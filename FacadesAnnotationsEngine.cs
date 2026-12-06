using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace RevitViewPlacer
{
    /// <summary>
    /// Модуль оформления осей, высотных отметок со ступенчатым разведением (< 400 мм),
    /// размерных цепочек осей, линии земли, очистки устаревших подписей («4495 mm»)
    /// и системных типов ГОСТ (шрифт GOST type A, размеры, отметки) для фасадов.
    /// </summary>
    public static class FacadesAnnotationsEngine
    {
        private static readonly Guid FacadeStorageGuid = new Guid("C74E9A15-2F63-4B08-8E11-5D3A7F9B2046");
        private static Schema? _schema;

        public sealed record FacadeElevationPoint(double ZFt, string Label, int Priority);

        public static double MmToFeet(double mm) =>
            UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);

        public static double FeetToMeters(double feet) =>
            UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Meters);

        #region 1. Системные типы ГОСТ (Текст без Arial, Размеры, Отметки) и очистка прошлых аннотаций

        public static TextNoteType? GetOrCreateGostTextType(
            Document doc,
            string typeName,
            string fontName,
            double heightMm,
            bool bold,
            List<string> createdLog)
        {
            List<TextNoteType> all = new FilteredElementCollector(doc)
                .OfClass(typeof(TextNoteType))
                .Cast<TextNoteType>()
                .ToList();

            TextNoteType? existing = all.FirstOrDefault(t => t.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                ConfigureTextType(existing, fontName, heightMm, bold);
                return existing;
            }

            TextNoteType? baseType = all.FirstOrDefault();
            if (baseType == null) return null;

            try
            {
                if (baseType.Duplicate(typeName) is TextNoteType created)
                {
                    ConfigureTextType(created, fontName, heightMm, bold);
                    createdLog.Add($"Создан текстовый тип «{typeName}» ({fontName}, {heightMm:0.#} мм)");
                    return created;
                }
            }
            catch { }

            return baseType;
        }

        private static void ConfigureTextType(TextNoteType t, string fontName, double heightMm, bool bold)
        {
            try { t.get_Parameter(BuiltInParameter.TEXT_FONT)?.Set(fontName); } catch { }
            try { t.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(MmToFeet(heightMm)); } catch { }
            try { t.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE)?.Set(0.85); } catch { }
            try { t.get_Parameter(BuiltInParameter.TEXT_STYLE_BOLD)?.Set(bold ? 1 : 0); } catch { }
            try { t.get_Parameter(BuiltInParameter.TEXT_BACKGROUND)?.Set(1); } catch { }
        }

        public static DimensionType? GetOrCreateGostLinearDimType(
            Document doc,
            string typeName,
            string fontName,
            int linePen,
            List<string> createdLog)
        {
            List<DimensionType> all = new FilteredElementCollector(doc)
                .OfClass(typeof(DimensionType))
                .Cast<DimensionType>()
                .Where(d => d.StyleType == DimensionStyleType.Linear)
                .ToList();

            DimensionType? existing = all.FirstOrDefault(d => d.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                ConfigureLinearDimType(doc, existing, fontName, linePen);
                return existing;
            }

            DimensionType? baseType = all.FirstOrDefault();
            if (baseType == null) return null;

            try
            {
                if (baseType.Duplicate(typeName) is DimensionType created)
                {
                    ConfigureLinearDimType(doc, created, fontName, linePen);
                    createdLog.Add($"Создан тип размера «{typeName}» (мм, засечка 45°, {fontName})");
                    return created;
                }
            }
            catch { }

            return baseType;
        }

        private static void ConfigureLinearDimType(Document doc, DimensionType dt, string fontName, int linePen)
        {
            try { dt.get_Parameter(BuiltInParameter.TEXT_FONT)?.Set(fontName); } catch { }
            try { dt.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(MmToFeet(2.5)); } catch { }
            try { dt.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE)?.Set(0.85); } catch { }
            try { dt.get_Parameter(BuiltInParameter.DIM_TEXT_BACKGROUND)?.Set(1); } catch { }
            try { dt.get_Parameter(BuiltInParameter.LINE_PEN)?.Set(linePen); } catch { }
            try { dt.get_Parameter(BuiltInParameter.TICK_MARK_PEN)?.Set(Math.Max(3, linePen + 2)); } catch { }

            try
            {
                ElementType? diagTick = new FilteredElementCollector(doc)
                    .OfClass(typeof(ElementType))
                    .Cast<ElementType>()
                    .FirstOrDefault(t =>
                        (t.FamilyName.Equals("Arrowhead", StringComparison.OrdinalIgnoreCase) ||
                         t.FamilyName.Equals("Стрелка", StringComparison.OrdinalIgnoreCase)) &&
                        (t.Name.Contains("Diagonal", StringComparison.OrdinalIgnoreCase) ||
                         t.Name.Contains("Засечк", StringComparison.OrdinalIgnoreCase) ||
                         t.Name.Contains("Диагонал", StringComparison.OrdinalIgnoreCase)));

                if (diagTick != null)
                {
                    dt.get_Parameter(BuiltInParameter.DIM_LEADER_ARROWHEAD)?.Set(diagTick.Id);
                    dt.get_Parameter(BuiltInParameter.DIM_STYLE_INTERIOR_TICK_MARK)?.Set(diagTick.Id);
                }
            }
            catch { }

            try
            {
                FormatOptions fo = new FormatOptions(UnitTypeId.Millimeters)
                {
                    UseDefault = false,
                    Accuracy = 1.0,
                    SuppressTrailingZeros = true
                };
                dt.SetUnitsFormatOptions(fo);
            }
            catch { }
        }

        public static SpotDimensionType? GetOrCreateGostSpotElevationType(
            Document doc,
            string typeName,
            string fontName,
            List<string> createdLog)
        {
            List<SpotDimensionType> all = new FilteredElementCollector(doc)
                .OfClass(typeof(SpotDimensionType))
                .Cast<SpotDimensionType>()
                .Where(d => d.StyleType == DimensionStyleType.SpotElevation)
                .ToList();

            SpotDimensionType? existing = all.FirstOrDefault(d => d.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                ConfigureSpotType(existing, fontName);
                return existing;
            }

            SpotDimensionType? baseType = all.FirstOrDefault();
            if (baseType == null) return null;

            try
            {
                if (baseType.Duplicate(typeName) is SpotDimensionType created)
                {
                    ConfigureSpotType(created, fontName);
                    createdLog.Add($"Создан тип высотной отметки «{typeName}» (метры ±0,000, {fontName})");
                    return created;
                }
            }
            catch { }

            return baseType;
        }

        private static void ConfigureSpotType(SpotDimensionType st, string fontName)
        {
            try { st.get_Parameter(BuiltInParameter.TEXT_FONT)?.Set(fontName); } catch { }
            try { st.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(MmToFeet(2.5)); } catch { }
            try { st.get_Parameter(BuiltInParameter.DIM_TEXT_BACKGROUND)?.Set(1); } catch { }
            try
            {
                FormatOptions fo = new FormatOptions(UnitTypeId.Meters)
                {
                    UseDefault = false,
                    Accuracy = 0.001,
                    SuppressTrailingZeros = false,
                    UsePlusPrefix = true
                };
                st.SetUnitsFormatOptions(fo);
            }
            catch { }
        }

        /// <summary>
        /// Очищает все прошлые аннотации команды «Фасады», старые подписи ViewGostStyler
        /// и мусорные текстовые подписи вида «Кровля 4495 mm» (Arial + мм).
        /// Использует OfClass(typeof(TextNote)) и OfClass(typeof(CurveElement)) (никогда DetailCurve!).
        /// </summary>
        public static void CleanPreviousFacadeAnnotations(Document doc, View view)
        {
            ViewGostStyler.CleanPreviousGostAnnotations(doc, view);

            try
            {
                Schema? schema = null;
                try { schema = Schema.Lookup(FacadeStorageGuid); } catch { }

                List<ElementId> toDelete = [];

                foreach (TextNote tn in new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(TextNote))
                    .Cast<TextNote>())
                {
                    bool match = HasFacadeTag(tn, schema);
                    if (!match)
                    {
                        string text = (tn.Text ?? string.Empty).Trim();
                        // Удаляем старые подписи вида «Кровля 4495 mm», «4495 mm», «+7,610» и прежние выноски
                        if (Regex.IsMatch(text, @"\b\d{3,5}\s*mm\b", RegexOptions.IgnoreCase) ||
                            Regex.IsMatch(text, @"^[±+\-−]\d+[.,]\d{3}(?:\s|$)") ||
                            Regex.IsMatch(text, @"^\d+\s+.+RAL\s*\d{3,4}", RegexOptions.IgnoreCase) ||
                            text.StartsWith("см. лист ", StringComparison.OrdinalIgnoreCase))
                        {
                            match = true;
                        }
                    }

                    if (match) toDelete.Add(tn.Id);
                }

                foreach (CurveElement ce in new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(CurveElement))
                    .Cast<CurveElement>())
                {
                    if (ce is not DetailCurve) continue;
                    if (HasFacadeTag(ce, schema) ||
                        (ce.LineStyle?.Name?.StartsWith("АР_ГОСТ_", StringComparison.OrdinalIgnoreCase) == true))
                    {
                        toDelete.Add(ce.Id);
                    }
                }

                if (toDelete.Count > 0)
                {
                    try { doc.Delete(toDelete); }
                    catch
                    {
                        foreach (ElementId id in toDelete)
                        {
                            try { doc.Delete(id); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        private static Schema GetOrCreateSchema()
        {
            if (_schema != null) return _schema;
            _schema = Schema.Lookup(FacadeStorageGuid);
            if (_schema == null)
            {
                SchemaBuilder sb = new SchemaBuilder(FacadeStorageGuid);
                sb.SetReadAccessLevel(AccessLevel.Public);
                sb.SetWriteAccessLevel(AccessLevel.Public);
                sb.SetSchemaName("FacadeGost21501Marker");
                sb.AddSimpleField("Tag", typeof(string));
                _schema = sb.Finish();
            }
            return _schema;
        }

        public static void TagFacadeElement(Element el, string tag)
        {
            try
            {
                Entity ent = new Entity(GetOrCreateSchema());
                ent.Set("Tag", tag);
                el.SetEntity(ent);
            }
            catch { }
        }

        private static bool HasFacadeTag(Element el, Schema? schema)
        {
            if (schema == null) return false;
            try { return el.GetEntity(schema).IsValid(); }
            catch { return false; }
        }

        #endregion

        #region 2. Утолщённая линия земли, оси внизу и размерные цепочки осей

        public static void DrawThickGroundLine(
            Document doc,
            ViewSection facade,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double uMax,
            double groundZ,
            double scaleFt,
            GraphicsStyle? wideStyle,
            GraphicsStyle? thinStyle)
        {
            try
            {
                double vGround = groundZ - origin.Z;
                double ext = 24.0 * scaleFt;
                double u0 = uMin - ext;
                double u1 = uMax + ext;
                XYZ p0 = origin + (u0 * rightDir) + (vGround * upDir);
                XYZ p1 = origin + (u1 * rightDir) + (vGround * upDir);
                if (p0.DistanceTo(p1) < 0.01) return;

                DetailCurve mainLine = doc.Create.NewDetailCurve(facade, Line.CreateBound(p0, p1));
                TagFacadeElement(mainLine, "GROUND");
                if (wideStyle != null) try { mainLine.LineStyle = wideStyle; } catch { }

                // Аккуратная условная штриховка земли 45° под утолщённой линией
                double step = 4.0 * scaleFt;
                double d = 2.8 * scaleFt * 0.7071;
                for (double u = u0 + step; u <= u1; u += step)
                {
                    XYZ h0 = origin + (u * rightDir) + (vGround * upDir);
                    XYZ h1 = origin + ((u - d) * rightDir) + ((vGround - d) * upDir);
                    DetailCurve hatch = doc.Create.NewDetailCurve(facade, Line.CreateBound(h0, h1));
                    TagFacadeElement(hatch, "GROUND");
                    if (thinStyle != null) try { hatch.LineStyle = thinStyle; } catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// Показывает на фасаде только крайние и пограничные оси с марками в кружках СНИЗУ,
        /// скрывает неперпендикулярные оси и добавляет цепочку размеров + общий размер по осям (без нулевых и дублей).
        /// </summary>
        public static (int ShownAxes, int DimsAdded) ConfigureFacadeAxesAndDimensions(
            Document doc,
            ViewSection facade,
            FacadePlanSpec spec,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double uMax,
            double groundZ,
            double roofZ,
            double scaleFt,
            DimensionType? dimType,
            bool addAxisDimensions)
        {
            HashSet<long> allowedIds = spec.PerpendicularGrids.Select(g => g.Id.Value).ToHashSet();
            List<ElementId> gridsToUnhide = [];
            List<ElementId> gridsToHide = [];
            List<(Grid Grid, double U)> visibleGrids = [];

            foreach (Grid g in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().Where(x => !x.ViewSpecific))
            {
                if (allowedIds.Contains(g.Id.Value))
                {
                    if (g.IsHidden(facade)) gridsToUnhide.Add(g.Id);
                    if (g.Curve is not Line gl) continue;
                    XYZ mid = (gl.GetEndPoint(0) + gl.GetEndPoint(1)) * 0.5;
                    double uPos = (mid - origin).DotProduct(rightDir);
                    visibleGrids.Add((g, uPos));
                }
                else if (!g.IsHidden(facade) && g.CanBeHidden(facade))
                {
                    gridsToHide.Add(g.Id);
                }
            }

            if (gridsToUnhide.Count > 0)
            {
                try { facade.UnhideElements(gridsToUnhide); } catch { }
            }
            if (gridsToHide.Count > 0)
            {
                try { facade.HideElements(gridsToHide); } catch { }
            }

            // Сохраняем ВСЕ перпендикулярные оси фасада (ни одну ось не скрываем; сближенные кружки отводим флажком-выноской)
            List<(Grid Grid, double U)> cleanGrids = visibleGrids.OrderBy(x => x.U).ToList();

            double vBottom = (groundZ - origin.Z) - (28.0 * scaleFt);
            double vTop = (roofZ - origin.Z) + (6.0 * scaleFt);
            double minBubbleDist = 9.5 * scaleFt;
            double lastBubbleU = double.MinValue;

            foreach (var (g, uPos) in cleanGrids)
            {
                try
                {
                    XYZ pBot = origin + (uPos * rightDir) + (vBottom * upDir);
                    XYZ pTop = origin + (uPos * rightDir) + (vTop * upDir);
                    g.SetDatumExtentType(DatumEnds.End0, facade, DatumExtentType.ViewSpecific);
                    g.SetDatumExtentType(DatumEnds.End1, facade, DatumExtentType.ViewSpecific);
                    g.SetCurveInView(DatumExtentType.ViewSpecific, facade, Line.CreateBound(pBot, pTop));
                    // Пузырь строго внизу ниже линии земли!
                    g.ShowBubbleInView(DatumEnds.End0, facade);
                    g.HideBubbleInView(DatumEnds.End1, facade);

                    if (uPos - lastBubbleU < minBubbleDist)
                    {
                        double shiftedU = lastBubbleU + minBubbleDist;
                        double du = shiftedU - uPos;
                        try
                        {
                            Leader? leader = g.GetLeader(DatumEnds.End0, facade) ?? g.AddLeader(DatumEnds.End0, facade);
                            if (leader != null)
                            {
                                XYZ anc = leader.Anchor;
                                leader.Elbow = anc + (du * rightDir) - ((3.0 * scaleFt) * upDir);
                                leader.End = anc + (du * rightDir) - ((6.5 * scaleFt) * upDir);
                                g.SetLeader(DatumEnds.End0, facade, leader);
                                lastBubbleU = shiftedU;
                            }
                            else
                            {
                                lastBubbleU = uPos;
                            }
                        }
                        catch
                        {
                            lastBubbleU = uPos;
                        }
                    }
                    else
                    {
                        lastBubbleU = uPos;
                    }
                }
                catch { }
            }

            int dimsAdded = 0;
            if (addAxisDimensions && dimType != null && cleanGrids.Count >= 2)
            {
                List<Dimension> existingDims = new FilteredElementCollector(doc, facade.Id)
                    .OfClass(typeof(Dimension))
                    .Cast<Dimension>()
                    .ToList();

                double zeroTol = MmToFeet(15.0);
                List<(Grid Grid, double U)> dimGrids = [];
                foreach (var g in cleanGrids)
                {
                    if (dimGrids.Count == 0 || (g.U - dimGrids[^1].U) >= zeroTol)
                        dimGrids.Add(g);
                }

                if (dimGrids.Count >= 2)
                {
                    double uStart = dimGrids[0].U;
                    double uEnd = dimGrids[^1].U;

                    // Цепочка 1: шаги между осями
                    double vStep = (groundZ - origin.Z) - (13.0 * scaleFt);
                    Line stepLine = Line.CreateBound(
                        origin + (uStart * rightDir) + (vStep * upDir),
                        origin + (uEnd * rightDir) + (vStep * upDir));

                    if (!HasSimilarDimension(existingDims, stepLine, rightDir, dimGrids.Count))
                    {
                        try
                        {
                            ReferenceArray ra = new ReferenceArray();
                            foreach (var g in dimGrids) ra.Append(new Reference(g.Grid));
                            Dimension d = doc.Create.NewDimension(facade, stepLine, ra, dimType);
                            if (d != null)
                            {
                                existingDims.Add(d);
                                dimsAdded++;
                            }
                        }
                        catch { }
                    }

                    // Цепочка 2: общий размер между крайними осями (ниже)
                    if (dimGrids.Count >= 3)
                    {
                        double vTot = (groundZ - origin.Z) - (20.5 * scaleFt);
                        Line totLine = Line.CreateBound(
                            origin + (uStart * rightDir) + (vTot * upDir),
                            origin + (uEnd * rightDir) + (vTot * upDir));

                        if (!HasSimilarDimension(existingDims, totLine, rightDir, 2))
                        {
                            try
                            {
                                ReferenceArray raTot = new ReferenceArray();
                                raTot.Append(new Reference(dimGrids[0].Grid));
                                raTot.Append(new Reference(dimGrids[^1].Grid));
                                Dimension dTot = doc.Create.NewDimension(facade, totLine, raTot, dimType);
                                if (dTot != null)
                                {
                                    existingDims.Add(dTot);
                                    dimsAdded++;
                                }
                            }
                            catch { }
                        }
                    }
                }
            }

            return (cleanGrids.Count, dimsAdded);
        }

        #endregion

        #region 3. Столбик высотных отметок слева (земля, цоколь, окна, карниз, кровля, ограждение, Л/К) со ступенчатым разведением

        /// <summary>
        /// Скрывает сырые нативные заголовки уровней с форматом «4495 mm» (чтобы не было Arial и мм!)
        /// и строит чистый столбик отметок ГОСТ слева от фасада по реальным высотам модели:
        /// земля, цоколь, низ/верх окон, карниз, кровля/парапет, верх ограждения террасы, верх лестничной клетки.
        /// Если расстояние между отметками < CloseElevationThresholdMm (по умолч. 400 мм) — сдвигает полки ступенями влево!
        /// </summary>
        public static int PlaceLeftElevationColumn(
            Document doc,
            ViewSection facade,
            FacadeModelAnalysis analysis,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double uMax,
            double scaleFt,
            TextNoteType bodyTextType,
            GraphicsStyle? thinStyle,
            FacadesSettings settings,
            out double leftmostU)
        {
            leftmostU = uMin - (24.0 * scaleFt);

            // 1. Нативные линии уровней оставляем аккуратными, но скрываем старые заголовки с «mm» / Arial,
            //    чтобы не было дублирующихся «Кровля 4495 mm» и наложения отметок!
            foreach (Level lvl in new FilteredElementCollector(doc, facade.Id).OfClass(typeof(Level)).Cast<Level>())
            {
                try
                {
                    lvl.HideBubbleInView(DatumEnds.End0, facade);
                    lvl.HideBubbleInView(DatumEnds.End1, facade);
                    if (lvl.CanBeHidden(facade))
                    {
                        facade.HideElements([lvl.Id]);
                    }
                }
                catch { }
            }

            // 2. Собираем реальные ключевые отметки из 3D-геометрии модели!
            List<FacadeElevationPoint> rawPoints = CollectModelFacadeElevations(doc, facade, analysis);

            // Дедуплицируем почти совпадающие высоты (< 35 мм), оставляя более приоритетную подпись
            rawPoints = rawPoints.OrderBy(p => p.ZFt).ThenByDescending(p => p.Priority).ToList();
            List<FacadeElevationPoint> merged = [];
            double mergeTolFt = MmToFeet(35.0);

            foreach (FacadeElevationPoint pt in rawPoints)
            {
                if (merged.Count == 0 || (pt.ZFt - merged[^1].ZFt) >= mergeTolFt)
                {
                    merged.Add(pt);
                }
                else if (pt.Priority > merged[^1].Priority)
                {
                    merged[^1] = pt;
                }
            }

            // 3. Выставляем столбик ГОСТ-отметок слева от фасада со ступенчатым разведением близких (< 400 мм и < 7.2 мм на бумаге)!
            //    Гарантирует отсутствие наложений как для < 400 мм, так и для пар вроде +4,000 и +4,495 (495 мм в 1:100 = 4.95 мм на бумаге).
            double baseUMark = uMin - (12.0 * scaleFt);
            double closeTolFt = Math.Max(MmToFeet(settings.CloseElevationThresholdMm), 7.2 * scaleFt);
            double minStepHorizFt = Math.Max(settings.CloseElevationStepHorizontalMm, 22.0) * scaleFt;

            const int maxTiers = 4;
            double[] tierLastZ = Enumerable.Repeat(double.MinValue, maxTiers).ToArray();
            double[] tierLeftEdgeU = Enumerable.Repeat(baseUMark, maxTiers).ToArray();
            int placed = 0;

            foreach (FacadeElevationPoint pt in merged)
            {
                string elevText = FormatGostElevationMeters(FeetToMeters(pt.ZFt));
                double shelfLen = Math.Max(13.5, Math.Max(elevText.Length, pt.Label.Length) * 1.65 + 3.0) * scaleFt;

                int chosenTier = 0;
                for (int t = 0; t < maxTiers; t++)
                {
                    if (tierLastZ[t] <= double.MinValue || (pt.ZFt - tierLastZ[t]) >= closeTolFt)
                    {
                        chosenTier = t;
                        break;
                    }
                    chosenTier = t;
                }

                double uTip;
                if (chosenTier == 0)
                {
                    uTip = baseUMark;
                }
                else
                {
                    // Сдвигаем строго левее окончания полки предыдущей ступени, чтобы тексты не пересекались по горизонтали!
                    double prevEdge = tierLeftEdgeU[chosenTier - 1];
                    uTip = Math.Min(baseUMark - (chosenTier * minStepHorizFt), prevEdge - (4.5 * scaleFt));
                }

                double vTip = pt.ZFt - origin.Z;

                // Тонкая выносная горизонтальная линия от контура фасада до знака отметки
                try
                {
                    XYZ pFacade = origin + ((uMin - (1.5 * scaleFt)) * rightDir) + (vTip * upDir);
                    XYZ pMark = origin + (uTip * rightDir) + (vTip * upDir);
                    if (pFacade.DistanceTo(pMark) > doc.Application.ShortCurveTolerance * 2.0)
                    {
                        DetailCurve lead = doc.Create.NewDetailCurve(facade, Line.CreateBound(pFacade, pMark));
                        TagFacadeElement(lead, "ELEV_MARK");
                        if (thinStyle != null) try { lead.LineStyle = thinStyle; } catch { }
                    }
                }
                catch { }

                if (DrawGostElevationMarkWithLabel(
                    doc, facade, origin, rightDir, upDir,
                    uTip, vTip, elevText, pt.Label,
                    scaleFt, bodyTextType.Id, thinStyle, shelfToLeft: true))
                {
                    placed++;
                }

                double labelLeftU = uTip - shelfLen;
                tierLastZ[chosenTier] = pt.ZFt;
                tierLeftEdgeU[chosenTier] = labelLeftU;
                if (labelLeftU < leftmostU) leftmostU = labelLeftU;
            }

            return placed;
        }

        private static List<FacadeElevationPoint> CollectModelFacadeElevations(
            Document doc,
            ViewSection facade,
            FacadeModelAnalysis analysis)
        {
            List<FacadeElevationPoint> pts = [];

            // 1. Земля (уровень земли или мин. отметка)
            pts.Add(new FacadeElevationPoint(analysis.GroundZFt, "Ур. з.", Priority: 100));

            // 2. Уровень чистого пола 1-го этажа (±0,000), если отличается от земли
            if (Math.Abs(analysis.GroundZFt) > MmToFeet(50.0))
            {
                pts.Add(new FacadeElevationPoint(0.0, "Ур. ч. п.", Priority: 98));
            }

            // 3. Цоколь (если есть стена цоколя)
            foreach (Wall w in new FilteredElementCollector(doc, facade.Id)
                .OfCategory(BuiltInCategory.OST_Walls)
                .WhereElementIsNotElementType()
                .OfType<Wall>())
            {
                string n = (w.Name ?? "") + " " + (doc.GetElement(w.GetTypeId())?.Name ?? "");
                if (n.Contains("цокол", StringComparison.OrdinalIgnoreCase) || n.Contains("plinth", StringComparison.OrdinalIgnoreCase))
                {
                    BoundingBoxXYZ? bb = w.get_BoundingBox(null);
                    if (bb != null && bb.Max.Z > analysis.GroundZFt + MmToFeet(150.0) && bb.Max.Z < analysis.GroundZFt + MmToFeet(2000.0))
                    {
                        pts.Add(new FacadeElevationPoint(bb.Max.Z, "Верх цоколя", Priority: 85));
                        break;
                    }
                }
            }

            // 4. Низ и верх окон на этом фасаде (наиболее частые отметки подоконников и перемычек)
            List<(double MinZ, double MaxZ)> winZs = [];
            foreach (FamilyInstance win in new FilteredElementCollector(doc, facade.Id)
                .OfCategory(BuiltInCategory.OST_Windows)
                .WhereElementIsNotElementType()
                .OfType<FamilyInstance>())
            {
                BoundingBoxXYZ? bb = win.get_BoundingBox(null);
                if (bb != null && (bb.Max.Z - bb.Min.Z) > MmToFeet(300.0))
                {
                    winZs.Add((bb.Min.Z, bb.Max.Z));
                }
            }

            if (winZs.Count > 0)
            {
                // Берём до 2 уникальных ярусов окон (1-й и 2-й этажи)
                var sillClusters = ClusterValues(winZs.Select(w => w.MinZ), MmToFeet(100.0)).Take(2);
                var headClusters = ClusterValues(winZs.Select(w => w.MaxZ), MmToFeet(100.0)).Take(2);
                foreach (double sz in sillClusters) pts.Add(new FacadeElevationPoint(sz, "Низ окна", Priority: 65));
                foreach (double hz in headClusters) pts.Add(new FacadeElevationPoint(hz, "Верх окна", Priority: 68));
            }

            // 5. Кровля / карниз / парапет
            List<BoundingBoxXYZ> roofBoxes = new FilteredElementCollector(doc, facade.Id)
                .OfCategory(BuiltInCategory.OST_Roofs)
                .WhereElementIsNotElementType()
                .Select(r => r.get_BoundingBox(null))
                .Where(bb => bb != null)
                .Cast<BoundingBoxXYZ>()
                .ToList();

            if (roofBoxes.Count > 0)
            {
                // Основная кровля (наиболее широкая) и карниз
                BoundingBoxXYZ mainRoof = roofBoxes.OrderByDescending(b => (b.Max.X - b.Min.X) * (b.Max.Y - b.Min.Y)).First();
                pts.Add(new FacadeElevationPoint(mainRoof.Min.Z, "Низ кровли", Priority: 78));
                pts.Add(new FacadeElevationPoint(mainRoof.Max.Z, "Верх кровли", Priority: 92));

                double maxRoofZ = roofBoxes.Max(b => b.Max.Z);
                if (maxRoofZ > mainRoof.Max.Z + MmToFeet(500.0))
                {
                    pts.Add(new FacadeElevationPoint(maxRoofZ, "Верх Л/К", Priority: 96));
                }
            }

            // 6. Ограждение террасы на кровле
            double? maxRailingZ = null;
            foreach (Element rail in new FilteredElementCollector(doc, facade.Id)
                .OfCategory(BuiltInCategory.OST_StairsRailing)
                .WhereElementIsNotElementType())
            {
                BoundingBoxXYZ? bb = rail.get_BoundingBox(null);
                if (bb != null && bb.Max.Z > analysis.GroundZFt + MmToFeet(2500.0))
                {
                    if (!maxRailingZ.HasValue || bb.Max.Z > maxRailingZ.Value)
                        maxRailingZ = bb.Max.Z;
                }
            }
            if (maxRailingZ.HasValue)
            {
                pts.Add(new FacadeElevationPoint(maxRailingZ.Value, "Огражд. террасы", Priority: 88));
            }

            // 7. Максимальная точка здания (верх парапета или лестничной клетки)
            pts.Add(new FacadeElevationPoint(analysis.BuildingMaxZFt, "Верх здания", Priority: 95));

            return pts;
        }

        private static List<double> ClusterValues(IEnumerable<double> vals, double tol)
        {
            List<double> sorted = vals.OrderBy(v => v).ToList();
            List<double> result = [];
            foreach (double v in sorted)
            {
                if (result.Count == 0 || (v - result[^1]) > tol)
                    result.Add(v);
            }
            return result;
        }

        public static bool DrawGostElevationMarkWithLabel(
            Document doc,
            ViewSection view,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uTip,
            double vTip,
            string elevMetersText,
            string captionText,
            double scaleFt,
            ElementId textTypeId,
            GraphicsStyle? thinStyle,
            bool shelfToLeft)
        {
            try
            {
                double d = 2.0 * scaleFt;
                double shelfLen = Math.Max(13.5, Math.Max(elevMetersText.Length, captionText.Length) * 1.65 + 3.0) * scaleFt;
                XYZ tip = origin + (uTip * rightDir) + (vTip * upDir);
                XYZ wL = tip - (d * rightDir) + (d * upDir);
                XYZ wR = tip + (d * rightDir) + (d * upDir);
                XYZ shelfEnd = shelfToLeft
                    ? tip - (shelfLen * rightDir) + (d * upDir)
                    : tip + (shelfLen * rightDir) + (d * upDir);

                foreach (Line l in new[]
                {
                    Line.CreateBound(tip, wL),
                    Line.CreateBound(tip, wR),
                    Line.CreateBound(shelfToLeft ? wR : wL, shelfEnd)
                })
                {
                    DetailCurve dc = doc.Create.NewDetailCurve(view, l);
                    TagFacadeElement(dc, "ELEV_MARK");
                    if (thinStyle != null) try { dc.LineStyle = thinStyle; } catch { }
                }

                double uText = shelfToLeft
                    ? (uTip - shelfLen + (0.6 * scaleFt))
                    : (uTip + d + (0.6 * scaleFt));

                // Отметка (+4,340 / ±0,000 / −0,550) строго НАД полкой
                XYZ elevPt = origin + (uText * rightDir) + ((vTip + d + (3.2 * scaleFt)) * upDir);
                TextNote tnElev = TextNote.Create(doc, view.Id, elevPt, elevMetersText, new TextNoteOptions
                {
                    TypeId = textTypeId,
                    HorizontalAlignment = HorizontalTextAlignment.Left
                });
                TagFacadeElement(tnElev, "ELEV_MARK");

                // Пояснение (Земля / Верх кровли / Верх Л/К) ПОД полкой
                if (!string.IsNullOrWhiteSpace(captionText))
                {
                    XYZ capPt = origin + (uText * rightDir) + ((vTip + d - (0.5 * scaleFt)) * upDir);
                    TextNote tnCap = TextNote.Create(doc, view.Id, capPt, captionText, new TextNoteOptions
                    {
                        TypeId = textTypeId,
                        HorizontalAlignment = HorizontalTextAlignment.Left
                    });
                    TagFacadeElement(tnCap, "ELEV_MARK");
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public static string FormatGostElevationMeters(double meters)
        {
            if (Math.Abs(meters) < 0.0005) return "±0,000";
            string num = Math.Abs(meters).ToString("F3", CultureInfo.InvariantCulture).Replace('.', ',');
            return meters > 0 ? $"+{num}" : $"−{num}";
        }

        public static bool HasSimilarDimension(List<Dimension> existingDims, Line candLine, XYZ dir, int refCount)
        {
            XYZ unitDir = dir.Normalize();
            XYZ cMid = (candLine.GetEndPoint(0) + candLine.GetEndPoint(1)) * 0.5;
            double perpTol = MmToFeet(400.0);
            double alongTol = MmToFeet(800.0);

            foreach (Dimension d in existingDims)
            {
                try
                {
                    if (d.References.Size != refCount) continue;
                    if (d.Curve is not Line dl) continue;
                    if (Math.Abs(dl.Direction.Normalize().DotProduct(unitDir)) < 0.96) continue;
                    double distPerp = (cMid - dl.Origin).CrossProduct(unitDir).GetLength();
                    if (distPerp >= perpTol) continue;

                    // Проверяем совпадение вдоль оси размера (чтобы два разных окна на одном этаже не считались дублями!)
                    XYZ? dCenter = d.Origin;
                    if (dCenter == null)
                    {
                        BoundingBoxXYZ? dbb = d.get_BoundingBox(d.View);
                        if (dbb != null) dCenter = (dbb.Min + dbb.Max) * 0.5;
                    }

                    if (dCenter != null)
                    {
                        double distAlong = Math.Abs((cMid - dCenter).DotProduct(unitDir));
                        if (distAlong >= alongTol) continue;
                    }

                    return true;
                }
                catch { }
            }
            return false;
        }

        #endregion
    }
}
