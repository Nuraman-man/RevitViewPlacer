using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    /// <summary>
    /// Автоматическое создание, высокодетализированная подготовка и ГОСТ-оформление
    /// листов с архитектурными разрезами здания (ГОСТ 21.501-2018 / ГОСТ Р 21.1101).
    /// </summary>
    public static class SectionSheetBuilder
    {
        private const double MmToFeet = 1.0 / 304.8;

        // Данные слоев конструкции (пирога) по ГОСТ 21.501
        public sealed record LayerItem(int Number, string Name, double ThicknessMm);
        public sealed record ConstructionCallout(string Title, string Code, List<LayerItem> Layers);

        // =========================================================================
        // 1. АВТОМАТИЧЕСКОЕ СОЗДАНИЕ СТАНДАРТНЫХ РАЗРЕЗОВ 1–1 И 2–2 ПРИ ИХ ОТСУТСТВИИ
        // =========================================================================

        /// <summary>
        /// Проверяет наличие архитектурных разрезов в проекте. Если их нет (или старый авто-разрез был сбит за пределы здания)
        /// и соответствующие флаги включены, автоматически строит продольный (1–1) и поперечный (2–2) разрезы
        /// строго через тело здания (приоритетно через лестничную клетку / максимум стен и перекрытий)
        /// и сразу применяет к ним ГОСТ-оформление.
        /// </summary>
        public static List<ViewSection> EnsureStandardSectionsExist(
            Document doc,
            BoundingBoxXYZ? buildingBox,
            bool createSec1 = true,
            bool createSec2 = true,
            bool autoApplyGostStyle = true)
        {
            List<ViewSection> existingSections = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSection))
                .Cast<ViewSection>()
                .Where(v => !v.IsTemplate && v.ViewType == ViewType.Section)
                .ToList();

            if (buildingBox == null)
            {
                return existingSections;
            }

            ViewFamilyType? sectionVft = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewFamilyType))
                .Cast<ViewFamilyType>()
                .FirstOrDefault(vft => vft.ViewFamily == ViewFamily.Section);

            if (sectionVft == null)
            {
                return existingSections;
            }

            double bMinX = buildingBox.Min.X;
            double bMaxX = buildingBox.Max.X;
            double bMinY = buildingBox.Min.Y;
            double bMaxY = buildingBox.Max.Y;
            double bMinZ = buildingBox.Min.Z;
            double bMaxZ = buildingBox.Max.Z;

            double widthX = bMaxX - bMinX;
            double lengthY = bMaxY - bMinY;
            double heightZ = Math.Max(3000.0 * MmToFeet, bMaxZ - bMinZ);
            double baseZ = bMinZ;

            // Определяем ориентацию здания: продольная и поперечная оси
            bool isLongAlongX = widthX >= lengthY;
            XYZ sec1AlongDir = isLongAlongX ? XYZ.BasisX : XYZ.BasisY;
            XYZ sec2AlongDir = isLongAlongX ? XYZ.BasisY : XYZ.BasisX;

            // 1. Разрез 1–1 (продольный — приоритетно через лестничную клетку и максимум конструкций)
            ViewSection? existingSec1 = existingSections.FirstOrDefault(s =>
                Regex.IsMatch(s.Name, @"(?:1[-–—]1|1\b|Продольн)", RegexOptions.IgnoreCase));

            // Если старый авто-разрез (АР_Разрез 1–1) имеет секущую плоскость вне здания (например, после старого бага), пересоздаём его!
            if (existingSec1 != null && createSec1 && IsBrokenAutoSectionOutsideBuilding(doc, existingSec1, buildingBox))
            {
                if (TryDeleteViewSafely(doc, existingSec1))
                {
                    existingSections.Remove(existingSec1);
                    existingSec1 = null;
                }
            }

            if (existingSec1 == null && createSec1)
            {
                try
                {
                    XYZ cutPt1 = FindBestSectionCutPoint(doc, buildingBox, sec1AlongDir, preferStairs: true);
                    double depthAlongLook1 = ComputeRequiredFarClipDepth(buildingBox, cutPt1, sec1AlongDir);

                    ViewSection sec1 = CreateSectionViewThroughPoint(
                        doc,
                        sectionVft.Id,
                        new XYZ(cutPt1.X, cutPt1.Y, baseZ),
                        sec1AlongDir,
                        halfLengthFt: (isLongAlongX ? widthX : lengthY) * 0.55 + (2500.0 * MmToFeet),
                        depthBelowFt: 1500.0 * MmToFeet,
                        heightAboveFt: heightZ + (2500.0 * MmToFeet),
                        farClipDepthFt: depthAlongLook1);

                    AssignUniqueViewName(doc, sec1, "АР_Разрез 1–1");
                    if (autoApplyGostStyle)
                    {
                        try { ViewGostStyler.PrepareArchitecturalViewForGost(doc, sec1, buildingBox); } catch { }
                    }
                    existingSections.Add(sec1);
                }
                catch
                {
                }
            }

            // 2. Разрез 2–2 (поперечный — через наиболее насыщенное поперечное сечение здания)
            ViewSection? existingSec2 = existingSections.FirstOrDefault(s =>
                Regex.IsMatch(s.Name, @"(?:2[-–—]2|2\b|Поперечн)", RegexOptions.IgnoreCase));

            if (existingSec2 != null && createSec2 && IsBrokenAutoSectionOutsideBuilding(doc, existingSec2, buildingBox))
            {
                if (TryDeleteViewSafely(doc, existingSec2))
                {
                    existingSections.Remove(existingSec2);
                    existingSec2 = null;
                }
            }

            if (existingSec2 == null && createSec2)
            {
                try
                {
                    XYZ cutPt2 = FindBestSectionCutPoint(doc, buildingBox, sec2AlongDir, preferStairs: false);
                    double depthAlongLook2 = ComputeRequiredFarClipDepth(buildingBox, cutPt2, sec2AlongDir);

                    ViewSection sec2 = CreateSectionViewThroughPoint(
                        doc,
                        sectionVft.Id,
                        new XYZ(cutPt2.X, cutPt2.Y, baseZ),
                        sec2AlongDir,
                        halfLengthFt: (isLongAlongX ? lengthY : widthX) * 0.55 + (2500.0 * MmToFeet),
                        depthBelowFt: 1500.0 * MmToFeet,
                        heightAboveFt: heightZ + (2500.0 * MmToFeet),
                        farClipDepthFt: depthAlongLook2);

                    AssignUniqueViewName(doc, sec2, "АР_Разрез 2–2");
                    if (autoApplyGostStyle)
                    {
                        try { ViewGostStyler.PrepareArchitecturalViewForGost(doc, sec2, buildingBox); } catch { }
                    }
                    existingSections.Add(sec2);
                }
                catch
                {
                }
            }

            return existingSections;
        }

        /// <summary>
        /// Вычисляет габариты верхней (высотной) части здания для многоэтажных зданий со стилобатом (башня + стилобат),
        /// чтобы секущая плоскость разреза ГАРАНТИРОВАННО проходила внутри башни, а не по краю стилобата перед фасадом!
        /// </summary>
        private static BoundingBoxXYZ? ComputeUpperMassBoundingBox(Document doc, BoundingBoxXYZ bBox)
        {
            double totalH = bBox.Max.Z - bBox.Min.Z;
            if (totalH < 9000.0 * MmToFeet)
            {
                return null;
            }

            double upperThresholdZ = bBox.Min.Z + (totalH * 0.45);
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            int count = 0;

            try
            {
                ElementFilter filter = new LogicalOrFilter(new List<ElementFilter>
                {
                    new ElementCategoryFilter(BuiltInCategory.OST_Floors),
                    new ElementCategoryFilter(BuiltInCategory.OST_Walls),
                    new ElementCategoryFilter(BuiltInCategory.OST_StructuralColumns),
                    new ElementCategoryFilter(BuiltInCategory.OST_Columns)
                });

                foreach (Element el in new FilteredElementCollector(doc)
                    .WhereElementIsNotElementType()
                    .WherePasses(filter))
                {
                    if (SheetLayoutEngine.IsSitePlanElement(doc, el)) continue;
                    if (el is Wall w && w.WallType?.Kind == WallKind.Curtain) continue;

                    BoundingBoxXYZ? bb = el.get_BoundingBox(null);
                    if (bb == null) continue;
                    if (bb.Max.Z < upperThresholdZ) continue;

                    minX = Math.Min(minX, bb.Min.X);
                    minY = Math.Min(minY, bb.Min.Y);
                    minZ = Math.Min(minZ, bb.Min.Z);
                    maxX = Math.Max(maxX, bb.Max.X);
                    maxY = Math.Max(maxY, bb.Max.Y);
                    maxZ = Math.Max(maxZ, bb.Max.Z);
                    count++;
                }
            }
            catch { }

            if (count < 2 || (maxX - minX) < (3000.0 * MmToFeet) || (maxY - minY) < (3000.0 * MmToFeet))
            {
                return null;
            }

            return new BoundingBoxXYZ
            {
                Min = new XYZ(minX, minY, minZ),
                Max = new XYZ(maxX, maxY, maxZ)
            };
        }

        /// <summary>
        /// Проверяет, вылетела ли реальная секущая плоскость автосозданного разреза «АР_Разрез ...» за габариты здания
        /// (включая случай старого бага +500 м или промах мимо высотной башни, когда разрез показывает фасад башни).
        /// </summary>
        private static bool IsBrokenAutoSectionOutsideBuilding(Document doc, ViewSection sec, BoundingBoxXYZ bBox)
        {
            if (sec.Name == null || !sec.Name.StartsWith("АР_Разрез", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                BoundingBoxXYZ? cb = sec.CropBox;
                if (cb == null) return true;

                // Если глубина вырождена — разрез сломан
                if (cb.Max.Z - cb.Min.Z < (200.0 * MmToFeet))
                {
                    return true;
                }

                // Вычисляем РЕАЛЬНУЮ точку на секущей плоскости разреза (local Z = cb.Max.Z)
                XYZ actualCutPt = cb.Transform.OfPoint(new XYZ(0.0, 0.0, cb.Max.Z));
                XYZ viewDir = sec.ViewDirection.Normalize();

                bool MissesBox(BoundingBoxXYZ box, double marginFt)
                {
                    XYZ[] corners =
                    [
                        new XYZ(box.Min.X, box.Min.Y, 0), new XYZ(box.Max.X, box.Min.Y, 0),
                        new XYZ(box.Max.X, box.Max.Y, 0), new XYZ(box.Min.X, box.Max.Y, 0)
                    ];

                    double minProj = double.MaxValue;
                    double maxProj = double.MinValue;
                    foreach (XYZ c in corners)
                    {
                        double p = (c - actualCutPt).DotProduct(viewDir);
                        minProj = Math.Min(minProj, p);
                        maxProj = Math.Max(maxProj, p);
                    }

                    // Секущая плоскость должна строго пересекать тело объёма (0 строго внутри [minProj .. maxProj])
                    return (minProj > -marginFt) || (maxProj < marginFt);
                }

                if (MissesBox(bBox, 300.0 * MmToFeet))
                {
                    return true;
                }

                // Для высотного здания со стилобатом: если авто-разрез прошёл только по стилобату перед башней
                // (и в итоге показывает фасад башни вместо разреза) — пересоздаём его строго через башню!
                BoundingBoxXYZ? upperBox = ComputeUpperMassBoundingBox(doc, bBox);
                if (upperBox != null && MissesBox(upperBox, 800.0 * MmToFeet))
                {
                    return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryDeleteViewSafely(Document doc, View view)
        {
            try
            {
                if (doc.ActiveView != null && doc.ActiveView.Id == view.Id)
                {
                    return false;
                }
                doc.Delete(view.Id);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Подбирает оптимальную точку секущей плоскости строго внутри тела здания (в т.ч. через высотную башню + стилобат):
        /// 1) для главного разреза (preferStairs = true) — через внутреннюю многоэтажную лестничную клетку (НЕ крыльцо!);
        /// 2) иначе сканирует 31 сечение строго внутри ядра/башни и выбирает плоскость, реально рассекающую максимум
        ///    этажных перекрытий и несущих стен (исключая скольжение по наружному витражу/фасаду!).
        /// </summary>
        private static XYZ FindBestSectionCutPoint(
            Document doc,
            BoundingBoxXYZ bBox,
            XYZ alongDir,
            bool preferStairs)
        {
            BoundingBoxXYZ? upperBox = ComputeUpperMassBoundingBox(doc, bBox);
            BoundingBoxXYZ primaryBox = upperBox ?? bBox;

            double cx = (primaryBox.Min.X + primaryBox.Max.X) * 0.5;
            double cy = (primaryBox.Min.Y + primaryBox.Max.Y) * 0.5;
            XYZ fallbackCenter = new XYZ(cx, cy, bBox.Min.Z);

            XYZ u = new XYZ(alongDir.X, alongDir.Y, 0.0).Normalize();
            XYZ normal = new XYZ(-u.Y, u.X, 0.0).Normalize(); // перпендикуляр к плоскости разреза

            static (double Min, double Max) ProjectBoxRange(BoundingBoxXYZ box, XYZ dir)
            {
                double p0 = new XYZ(box.Min.X, box.Min.Y, 0).DotProduct(dir);
                double p1 = new XYZ(box.Max.X, box.Min.Y, 0).DotProduct(dir);
                double p2 = new XYZ(box.Max.X, box.Max.Y, 0).DotProduct(dir);
                double p3 = new XYZ(box.Min.X, box.Max.Y, 0).DotProduct(dir);
                return (Math.Min(Math.Min(p0, p1), Math.Min(p2, p3)), Math.Max(Math.Max(p0, p1), Math.Max(p2, p3)));
            }

            (double coreMinRaw, double coreMaxRaw) = ProjectBoxRange(primaryBox, normal);
            double coreSpan = coreMaxRaw - coreMinRaw;
            if (coreSpan < 1.0)
            {
                return fallbackCenter;
            }

            double insetN = Math.Min(1500.0 * MmToFeet, coreSpan * 0.20);
            double coreMinN = coreMinRaw + insetN;
            double coreMaxN = coreMaxRaw - insetN;
            if (coreMaxN <= coreMinN)
            {
                coreMinN = coreMinRaw + (coreSpan * 0.20);
                coreMaxN = coreMaxRaw - (coreSpan * 0.20);
            }
            double coreCenterN = (coreMinN + coreMaxN) * 0.5;
            double totalHeight = Math.Max(3000.0 * MmToFeet, bBox.Max.Z - bBox.Min.Z);

            // 1. Поиск ВНУТРЕННЕЙ лестничной клетки (исключаем наружные крыльца и низкие лестницы вне ядра башни!)
            if (preferStairs)
            {
                try
                {
                    List<Element> stairs = new FilteredElementCollector(doc)
                        .OfCategory(BuiltInCategory.OST_Stairs)
                        .WhereElementIsNotElementType()
                        .Where(s => !SheetLayoutEngine.IsSitePlanElement(doc, s))
                        .ToList();

                    double minStairHeight = totalHeight > (6000.0 * MmToFeet) ? (2200.0 * MmToFeet) : (800.0 * MmToFeet);
                    BoundingBoxXYZ? bestStairBb = null;
                    double bestStairScore = double.MinValue;

                    foreach (Element st in stairs)
                    {
                        BoundingBoxXYZ? bb = st.get_BoundingBox(null);
                        if (bb == null) continue;

                        double stHeight = bb.Max.Z - bb.Min.Z;
                        if (stHeight < minStairHeight) continue;

                        XYZ stCenter = (bb.Min + bb.Max) * 0.5;
                        double stN = new XYZ(stCenter.X, stCenter.Y, 0.0).DotProduct(normal);

                        // Лестница ОБЯЗАНА лежать строго внутри основного объёма/башни (не наружное крыльцо на стилобате!)
                        if (stN < coreMinN || stN > coreMaxN) continue;

                        if (stCenter.X < primaryBox.Min.X || stCenter.X > primaryBox.Max.X ||
                            stCenter.Y < primaryBox.Min.Y || stCenter.Y > primaryBox.Max.Y)
                        {
                            continue;
                        }

                        // Приоритет: самая высокая многоэтажная лестничная клетка + близость к центру башни
                        double distToCenter = Math.Sqrt(Math.Pow(stCenter.X - cx, 2) + Math.Pow(stCenter.Y - cy, 2));
                        double score = (stHeight * 3.0) - (distToCenter * 0.25);
                        if (score > bestStairScore)
                        {
                            bestStairScore = score;
                            bestStairBb = bb;
                        }
                    }

                    if (bestStairBb != null)
                    {
                        XYZ stMid = (bestStairBb.Min + bestStairBb.Max) * 0.5;
                        double shiftN = (stMid - fallbackCenter).DotProduct(normal);
                        XYZ stairCut = fallbackCenter + (shiftN * normal);
                        return new XYZ(stairCut.X, stairCut.Y, bBox.Min.Z);
                    }
                }
                catch { }
            }

            // 2. Сканируем 31 сечение строго внутри ядра/башни [coreMinN..coreMaxN] с приоритетом на:
            //    - максимальное число реально рассечённых этажных перекрытий (по уникальным отметкам Z!),
            //    - пересечение внутренних капитальных стен,
            //    - жёсткий штраф за близость к параллельным витражам/фасадам (WallKind.Curtain)!
            try
            {
                List<(double NMin, double NMax, double ZMid)> floorSlabs = [];
                List<(double NMin, double NMax, double ZSpan)> solidWalls = [];
                List<(double NMin, double NMax, double USpan)> curtainFacades = [];

                foreach (Element el in new FilteredElementCollector(doc)
                    .WhereElementIsNotElementType()
                    .WherePasses(new LogicalOrFilter(new List<ElementFilter>
                    {
                        new ElementCategoryFilter(BuiltInCategory.OST_Floors),
                        new ElementCategoryFilter(BuiltInCategory.OST_Walls),
                        new ElementCategoryFilter(BuiltInCategory.OST_Roofs)
                    }))
                    .Where(e => !SheetLayoutEngine.IsSitePlanElement(doc, e)))
                {
                    BoundingBoxXYZ? bb = el.get_BoundingBox(null);
                    if (bb == null) continue;

                    (double eMin, double eMax) = ProjectBoxRange(bb, normal);
                    double zSpan = Math.Max(0.0, bb.Max.Z - bb.Min.Z);

                    if (el is Wall wall && wall.WallType?.Kind == WallKind.Curtain)
                    {
                        (double uMinW, double uMaxW) = ProjectBoxRange(bb, u);
                        curtainFacades.Add((eMin, eMax, uMaxW - uMinW));
                    }
                    else if (el is Floor || el is RoofBase)
                    {
                        floorSlabs.Add((eMin, eMax, bb.Max.Z));
                    }
                    else
                    {
                        solidWalls.Add((eMin, eMax, zSpan));
                    }
                }

                if (floorSlabs.Count == 0 && solidWalls.Count == 0)
                {
                    return fallbackCenter;
                }

                List<(double NMin, double NMax)> hallOrTerraceBoxes = [];
                try
                {
                    foreach (Autodesk.Revit.DB.Architecture.Room rm in new FilteredElementCollector(doc)
                        .OfCategory(BuiltInCategory.OST_Rooms)
                        .WhereElementIsNotElementType()
                        .OfType<Autodesk.Revit.DB.Architecture.Room>())
                    {
                        if (rm.Area <= 1e-4) continue;
                        string rName = rm.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? string.Empty;
                        if (rName.Contains("зал", StringComparison.OrdinalIgnoreCase) ||
                            rName.Contains("террас", StringComparison.OrdinalIgnoreCase) ||
                            rName.Contains("холл", StringComparison.OrdinalIgnoreCase) ||
                            rName.Contains("гостин", StringComparison.OrdinalIgnoreCase) ||
                            rName.Contains("hall", StringComparison.OrdinalIgnoreCase) ||
                            rName.Contains("terrace", StringComparison.OrdinalIgnoreCase))
                        {
                            BoundingBoxXYZ? rb = rm.get_BoundingBox(null);
                            if (rb != null) hallOrTerraceBoxes.Add(ProjectBoxRange(rb, normal));
                        }
                    }
                }
                catch { }

                double bestN = coreCenterN;
                double bestScore = double.MinValue;
                double slabInnerPad = 500.0 * MmToFeet;
                double facadeAvoidTol = 1200.0 * MmToFeet;
                double zLevelBucketFt = 1500.0 * MmToFeet;

                const int steps = 31;
                for (int i = 0; i < steps; i++)
                {
                    double frac = (double)i / (steps - 1);
                    double nCand = coreMinN + ((coreMaxN - coreMinN) * frac);

                    double score = 0.0;

                    // А) Перекрытия/кровли, которые сечение СТРОГО рассекает внутри (не по наружному краю!)
                    HashSet<int> crossedLevels = [];
                    foreach (var fl in floorSlabs)
                    {
                        double pad = Math.Min(slabInnerPad, (fl.NMax - fl.NMin) * 0.25);
                        if (nCand >= fl.NMin + pad && nCand <= fl.NMax - pad)
                        {
                            score += 1.5;
                            crossedLevels.Add((int)Math.Round(fl.ZMid / zLevelBucketFt));
                        }
                    }
                    // Каждый уникальный рассечённый этаж даёт решающий вес (для 15-этажной башни = +90!)
                    score += crossedLevels.Count * 6.0;

                    // Б) Капитальные стены (перпендикулярные разрезу дают +, скольжение вдоль стены даёт штраф)
                    foreach (var w in solidWalls)
                    {
                        if (nCand >= w.NMin && nCand <= w.NMax)
                        {
                            double wDepth = w.NMax - w.NMin;
                            double zMeters = w.ZSpan / (1000.0 * MmToFeet);
                            if (wDepth >= 400.0 * MmToFeet)
                            {
                                score += 1.0 + Math.Min(10.0, zMeters * 0.45);
                            }
                            else
                            {
                                // Не режем прямо по оси продольной стены
                                score -= 1.5;
                            }
                        }
                    }

                    // В) Штраф за близость к параллельному наружному витражу (чтобы разрез НИКОГДА не стал фасадом!)
                    foreach (var cw in curtainFacades)
                    {
                        double cwDepth = cw.NMax - cw.NMin;
                        if (cwDepth < (800.0 * MmToFeet) && cw.USpan > (3000.0 * MmToFeet))
                        {
                            double cwMid = (cw.NMin + cw.NMax) * 0.5;
                            if (Math.Abs(nCand - cwMid) < facadeAvoidTol)
                            {
                                score -= 25.0;
                            }
                        }
                    }

                    // Г) Небольшой бонус за зал/холл/террасу (не перевешивает этажность башни!)
                    foreach (var hb in hallOrTerraceBoxes)
                    {
                        if (nCand >= hb.NMin && nCand <= hb.NMax) score += 2.0;
                    }

                    // Лёгкий приоритет сечениям ближе к центру ядра при равном балле
                    double centerFactor = 1.0 - (Math.Abs(frac - 0.5) * 0.22);
                    double finalScore = score >= 0 ? (score * centerFactor) : score;

                    if (finalScore > bestScore)
                    {
                        bestScore = finalScore;
                        bestN = nCand;
                    }
                }

                double deltaN = bestN - fallbackCenter.DotProduct(normal);
                XYZ res = fallbackCenter + (deltaN * normal);
                return new XYZ(res.X, res.Y, bBox.Min.Z);
            }
            catch
            {
                return fallbackCenter;
            }
        }

        private static double ComputeRequiredFarClipDepth(BoundingBoxXYZ bBox, XYZ cutPt, XYZ alongDir)
        {
            XYZ u = alongDir.Normalize();
            XYZ w = u.CrossProduct(XYZ.BasisZ).Normalize();

            XYZ[] corners =
            [
                new XYZ(bBox.Min.X, bBox.Min.Y, 0), new XYZ(bBox.Max.X, bBox.Min.Y, 0),
                new XYZ(bBox.Max.X, bBox.Max.Y, 0), new XYZ(bBox.Min.X, bBox.Max.Y, 0)
            ];

            // Берём максимальное расстояние от секущей плоскости до дальней границы здания (+ 3 м запаса, до 180 м для крупных зданий!)
            double maxDist = corners.Max(c => Math.Abs((c - cutPt).DotProduct(w)));
            return Math.Max(8000.0 * MmToFeet, Math.Min(maxDist + (3000.0 * MmToFeet), 180000.0 * MmToFeet));
        }

        /// <summary>
        /// Создаёт ViewSection строго через заданную точку cutPoint внутри здания:
        /// - после создания проверяет фактическую точку секущей плоскости (cb.Transform.OfPoint(0, 0, cb.Max.Z))
        ///   и направление осей слева направо (RightDirection по ГОСТ: +X для продольного, +Y для поперечного);
        /// - никогда не сбрасывает Max.Z на 0.0 вслепую, если Transform.Origin смещён от cutPoint!
        /// </summary>
        private static ViewSection CreateSectionViewThroughPoint(
            Document doc,
            ElementId sectionVftId,
            XYZ cutPoint,
            XYZ alongDir,
            double halfLengthFt,
            double depthBelowFt,
            double heightAboveFt,
            double farClipDepthFt)
        {
            double clipDepth = Math.Max(4000.0 * MmToFeet, farClipDepthFt);
            XYZ desiredRight = alongDir.Normalize();

            ViewSection BuildAtOrigin(XYZ originPt, XYZ basisXDir)
            {
                XYZ u = basisXDir.Normalize();
                XYZ v = XYZ.BasisZ;
                XYZ w = u.CrossProduct(v).Normalize();

                Transform t = Transform.Identity;
                t.Origin = originPt;
                t.BasisX = u;
                t.BasisY = v;
                t.BasisZ = w;

                BoundingBoxXYZ sectionBox = new BoundingBoxXYZ
                {
                    Transform = t,
                    Min = new XYZ(-halfLengthFt, -depthBelowFt, -clipDepth),
                    Max = new XYZ(halfLengthFt, heightAboveFt, 0.0)
                };

                return ViewSection.CreateSection(doc, sectionVftId, sectionBox);
            }

            // Для соответствия ГОСТ-порядку осей слева направо (1..N по +X, А..Я по +Y)
            // проверяем реальный RightDirection после создания и при инверсии разворачиваем базис!
            XYZ basisX = desiredRight;
            ViewSection sec = BuildAtOrigin(cutPoint, basisX);
            doc.Regenerate();

            try
            {
                if (sec.RightDirection.DotProduct(desiredRight) < -0.5)
                {
                    basisX = -desiredRight;
                    doc.Delete(sec.Id);
                    sec = BuildAtOrigin(cutPoint, basisX);
                    doc.Regenerate();
                }

                // Самопроверка РЕАЛЬНОЙ секущей плоскости: cb.Transform.OfPoint(0, 0, cb.Max.Z) обязана лежать в cutPoint!
                BoundingBoxXYZ cb = sec.CropBox;
                XYZ vDir = sec.ViewDirection.Normalize();
                XYZ actualCutPt = cb.Transform.OfPoint(new XYZ(0.0, 0.0, cb.Max.Z));
                double planeShift = (actualCutPt - cutPoint).DotProduct(vDir);

                if (Math.Abs(planeShift) > (150.0 * MmToFeet))
                {
                    XYZ correctedOrigin = cutPoint - (planeShift * vDir);
                    doc.Delete(sec.Id);
                    sec = BuildAtOrigin(correctedOrigin, basisX);
                    doc.Regenerate();
                }

                // Корректируем Z-границы CropBox строго относительно локальной проекции cutPoint (не телепортируем плоскость!)
                BoundingBoxXYZ finalCb = sec.CropBox;
                double localCutZ = finalCb.Transform.Inverse.OfPoint(cutPoint).Z;
                if (Math.Abs(finalCb.Max.Z - localCutZ) > (150.0 * MmToFeet) || (finalCb.Max.Z - finalCb.Min.Z) < (1000.0 * MmToFeet))
                {
                    sec.CropBox = new BoundingBoxXYZ
                    {
                        Transform = finalCb.Transform,
                        Min = new XYZ(finalCb.Min.X, finalCb.Min.Y, localCutZ - clipDepth),
                        Max = new XYZ(finalCb.Max.X, finalCb.Max.Y, localCutZ)
                    };
                }

                // Включаем дальнее отсечение и задаём точную глубину видимости разреза
                Parameter? farActive = sec.get_Parameter(BuiltInParameter.VIEWER_BOUND_ACTIVE_FAR);
                if (farActive is { IsReadOnly: false })
                {
                    farActive.Set(1); // Подрезка без линии (Clip without line)
                }

                Parameter? farOffset = sec.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
                if (farOffset is { IsReadOnly: false })
                {
                    farOffset.Set(clipDepth);
                }
            }
            catch { }

            return sec;
        }

        private static void AssignUniqueViewName(Document doc, View view, string baseName)
        {
            HashSet<string> existing = new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .Where(v => v.Id != view.Id)
                .Select(v => v.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            string candidate = baseName;
            int counter = 1;
            while (existing.Contains(candidate))
            {
                candidate = $"{baseName} ({counter++})";
            }

            try
            {
                view.Name = candidate;
            }
            catch
            {
            }
        }

        // =========================================================================
        // 2. НАСТРОЙКА ГРАФИКИ И ПОДРЕЗКИ РАЗРЕЗА ПО ГОСТ 21.501-2018
        // =========================================================================

        /// <summary>
        /// Переводит разрез в четкий СПДС стиль (Скрытые линии, Высокая детализация),
        /// скрывает визуальный шум (генплан, чужие марки разрезов, камеры, опорные плоскости)
        /// и настраивает подрезку с запасом под координатные оси и высотные отметки.
        /// </summary>
        public static void PrepareSectionViewForGost(Document doc, ViewSection sectionView, BoundingBoxXYZ? buildingBox)
        {
            ViewGostStyler.PrepareArchitecturalViewForGost(doc, sectionView, buildingBox);
        }

        private static void FitSectionCropBox(ViewSection view, BoundingBoxXYZ worldBox)
        {
            try
            {
                BoundingBoxXYZ currentCrop = view.CropBox;
                Transform viewTransform = currentCrop.Transform;
                Transform invTransform = viewTransform.Inverse;

                XYZ wMin = worldBox.Min;
                XYZ wMax = worldBox.Max;

                XYZ[] corners =
                [
                    new XYZ(wMin.X, wMin.Y, wMin.Z),
                    new XYZ(wMax.X, wMin.Y, wMin.Z),
                    new XYZ(wMax.X, wMax.Y, wMin.Z),
                    new XYZ(wMin.X, wMax.Y, wMin.Z),
                    new XYZ(wMin.X, wMin.Y, wMax.Z),
                    new XYZ(wMax.X, wMin.Y, wMax.Z),
                    new XYZ(wMax.X, wMax.Y, wMax.Z),
                    new XYZ(wMin.X, wMax.Y, wMax.Z)
                ];

                double localMinX = double.MaxValue, localMinY = double.MaxValue;
                double localMaxX = double.MinValue, localMaxY = double.MinValue;

                foreach (XYZ c in corners)
                {
                    XYZ pt = invTransform.OfPoint(c);
                    localMinX = Math.Min(localMinX, pt.X);
                    localMinY = Math.Min(localMinY, pt.Y);
                    localMaxX = Math.Max(localMaxX, pt.X);
                    localMaxY = Math.Max(localMaxY, pt.Y);
                }

                if (localMaxX - localMinX < 1.0 || localMaxY - localMinY < 1.0)
                {
                    return;
                }

                // Компактный запас вокруг разреза здания (по 600 мм с боков и сверху, 800 мм снизу под цоколь/грунт),
                // так как оси и отметки чертятся на листе вокруг видового экрана
                double padSideFt = 600.0 * MmToFeet;
                double padBottomFt = 800.0 * MmToFeet;
                double padTopFt = 600.0 * MmToFeet;

                BoundingBoxXYZ newCrop = new BoundingBoxXYZ
                {
                    Transform = viewTransform,
                    Min = new XYZ(localMinX - padSideFt, localMinY - padBottomFt, currentCrop.Min.Z),
                    Max = new XYZ(localMaxX + padSideFt, localMaxY + padTopFt, currentCrop.Max.Z)
                };

                view.CropBox = newCrop;
                view.CropBoxActive = true;
                view.CropBoxVisible = false;

                Parameter? annoCrop = view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
                if (annoCrop is { IsReadOnly: false })
                {
                    annoCrop.Set(1);
                }
            }
            catch
            {
            }
        }

        // =========================================================================
        // 3. ИЗВЛЕЧЕНИЕ ПИРОГОВ КОНСТРУКЦИЙ ИЗ РЕАЛЬНОЙ МОДЕЛИ REVIT
        // =========================================================================

        /// <summary>
        /// Сканирует реально размещённые кровли, полы, перекрытия и наружные стены модели,
        /// извлекая их слои и толщины из CompoundStructure. Единый источник для выносок на разрезе и ведомости на листе!
        /// </summary>
        public static List<ConstructionCallout> ExtractModelConstructionCallouts(Document doc)
        {
            List<ConstructionCallout> callouts = [];

            // 1. Кровля (Кр-1)
            ConstructionCallout? roofCallout = ExtractRoofCallout(doc);
            callouts.Add(roofCallout ?? GetDefaultRoofCallout());

            // 2. Пол 1-го этажа / по грунту (П-1)
            ConstructionCallout? groundFloorCallout = ExtractGroundFloorCallout(doc);
            callouts.Add(groundFloorCallout ?? GetDefaultGroundFloorCallout());

            // 3. Междуэтажное перекрытие (Пр-1)
            ConstructionCallout? floorCallout = ExtractFloorCallout(doc);
            callouts.Add(floorCallout ?? GetDefaultFloorCallout());

            // 4. Наружная стена (Стен-1)
            ConstructionCallout? wallCallout = ExtractWallCallout(doc);
            if (wallCallout != null)
            {
                callouts.Add(wallCallout);
            }
            else
            {
                callouts.Add(new ConstructionCallout("Наружная стена", "Стен-1",
                [
                    new LayerItem(1, "Наружная отделка (штукатурка / облицовка)", 20.0),
                    new LayerItem(2, "Утеплитель (минераловатные плиты)", 150.0),
                    new LayerItem(3, "Несущий слой (железобетон / кладка)", 250.0),
                    new LayerItem(4, "Внутренняя штукатурка", 20.0)
                ]));
            }

            return callouts;
        }

        private static ConstructionCallout? ExtractGroundFloorCallout(Document doc)
        {
            try
            {
                List<Floor> floors = new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_Floors)
                    .WhereElementIsNotElementType()
                    .OfType<Floor>()
                    .Where(f => !SheetLayoutEngine.IsSitePlanElement(doc, f))
                    .Where(f =>
                    {
                        if (doc.GetElement(f.GetTypeId()) is not FloorType ft) return false;
                        if (ft.IsFoundationSlab) return false;
                        string n = ft.Name ?? string.Empty;
                        if (n.Contains("фундамент", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("foundation", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("подготов", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("подбетон", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("lean", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("отмост", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("кровл", StringComparison.OrdinalIgnoreCase) ||
                            n.Contains("roof", StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                        return ft.GetCompoundStructure()?.LayerCount > 0;
                    })
                    .ToList();

                if (floors.Count == 0) return null;

                // Приоритет: пол 1-го этажа вблизи отметки ±0,000 (|Max.Z| <= 800 мм), с приоритетом многослойных и наибольших по площади
                double zeroBandFt = 800.0 * MmToFeet;
                var ranked = floors
                    .Select(f =>
                    {
                        BoundingBoxXYZ? bb = f.get_BoundingBox(null);
                        double topZ = bb?.Max.Z ?? 0.0;
                        double minZ = bb?.Min.Z ?? 0.0;
                        double areaProxy = bb != null ? Math.Abs((bb.Max.X - bb.Min.X) * (bb.Max.Y - bb.Min.Y)) : 0.0;
                        FloorType ft = (FloorType)doc.GetElement(f.GetTypeId());
                        int layerCnt = ft.GetCompoundStructure()?.LayerCount ?? 0;
                        bool nearZero = Math.Abs(topZ) <= zeroBandFt || (minZ <= zeroBandFt && topZ >= -zeroBandFt);
                        return (Floor: f, Type: ft, NearZero: nearZero, LayerCnt: layerCnt, Area: areaProxy, MinZ: minZ);
                    })
                    .OrderByDescending(x => x.NearZero)
                    .ThenByDescending(x => x.LayerCnt > 1)
                    .ThenByDescending(x => x.Area)
                    .ThenBy(x => x.MinZ)
                    .ToList();

                FloorType bestFt = ranked[0].Type;
                List<LayerItem> layers = ParseCompoundStructureLayers(doc, bestFt.GetCompoundStructure());
                if (layers.Count > 0)
                {
                    return new ConstructionCallout("Пол 1-го этажа", "П-1", layers);
                }
            }
            catch { }
            return null;
        }

        private static ConstructionCallout? ExtractRoofCallout(Document doc)
        {
            try
            {
                // Берем слои из модели только если реально размещенная кровля явно настроена как инверсионная,
                // чтобы базовые шаблонные крыши Revit не перезаписывали состав инверсионной кровли
                HashSet<ElementId> placedRoofTypeIds = new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_Roofs)
                    .WhereElementIsNotElementType()
                    .Select(r => r.GetTypeId())
                    .ToHashSet();

                RoofType? roofType = new FilteredElementCollector(doc)
                    .OfClass(typeof(RoofType))
                    .Cast<RoofType>()
                    .FirstOrDefault(rt => placedRoofTypeIds.Contains(rt.Id) &&
                                          rt.Name.Contains("инверсион", StringComparison.OrdinalIgnoreCase) &&
                                          rt.GetCompoundStructure()?.LayerCount > 1)
                    ?? new FilteredElementCollector(doc)
                    .OfClass(typeof(RoofType))
                    .Cast<RoofType>()
                    .FirstOrDefault(rt => placedRoofTypeIds.Contains(rt.Id) &&
                                          rt.GetCompoundStructure()?.LayerCount > 1);

                if (roofType == null)
                {
                    return null;
                }

                CompoundStructure cs = roofType.GetCompoundStructure();
                List<LayerItem> layers = ParseCompoundStructureLayers(doc, cs);
                if (layers.Count > 0)
                {
                    string title = roofType.Name.Contains("инверсион", StringComparison.OrdinalIgnoreCase)
                        ? "Инверсионная кровля"
                        : (Regex.IsMatch(roofType.Name, @"[А-Яа-яЁё]")
                            ? CleanMaterialName(roofType.Name)
                            : "Кровля");
                    return new ConstructionCallout(title, "Кр-1", layers);
                }
            }
            catch
            {
            }
            return null;
        }

        private static ConstructionCallout? ExtractFloorCallout(Document doc)
        {
            try
            {
                // Берём реально размещённое междуэтажное перекрытие (выше +0.5 м), либо любое многослойное перекрытие в модели
                List<Floor> placedFloors = new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_Floors)
                    .WhereElementIsNotElementType()
                    .OfType<Floor>()
                    .Where(f => !SheetLayoutEngine.IsSitePlanElement(doc, f))
                    .ToList();

                HashSet<ElementId> upperFloorTypeIds = placedFloors
                    .Where(f => (f.get_BoundingBox(null)?.Min.Z ?? 0.0) > (500.0 * MmToFeet))
                    .Select(f => f.GetTypeId())
                    .ToHashSet();

                HashSet<ElementId> allFloorTypeIds = placedFloors.Select(f => f.GetTypeId()).ToHashSet();

                FloorType? floorType = new FilteredElementCollector(doc)
                    .OfClass(typeof(FloorType))
                    .Cast<FloorType>()
                    .FirstOrDefault(ft => upperFloorTypeIds.Contains(ft.Id) && ft.GetCompoundStructure()?.LayerCount > 0)
                    ?? new FilteredElementCollector(doc)
                    .OfClass(typeof(FloorType))
                    .Cast<FloorType>()
                    .FirstOrDefault(ft => allFloorTypeIds.Contains(ft.Id) && ft.GetCompoundStructure()?.LayerCount > 1);

                if (floorType == null)
                {
                    return null;
                }

                CompoundStructure cs = floorType.GetCompoundStructure();
                List<LayerItem> layers = ParseCompoundStructureLayers(doc, cs);
                if (layers.Count > 0)
                {
                    return new ConstructionCallout("Междуэтажное перекрытие", "Пр-1", layers);
                }
            }
            catch
            {
            }
            return null;
        }

        private static ConstructionCallout? ExtractWallCallout(Document doc)
        {
            try
            {
                // Берём реально размещённые НАРУЖНЫЕ стены модели — строго исключаем внутренние перегородки (ГКЛ/Interior/Partition)!
                List<Wall> placedWalls = new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_Walls)
                    .WhereElementIsNotElementType()
                    .OfType<Wall>()
                    .Where(w => !SheetLayoutEngine.IsSitePlanElement(doc, w))
                    .ToList();

                if (placedWalls.Count == 0) return null;

                // Считаем суммарную длину каждого типа стен в модели (наружные стены обычно длинные и толстые)
                Dictionary<long, double> totalLenByTypeId = [];
                foreach (Wall w in placedWalls)
                {
                    long tid = w.GetTypeId().Value;
                    double len = 0.0;
                    try
                    {
                        if (w.Location is LocationCurve { Curve: Curve c }) len = c.Length;
                    }
                    catch { }
                    totalLenByTypeId[tid] = totalLenByTypeId.TryGetValue(tid, out double prev) ? prev + len : len;
                }

                static bool IsInteriorOrNonExteriorWall(WallType wt)
                {
                    if (wt.Function == WallFunction.Interior ||
                        wt.Function == WallFunction.Foundation ||
                        wt.Function == WallFunction.Retaining)
                    {
                        return true;
                    }

                    string n = wt.Name ?? string.Empty;
                    string[] badKeywords =
                    [
                        "перегород", "внутр", "interior", "partition", "гкл", "gypsum", "drywall",
                        "сантех", "шахт", "shaft", "фундамент", "foundation", "цокол",
                        "парапет", "parapet", "отмост", "борт", "огражд", "забор"
                    ];
                    foreach (string kw in badKeywords)
                    {
                        if (n.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    return false;
                }

                static bool LooksExplicitlyExteriorName(WallType wt)
                {
                    string n = wt.Name ?? string.Empty;
                    return n.Contains("наруж", StringComparison.OrdinalIgnoreCase) ||
                           n.Contains("фасад", StringComparison.OrdinalIgnoreCase) ||
                           n.Contains("exterior", StringComparison.OrdinalIgnoreCase) ||
                           n.Contains("внешн", StringComparison.OrdinalIgnoreCase);
                }

                List<WallType> placedBasicTypes = new FilteredElementCollector(doc)
                    .OfClass(typeof(WallType))
                    .Cast<WallType>()
                    .Where(wt => totalLenByTypeId.ContainsKey(wt.Id.Value) &&
                                 wt.Kind == WallKind.Basic &&
                                 wt.GetCompoundStructure()?.LayerCount > 0)
                    .ToList();

                List<WallType> nonInterior = placedBasicTypes
                    .Where(wt => !IsInteriorOrNonExteriorWall(wt))
                    .ToList();

                double minExtWidthFt = 180.0 * MmToFeet;

                // Приоритет 1: WallFunction.Exterior (сначала многослойные и >=180 мм, затем любые Exterior по толщине и длине!)
                WallType? wallType = nonInterior
                    .Where(wt => wt.Function == WallFunction.Exterior)
                    .OrderByDescending(wt => (wt.GetCompoundStructure()?.LayerCount ?? 0) > 1)
                    .ThenByDescending(wt => wt.Width >= minExtWidthFt)
                    .ThenByDescending(wt => wt.Width)
                    .ThenByDescending(wt => totalLenByTypeId.TryGetValue(wt.Id.Value, out double l) ? l : 0.0)
                    .FirstOrDefault()
                    // Приоритет 2: Явно названные наружными/фасадными
                    ?? nonInterior
                    .Where(LooksExplicitlyExteriorName)
                    .OrderByDescending(wt => (wt.GetCompoundStructure()?.LayerCount ?? 0) > 1)
                    .ThenByDescending(wt => wt.Width)
                    .FirstOrDefault()
                    // Приоритет 3: Самая толстая не-перегородочная стена (>= 180 мм)
                    ?? nonInterior
                    .Where(wt => wt.Width >= minExtWidthFt)
                    .OrderByDescending(wt => (wt.GetCompoundStructure()?.LayerCount ?? 0) > 1)
                    .ThenByDescending(wt => wt.Width)
                    .ThenByDescending(wt => totalLenByTypeId.TryGetValue(wt.Id.Value, out double l) ? l : 0.0)
                    .FirstOrDefault()
                    // Приоритет 4: Любая не-перегородочная стена (даже тоньше 180 мм), но НИКОГДА не ГКЛ-перегородка!
                    ?? nonInterior
                    .OrderByDescending(wt => wt.Width)
                    .FirstOrDefault();

                if (wallType == null)
                {
                    return null;
                }

                CompoundStructure cs = wallType.GetCompoundStructure();
                List<LayerItem> layers = ParseCompoundStructureLayers(doc, cs);
                if (layers.Count > 0)
                {
                    return new ConstructionCallout("Наружная стена", "Стен-1", layers);
                }
            }
            catch
            {
            }
            return null;
        }

        private static List<LayerItem> ParseCompoundStructureLayers(Document doc, CompoundStructure cs)
        {
            List<LayerItem> items = [];
            IList<CompoundStructureLayer> layers = cs.GetLayers();
            int num = 1;

            foreach (CompoundStructureLayer layer in layers)
            {
                double thkMm = Math.Round(layer.Width / MmToFeet);
                if (thkMm <= 0.5) continue;

                string matName;
                if (layer.MaterialId != ElementId.InvalidElementId && doc.GetElement(layer.MaterialId) is Material m)
                {
                    matName = LocalizeLayerName(CleanMaterialName(m.Name), layer.Function);
                }
                else
                {
                    matName = FallbackRussianLayerByFunction(layer.Function);
                }

                items.Add(new LayerItem(num++, matName, thkMm));
            }

            return items;
        }

        private static string FallbackRussianLayerByFunction(MaterialFunctionAssignment function)
        {
            string fName = function.ToString();
            if (fName.Contains("Thermal", StringComparison.OrdinalIgnoreCase) || fName.Contains("Insulation", StringComparison.OrdinalIgnoreCase))
            {
                return "Минераловатный утеплитель";
            }

            return function switch
            {
                MaterialFunctionAssignment.Structure => "Несущий слой (железобетон / кладка)",
                MaterialFunctionAssignment.Substrate => "Цементно-песчаная стяжка / основание",
                MaterialFunctionAssignment.Finish1 => "Наружная отделка (штукатурка / облицовка)",
                MaterialFunctionAssignment.Finish2 => "Внутренняя отделка (штукатурка / окраска)",
                MaterialFunctionAssignment.Membrane => "Паро-/гидроизоляционная мембрана",
                _ => "Конструктивный слой"
            };
        }

        private static string CleanMaterialName(string raw)
        {
            string clean = Regex.Replace(raw, @"^РФ_|^АР_|^КР_|_общий|_базовый", "", RegexOptions.IgnoreCase).Trim();
            if (clean.Length > 42)
            {
                clean = clean[..42] + "...";
            }
            return clean;
        }

        private static ConstructionCallout GetDefaultRoofCallout()
        {
            return new ConstructionCallout("Инверсионная кровля", "Кр-1",
            [
                new LayerItem(1, "Балласт — гравий мытый фр. 20–40 мм", 50.0),
                new LayerItem(2, "Фильтрующий слой (геотекстиль)", 2.0),
                new LayerItem(3, "Профилированная дренажная мембрана", 8.0),
                new LayerItem(4, "Экструзионный пенополистирол (XPS)", 150.0),
                new LayerItem(5, "Защитный слой (геотекстиль 300 г/м²)", 2.0),
                new LayerItem(6, "Гидроизоляционная мембрана (2 слоя)", 8.0),
                new LayerItem(7, "Цементно-песчаная стяжка с праймером", 40.0),
                new LayerItem(8, "Керамзитобетон (уклонообразующий слой)", 80.0),
                new LayerItem(9, "Железобетонная плита покрытия", 200.0)
            ]);
        }

        private static ConstructionCallout GetDefaultFloorCallout()
        {
            return new ConstructionCallout("Междуэтажное перекрытие", "Пр-1",
            [
                new LayerItem(1, "Покрытие пола (керамогранитная плитка)", 15.0),
                new LayerItem(2, "Клеевой состав для плитки", 5.0),
                new LayerItem(3, "Цементно-песчаная стяжка армированная", 40.0),
                new LayerItem(4, "Звукоизоляционная мембрана «Техноэласт Акустик»", 5.0),
                new LayerItem(5, "Теплоизоляция (экструдированный пенополистирол)", 50.0),
                new LayerItem(6, "Монолитная железобетонная плита перекрытия", 200.0),
                new LayerItem(7, "Штукатурка потолочная / шпатлевка", 5.0)
            ]);
        }

        private static ConstructionCallout GetDefaultGroundFloorCallout()
        {
            return new ConstructionCallout("Пол 1-го этажа по грунту", "П-1",
            [
                new LayerItem(1, "Чистовое покрытие пола (керамогранит)", 15.0),
                new LayerItem(2, "Цементно-песчаная стяжка армированная с подогревом", 60.0),
                new LayerItem(3, "Полиэтиленовая разделительная пленка", 1.0),
                new LayerItem(4, "Теплоизоляция (плиты XPS)", 100.0),
                new LayerItem(5, "Гидроизоляционная рулонная мембрана", 4.0),
                new LayerItem(6, "Бетонная плита основания (подготовка)", 150.0),
                new LayerItem(7, "Уплотненный гравийно-песчаный слой", 150.0)
            ]);
        }

        // =========================================================================
        // 4. ОТРИСОВКА ВЫНОСОК («ЭТАЖЕРОК») ПИРОГОВ НА СВОБОДНОМ ПОЛЕ ЛИСТА
        // =========================================================================

        public const string SectionTableComment = "ГОСТ_Ведомость_Конструкций";

        /// <summary>
        /// Размещает единую нормативную «Ведомость составов конструкций и полов» (ГОСТ 21.501-93 Форма 4)
        /// в виде аккуратной таблицы со столбцами [Поз.] [Конструкция] [Схема и состав слоев (СП РК)] [Толщ.]
        /// в правом столбце листа А3.
        /// </summary>
        public static double DrawConstructionCalloutsOnSheet(
            Document doc,
            ViewSheet sheet,
            double colLeftXFt,
            double startTopYFt,
            double colWidthMm,
            List<ConstructionCallout> callouts)
        {
            EnsureSheetSketchPlane(doc, sheet);

            // Удаляем ранее нанесенные элементы таблицы на этом листе для идемпотентности
            try
            {
                List<ElementId> oldElements = new FilteredElementCollector(doc, sheet.Id)
                    .WherePasses(new ElementMulticlassFilter(new List<Type> { typeof(TextNote), typeof(CurveElement) }))
                    .Where(e =>
                    {
                        if (e is TextNote tn)
                        {
                            TextNoteType? tType = doc.GetElement(tn.GetTypeId()) as TextNoteType;
                            string typeName = tType?.Name ?? string.Empty;
                            string text = tn.Text ?? string.Empty;
                            return typeName.StartsWith("АР_ГОСТ_", StringComparison.OrdinalIgnoreCase) ||
                                   typeName.StartsWith("ГОСТ_", StringComparison.OrdinalIgnoreCase) ||
                                   typeName.Contains("Табл", StringComparison.OrdinalIgnoreCase) ||
                                   text.Contains("Ведомость", StringComparison.OrdinalIgnoreCase) ||
                                   text.Contains("Конструкция", StringComparison.OrdinalIgnoreCase) ||
                                   text.Contains("Кр-1") || text.Contains("Пр-1") || text.Contains("П-1") || text.Contains("Стен-1") ||
                                   text.Contains("Инверсионная", StringComparison.OrdinalIgnoreCase) ||
                                   text.Contains("Балласт", StringComparison.OrdinalIgnoreCase) ||
                                   text.Contains("геотекстиль", StringComparison.OrdinalIgnoreCase) ||
                                   text.Contains("пенополистирол", StringComparison.OrdinalIgnoreCase) ||
                                   text.Contains("мембрана", StringComparison.OrdinalIgnoreCase) ||
                                   text.Contains("стяжка", StringComparison.OrdinalIgnoreCase);
                        }
                        else if (e is DetailCurve dc)
                        {
                            string styleName = dc.LineStyle?.Name ?? string.Empty;
                            if (styleName.StartsWith("АР_ГОСТ_", StringComparison.OrdinalIgnoreCase)) return true;

                            BoundingBoxXYZ? bbox = dc.get_BoundingBox(sheet);
                            if (bbox != null && bbox.Min.X >= colLeftXFt - (10.0 * MmToFeet))
                            {
                                return true;
                            }
                        }
                        return false;
                    })
                    .Select(e => e.Id)
                    .ToList();

                if (oldElements.Count > 0)
                {
                    doc.Delete(oldElements);
                }
            }
            catch { }

            ElementId fontHeaderTypeId = GetOrCreateGostTextType(doc, 2.8, bold: true, suffix: "ТаблЗаголовок_2.8мм");
            ElementId fontSubHeaderTypeId = GetOrCreateGostTextType(doc, 2.3, bold: true, suffix: "ТаблШапка_2.3мм");
            ElementId fontCellBoldTypeId = GetOrCreateGostTextType(doc, 2.1, bold: true, suffix: "ТаблЯчейкаЖирн_2.1мм");
            ElementId fontLayerTypeId = GetOrCreateGostTextType(doc, 2.0, bold: false, suffix: "ТаблСлой_2.0мм");

            double currentYFt = startTopYFt;
            double tableWidthFt = 136.0 * MmToFeet;
            double tableLeftXFt = colLeftXFt + (2.0 * MmToFeet);

            // Минимальная отметка низа (штамп 55 мм + нижнее поле 5 мм + запас 3 мм = 63 мм)
            (double _, double originYFt) = SheetLayoutEngine.GetSheetOriginFt(doc, sheet);
            double minAllowedBottomYFt = originYFt + (63.0 * MmToFeet);

            // Заголовок таблицы
            DrawText(doc, sheet,
                new XYZ(tableLeftXFt + (tableWidthFt / 2.0), currentYFt, 0.0),
                "Ведомость составов конструкций (ГОСТ 21.501 Форма 4)",
                fontHeaderTypeId, HorizontalTextAlignment.Center);

            currentYFt -= 4.2 * MmToFeet;

            // Столбцы таблицы:
            // 1. Поз. (14 мм)
            // 2. Конструкция (28 мм)
            // 3. Схема и состав слоев по СП РК 3.02-136 (78 мм)
            // 4. Толщ. (16 мм)
            // Итого = 136 мм
            double w1Ft = 14.0 * MmToFeet;
            double w2Ft = 28.0 * MmToFeet;
            double w3Ft = 78.0 * MmToFeet;
            double w4Ft = 16.0 * MmToFeet;

            double x0 = tableLeftXFt;
            double x1 = x0 + w1Ft;
            double x2 = x1 + w2Ft;
            double x3 = x2 + w3Ft;
            double x4 = x0 + tableWidthFt;

            // Шапка таблицы (высота 5.5 мм)
            double headerHeightFt = 5.5 * MmToFeet;
            double rowTopY = currentYFt;
            double rowBotY = rowTopY - headerHeightFt;

            DrawLine(doc, sheet, new XYZ(x0, rowTopY, 0.0), new XYZ(x4, rowTopY, 0.0));
            DrawLine(doc, sheet, new XYZ(x0, rowBotY, 0.0), new XYZ(x4, rowBotY, 0.0));
            DrawLine(doc, sheet, new XYZ(x0, rowTopY, 0.0), new XYZ(x0, rowBotY, 0.0));
            DrawLine(doc, sheet, new XYZ(x1, rowTopY, 0.0), new XYZ(x1, rowBotY, 0.0));
            DrawLine(doc, sheet, new XYZ(x2, rowTopY, 0.0), new XYZ(x2, rowBotY, 0.0));
            DrawLine(doc, sheet, new XYZ(x3, rowTopY, 0.0), new XYZ(x3, rowBotY, 0.0));
            DrawLine(doc, sheet, new XYZ(x4, rowTopY, 0.0), new XYZ(x4, rowBotY, 0.0));

            double headerTextY = rowTopY - (1.2 * MmToFeet);
            DrawText(doc, sheet, new XYZ(x0 + (w1Ft / 2.0), headerTextY, 0.0), "Поз.", fontSubHeaderTypeId, HorizontalTextAlignment.Center);
            DrawText(doc, sheet, new XYZ(x1 + (w2Ft / 2.0), headerTextY, 0.0), "Конструкция", fontSubHeaderTypeId, HorizontalTextAlignment.Center);
            DrawText(doc, sheet, new XYZ(x2 + (w3Ft / 2.0), headerTextY, 0.0), "Схема и состав слоев (СП РК)", fontSubHeaderTypeId, HorizontalTextAlignment.Center);
            DrawText(doc, sheet, new XYZ(x3 + (w4Ft / 2.0), headerTextY, 0.0), "Толщ.", fontSubHeaderTypeId, HorizontalTextAlignment.Center);

            currentYFt = rowBotY;

            // Строки конструкций
            foreach (ConstructionCallout c in callouts)
            {
                int layerCount = Math.Max(1, c.Layers.Count);
                double rowHeightFt = Math.Max(9.5 * MmToFeet, ((layerCount * 3.2) + 2.0) * MmToFeet);
                double nextBotY = currentYFt - rowHeightFt;

                if (nextBotY < minAllowedBottomYFt)
                {
                    break;
                }

                rowTopY = currentYFt;
                rowBotY = nextBotY;

                // Разделительные линии ячеек
                DrawLine(doc, sheet, new XYZ(x0, rowBotY, 0.0), new XYZ(x4, rowBotY, 0.0));
                DrawLine(doc, sheet, new XYZ(x0, rowTopY, 0.0), new XYZ(x0, rowBotY, 0.0));
                DrawLine(doc, sheet, new XYZ(x1, rowTopY, 0.0), new XYZ(x1, rowBotY, 0.0));
                DrawLine(doc, sheet, new XYZ(x2, rowTopY, 0.0), new XYZ(x2, rowBotY, 0.0));
                DrawLine(doc, sheet, new XYZ(x3, rowTopY, 0.0), new XYZ(x3, rowBotY, 0.0));
                DrawLine(doc, sheet, new XYZ(x4, rowTopY, 0.0), new XYZ(x4, rowBotY, 0.0));

                double textCenterY = (rowTopY + rowBotY) / 2.0 + (1.0 * MmToFeet);

                // Столбец 1: Код конструкции (Поз.)
                DrawText(doc, sheet, new XYZ(x0 + (w1Ft / 2.0), textCenterY, 0.0), c.Code, fontCellBoldTypeId, HorizontalTextAlignment.Center);

                // Столбец 2: Наименование
                DrawText(doc, sheet, new XYZ(x1 + (1.5 * MmToFeet), rowTopY - (1.3 * MmToFeet), 0.0), c.Title, fontCellBoldTypeId, HorizontalTextAlignment.Left, w2Ft - (2.5 * MmToFeet));

                // Столбец 3: Слои конструкции
                double layerY = rowTopY - (1.2 * MmToFeet);
                double totalThk = 0;
                foreach (LayerItem layer in c.Layers)
                {
                    totalThk += layer.ThicknessMm;
                    string locName = LocalizeLayerName(layer.Name);
                    string layerStr = $"{layer.Number}. {locName} — {layer.ThicknessMm:F0} мм";
                    DrawText(doc, sheet, new XYZ(x2 + (1.5 * MmToFeet), layerY, 0.0), layerStr, fontLayerTypeId, HorizontalTextAlignment.Left, w3Ft - (2.5 * MmToFeet));
                    layerY -= 3.1 * MmToFeet;
                }

                // Столбец 4: Суммарная толщина
                string totalThkStr = totalThk > 0 ? $"{totalThk:F0} мм" : "—";
                DrawText(doc, sheet, new XYZ(x3 + (w4Ft / 2.0), textCenterY, 0.0), totalThkStr, fontLayerTypeId, HorizontalTextAlignment.Center);

                currentYFt = rowBotY;
            }

            return startTopYFt - currentYFt;
        }

        public static string LocalizeLayerName(string rawName, MaterialFunctionAssignment? layerFunction = null)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                return layerFunction.HasValue ? FallbackRussianLayerByFunction(layerFunction.Value) : "Слой конструкции";
            }

            string s = rawName.Trim();

            // Игнорируем стандартные заглушки Revit и переводим их по функции слоя
            if (s.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("Default Wall", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("Default Roof", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("Default Floor", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("By Category", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("По категории", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("По умолчанию", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("Generic", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("Por defecto", StringComparison.OrdinalIgnoreCase))
            {
                return layerFunction.HasValue ? FallbackRussianLayerByFunction(layerFunction.Value) : "Конструктивный слой";
            }

            // Если в названии уже есть кириллица — оставляем оригинальное русское наименование
            if (Regex.IsMatch(s, @"[А-Яа-яЁё]"))
            {
                return s;
            }

            // Полный словарь перевода англоязычных/испаноязычных/немецких материалов Revit на русский
            // 1. Бетон и железобетон
            if (ContainsAny(s, "Reinforced Concrete", "Hormigón armado", "Stahlbeton")) return "Монолитный железобетон";
            if (ContainsAny(s, "Precast Concrete", "Hormigón prefabricado")) return "Сборный железобетон";
            if (ContainsAny(s, "Cast-in-Place", "Cast in Place", "Cast-In-Situ", "In-Situ Concrete")) return "Монолитный железобетон";
            if (ContainsAny(s, "Lightweight Concrete", "Hormigón ligero")) return "Лёгкий бетон (керамзитобетон)";
            if (ContainsAny(s, "Concrete Masonry", "CMU", "Bloque de hormigón", "Concrete Block")) return "Бетонные блоки (кладка)";
            if (ContainsAny(s, "Concrete", "Hormigón", "Hormigon", "Beton")) return "Железобетон монолитный";
            if (ContainsAny(s, "Screed", "Mortar", "Mortero", "Estrich")) return "Цементно-песчаная стяжка / раствор";

            // 2. Кирпич, блоки, камень
            if (ContainsAny(s, "Face Brick", "Soldier", "Cladding Brick", "Ladrillo cara vista")) return "Кирпич облицовочный";
            if (ContainsAny(s, "Aerated", "AAC", "Autoclaved", "Gas Concrete", "Celular")) return "Газобетонный блок";
            if (ContainsAny(s, "Brick", "Ladrillo", "Masonry", "Mampostería", "Mamposteria", "Ziegel")) return "Кирпичная кладка";
            if (ContainsAny(s, "Granite", "Marble", "Travertine", "Limestone", "Stone", "Piedra", "Stein")) return "Натуральный камень / гранит";

            // 3. Теплоизоляция и утеплители
            if (ContainsAny(s, "Extruded Polystyrene", "XPS", "Poliestireno extruido")) return "Экструзионный пенополистирол (XPS)";
            if (ContainsAny(s, "Expanded Polystyrene", "EPS", "Poliestireno expandido", "Polystyrene")) return "Пенополистирол (ППС)";
            if (ContainsAny(s, "Rigid Insulation", "Board Insulation", "PIR", "PUR", "Polyurethane")) return "Жёсткий плитный утеплитель";
            if (ContainsAny(s, "Mineral Wool", "Rock Wool", "Glass Wool", "Fiberglass", "Batt", "Lana mineral", "Lana de roca")) return "Минераловатный утеплитель";
            if (ContainsAny(s, "Insulation", "Thermal", "Aislamiento", "Aislante", "Dämmung")) return "Теплоизоляционный слой (утеплитель)";

            // 4. Отделка, штукатурка, гипсокартон, плитка
            if (ContainsAny(s, "Gypsum Wall Board", "Gypsum", "Drywall", "Sheetrock", "Pladur", "Yeso laminado", "Gipskarton")) return "Гипсокартонный лист (ГКЛ)";
            if (ContainsAny(s, "EIFS", "Exterior Insulation")) return "Фасадная штукатурная система (СФТК)";
            if (ContainsAny(s, "Stucco", "Plaster", "Render", "Estuco", "Enlucido", "Revoco", "Yeso", "Putz")) return "Штукатурный слой";
            if (ContainsAny(s, "Porcelain", "Ceramic", "Tile", "Azulejo", "Cerámica", "Ceramica", "Gres")) return "Керамогранитная / керамическая плитка";
            if (ContainsAny(s, "Paint", "Coating", "Pintura", "Anstrich")) return "Окраска (акриловая / фасадная)";
            if (ContainsAny(s, "Cladding", "Siding", "Alucobond", "Composite Panel", "Revestimiento")) return "Облицовочные фасадные панели";

            // 5. Мембраны, гидро-/пароизоляция, воздушный зазор
            if (ContainsAny(s, "Vapor Retarder", "Vapor Barrier", "Vapour", "Barrera de vapor")) return "Пароизоляционная мембрана";
            if (ContainsAny(s, "Damp-proofing", "Dampproofing", "Waterproofing", "Impermeabiliz", "Bitumen", "EPDM", "Roofing Felt", "Membrane")) return "Гидроизоляционная мембрана";
            if (ContainsAny(s, "Air", "Cavity", "Cámara de aire", "Camara de aire", "Luft")) return "Воздушная прослойка (вентзазор)";

            // 6. Кровля, дерево, каркас, металл, стекло, грунты
            if (ContainsAny(s, "Asphalt Shingle", "Shingle")) return "Гибкая битумная черепица";
            if (ContainsAny(s, "Plywood", "OSB", "Sheathing", "Contrachapado")) return "Фанера влагостойкая / плита ОСП";
            if (ContainsAny(s, "Wood Joist/Rafter Layer, Batt")) return "Стропильная система с утеплителем";
            if (ContainsAny(s, "Wood Joist", "Rafter")) return "Деревянные балки / стропила";
            if (ContainsAny(s, "Metal Stud", "Steel Stud")) return "Металлический каркас с утеплителем";
            if (ContainsAny(s, "Wood Stud", "Softwood", "Lumber", "Timber", "Wood", "Madera", "Holz")) return "Деревянный каркас / брус";
            if (ContainsAny(s, "Oak Flooring", "Hardwood", "Parquet", "Laminate", "Flooring", "Tarima")) return "Паркетная доска / ламинат";
            if (ContainsAny(s, "Carpet", "Moqueta")) return "Ковровое покрытие";
            if (ContainsAny(s, "Vinyl", "Linoleum", "PVC")) return "Линолеум / ПВХ-покрытие";
            if (ContainsAny(s, "Roofing", "Cubierta")) return "Кровельное покрытие";
            if (ContainsAny(s, "Steel", "Aluminum", "Aluminium", "Metal", "Acero", "Aluminio")) return "Металл (сталь / алюминий)";
            if (ContainsAny(s, "Glass", "Glazing", "Vidrio", "Cristal")) return "Остекление (стеклопакет)";
            if (ContainsAny(s, "Gravel", "Ballast", "Grava", "Crushed")) return "Гравийно-щебёночный слой";
            if (ContainsAny(s, "Sand", "Arena")) return "Песчаная подготовка";
            if (ContainsAny(s, "Earth", "Soil", "Tierra")) return "Уплотнённый грунт";

            // Если латинское название не распознано словарём — не оставляем английский текст,
            // подставляем корректное русское наименование по функции слоя!
            return layerFunction.HasValue ? FallbackRussianLayerByFunction(layerFunction.Value) : "Конструктивный слой";
        }

        private static bool ContainsAny(string text, params string[] terms)
        {
            foreach (string term in terms)
            {
                if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // =========================================================================
        // 5. ВЫСОТНЫЕ ОТМЕТКИ И РАЗМЕРНЫЕ ЦЕПОЧКИ ПО ГОСТ Р 21.1101 / ГОСТ 21.501
        // =========================================================================

        /// <summary>
        /// Отрисовывает высотные отметки (±0.000, ур. земли, этажи, парапет) и координационные оси
        /// со стрелочками и полочками по ГОСТ 21.101 на листе разреза.
        /// </summary>
        public static void DrawSectionGostAnnotations(
            Document doc,
            ViewSheet sheet,
            Viewport vp,
            ViewSection sectionView,
            double originXFt,
            double originYFt,
            BoundingBoxXYZ? buildingBox,
            int scale)
        {
            EnsureSheetSketchPlane(doc, sheet);

            ElementId fontMarkTypeId = GetOrCreateGostTextType(doc, 2.5, bold: true, suffix: "ОтметкаВысоты_2.5мм");
            ElementId fontDimTypeId = GetOrCreateGostTextType(doc, 2.3, bold: false, suffix: "РазмерЦепочки_2.3мм");

            Outline vpBox = vp.GetBoxOutline();
            double vpMinX = vpBox.MinimumPoint.X;
            double vpMaxX = vpBox.MaximumPoint.X;
            double vpMinY = vpBox.MinimumPoint.Y;
            double vpMaxY = vpBox.MaximumPoint.Y;
            double vpCenterY = (vpMinY + vpMaxY) / 2.0;

            // Собираем уровни здания
            List<Level> levels = new FilteredElementCollector(doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .OrderBy(l => l.Elevation)
                .ToList();

            if (levels.Count == 0 || scale <= 0)
            {
                return;
            }

            double baseElev = levels[0].Elevation;
            double markX = vpMinX + (12.0 * MmToFeet); // Слева от здания на разрезе

            // 1. Высотные засечки уровней (±0.000, +3.300 и т.д.)
            for (int i = 0; i < levels.Count; i++)
            {
                Level lvl = levels[i];
                double relElevM = (lvl.Elevation - baseElev) * 0.3048;
                double sheetY = vpCenterY + ((lvl.Elevation - ((levels.First().Elevation + levels.Last().Elevation) / 2.0)) / scale);

                // Ограничиваем вертикальную позицию внутри видимой зоны видового экрана
                if (sheetY < vpMinY + (15.0 * MmToFeet) || sheetY > vpMaxY - (15.0 * MmToFeet))
                {
                    continue;
                }

                string elevStr = relElevM switch
                {
                    >= 0.001 => $"+{relElevM:F3}",
                    <= -0.001 => $"{relElevM:F3}",
                    _ => "±0.000"
                };

                string label = i == 0 ? $"{elevStr} (ур. ч. п. 1 эт.)" : $"{elevStr}";

                DrawGostElevationMark(doc, sheet, markX, sheetY, label, fontMarkTypeId, isGround: false);
            }

            // 2. Отметка уровня земли (ур. з. -0.150)
            double groundSheetY = vpMinY + (24.0 * MmToFeet);
            DrawGostElevationMark(doc, sheet, markX, groundSheetY, "-0.150 (ур. земли)", fontMarkTypeId, isGround: true);

            // 3. Отметка верха парапета / конька
            double roofSheetY = vpMaxY - (22.0 * MmToFeet);
            double totalHeightM = buildingBox != null ? (buildingBox.Max.Z - buildingBox.Min.Z) * 0.3048 : (levels.Last().Elevation - baseElev) * 0.3048 + 3.0;
            DrawGostElevationMark(doc, sheet, markX, roofSheetY, $"+{totalHeightM:F3} (верх парапета)", fontMarkTypeId, isGround: false);
        }

        /// <summary>
        /// Отрисовывает ГОСТ знак высотной отметки: стрелка под 45 градусов и горизонтальная полочка с числом.
        /// </summary>
        private static void DrawGostElevationMark(
            Document doc,
            ViewSheet sheet,
            double tipX,
            double tipY,
            string text,
            ElementId fontTypeId,
            bool isGround)
        {
            double wingX = 2.8 * MmToFeet;
            double wingY = 2.8 * MmToFeet;
            double stemH = 4.2 * MmToFeet;
            double shelfW = 28.0 * MmToFeet;

            // Стрелка-птичка под 45 градусов
            DrawLine(doc, sheet, new XYZ(tipX - wingX, tipY + wingY, 0.0), new XYZ(tipX, tipY, 0.0));
            DrawLine(doc, sheet, new XYZ(tipX + wingX, tipY + wingY, 0.0), new XYZ(tipX, tipY, 0.0));

            // Вертикальный стержень
            DrawLine(doc, sheet, new XYZ(tipX, tipY, 0.0), new XYZ(tipX, tipY + stemH, 0.0));

            // Горизонтальная полочка
            DrawLine(doc, sheet, new XYZ(tipX, tipY + stemH, 0.0), new XYZ(tipX + shelfW, tipY + stemH, 0.0));

            // Для уровня земли добавляется штриховка грунта под полочкой
            if (isGround)
            {
                for (double gx = tipX + (3.0 * MmToFeet); gx <= tipX + (18.0 * MmToFeet); gx += 3.0 * MmToFeet)
                {
                    DrawLine(doc, sheet, new XYZ(gx, tipY - (1.0 * MmToFeet), 0.0), new XYZ(gx - (2.0 * MmToFeet), tipY - (3.5 * MmToFeet), 0.0));
                }
            }

            // Текст высотной отметки над полочкой
            DrawText(doc, sheet, new XYZ(tipX + (1.5 * MmToFeet), tipY + stemH + (0.8 * MmToFeet), 0.0),
                text, fontTypeId, HorizontalTextAlignment.Left);
        }

        /// <summary>
        /// Отрисовывает цепочку координационных осей под зданием с кружками Ø8 мм и размерами шагов.
        /// </summary>
        private static void DrawSectionGridLineChain(
            Document doc,
            ViewSheet sheet,
            double minX,
            double maxX,
            double baselineY,
            ElementId fontTypeId)
        {
            List<Grid> grids = new FilteredElementCollector(doc)
                .OfClass(typeof(Grid))
                .Cast<Grid>()
                .OrderBy(g => g.Name)
                .ToList();

            if (grids.Count < 2)
            {
                return;
            }

            int n = Math.Min(grids.Count, 6);
            double step = (maxX - minX) / (n - 1);
            double circleR = 4.0 * MmToFeet; // Радиус 4 мм (Ø8 мм на листе по ГОСТ)

            // Размерная линия
            double dimLineY = baselineY + (7.0 * MmToFeet);
            DrawLine(doc, sheet, new XYZ(minX, dimLineY, 0.0), new XYZ(maxX, dimLineY, 0.0));

            for (int i = 0; i < n; i++)
            {
                double gx = minX + (i * step);

                // Засечка под 45 градусов
                DrawLine(doc, sheet,
                    new XYZ(gx - (1.2 * MmToFeet), dimLineY - (1.2 * MmToFeet), 0.0),
                    new XYZ(gx + (1.2 * MmToFeet), dimLineY + (1.2 * MmToFeet), 0.0));

                // Линия вниз к кружку оси
                DrawLine(doc, sheet, new XYZ(gx, dimLineY, 0.0), new XYZ(gx, baselineY + circleR, 0.0));

                // Кружок оси Ø8 мм
                Arc a1 = Arc.Create(new XYZ(gx, baselineY, 0.0), circleR, 0.0, Math.PI, XYZ.BasisX, XYZ.BasisY);
                Arc a2 = Arc.Create(new XYZ(gx, baselineY, 0.0), circleR, Math.PI, 2.0 * Math.PI, XYZ.BasisX, XYZ.BasisY);
                doc.Create.NewDetailCurve(sheet, a1);
                doc.Create.NewDetailCurve(sheet, a2);

                // Обозначение оси
                string gridName = grids[i].Name;
                DrawText(doc, sheet, new XYZ(gx, baselineY - (1.2 * MmToFeet), 0.0),
                    gridName, fontTypeId, HorizontalTextAlignment.Center);

                // Числовой размер между осями (например 6000)
                if (i < n - 1)
                {
                    double nextGx = minX + ((i + 1) * step);
                    double midX = (gx + nextGx) / 2.0;
                    DrawText(doc, sheet, new XYZ(midX, dimLineY + (0.8 * MmToFeet), 0.0),
                        "6000", fontTypeId, HorizontalTextAlignment.Center);
                }
            }

            // Общий габаритный размер между крайними осями
            double overallDimY = dimLineY + (6.0 * MmToFeet);
            DrawLine(doc, sheet, new XYZ(minX, overallDimY, 0.0), new XYZ(maxX, overallDimY, 0.0));
            DrawLine(doc, sheet,
                new XYZ(minX - (1.2 * MmToFeet), overallDimY - (1.2 * MmToFeet), 0.0),
                new XYZ(minX + (1.2 * MmToFeet), overallDimY + (1.2 * MmToFeet), 0.0));
            DrawLine(doc, sheet,
                new XYZ(maxX - (1.2 * MmToFeet), overallDimY - (1.2 * MmToFeet), 0.0),
                new XYZ(maxX + (1.2 * MmToFeet), overallDimY + (1.2 * MmToFeet), 0.0));

            int totalLenMm = (n - 1) * 6000;
            DrawText(doc, sheet, new XYZ((minX + maxX) / 2.0, overallDimY + (0.8 * MmToFeet), 0.0),
                totalLenMm.ToString(), fontTypeId, HorizontalTextAlignment.Center);
        }

        // =========================================================================
        // ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ ЧЕРЧЕНИЯ НА ЛИСТЕ
        // =========================================================================

        private static void EnsureSheetSketchPlane(Document doc, ViewSheet sheet)
        {
            if (sheet.SketchPlane == null)
            {
                try
                {
                    Plane plane = Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero);
                    sheet.SketchPlane = SketchPlane.Create(doc, plane);
                }
                catch
                {
                }
            }
        }

        private static void DrawLine(Document doc, ViewSheet sheet, XYZ p0, XYZ p1)
        {
            try
            {
                Line line = Line.CreateBound(p0, p1);
                DetailCurve curve = doc.Create.NewDetailCurve(sheet, line);
                GraphicsStyle? style = ViewGostStyler.GetOrCreateGostLineStyle(doc, ViewGostStyler.GostLineSubcategoryName, 0, 0, 0, 1);
                if (style != null)
                {
                    try { curve.LineStyle = style; } catch { }
                }
                TagElement(curve, SectionTableComment);
            }
            catch
            {
            }
        }

        private static TextNote? DrawText(
            Document doc,
            ViewSheet sheet,
            XYZ origin,
            string text,
            ElementId textTypeId,
            HorizontalTextAlignment align = HorizontalTextAlignment.Left,
            double widthFt = 0.0)
        {
            if (string.IsNullOrEmpty(text) || textTypeId == ElementId.InvalidElementId)
            {
                return null;
            }

            try
            {
                TextNoteOptions options = new TextNoteOptions(textTypeId)
                {
                    HorizontalAlignment = align,
                    Rotation = 0.0
                };

                TextNote note = widthFt > 1e-4
                    ? TextNote.Create(doc, sheet.Id, origin, widthFt, text, options)
                    : TextNote.Create(doc, sheet.Id, origin, text, options);
                TagElement(note, SectionTableComment);
                return note;
            }
            catch
            {
                return null;
            }
        }

        private static void TagElement(Element elem, string tag)
        {
            ViewGostStyler.TagGostElement(elem, tag);
        }

        private static ElementId GetOrCreateGostTextType(Document doc, double heightMm, bool bold, string suffix)
        {
            string typeName = $"АР_Текст_{suffix}";
            TextNoteType? existing = new FilteredElementCollector(doc)
                .OfClass(typeof(TextNoteType))
                .Cast<TextNoteType>()
                .FirstOrDefault(t => t.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                return existing.Id;
            }

            TextNoteType? baseType = new FilteredElementCollector(doc)
                .OfClass(typeof(TextNoteType))
                .Cast<TextNoteType>()
                .FirstOrDefault();

            if (baseType == null)
            {
                return ElementId.InvalidElementId;
            }

            try
            {
                TextNoteType newType = (TextNoteType)baseType.Duplicate(typeName);
                Parameter? sizeParam = newType.get_Parameter(BuiltInParameter.TEXT_SIZE);
                if (sizeParam is { IsReadOnly: false })
                {
                    sizeParam.Set(heightMm * MmToFeet);
                }

                Parameter? fontParam = newType.get_Parameter(BuiltInParameter.TEXT_FONT);
                if (fontParam is { IsReadOnly: false })
                {
                    fontParam.Set(SectionGostSettings.Load().GostFontName);
                }

                Parameter? boldParam = newType.get_Parameter(BuiltInParameter.TEXT_STYLE_BOLD);
                if (boldParam is { IsReadOnly: false })
                {
                    boldParam.Set(bold ? 1 : 0);
                }

                Parameter? bgParam = newType.get_Parameter(BuiltInParameter.TEXT_BACKGROUND);
                if (bgParam is { IsReadOnly: false })
                {
                    bgParam.Set(1); // Transparent
                }

                return newType.Id;
            }
            catch
            {
                return baseType.Id;
            }
        }
    }
}
