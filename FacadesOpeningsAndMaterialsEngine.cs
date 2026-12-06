using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    /// <summary>
    /// Реестр детерминированных марок окон (ОК-1, ОК-2...) и дверей (Д-1, Д-2...) по типоразмерам модели.
    /// </summary>
    public sealed class OpeningMarkRegistry
    {
        public Dictionary<long, string> TypeIdToMark { get; } = [];
        public HashSet<long> GeneratedElementIds { get; } = [];
    }

    /// <summary>
    /// Модуль оформления проёмов (марки ОК-1/Д-2 через IndependentTag, групповые размеры и отметки проёмов),
    /// выносок материалов ведомости отделки (MaterialTag или TextNote с Leaders, без пересечений),
    /// элементов фасада (ограждение террасы, водостоки, козырьки, вывески) и создания ViewSchedule ведомости отделки.
    /// </summary>
    public static class FacadesOpeningsAndMaterialsEngine
    {
        public readonly record struct Rect2D(double UMin, double VMin, double UMax, double VMax)
        {
            public bool Intersects(Rect2D other, double pad = 0.0) =>
                UMin - pad < other.UMax && UMax + pad > other.UMin &&
                VMin - pad < other.VMax && VMax + pad > other.VMin;
        }

        private sealed class VisibleOpeningInfo
        {
            public required FamilyInstance Instance { get; init; }
            public bool IsWindow { get; init; }
            public long TypeIdValue { get; init; }
            public string Mark { get; set; } = string.Empty;
            public double UMin { get; init; }
            public double UMax { get; init; }
            public double VMin { get; init; }
            public double VMax { get; init; }
            public double UCenter => (UMin + UMax) * 0.5;
            public double VCenter => (VMin + VMax) * 0.5;
            public double WidthFt => Math.Max(0.0, UMax - UMin);
            public double HeightFt => Math.Max(0.0, VMax - VMin);
            public double ZMin { get; init; }
            public double ZMax { get; init; }
            public XYZ CenterWorld { get; init; } = XYZ.Zero;
            public Rect2D Box => new(UMin, VMin, UMax, VMax);
        }

        private static double MmToFeet(double mm) =>
            UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);

        private static double FeetToMm(double feet) =>
            UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Millimeters);

        private static double FeetToMeters(double feet) =>
            UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Meters);

        #region 1. Реестр марок окон и дверей (ОК-1, Д-2)

        public static OpeningMarkRegistry BuildOpeningMarkRegistry(Document doc)
        {
            OpeningMarkRegistry reg = new OpeningMarkRegistry();

            AssignTypeMarksForCategory(doc, BuiltInCategory.OST_Windows, "ОК-", reg);
            AssignTypeMarksForCategory(doc, BuiltInCategory.OST_Doors, "Д-", reg);

            return reg;
        }

        private static void AssignTypeMarksForCategory(
            Document doc,
            BuiltInCategory cat,
            string prefix,
            OpeningMarkRegistry reg)
        {
            List<FamilySymbol> usedTypes = new FilteredElementCollector(doc)
                .OfCategory(cat)
                .WhereElementIsNotElementType()
                .OfType<FamilyInstance>()
                .Select(fi => fi.Symbol)
                .Where(s => s != null)
                .GroupBy(s => s.Id.Value)
                .Select(g => g.First())
                .OrderBy(s => GetSymbolWidthMm(s))
                .ThenBy(s => GetSymbolHeightMm(s))
                .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            HashSet<string> reserved = new(StringComparer.OrdinalIgnoreCase);
            foreach (FamilySymbol sym in usedTypes)
            {
                string? tm = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString()?.Trim();
                if (!string.IsNullOrWhiteSpace(tm) &&
                    tm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    reg.TypeIdToMark[sym.Id.Value] = tm;
                    reserved.Add(tm);
                }
            }

            int nextNum = 1;
            foreach (FamilySymbol sym in usedTypes)
            {
                if (reg.TypeIdToMark.ContainsKey(sym.Id.Value)) continue;
                string candidate;
                do
                {
                    candidate = $"{prefix}{nextNum++}";
                }
                while (reserved.Contains(candidate));

                reg.TypeIdToMark[sym.Id.Value] = candidate;
                reserved.Add(candidate);
            }
        }

        private static double GetSymbolWidthMm(FamilySymbol sym)
        {
            Parameter? p = sym.get_Parameter(BuiltInParameter.WINDOW_WIDTH)
                           ?? sym.get_Parameter(BuiltInParameter.DOOR_WIDTH)
                           ?? sym.get_Parameter(BuiltInParameter.GENERIC_WIDTH);
            return p != null && p.HasValue ? FeetToMm(p.AsDouble()) : 0.0;
        }

        private static double GetSymbolHeightMm(FamilySymbol sym)
        {
            Parameter? p = sym.get_Parameter(BuiltInParameter.WINDOW_HEIGHT)
                           ?? sym.get_Parameter(BuiltInParameter.DOOR_HEIGHT)
                           ?? sym.get_Parameter(BuiltInParameter.GENERIC_HEIGHT);
            return p != null && p.HasValue ? FeetToMm(p.AsDouble()) : 0.0;
        }

        #endregion

        #region 2. Маркировка и размеры проёмов (OST_Windows, OST_Doors)

        /// <summary>
        /// Находит видимые проёмы на данном фасаде, гарантирует заполнение параметра «Марка» (ОК-1 / Д-2),
        /// расставляет марки через IndependentTag (без дубликатов), групповые размеры проёмов и отметки низа/верха.
        /// </summary>
        public static (int TaggedCount, int GeneratedMarksCount, int DimsAdded, List<Rect2D> OpeningBoxes) ProcessFacadeOpenings(
            Document doc,
            ViewSection facade,
            FacadePlanSpec spec,
            FacadeModelAnalysis analysis,
            OpeningMarkRegistry markRegistry,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            XYZ viewDir,
            double scaleFt,
            DimensionType? dimType,
            TextNoteType bodyTextType,
            GraphicsStyle? thinStyle,
            FacadesSettings settings,
            Action<int, int, string>? reportProgress = null,
            Func<bool>? isCancelled = null)
        {
            List<VisibleOpeningInfo> openings = CollectFrontFacingOpenings(
                doc, facade, spec, analysis, origin, rightDir, upDir, viewDir);

            List<Rect2D> openingBoxes = openings.Select(o => o.Box).ToList();
            if (openings.Count == 0)
            {
                return (0, 0, 0, openingBoxes);
            }

            // 1. Определяем и при необходимости записываем марки ОК-1 / Д-2 в параметр Mark (и Type Mark если пуст)
            int generatedCount = 0;
            int idx = 0;
            bool needGranularProgress = openings.Count >= 50 || analysis.OpeningsCount >= 500;

            foreach (VisibleOpeningInfo op in openings)
            {
                idx++;
                if (isCancelled?.Invoke() == true) break;
                if (needGranularProgress && (idx % 25 == 0 || idx == openings.Count))
                {
                    reportProgress?.Invoke(idx, openings.Count, $"{spec.ViewName}: маркировка проёмов ({idx}/{openings.Count})...");
                }

                Parameter? markParam = op.Instance.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
                string curMark = markParam?.AsString()?.Trim() ?? string.Empty;

                if (string.IsNullOrWhiteSpace(curMark))
                {
                    string generated = markRegistry.TypeIdToMark.TryGetValue(op.TypeIdValue, out string? mapped)
                        ? mapped
                        : (op.IsWindow ? "ОК-1" : "Д-1");

                    op.Mark = generated;
                    if (settings.WriteOpeningMarksToModel)
                    {
                        try
                        {
                            if (markParam is { IsReadOnly: false })
                            {
                                markParam.Set(generated);
                                if (markRegistry.GeneratedElementIds.Add(op.Instance.Id.Value))
                                {
                                    generatedCount++;
                                }
                            }

                            // Синхронно заполняем Type Mark у типоразмера, если он пуст — тогда любая русская марка (по Mark или Type Mark) покажет ОК-1 / Д-2!
                            Parameter? typeMarkParam = op.Instance.Symbol?.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                            if (typeMarkParam is { IsReadOnly: false } && string.IsNullOrWhiteSpace(typeMarkParam.AsString()))
                            {
                                typeMarkParam.Set(generated);
                            }
                        }
                        catch { }
                    }
                }
                else
                {
                    op.Mark = curMark;
                }
            }

            // 2. Расставляем марки проёмов через IndependentTag (без дубликатов при повторном запуске!)
            int taggedCount = 0;
            if (settings.TagOpenings)
            {
                FamilySymbol? winTagSym = ResolveOpeningTagSymbol(doc, BuiltInCategory.OST_WindowTags, settings.WindowTagTypeName, @"Архитектурные\Марка окна.rfa");
                FamilySymbol? doorTagSym = ResolveOpeningTagSymbol(doc, BuiltInCategory.OST_DoorTags, settings.DoorTagTypeName, @"Архитектурные\Марка двери.rfa");

                HashSet<long> alreadyTaggedIds = CollectAlreadyTaggedElementIds(doc, facade.Id);
                List<XYZ> placedTagCenters = [];
                double minTagDist = 4.2 * scaleFt;

                int tIdx = 0;
                foreach (VisibleOpeningInfo op in openings)
                {
                    tIdx++;
                    if (isCancelled?.Invoke() == true) break;
                    if (needGranularProgress && (tIdx % 25 == 0 || tIdx == openings.Count))
                    {
                        reportProgress?.Invoke(tIdx, openings.Count, $"{spec.ViewName}: расстановка марок ({tIdx}/{openings.Count})...");
                    }

                    if (alreadyTaggedIds.Contains(op.Instance.Id.Value))
                    {
                        taggedCount++;
                        continue;
                    }

                    XYZ tagPt = origin + (op.UCenter * rightDir) + (op.VCenter * upDir);

                    // Если проёмы очень узкие и стоят вплотную, слегка смещаем марку вверх, чтобы кружки не налезли
                    if (placedTagCenters.Any(p => p.DistanceTo(tagPt) < minTagDist))
                    {
                        tagPt = origin + (op.UCenter * rightDir) + ((op.VMax - (2.5 * scaleFt)) * upDir);
                    }

                    FamilySymbol? sym = op.IsWindow ? winTagSym : doorTagSym;
                    bool created = false;

                    if (sym != null)
                    {
                        try
                        {
                            if (!sym.IsActive) sym.Activate();
                            IndependentTag? tag = IndependentTag.Create(
                                doc,
                                sym.Id,
                                facade.Id,
                                new Reference(op.Instance),
                                false,
                                TagOrientation.Horizontal,
                                tagPt);
                            if (tag != null)
                            {
                                created = true;
                                alreadyTaggedIds.Add(op.Instance.Id.Value);
                                placedTagCenters.Add(tagPt);
                                taggedCount++;
                            }
                        }
                        catch { }
                    }

                    if (!created)
                    {
                        // Резервный вариант: аккуратная текстовая марка шрифтом GOST type A, если в шаблоне нет семейства марки
                        try
                        {
                            TextNote tn = TextNote.Create(doc, facade.Id, tagPt, op.Mark, new TextNoteOptions
                            {
                                TypeId = bodyTextType.Id,
                                HorizontalAlignment = HorizontalTextAlignment.Center
                            });
                            FacadesAnnotationsEngine.TagFacadeElement(tn, "OPENING_MARK");
                            placedTagCenters.Add(tagPt);
                            taggedCount++;
                        }
                        catch { }
                    }
                }
            }

            // 3. Групповые размеры проёмов (ширина и высота рядом с представителем каждой уникальной группы проёмов!)
            int dimsAdded = 0;
            if (settings.DimensionOpenings && dimType != null)
            {
                List<Dimension> existingDims = new FilteredElementCollector(doc, facade.Id)
                    .OfClass(typeof(Dimension))
                    .Cast<Dimension>()
                    .ToList();

                // Группируем одинаковые проёмы (тип + округлённые до 20 мм габариты)
                var groups = openings
                    .GroupBy(o => (
                        o.IsWindow,
                        o.TypeIdValue,
                        W: (int)Math.Round(FeetToMm(o.WidthFt) / 20.0) * 20,
                        H: (int)Math.Round(FeetToMm(o.HeightFt) / 20.0) * 20))
                    .Where(g => g.Key.W >= 300 && g.Key.H >= 300)
                    .OrderByDescending(g => g.Count())
                    .ThenBy(g => g.Min(o => o.UMin))
                    .ToList();

                List<Rect2D> usedDimZones = [];

                foreach (var grp in groups)
                {
                    if (isCancelled?.Invoke() == true) break;

                    // Выбираем одного представителя группы с наибольшим свободным пространством вокруг
                    VisibleOpeningInfo rep = PickBestRepresentativeOpening(grp.ToList(), openings, usedDimZones, scaleFt);

                    // Ширина проёма (горизонтальный размер чуть выше проёма)
                    double vWidthDim = rep.VMax + (3.2 * scaleFt);
                    Rect2D wZone = new(rep.UMin, vWidthDim - (2.0 * scaleFt), rep.UMax, vWidthDim + (3.0 * scaleFt));
                    if (!usedDimZones.Any(z => z.Intersects(wZone)) &&
                        !openings.Any(o => o != rep && o.Box.Intersects(wZone)))
                    {
                        if (TryCreateOpeningDimension(doc, facade, rep.Instance, FamilyInstanceReferenceType.Left, FamilyInstanceReferenceType.Right,
                            origin + (rep.UMin * rightDir) + (vWidthDim * upDir),
                            origin + (rep.UMax * rightDir) + (vWidthDim * upDir),
                            rightDir, dimType, existingDims))
                        {
                            dimsAdded++;
                            usedDimZones.Add(wZone);
                        }
                    }

                    // Высота проёма (вертикальный размер чуть правее проёма)
                    double uHeightDim = rep.UMax + (3.2 * scaleFt);
                    Rect2D hZone = new(uHeightDim - (2.0 * scaleFt), rep.VMin, uHeightDim + (3.5 * scaleFt), rep.VMax);
                    if (!usedDimZones.Any(z => z.Intersects(hZone)) &&
                        !openings.Any(o => o != rep && o.Box.Intersects(hZone)))
                    {
                        if (TryCreateOpeningDimension(doc, facade, rep.Instance, FamilyInstanceReferenceType.Bottom, FamilyInstanceReferenceType.Top,
                            origin + (uHeightDim * rightDir) + (rep.VMin * upDir),
                            origin + (uHeightDim * rightDir) + (rep.VMax * upDir),
                            upDir, dimType, existingDims))
                        {
                            dimsAdded++;
                            usedDimZones.Add(hZone);
                        }
                    }

                    // Если у нестандартного семейства отсутствуют опорные плоскости Left/Right/Top/Bottom -> ставим компактный текст «1500×1800»
                    if (!usedDimZones.Contains(wZone) && !usedDimZones.Contains(hZone) &&
                        !usedDimZones.Any(z => z.Intersects(wZone)))
                    {
                        try
                        {
                            int wMm = (int)Math.Round(FeetToMm(rep.WidthFt) / 10.0) * 10;
                            int hMm = (int)Math.Round(FeetToMm(rep.HeightFt) / 10.0) * 10;
                            XYZ lblPt = origin + (rep.UCenter * rightDir) + ((rep.VMax + (3.8 * scaleFt)) * upDir);
                            TextNote tn = TextNote.Create(doc, facade.Id, lblPt, $"{wMm}×{hMm}", new TextNoteOptions
                            {
                                TypeId = bodyTextType.Id,
                                HorizontalAlignment = HorizontalTextAlignment.Center
                            });
                            FacadesAnnotationsEngine.TagFacadeElement(tn, "OPENING_DIM");
                            usedDimZones.Add(wZone);
                            dimsAdded++;
                        }
                        catch { }
                    }

                    // 4. Высотные отметки низа и верха проёма прямо у представителя группы, если позволяет место
                    if (settings.AddOpeningElevations && rep.HeightFt >= MmToFeet(800.0))
                    {
                        double uEl = rep.UMin - (1.8 * scaleFt);
                        Rect2D elZone = new(uEl - (15.0 * scaleFt), rep.VMin - (2.0 * scaleFt), uEl + (1.0 * scaleFt), rep.VMax + (6.0 * scaleFt));
                        bool freeLeft = !openings.Any(o => o != rep && o.Box.Intersects(elZone)) &&
                                        !usedDimZones.Any(z => z.Intersects(elZone));

                        if (freeLeft)
                        {
                            string headStr = FacadesAnnotationsEngine.FormatGostElevationMeters(FeetToMeters(rep.ZMax));
                            FacadesAnnotationsEngine.DrawGostElevationMarkWithLabel(
                                doc, facade, origin, rightDir, upDir,
                                uEl, rep.VMax, headStr, string.Empty,
                                scaleFt, bodyTextType.Id, thinStyle, shelfToLeft: true);

                            if (rep.IsWindow && (rep.ZMax - rep.ZMin) >= MmToFeet(900.0))
                            {
                                string sillStr = FacadesAnnotationsEngine.FormatGostElevationMeters(FeetToMeters(rep.ZMin));
                                FacadesAnnotationsEngine.DrawGostElevationMarkWithLabel(
                                    doc, facade, origin, rightDir, upDir,
                                    uEl, rep.VMin, sillStr, string.Empty,
                                    scaleFt, bodyTextType.Id, thinStyle, shelfToLeft: true);
                            }

                            usedDimZones.Add(elZone);
                        }
                    }
                }
            }

            return (taggedCount, generatedCount, dimsAdded, openingBoxes);
        }

        private static List<VisibleOpeningInfo> CollectFrontFacingOpenings(
            Document doc,
            ViewSection facade,
            FacadePlanSpec spec,
            FacadeModelAnalysis analysis,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            XYZ viewDir)
        {
            List<VisibleOpeningInfo> result = [];
            ElementFilter winOrDoor = new LogicalOrFilter(
                new ElementCategoryFilter(BuiltInCategory.OST_Windows),
                new ElementCategoryFilter(BuiltInCategory.OST_Doors));

            double depth = Math.Max(MmToFeet(1000.0), spec.FacadeDepthFt);

            foreach (FamilyInstance fi in new FilteredElementCollector(doc, facade.Id)
                .WherePasses(winOrDoor)
                .WhereElementIsNotElementType()
                .OfType<FamilyInstance>())
            {
                if (fi.SuperComponent != null) continue; // Вложенные подсемейства не маркируем отдельно

                BoundingBoxXYZ? bb = fi.get_BoundingBox(facade) ?? fi.get_BoundingBox(null);
                if (bb == null) continue;

                XYZ center = (bb.Min + bb.Max) * 0.5;

                // Проверяем, что проём находится в наружной стене (или без стены) и обращён к данному фасаду
                Wall? hostWall = fi.Host as Wall;
                if (hostWall != null && !FacadesViewBuilder.IsLikelyExteriorWall(doc, hostWall))
                {
                    continue;
                }

                XYZ faceVec = hostWall != null ? hostWall.Orientation : fi.FacingOrientation;
                if (faceVec != null && faceVec.GetLength() > 1e-4)
                {
                    faceVec = new XYZ(faceVec.X, faceVec.Y, 0.0);
                    if (faceVec.GetLength() > 1e-4)
                    {
                        faceVec = faceVec.Normalize();
                        double absAlign = Math.Abs(faceVec.DotProduct(viewDir));
                        if (absAlign < 0.72) continue; // Перпендикулярная (боковая) стена — видна ребром!

                        double depthTowardViewer = (center - analysis.ObbCenterWorld).DotProduct(viewDir);
                        double signedDot = faceVec.DotProduct(viewDir);

                        // Исключаем проёмы противоположного заднего фасада:
                        // берём проём, если он в передней половине здания ИЛИ его наружная нормаль явно смотрит на нас
                        if (depthTowardViewer < -0.15 * depth && signedDot < 0.55)
                        {
                            continue;
                        }
                        if (depthTowardViewer < -0.35 * depth && signedDot < 0.75)
                        {
                            continue;
                        }
                    }
                }

                // Проецируем 8 вершин BoundingBox проёма в плоскость (U, V) фасада
                XYZ[] corners =
                [
                    new(bb.Min.X, bb.Min.Y, bb.Min.Z),
                    new(bb.Max.X, bb.Min.Y, bb.Min.Z),
                    new(bb.Max.X, bb.Max.Y, bb.Min.Z),
                    new(bb.Min.X, bb.Max.Y, bb.Min.Z),
                    new(bb.Min.X, bb.Min.Y, bb.Max.Z),
                    new(bb.Max.X, bb.Min.Y, bb.Max.Z),
                    new(bb.Max.X, bb.Max.Y, bb.Max.Z),
                    new(bb.Min.X, bb.Max.Y, bb.Max.Z)
                ];

                double uMin = double.MaxValue, uMax = double.MinValue;
                double vMin = double.MaxValue, vMax = double.MinValue;
                foreach (XYZ c in corners)
                {
                    XYZ rel = c - origin;
                    double u = rel.DotProduct(rightDir);
                    double v = rel.DotProduct(upDir);
                    if (u < uMin) uMin = u;
                    if (u > uMax) uMax = u;
                    if (v < vMin) vMin = v;
                    if (v > vMax) vMax = v;
                }

                if ((uMax - uMin) < MmToFeet(200.0) || (vMax - vMin) < MmToFeet(200.0))
                    continue;

                bool isWindow = fi.Category?.Id.Value == (long)BuiltInCategory.OST_Windows;
                result.Add(new VisibleOpeningInfo
                {
                    Instance = fi,
                    IsWindow = isWindow,
                    TypeIdValue = fi.GetTypeId().Value,
                    UMin = uMin,
                    UMax = uMax,
                    VMin = vMin,
                    VMax = vMax,
                    ZMin = bb.Min.Z,
                    ZMax = bb.Max.Z,
                    CenterWorld = center
                });
            }

            return result.OrderBy(o => o.UMin).ThenBy(o => o.VMin).ToList();
        }

        private static VisibleOpeningInfo PickBestRepresentativeOpening(
            List<VisibleOpeningInfo> group,
            List<VisibleOpeningInfo> allOpenings,
            List<Rect2D> usedDimZones,
            double scaleFt)
        {
            if (group.Count == 1) return group[0];

            VisibleOpeningInfo best = group[0];
            double bestScore = double.MinValue;

            foreach (VisibleOpeningInfo cand in group)
            {
                double minDist = double.MaxValue;
                foreach (VisibleOpeningInfo other in allOpenings)
                {
                    if (other == cand) continue;
                    double du = Math.Max(0.0, Math.Max(other.UMin - cand.UMax, cand.UMin - other.UMax));
                    double dv = Math.Max(0.0, Math.Max(other.VMin - cand.VMax, cand.VMin - other.VMax));
                    double d = Math.Sqrt((du * du) + (dv * dv));
                    if (d < minDist) minDist = d;
                }

                bool overlapsUsed = usedDimZones.Any(z => z.Intersects(cand.Box, 3.0 * scaleFt));
                double score = Math.Min(minDist, MmToFeet(4000.0)) - (overlapsUsed ? 100.0 : 0.0);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = cand;
                }
            }

            return best;
        }

        private static bool TryCreateOpeningDimension(
            Document doc,
            ViewSection facade,
            FamilyInstance fi,
            FamilyInstanceReferenceType refTypeA,
            FamilyInstanceReferenceType refTypeB,
            XYZ p0,
            XYZ p1,
            XYZ dir,
            DimensionType dimType,
            List<Dimension> existingDims)
        {
            if (p0.DistanceTo(p1) < MmToFeet(100.0)) return false;

            try
            {
                IList<Reference> refsA = fi.GetReferences(refTypeA);
                IList<Reference> refsB = fi.GetReferences(refTypeB);
                if (refsA == null || refsA.Count == 0 || refsB == null || refsB.Count == 0)
                    return false;

                Line line = Line.CreateBound(p0, p1);
                if (FacadesAnnotationsEngine.HasSimilarDimension(existingDims, line, dir, 2))
                    return false;

                ReferenceArray ra = new ReferenceArray();
                ra.Append(refsA[0]);
                ra.Append(refsB[0]);

                Dimension? dim = doc.Create.NewDimension(facade, line, ra, dimType);
                if (dim != null)
                {
                    existingDims.Add(dim);
                    return true;
                }
            }
            catch { }

            return false;
        }

        private static HashSet<long> CollectAlreadyTaggedElementIds(Document doc, ElementId viewId)
        {
            HashSet<long> ids = [];
            foreach (IndependentTag tag in new FilteredElementCollector(doc, viewId)
                .OfClass(typeof(IndependentTag))
                .Cast<IndependentTag>())
            {
                try
                {
                    foreach (ElementId id in tag.GetTaggedLocalElementIds())
                    {
                        if (id != ElementId.InvalidElementId)
                            ids.Add(id.Value);
                    }
                }
                catch { }
            }
            return ids;
        }

        private static FamilySymbol? ResolveOpeningTagSymbol(
            Document doc,
            BuiltInCategory tagCat,
            string preferredName,
            string fallbackRelativeRfa)
        {
            List<FamilySymbol> loaded = new FilteredElementCollector(doc)
                .OfCategory(tagCat)
                .WhereElementIsElementType()
                .OfType<FamilySymbol>()
                .ToList();

            if (!string.IsNullOrWhiteSpace(preferredName))
            {
                FamilySymbol? exact = loaded.FirstOrDefault(s =>
                    $"{s.FamilyName} : {s.Name}".Equals(preferredName, StringComparison.OrdinalIgnoreCase) ||
                    s.Name.Equals(preferredName, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
            }

            // Предпочитаем российскую марку (ГОСТ / ADSK / Марка окна / Марка двери)
            FamilySymbol? russian = loaded.FirstOrDefault(s =>
                s.FamilyName.Contains("Марка", StringComparison.OrdinalIgnoreCase) ||
                s.FamilyName.Contains("ГОСТ", StringComparison.OrdinalIgnoreCase) ||
                s.FamilyName.Contains("ADSK", StringComparison.OrdinalIgnoreCase));
            if (russian != null) return russian;

            // Пробуем подгрузить из встроенной библиотеки Annotations\ плагина
            string? rootDir = GostAnnotationsManager.ResolveAnnotationsRootDir();
            if (!string.IsNullOrWhiteSpace(rootDir))
            {
                string rfaPath = Path.Combine(rootDir, fallbackRelativeRfa);
                if (File.Exists(rfaPath))
                {
                    try
                    {
                        if (doc.LoadFamily(rfaPath, out Family fam) && fam != null)
                        {
                            ElementId? firstId = fam.GetFamilySymbolIds().FirstOrDefault();
                            if (firstId != null && doc.GetElement(firstId) is FamilySymbol newlyLoaded)
                                return newlyLoaded;
                        }
                    }
                    catch { }
                }
            }

            return loaded.FirstOrDefault();
        }

        #endregion

        #region 3. Выноски материалов (ведомость отделки 1–5) и элементов фасада без пересечений

        private sealed class CalloutCandidate
        {
            public required Element Element { get; init; }
            public required string Text { get; init; }
            public double TargetU { get; init; }
            public double TargetV { get; init; }
            public int SortPriority { get; init; }
            public bool IsMaterial { get; init; }
            public FacadeFinishPosition? FinishPosition { get; init; }
        }

        /// <summary>
        /// Находит элементы фасада по позициям ведомости отделки (1..5), ставит не более 2 выносок на позицию
        /// (MaterialTag при выборе в настройках или TextNote с Leaders в формате «1 Панели НГ, RAL 9002»),
        /// укладывает их в столбик справа (и при необходимости слева) без пересечения проёмов и друг друга,
        /// а также подписывает элементы фасада (ограждение террасы, водостоки, козырьки, вывески).
        /// </summary>
        public static (int MaterialCallouts, int FacadeElementLabels, bool TerraceRailingVisibleOnFacade, double RightmostU)
            PlaceMaterialCalloutsAndFacadeElements(
                Document doc,
                ViewSection facade,
                FacadePlanSpec spec,
                FacadeModelAnalysis analysis,
                XYZ origin,
                XYZ rightDir,
                XYZ upDir,
                XYZ viewDir,
                double uMinModel,
                double uMaxModel,
                double vMinModel,
                double vMaxModel,
                double scaleFt,
                TextNoteType bodyTextType,
                GraphicsStyle? thinStyle,
                List<Rect2D> openingBoxes,
                FacadesSettings settings,
                FacadesBatchResult batchResult)
        {
            double rightmostU = uMaxModel + (18.0 * scaleFt);
            List<CalloutCandidate> candidates = [];

            // 1. Позиции ведомости отделки 1..5 (связь со слоями наружных стен через их материалы!)
            if (settings.AddMaterialCallouts && settings.FinishPositions.Count > 0)
            {
                ElementFilter finishFilter = new LogicalOrFilter(new List<ElementFilter>
                {
                    new ElementCategoryFilter(BuiltInCategory.OST_Walls),
                    new ElementCategoryFilter(BuiltInCategory.OST_Windows),
                    new ElementCategoryFilter(BuiltInCategory.OST_Doors),
                    new ElementCategoryFilter(BuiltInCategory.OST_Roofs),
                    new ElementCategoryFilter(BuiltInCategory.OST_CurtainWallPanels),
                    new ElementCategoryFilter(BuiltInCategory.OST_CurtainWallMullions)
                });

                List<Element> facadeElements = new FilteredElementCollector(doc, facade.Id)
                    .WhereElementIsNotElementType()
                    .WherePasses(finishFilter)
                    .ToList();

                // Связываем материалы слоёв наружных стен с позициями ведомости отделки (заполняем Mark/Comments/Description для ViewSchedule)
                SyncFacadeMaterialsWithFinishSchedule(doc, facadeElements, settings.FinishPositions);

                double uMidModel = (uMinModel + uMaxModel) * 0.5;
                double wideFacadeThreshold = MmToFeet(18000.0);
                bool allowTwoPerPosition = (uMaxModel - uMinModel) >= wideFacadeThreshold;

                foreach (FacadeFinishPosition pos in settings.FinishPositions.OrderBy(p => p.PositionNumber))
                {
                    List<(Element El, double U, double V)> matches = [];

                    foreach (Element el in facadeElements)
                    {
                        if (el is Wall w && !FacadesViewBuilder.IsLikelyExteriorWall(doc, w)) continue;
                        FacadeFinishPosition? m = FacadesViewBuilder.MatchFinishPositionForElement(doc, el, settings.FinishPositions);
                        if (m == null || m.PositionNumber != pos.PositionNumber) continue;

                        if (!TryPickCleanAnchorPointOnElement(doc, el, facade, origin, rightDir, upDir, viewDir,
                            analysis, spec, openingBoxes, scaleFt, pos.PositionNumber, out double au, out double av))
                        {
                            continue;
                        }

                        matches.Add((el, au, av));
                    }

                    if (matches.Count == 0) continue;

                    // Берём 1 (или максимум 2 для широких фасадов с элементами по обе стороны) представителя — не более 2 раз на фасад!
                    List<(Element El, double U, double V)> chosen = [];
                    var rightBest = matches.OrderByDescending(x => x.U).First();
                    chosen.Add(rightBest);

                    if (allowTwoPerPosition && pos.PositionNumber is 1 or 2)
                    {
                        var farOther = matches
                            .Where(x => Math.Abs(x.U - rightBest.U) > MmToFeet(10000.0) && x.U < uMidModel)
                            .OrderBy(x => x.U)
                            .FirstOrDefault();
                        if (farOther.El != null && chosen.Count < 2)
                        {
                            // Учитываем, что слева уже стоит столбик отметок — вторую выноску добавляем только если она не конфликтует
                            chosen.Add(farOther);
                        }
                    }

                    foreach (var ch in chosen.Take(2))
                    {
                        candidates.Add(new CalloutCandidate
                        {
                            Element = ch.El,
                            Text = pos.FormatCalloutText(),
                            TargetU = ch.U,
                            TargetV = ch.V,
                            SortPriority = pos.PositionNumber,
                            IsMaterial = true,
                            FinishPosition = pos
                        });
                    }
                }
            }

            // 2. Элементы фасада: ограждение террасы, водостоки, козырьки, вывески
            bool terraceRailingVisible = false;
            if (settings.AnnotateFacadeElements)
            {
                // 2a. Ограждение террасы (OST_StairsRailing)
                Element? terraceRail = null;
                double railU = 0, railV = 0;
                foreach (Element r in new FilteredElementCollector(doc, facade.Id)
                    .OfCategory(BuiltInCategory.OST_StairsRailing)
                    .WhereElementIsNotElementType())
                {
                    BoundingBoxXYZ? bb = r.get_BoundingBox(facade) ?? r.get_BoundingBox(null);
                    if (bb == null) continue;
                    if (bb.Max.Z > analysis.GroundZFt + MmToFeet(2400.0))
                    {
                        terraceRailingVisible = true;
                        if (terraceRail == null)
                        {
                            XYZ pt = new((bb.Min.X + bb.Max.X) * 0.5, (bb.Min.Y + bb.Max.Y) * 0.5, (bb.Min.Z + bb.Max.Z) * 0.5);
                            terraceRail = r;
                            railU = (pt - origin).DotProduct(rightDir);
                            railV = (pt - origin).DotProduct(upDir);
                        }
                    }
                }

                if (terraceRail != null)
                {
                    candidates.Add(new CalloutCandidate
                    {
                        Element = terraceRail,
                        Text = "Ограждение террасы",
                        TargetU = railU,
                        TargetV = railV,
                        SortPriority = 20,
                        IsMaterial = false
                    });
                }

                // 2b. Водостоки, козырьки и вывески
                TryAddNamedFacadeElementCandidate(doc, facade, origin, rightDir, upDir,
                    [BuiltInCategory.OST_Gutter, BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_GenericModel],
                    ["водосто", "водоотв", "желоб", "downspout", "gutter", "rainwater"],
                    "Водосточная система", 21, candidates, forceCategoryMatch: BuiltInCategory.OST_Gutter);

                TryAddNamedFacadeElementCandidate(doc, facade, origin, rightDir, upDir,
                    [BuiltInCategory.OST_Roofs, BuiltInCategory.OST_GenericModel, BuiltInCategory.OST_StructuralFraming],
                    ["козыр", "навес", "canopy", "awning"],
                    "Козырёк над входом", 22, candidates);

                TryAddNamedFacadeElementCandidate(doc, facade, origin, rightDir, upDir,
                    [BuiltInCategory.OST_GenericModel, BuiltInCategory.OST_Furniture, BuiltInCategory.OST_SpecialityEquipment],
                    ["вывеск", "логотип", "реклам", "signage", "sign"],
                    "Вывеска", 23, candidates);
            }

            // 3. Раскладываем все выноски в аккуратный столбик СПРАВА от фасада (чтобы не конфликтовать со столбиком отметок слева!)
            //    и с проверкой на отсутствие пересечений выносок и текстов друг с другом!
            FamilySymbol? preferredMatTag = !string.IsNullOrWhiteSpace(settings.MaterialTagTypeName)
                ? ResolveOpeningTagSymbol(doc, BuiltInCategory.OST_MaterialTags, settings.MaterialTagTypeName, @"Архитектурные\Марка материала.rfa")
                : null;

            List<CalloutCandidate> ordered = candidates
                .OrderBy(c => c.TargetV)
                .ThenBy(c => c.SortPriority)
                .ToList();

            double uShelfStart = uMaxModel + (10.0 * scaleFt);
            double minRowStep = 7.2 * scaleFt;
            double lastPlacedV = double.MinValue;
            List<Rect2D> placedLabelRects = [];

            int matCalloutsPlaced = 0;
            int elemLabelsPlaced = 0;

            foreach (CalloutCandidate cand in ordered)
            {
                double vShelf = Math.Max(cand.TargetV, vMinModel + (2.0 * scaleFt));
                if (lastPlacedV > double.MinValue && (vShelf - lastPlacedV) < minRowStep)
                {
                    vShelf = lastPlacedV + minRowStep;
                }

                double textWidthFt = Math.Max(22.0, cand.Text.Length * 1.55 + 3.0) * scaleFt;
                Rect2D candRect = new(uShelfStart, vShelf - (1.8 * scaleFt), uShelfStart + textWidthFt, vShelf + (3.2 * scaleFt));

                // Проверяем, нет ли пересечения с другими подписями
                bool hasOverlap = placedLabelRects.Any(r => r.Intersects(candRect));
                if (hasOverlap)
                {
                    vShelf = placedLabelRects.Max(r => r.VMax) + (2.2 * scaleFt);
                    candRect = new(uShelfStart, vShelf - (1.8 * scaleFt), uShelfStart + textWidthFt, vShelf + (3.2 * scaleFt));
                    hasOverlap = placedLabelRects.Any(r => r.Intersects(candRect));
                }

                if (hasOverlap)
                {
                    batchResult.Warnings.Add(new FacadeIssue
                    {
                        Category = "Перекрытие подписей",
                        Description = $"{spec.ViewName}: плотная компоновка выноски «{cand.Text}» (элемент ID {cand.Element.Id.Value}).",
                        ElementIds = [cand.Element.Id]
                    });
                    batchResult.ProblemElementIds.Add(cand.Element.Id);
                }

                // Точка привязки на фасаде + промежуточный излом выноски за правым контуром (выноска не пересекает проёмы!)
                double safeTargetU = AdjustAnchorToAvoidOpenings(cand.TargetU, cand.TargetV, uMinModel, uMaxModel, openingBoxes, scaleFt);
                XYZ pTarget = origin + (safeTargetU * rightDir) + (cand.TargetV * upDir);
                XYZ pElbow = origin + ((uShelfStart - (3.0 * scaleFt)) * rightDir) + (vShelf * upDir);
                XYZ pText = origin + (uShelfStart * rightDir) + ((vShelf + (1.8 * scaleFt)) * upDir);

                bool createdViaMaterialTag = false;
                if (cand.IsMaterial && preferredMatTag != null)
                {
                    createdViaMaterialTag = TryPlaceMaterialTag(doc, facade, cand.Element, preferredMatTag, pText);
                }

                if (!createdViaMaterialTag)
                {
                    bool placedNote = PlaceLeaderTextNote(
                        doc, facade, pText, pElbow, pTarget, cand.Text,
                        bodyTextType.Id, thinStyle, rightDir, upDir, scaleFt,
                        cand.IsMaterial ? "MAT_CALLOUT" : "FACADE_ELEM");

                    if (!placedNote) continue;
                }

                placedLabelRects.Add(candRect);
                lastPlacedV = vShelf;
                if (candRect.UMax + (4.0 * scaleFt) > rightmostU)
                {
                    rightmostU = candRect.UMax + (4.0 * scaleFt);
                }

                if (cand.IsMaterial) matCalloutsPlaced++;
                else elemLabelsPlaced++;
            }

            return (matCalloutsPlaced, elemLabelsPlaced, terraceRailingVisible, rightmostU);
        }

        private static bool TryPickCleanAnchorPointOnElement(
            Document doc,
            Element el,
            ViewSection facade,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            XYZ viewDir,
            FacadeModelAnalysis analysis,
            FacadePlanSpec spec,
            List<Rect2D> openingBoxes,
            double scaleFt,
            int posNum,
            out double uOut,
            out double vOut)
        {
            uOut = 0;
            vOut = 0;

            BoundingBoxXYZ? bb = el.get_BoundingBox(facade) ?? el.get_BoundingBox(null);
            if (bb == null) return false;

            XYZ center = (bb.Min + bb.Max) * 0.5;
            double depthTowardViewer = (center - analysis.ObbCenterWorld).DotProduct(viewDir);
            if (el is Wall && depthTowardViewer < -0.25 * Math.Max(MmToFeet(1000.0), spec.FacadeDepthFt))
            {
                // Не привязываем выноску к задней стене, если есть передняя
                Wall w = (Wall)el;
                if (w.Orientation.DotProduct(viewDir) < 0.5)
                    return false;
            }

            XYZ[] corners =
            [
                new(bb.Min.X, bb.Min.Y, bb.Min.Z),
                new(bb.Max.X, bb.Min.Y, bb.Min.Z),
                new(bb.Max.X, bb.Max.Y, bb.Min.Z),
                new(bb.Min.X, bb.Max.Y, bb.Min.Z),
                new(bb.Min.X, bb.Min.Y, bb.Max.Z),
                new(bb.Max.X, bb.Min.Y, bb.Max.Z),
                new(bb.Max.X, bb.Max.Y, bb.Max.Z),
                new(bb.Min.X, bb.Max.Y, bb.Max.Z)
            ];

            double uMin = double.MaxValue, uMax = double.MinValue;
            double vMin = double.MaxValue, vMax = double.MinValue;
            foreach (XYZ c in corners)
            {
                XYZ rel = c - origin;
                double u = rel.DotProduct(rightDir);
                double v = rel.DotProduct(upDir);
                if (u < uMin) uMin = u;
                if (u > uMax) uMax = u;
                if (v < vMin) vMin = v;
                if (v > vMax) vMax = v;
            }

            if ((uMax - uMin) < MmToFeet(150.0) || (vMax - vMin) < MmToFeet(100.0))
                return false;

            // Для панелей (поз.1) берём правую часть простенка; для цоколя (поз.2) — нижнюю зону; для парапета (поз.5) — верхний край
            double candU = posNum is 1 or 2 or 5
                ? uMax - Math.Min(MmToFeet(900.0), (uMax - uMin) * 0.2)
                : (uMin + uMax) * 0.5;

            double candV = posNum switch
            {
                2 => vMin + ((vMax - vMin) * 0.45),
                5 => vMax - Math.Min(MmToFeet(250.0), (vMax - vMin) * 0.25),
                _ => vMin + ((vMax - vMin) * 0.60)
            };

            // Для панелей и цоколя проверяем, чтобы точка не попадала внутрь окна/двери
            if (posNum is 1 or 2)
            {
                Rect2D ptBox = new(candU - scaleFt, candV - scaleFt, candU + scaleFt, candV + scaleFt);
                if (openingBoxes.Any(ob => ob.Intersects(ptBox)))
                {
                    candU = uMax - Math.Min(MmToFeet(300.0), (uMax - uMin) * 0.08);
                    candV = vMax - Math.Min(MmToFeet(450.0), (vMax - vMin) * 0.15);
                }
            }

            uOut = candU;
            vOut = candV;
            return true;
        }

        private static double AdjustAnchorToAvoidOpenings(
            double targetU,
            double targetV,
            double uMinModel,
            double uMaxModel,
            List<Rect2D> openingBoxes,
            double scaleFt)
        {
            // Проверяем, пересекает ли горизонтальный луч от targetU вправо (к правому столбцу выносок) какой-либо проём!
            // Если пересекает — переносим точку на правый торец простенка правее крайнего проёма на этом уровне V!
            double rightmostBlockingU = targetU;
            bool blocked = false;
            foreach (Rect2D ob in openingBoxes)
            {
                if (targetV >= ob.VMin - scaleFt && targetV <= ob.VMax + scaleFt && ob.UMax > targetU)
                {
                    blocked = true;
                    if (ob.UMax > rightmostBlockingU) rightmostBlockingU = ob.UMax;
                }
            }

            if (blocked && rightmostBlockingU + MmToFeet(250.0) <= uMaxModel)
            {
                return Math.Min(uMaxModel - MmToFeet(150.0), rightmostBlockingU + MmToFeet(350.0));
            }

            return Math.Max(uMinModel, Math.Min(uMaxModel, targetU));
        }

        private static bool TryPlaceMaterialTag(
            Document doc,
            ViewSection facade,
            Element el,
            FamilySymbol matTagSym,
            XYZ tagPos)
        {
            try
            {
                // Не дублируем MaterialTag при повторном запуске
                HashSet<long> tagged = CollectAlreadyTaggedElementIds(doc, facade.Id);
                if (tagged.Contains(el.Id.Value)) return true;

                if (!matTagSym.IsActive) matTagSym.Activate();
                IndependentTag? tag = IndependentTag.Create(
                    doc,
                    matTagSym.Id,
                    facade.Id,
                    new Reference(el),
                    true,
                    TagOrientation.Horizontal,
                    tagPos);
                return tag != null;
            }
            catch
            {
                return false;
            }
        }

        private static bool PlaceLeaderTextNote(
            Document doc,
            ViewSection facade,
            XYZ textPos,
            XYZ elbowPos,
            XYZ targetPos,
            string text,
            ElementId textTypeId,
            GraphicsStyle? thinStyle,
            XYZ rightDir,
            XYZ upDir,
            double scaleFt,
            string storageTag)
        {
            try
            {
                TextNote tn = TextNote.Create(doc, facade.Id, textPos, text, new TextNoteOptions
                {
                    TypeId = textTypeId,
                    HorizontalAlignment = HorizontalTextAlignment.Left
                });
                FacadesAnnotationsEngine.TagFacadeElement(tn, storageTag);

                // Используем нативную выноску TextNote с Leader (если Revit позволяет на данном виде)
                bool nativeLeaderAdded = false;
                try
                {
                    Leader leader = tn.AddLeader(TextNoteLeaderTypes.TNLT_STRAIGHT_L);
                    leader.End = targetPos;
                    leader.Elbow = elbowPos;
                    nativeLeaderAdded = true;
                }
                catch { }

                if (!nativeLeaderAdded)
                {
                    // Чёткая ГОСТ-линия-выноска с полкой и точкой, если нативный Leader недоступен
                    double shelfLen = Math.Max(18.0, text.Length * 1.55) * scaleFt;
                    XYZ shelfStart = elbowPos + (3.0 * scaleFt * rightDir);
                    XYZ shelfEnd = shelfStart + (shelfLen * rightDir);

                    foreach (Line seg in new[]
                    {
                        Line.CreateBound(targetPos, elbowPos),
                        Line.CreateBound(elbowPos, shelfEnd)
                    })
                    {
                        if (seg.Length > doc.Application.ShortCurveTolerance * 2.0)
                        {
                            DetailCurve dc = doc.Create.NewDetailCurve(facade, seg);
                            FacadesAnnotationsEngine.TagFacadeElement(dc, storageTag);
                            if (thinStyle != null) try { dc.LineStyle = thinStyle; } catch { }
                        }
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TryAddNamedFacadeElementCandidate(
            Document doc,
            ViewSection facade,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            BuiltInCategory[] categories,
            string[] keywords,
            string label,
            int priority,
            List<CalloutCandidate> candidates,
            BuiltInCategory? forceCategoryMatch = null)
        {
            List<ElementFilter> filters = categories.Select(c => (ElementFilter)new ElementCategoryFilter(c)).ToList();
            ElementFilter combined = filters.Count == 1 ? filters[0] : new LogicalOrFilter(filters);

            foreach (Element el in new FilteredElementCollector(doc, facade.Id)
                .WhereElementIsNotElementType()
                .WherePasses(combined))
            {
                bool catForce = forceCategoryMatch.HasValue && el.Category?.Id.Value == (long)forceCategoryMatch.Value;
                string nameAll = $"{el.Name} {doc.GetElement(el.GetTypeId())?.Name}";
                bool kwMatch = keywords.Any(k => nameAll.Contains(k, StringComparison.OrdinalIgnoreCase));
                if (!catForce && !kwMatch) continue;

                BoundingBoxXYZ? bb = el.get_BoundingBox(facade) ?? el.get_BoundingBox(null);
                if (bb == null) continue;

                XYZ mid = (bb.Min + bb.Max) * 0.5;
                candidates.Add(new CalloutCandidate
                {
                    Element = el,
                    Text = label,
                    TargetU = (mid - origin).DotProduct(rightDir),
                    TargetV = (mid - origin).DotProduct(upDir),
                    SortPriority = priority,
                    IsMaterial = false
                });
                return; // По одной выноске данного типа на фасад достаточно
            }
        }

        #endregion

        #region 4. Ведомость отделки фасадов (ViewSchedule по материалам: позиция, элемент, материал, цвет RAL)

        /// <summary>
        /// Связывает материалы слоёв наружных стен (CompoundStructure) и элементов фасада с позициями ведомости отделки,
        /// записывая номер позиции в Material: Mark, элемент в Material: Comments и RAL в Material: Description.
        /// </summary>
        private static void SyncFacadeMaterialsWithFinishSchedule(
            Document doc,
            List<Element> facadeElements,
            List<FacadeFinishPosition> positions)
        {
            HashSet<long> processedMatIds = [];

            foreach (Element el in facadeElements)
            {
                if (el is Wall w && !FacadesViewBuilder.IsLikelyExteriorWall(doc, w)) continue;
                FacadeFinishPosition? pos = FacadesViewBuilder.MatchFinishPositionForElement(doc, el, positions);
                if (pos == null) continue;

                List<ElementId> targetMatIds = [];

                // Приоритет: наружный отделочный слой многослойной стены (CompoundStructure)
                if (el is Wall extWall && doc.GetElement(extWall.GetTypeId()) is WallType wt)
                {
                    CompoundStructure? cs = wt.GetCompoundStructure();
                    if (cs != null)
                    {
                        IList<CompoundStructureLayer> layers = cs.GetLayers();
                        if (layers.Count > 0)
                        {
                            // В Revit слой 0 — наружный (Exterior side)
                            ElementId extMatId = layers[0].MaterialId;
                            if (extMatId != ElementId.InvalidElementId)
                            {
                                targetMatIds.Add(extMatId);
                            }
                        }
                    }
                }

                if (targetMatIds.Count == 0)
                {
                    targetMatIds.AddRange(el.GetMaterialIds(false));
                }

                foreach (ElementId mId in targetMatIds)
                {
                    if (!processedMatIds.Add(mId.Value)) continue;
                    if (doc.GetElement(mId) is not Material mat) continue;
                    string mn = mat.Name ?? string.Empty;
                    if (mn.Contains("стекл", StringComparison.OrdinalIgnoreCase) ||
                        mn.Contains("glass", StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        Parameter? markP = mat.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
                        if (markP is { IsReadOnly: false })
                            markP.Set(pos.PositionNumber.ToString(CultureInfo.InvariantCulture));

                        Parameter? commP = mat.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                        if (commP is { IsReadOnly: false })
                            commP.Set(pos.ElementLabel);

                        Parameter? descP = mat.get_Parameter(BuiltInParameter.ALL_MODEL_DESCRIPTION);
                        if (descP is { IsReadOnly: false })
                        {
                            string curDesc = descP.AsString() ?? string.Empty;
                            if (string.IsNullOrWhiteSpace(curDesc) || !curDesc.Contains("RAL", StringComparison.OrdinalIgnoreCase))
                            {
                                descP.Set(string.IsNullOrWhiteSpace(pos.RalCode)
                                    ? pos.MaterialLabel
                                    : $"{pos.MaterialLabel}, {pos.RalCode}");
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        /// <summary>
        /// Находит существующую или создаёт новую спецификацию материалов «Ведомость отделки фасадов»
        /// (ViewSchedule.CreateMaterialTakeoff) с колонками: Позиция, Элемент, Материал, Цвет RAL (шрифт GOST type A).
        /// </summary>
        public static ViewSchedule? FindOrCreateFinishSchedule(
            Document doc,
            FacadesSettings settings,
            TextNoteType? titleTextType,
            TextNoteType? bodyTextType,
            List<string> createdLog)
        {
            if (!settings.CreateFinishSchedule) return null;

            string scheduleName = settings.FinishScheduleName.Trim();

            ViewSchedule? existing = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSchedule))
                .Cast<ViewSchedule>()
                .FirstOrDefault(vs => !vs.IsTemplate && vs.Name.Equals(scheduleName, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                ApplyScheduleGostStyling(existing, titleTextType, bodyTextType);
                return existing;
            }

            // Гарантируем, что материалы наружных элементов уже промаркированы позициями 1..5 до фильтрации спецификации
            List<Element> modelFacadeElems = new FilteredElementCollector(doc)
                .WhereElementIsNotElementType()
                .WherePasses(new LogicalOrFilter(new List<ElementFilter>
                {
                    new ElementCategoryFilter(BuiltInCategory.OST_Walls),
                    new ElementCategoryFilter(BuiltInCategory.OST_Windows),
                    new ElementCategoryFilter(BuiltInCategory.OST_Doors),
                    new ElementCategoryFilter(BuiltInCategory.OST_Roofs)
                }))
                .ToList();
            SyncFacadeMaterialsWithFinishSchedule(doc, modelFacadeElems, settings.FinishPositions);

            ViewSchedule? vs;
            try
            {
                // Многокатегорийная ведомость материалов (стены, окна, двери, кровли/парапет)
                vs = ViewSchedule.CreateMaterialTakeoff(doc, ElementId.InvalidElementId);
                vs.Name = scheduleName;
            }
            catch
            {
                try
                {
                    vs = ViewSchedule.CreateMaterialTakeoff(doc, new ElementId(BuiltInCategory.OST_Walls));
                    vs.Name = scheduleName;
                }
                catch
                {
                    return null;
                }
            }

            ScheduleDefinition def = vs.Definition;
            IList<SchedulableField> fields = def.GetSchedulableFields();

            SchedulableField? posField = FindMaterialField(fields, BuiltInParameter.ALL_MODEL_MARK);
            SchedulableField? elemField = FindMaterialField(fields, BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
                                          ?? fields.FirstOrDefault(f => f.ParameterId == new ElementId(BuiltInParameter.ELEM_CATEGORY_PARAM_MT))
                                          ?? fields.FirstOrDefault(f => f.ParameterId == new ElementId(BuiltInParameter.ELEM_CATEGORY_PARAM));
            SchedulableField? matNameField = FindMaterialField(fields, BuiltInParameter.MATERIAL_NAME);
            SchedulableField? ralField = FindMaterialField(fields, BuiltInParameter.ALL_MODEL_DESCRIPTION)
                                         ?? FindMaterialField(fields, BuiltInParameter.KEYNOTE_PARAM);

            ScheduleField? addedPos = AddConfiguredField(def, posField, "Поз.", 14.0);
            AddConfiguredField(def, elemField, "Элемент", 42.0);
            AddConfiguredField(def, matNameField, "Материал", 48.0);
            AddConfiguredField(def, ralField, "Цвет RAL", 38.0);

            if (addedPos != null)
            {
                try
                {
                    def.AddFilter(new ScheduleFilter(addedPos.FieldId, ScheduleFilterType.HasValue));
                    def.AddSortGroupField(new ScheduleSortGroupField(addedPos.FieldId, ScheduleSortOrder.Ascending));
                    def.IsItemized = false;
                }
                catch { }
            }

            ApplyScheduleGostStyling(vs, titleTextType, bodyTextType);
            createdLog.Add($"Создана ведомость отделки «{scheduleName}» (Поз. / Элемент / Материал / Цвет RAL)");
            return vs;
        }

        private static SchedulableField? FindMaterialField(IList<SchedulableField> fields, BuiltInParameter bip)
        {
            ElementId targetId = new ElementId(bip);
            return fields.FirstOrDefault(f => f.FieldType == ScheduleFieldType.Material && f.ParameterId == targetId)
                   ?? fields.FirstOrDefault(f => f.ParameterId == targetId);
        }

        private static ScheduleField? AddConfiguredField(
            ScheduleDefinition def,
            SchedulableField? sf,
            string heading,
            double widthMm)
        {
            if (sf == null) return null;
            try
            {
                ScheduleField f = def.AddField(sf);
                f.ColumnHeading = heading;
                f.SheetColumnWidth = MmToFeet(widthMm);
                return f;
            }
            catch
            {
                return null;
            }
        }

        private static void ApplyScheduleGostStyling(
            ViewSchedule vs,
            TextNoteType? titleTextType,
            TextNoteType? bodyTextType)
        {
            try
            {
                if (titleTextType != null) vs.TitleTextTypeId = titleTextType.Id;
                if (bodyTextType != null)
                {
                    vs.HeaderTextTypeId = bodyTextType.Id;
                    vs.BodyTextTypeId = bodyTextType.Id;
                }
            }
            catch { }
        }

        #endregion
    }
}
