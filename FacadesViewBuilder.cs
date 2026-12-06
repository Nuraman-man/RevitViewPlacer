using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    /// <summary>
    /// Описание одного из 4 фасадов (направление, реальные крайние оси, имя вида, положение ElevationMarker).
    /// </summary>
    public sealed class FacadePlanSpec
    {
        public int Index { get; init; }              // 0..3
        public string SideKey { get; init; } = string.Empty; // U_FWD, U_REV, V_FWD, V_REV
        public string ViewName { get; init; } = string.Empty; // «Фасад 1–7»
        public string AxisStartLabel { get; init; } = string.Empty;
        public string AxisEndLabel { get; init; } = string.Empty;
        public XYZ TargetRightDir { get; init; } = XYZ.BasisX; // вправо на чертеже фасада
        public XYZ TargetViewDir { get; init; } = -XYZ.BasisY; // куда смотрит ViewDirection (от здания к наблюдателю)
        public XYZ MarkerPoint { get; init; } = XYZ.Zero;
        public double FacadeWidthFt { get; init; }
        public double FacadeDepthFt { get; init; }
        public List<Grid> PerpendicularGrids { get; init; } = [];
    }

    /// <summary>
    /// Модуль предпроверок модели, определения ориентации (включая повёрнутые на 30° здания),
    /// естественной сортировки осей, создания/обновления 4 фасадов через ElevationMarker,
    /// автоподбора масштаба под лист А3 (1:100 → 1:150 → 1:200), CropBox и графики (Цветной с RAL / Чертёж).
    /// </summary>
    public static class FacadesViewBuilder
    {
        public static double MmToFeet(double mm) =>
            UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);

        public static double FeetToMm(double feet) =>
            UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Millimeters);

        public static double FeetToMeters(double feet) =>
            UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Meters);

        #region 1. Предварительный анализ модели, ТЭП и ориентация здания

        public static FacadeModelAnalysis AnalyzeModel(Document doc, FacadesSettings settings)
        {
            FacadeModelAnalysis analysis = new FacadeModelAnalysis();

            List<Level> levels = new FilteredElementCollector(doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .OrderBy(l => l.Elevation)
                .ToList();
            analysis.LevelsCount = levels.Count;

            List<Grid> grids = new FilteredElementCollector(doc)
                .OfClass(typeof(Grid))
                .Cast<Grid>()
                .Where(g => !g.ViewSpecific)
                .ToList();
            analysis.GridsCount = grids.Count;

            List<Wall> allWalls = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Walls)
                .WhereElementIsNotElementType()
                .OfType<Wall>()
                .Where(w => !SheetLayoutEngine.IsSitePlanElement(doc, w))
                .ToList();

            List<Wall> exteriorWalls = allWalls
                .Where(w => IsLikelyExteriorWall(doc, w))
                .ToList();
            analysis.ExteriorWallsCount = exteriorWalls.Count;

            // Блокирующие проверки до работы
            if (levels.Count == 0)
                analysis.BlockingErrors.Add("В проекте не найдено ни одного уровня (Level). Создайте уровни этажей.");
            if (grids.Count == 0)
                analysis.BlockingErrors.Add("В проекте не найдено ни одной координационной оси (Grid). Постройте сетку осей.");
            if (exteriorWalls.Count == 0)
                analysis.BlockingErrors.Add("В модели не найдено наружных стен (WallFunction.Exterior / наружные стены).");

            if (analysis.BlockingErrors.Count > 0)
            {
                analysis.IsValid = false;
                return analysis;
            }

            // Собираем внешний контур здания: стены, колонны, перекрытия и кровли
            List<XYZ> envelopePts = [];
            double minZ = double.MaxValue;
            double maxZ = double.MinValue;
            double wMinX = double.MaxValue, wMinY = double.MaxValue;
            double wMaxX = double.MinValue, wMaxY = double.MinValue;

            BuiltInCategory[] contourCats =
            [
                BuiltInCategory.OST_Walls,
                BuiltInCategory.OST_StructuralColumns,
                BuiltInCategory.OST_Columns,
                BuiltInCategory.OST_Floors,
                BuiltInCategory.OST_Roofs,
                BuiltInCategory.OST_StairsRailing
            ];

            foreach (BuiltInCategory bic in contourCats)
            {
                foreach (Element el in new FilteredElementCollector(doc)
                    .OfCategory(bic)
                    .WhereElementIsNotElementType())
                {
                    if (SheetLayoutEngine.IsSitePlanElement(doc, el)) continue;
                    BoundingBoxXYZ? bb = el.get_BoundingBox(null);
                    if (bb == null) continue;

                    wMinX = Math.Min(wMinX, bb.Min.X);
                    wMinY = Math.Min(wMinY, bb.Min.Y);
                    wMaxX = Math.Max(wMaxX, bb.Max.X);
                    wMaxY = Math.Max(wMaxY, bb.Max.Y);
                    minZ = Math.Min(minZ, bb.Min.Z);
                    maxZ = Math.Max(maxZ, bb.Max.Z);

                    // Для точного повёрнутого OBB берём крайние точки стен и колонн
                    if (el is Wall wall && wall.Location is LocationCurve { Curve: Curve wc })
                    {
                        envelopePts.Add(wc.GetEndPoint(0));
                        envelopePts.Add(wc.GetEndPoint(1));
                    }
                    else
                    {
                        envelopePts.Add(new XYZ(bb.Min.X, bb.Min.Y, 0));
                        envelopePts.Add(new XYZ(bb.Max.X, bb.Min.Y, 0));
                        envelopePts.Add(new XYZ(bb.Max.X, bb.Max.Y, 0));
                        envelopePts.Add(new XYZ(bb.Min.X, bb.Max.Y, 0));
                    }
                }
            }

            if (envelopePts.Count == 0 || wMaxX <= wMinX || wMaxY <= wMinY)
            {
                analysis.BlockingErrors.Add("Не удалось вычислить габариты здания (модель пуста).");
                analysis.IsValid = false;
                return analysis;
            }

            analysis.WorldBoundingBox = new BoundingBoxXYZ
            {
                Min = new XYZ(wMinX, wMinY, minZ),
                Max = new XYZ(wMaxX, wMaxY, Math.Max(maxZ, minZ + MmToFeet(3000.0)))
            };

            // Определяем основную ориентацию здания (поддержка повёрнутых на 30° и др. зданий!)
            double angleRad = settings.OrientationMode == FacadeOrientationMode.ProjectAxesXY
                ? 0.0
                : DetectPrimaryBuildingAngleRad(grids, exteriorWalls);

            analysis.OrientationAngleRad = angleRad;
            XYZ axisU = new XYZ(Math.Cos(angleRad), Math.Sin(angleRad), 0.0).Normalize();
            XYZ axisV = new XYZ(-Math.Sin(angleRad), Math.Cos(angleRad), 0.0).Normalize();
            analysis.AxisU = axisU;
            analysis.AxisV = axisV;

            // Проецируем контур здания на локальный базис (U, V) -> точный повёрнутый OBB!
            double uMin = double.MaxValue, uMax = double.MinValue;
            double vMin = double.MaxValue, vMax = double.MinValue;
            foreach (XYZ pt in envelopePts)
            {
                double u = (pt.X * axisU.X) + (pt.Y * axisU.Y);
                double v = (pt.X * axisV.X) + (pt.Y * axisV.Y);
                if (u < uMin) uMin = u;
                if (u > uMax) uMax = u;
                if (v < vMin) vMin = v;
                if (v > vMax) vMax = v;
            }

            double uCenter = (uMin + uMax) * 0.5;
            double vCenter = (vMin + vMax) * 0.5;
            analysis.ObbWidthUFt = Math.Max(MmToFeet(1000.0), uMax - uMin);
            analysis.ObbDepthVFt = Math.Max(MmToFeet(1000.0), vMax - vMin);
            analysis.ObbCenterWorld = (axisU * uCenter) + (axisV * vCenter);
            analysis.BuildingMinZFt = minZ;
            analysis.BuildingMaxZFt = maxZ;

            // Отметка земли (если нет явного уровня земли — берём ближайший к 0.000 или минимальную точку / 0.0)
            Level? explicitGround = levels.FirstOrDefault(l =>
                l.Name.Contains("земл", StringComparison.OrdinalIgnoreCase) ||
                l.Name.Contains("ground", StringComparison.OrdinalIgnoreCase) ||
                l.Name.Contains("планир", StringComparison.OrdinalIgnoreCase) ||
                l.Name.Contains("nivel -1", StringComparison.OrdinalIgnoreCase));

            if (explicitGround != null)
            {
                analysis.HasExplicitGroundLevel = true;
                analysis.GroundZFt = explicitGround.Elevation;
            }
            else
            {
                analysis.HasExplicitGroundLevel = false;
                Level? zeroLvl = levels.OrderBy(l => Math.Abs(l.Elevation)).FirstOrDefault();
                // Если минимальная отметка здания близка к 0 или ниже — берём её (но не ниже -1.2 м от 0)
                if (zeroLvl != null && Math.Abs(zeroLvl.Elevation) <= MmToFeet(500.0))
                {
                    analysis.GroundZFt = Math.Min(zeroLvl.Elevation, Math.Max(minZ, zeroLvl.Elevation - MmToFeet(600.0)));
                }
                else
                {
                    analysis.GroundZFt = Math.Abs(minZ) < MmToFeet(5000.0) ? minZ : 0.0;
                }
                analysis.PreWarnings.Add($"Уровень земли явно не задан — принята отметка {FeetToMeters(analysis.GroundZFt):+0.000;-0.000;±0.000} м");
            }

            // Высота здания и число этажей (для подтверждения ТЭП в окне!)
            analysis.BuildingHeightMeters = Math.Max(0.0, FeetToMeters(maxZ - analysis.GroundZFt));
            List<Level> storyLevels = levels
                .Where(l => l.Elevation >= analysis.GroundZFt - MmToFeet(200.0) &&
                            l.Elevation <= maxZ - MmToFeet(1800.0))
                .ToList();
            // Схлопываем близкие уровни (< 1.8 м) в один этаж (например NIVEL 1 + 1 этаж)
            int floorCount = 0;
            double lastFloorZ = double.MinValue;
            foreach (Level l in storyLevels)
            {
                if (floorCount == 0 || (l.Elevation - lastFloorZ) >= MmToFeet(1800.0))
                {
                    floorCount++;
                    lastFloorZ = l.Elevation;
                }
            }
            analysis.FloorCount = Math.Max(1, floorCount);

            // Проёмы, террасы, водостоки, лист визуализации
            analysis.OpeningsCount = new FilteredElementCollector(doc)
                .WherePasses(new LogicalOrFilter(
                    new ElementCategoryFilter(BuiltInCategory.OST_Windows),
                    new ElementCategoryFilter(BuiltInCategory.OST_Doors)))
                .WhereElementIsNotElementType()
                .GetElementCount();

            analysis.HasTerraceInModel = DetectTerracePresence(doc);
            analysis.HasDownspoutsInModel = DetectDownspoutsPresence(doc);
            analysis.DetectedVisualizationSheetNumber = DetectVisualizationSheetNumber(doc);

            if (!analysis.HasDownspoutsInModel)
            {
                analysis.PreWarnings.Add("В модели не найдены водосточные трубы (водоотвод не будет показан)");
            }

            // Строим 4 плана фасадов и их реальные имена по осям!
            List<FacadePlanSpec> specs = BuildFourFacadeSpecs(doc, analysis);
            foreach (FacadePlanSpec s in specs)
            {
                analysis.PlannedFacadeNames.Add(s.ViewName);
            }

            analysis.IsValid = true;
            return analysis;
        }

        public static List<FacadePlanSpec> BuildFourFacadeSpecs(Document doc, FacadeModelAnalysis analysis)
        {
            XYZ u = analysis.AxisU;
            XYZ v = analysis.AxisV;
            XYZ c = analysis.ObbCenterWorld;
            double halfU = analysis.ObbWidthUFt * 0.5;
            double halfV = analysis.ObbDepthVFt * 0.5;
            double markerDistFt = MmToFeet(7500.0);
            double gridBandPadFt = MmToFeet(3000.0);

            // Группируем прямые оси, реально пересекающие/ограничивающие контур здания:
            // - gridsAlongV (линия оси идёт вдоль V -> пересекает фасад вдоль U, например 1, 2, 3... 7)
            // - gridsAlongU (линия оси идёт вдоль U -> пересекает фасад вдоль V, например А, Б, В... Е)
            List<(Grid Grid, double PosU)> gridsAcrossU = [];
            List<(Grid Grid, double PosV)> gridsAcrossV = [];

            foreach (Grid g in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>())
            {
                if (g.ViewSpecific || g.Curve is not Line line) continue;
                XYZ p0 = line.GetEndPoint(0);
                XYZ p1 = line.GetEndPoint(1);
                XYZ dir = new XYZ(p1.X - p0.X, p1.Y - p0.Y, 0.0);
                if (dir.GetLength() < 1e-4) continue;
                dir = dir.Normalize();

                double dotU = Math.Abs(dir.DotProduct(u));
                double dotV = Math.Abs(dir.DotProduct(v));

                XYZ mid = (p0 + p1) * 0.5;
                XYZ relMid = mid - c;
                double midU = relMid.DotProduct(u);
                double midV = relMid.DotProduct(v);

                // Ось перпендикулярна фасаду U (линия идёт вдоль V)
                if (dotV > 0.85)
                {
                    if (Math.Abs(midU) <= halfU + gridBandPadFt)
                    {
                        gridsAcrossU.Add((g, midU));
                    }
                }
                else if (dotU > 0.85)
                {
                    if (Math.Abs(midV) <= halfV + gridBandPadFt)
                    {
                        gridsAcrossV.Add((g, midV));
                    }
                }
            }

            // Если ни одна ось не попала в жёсткий допуск — берём все ортогональные оси
            if (gridsAcrossU.Count < 2 || gridsAcrossV.Count < 2)
            {
                foreach (Grid g in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>())
                {
                    if (g.ViewSpecific || g.Curve is not Line line) continue;
                    XYZ p0 = line.GetEndPoint(0);
                    XYZ p1 = line.GetEndPoint(1);
                    XYZ dir = new XYZ(p1.X - p0.X, p1.Y - p0.Y, 0.0);
                    if (dir.GetLength() < 1e-4) continue;
                    dir = dir.Normalize();
                    XYZ relMid = ((p0 + p1) * 0.5) - c;
                    if (Math.Abs(dir.DotProduct(v)) >= Math.Abs(dir.DotProduct(u)))
                    {
                        if (gridsAcrossU.All(x => x.Grid.Id != g.Id))
                            gridsAcrossU.Add((g, relMid.DotProduct(u)));
                    }
                    else
                    {
                        if (gridsAcrossV.All(x => x.Grid.Id != g.Id))
                            gridsAcrossV.Add((g, relMid.DotProduct(v)));
                    }
                }
            }

            // Сортируем пространственно вдоль +U и +V (а при совпадении — естественным порядком для цифр и кириллицы)
            gridsAcrossU = gridsAcrossU
                .OrderBy(x => x.PosU)
                .ThenBy(x => x.Grid.Name, NaturalGostAxisComparer.Instance)
                .ToList();

            gridsAcrossV = gridsAcrossV
                .OrderBy(x => x.PosV)
                .ThenBy(x => x.Grid.Name, NaturalGostAxisComparer.Instance)
                .ToList();

            (string uStart, string uEnd) = ResolveExtremeAxisPair(gridsAcrossU.Select(x => x.Grid.Name).ToList(), fallbackStart: "1", fallbackEnd: "2");
            (string vStart, string vEnd) = ResolveExtremeAxisPair(gridsAcrossV.Select(x => x.Grid.Name).ToList(), fallbackStart: "А", fallbackEnd: "Б");

            analysis.AxisUStartName = uStart;
            analysis.AxisUEndName = uEnd;
            analysis.AxisVStartName = vStart;
            analysis.AxisVEndName = vEnd;

            // В Revit ViewSection:
            //   RightDirection = вправо на чертеже
            //   UpDirection = +Z
            //   ViewDirection = RightDirection × UpDirection (направлено ОТ здания к наблюдателю!)
            // 1. Фасад 1–7: наблюдатель со стороны -V, смотрит в +V -> Right = +U, ViewDir = -V
            // 2. Фасад 7–1: наблюдатель со стороны +V, смотрит в -V -> Right = -U, ViewDir = +V
            // 3. Фасад А–Е: наблюдатель со стороны +U, смотрит в -U -> Right = +V, ViewDir = +U
            // 4. Фасад Е–А: наблюдатель со стороны -U, смотрит в +U -> Right = -V, ViewDir = -U
            List<Grid> uGridObjs = gridsAcrossU.Select(x => x.Grid).ToList();
            List<Grid> vGridObjs = gridsAcrossV.Select(x => x.Grid).ToList();

            return
            [
                new FacadePlanSpec
                {
                    Index = 0,
                    SideKey = "U_FWD",
                    ViewName = $"Фасад {uStart}–{uEnd}",
                    AxisStartLabel = uStart,
                    AxisEndLabel = uEnd,
                    TargetRightDir = u,
                    TargetViewDir = -v,
                    MarkerPoint = new XYZ(c.X - (v.X * (halfV + markerDistFt)), c.Y - (v.Y * (halfV + markerDistFt)), analysis.GroundZFt),
                    FacadeWidthFt = analysis.ObbWidthUFt,
                    FacadeDepthFt = analysis.ObbDepthVFt,
                    PerpendicularGrids = uGridObjs
                },
                new FacadePlanSpec
                {
                    Index = 1,
                    SideKey = "U_REV",
                    ViewName = $"Фасад {uEnd}–{uStart}",
                    AxisStartLabel = uEnd,
                    AxisEndLabel = uStart,
                    TargetRightDir = -u,
                    TargetViewDir = v,
                    MarkerPoint = new XYZ(c.X + (v.X * (halfV + markerDistFt)), c.Y + (v.Y * (halfV + markerDistFt)), analysis.GroundZFt),
                    FacadeWidthFt = analysis.ObbWidthUFt,
                    FacadeDepthFt = analysis.ObbDepthVFt,
                    PerpendicularGrids = uGridObjs
                },
                new FacadePlanSpec
                {
                    Index = 2,
                    SideKey = "V_FWD",
                    ViewName = $"Фасад {vStart}–{vEnd}",
                    AxisStartLabel = vStart,
                    AxisEndLabel = vEnd,
                    TargetRightDir = v,
                    TargetViewDir = u,
                    MarkerPoint = new XYZ(c.X + (u.X * (halfU + markerDistFt)), c.Y + (u.Y * (halfU + markerDistFt)), analysis.GroundZFt),
                    FacadeWidthFt = analysis.ObbDepthVFt,
                    FacadeDepthFt = analysis.ObbWidthUFt,
                    PerpendicularGrids = vGridObjs
                },
                new FacadePlanSpec
                {
                    Index = 3,
                    SideKey = "V_REV",
                    ViewName = $"Фасад {vEnd}–{vStart}",
                    AxisStartLabel = vEnd,
                    AxisEndLabel = vStart,
                    TargetRightDir = -v,
                    TargetViewDir = -u,
                    MarkerPoint = new XYZ(c.X - (u.X * (halfU + markerDistFt)), c.Y - (u.Y * (halfU + markerDistFt)), analysis.GroundZFt),
                    FacadeWidthFt = analysis.ObbDepthVFt,
                    FacadeDepthFt = analysis.ObbWidthUFt,
                    PerpendicularGrids = vGridObjs
                }
            ];
        }

        private static (string Start, string End) ResolveExtremeAxisPair(List<string> spatialNames, string fallbackStart, string fallbackEnd)
        {
            List<string> clean = spatialNames
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (clean.Count == 0) return (fallbackStart, fallbackEnd);
            if (clean.Count == 1) return (clean[0], clean[0]);

            // Берём крайние имена по естественному порядку (самое маленькое и самое большое среди пересекающихся осей),
            // сохраняя правильное направление слева направо
            List<string> naturalSorted = clean.OrderBy(n => n, NaturalGostAxisComparer.Instance).ToList();
            string minNatural = naturalSorted[0];
            string maxNatural = naturalSorted[^1];

            int idxMin = clean.FindIndex(n => n.Equals(minNatural, StringComparison.OrdinalIgnoreCase));
            int idxMax = clean.FindIndex(n => n.Equals(maxNatural, StringComparison.OrdinalIgnoreCase));

            return idxMin <= idxMax ? (minNatural, maxNatural) : (maxNatural, minNatural);
        }

        /// <summary>
        /// Естественная сортировка имён осей для цифр (1 < 2 < 7 < 10) и кириллицы (А < Б < В < Г < Д < Е < Ж).
        /// </summary>
        public sealed class NaturalGostAxisComparer : IComparer<string>
        {
            public static readonly NaturalGostAxisComparer Instance = new();

            private const string CyrillicOrder = "АБВГДЕЁЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЫЬЭЮЯ";

            public int Compare(string? a, string? b)
            {
                string sa = (a ?? string.Empty).Trim();
                string sb = (b ?? string.Empty).Trim();
                if (sa.Equals(sb, StringComparison.OrdinalIgnoreCase)) return 0;

                bool aNum = TryExtractLeadingInt(sa, out int ia, out string restA);
                bool bNum = TryExtractLeadingInt(sb, out int ib, out string restB);

                if (aNum && bNum)
                {
                    int c = ia.CompareTo(ib);
                    return c != 0 ? c : string.Compare(restA, restB, StringComparison.CurrentCultureIgnoreCase);
                }

                if (aNum != bNum) return aNum ? -1 : 1;

                int ca = GetCyrillicRank(sa);
                int cb = GetCyrillicRank(sb);
                if (ca >= 0 && cb >= 0 && ca != cb) return ca.CompareTo(cb);

                return string.Compare(sa, sb, StringComparison.CurrentCultureIgnoreCase);
            }

            private static bool TryExtractLeadingInt(string s, out int val, out string rest)
            {
                val = 0;
                rest = string.Empty;
                Match m = Regex.Match(s, @"^(\d+)(.*)$");
                if (m.Success && int.TryParse(m.Groups[1].Value, out val))
                {
                    rest = m.Groups[2].Value;
                    return true;
                }
                return false;
            }

            private static int GetCyrillicRank(string s)
            {
                if (string.IsNullOrEmpty(s)) return -1;
                char ch = char.ToUpperInvariant(s[0]);
                return CyrillicOrder.IndexOf(ch);
            }
        }

        private static double DetectPrimaryBuildingAngleRad(List<Grid> grids, List<Wall> exteriorWalls)
        {
            const double halfPi = Math.PI * 0.5;
            static double NormMod90(double rad)
            {
                double a = rad % halfPi;
                if (a < -Math.PI * 0.25) a += halfPi;
                if (a >= Math.PI * 0.25) a -= halfPi;
                return a;
            }

            // 1. Приоритет: доминирующий угол прямых координационных осей (Grid)
            List<(double Angle, double Weight)> weightedAngles = [];
            foreach (Grid g in grids)
            {
                if (g.Curve is not Line line) continue;
                XYZ d = line.GetEndPoint(1) - line.GetEndPoint(0);
                double len = Math.Sqrt((d.X * d.X) + (d.Y * d.Y));
                if (len < 0.1) continue;
                weightedAngles.Add((NormMod90(Math.Atan2(d.Y, d.X)), len));
            }

            // 2. Если осей мало/дуговые — ориентируемся по самым длинным наружным стенам
            if (weightedAngles.Count == 0)
            {
                foreach (Wall w in exteriorWalls)
                {
                    if (w.Location is not LocationCurve { Curve: Line line }) continue;
                    XYZ d = line.GetEndPoint(1) - line.GetEndPoint(0);
                    double len = Math.Sqrt((d.X * d.X) + (d.Y * d.Y));
                    if (len < 0.5) continue;
                    weightedAngles.Add((NormMod90(Math.Atan2(d.Y, d.X)), len));
                }
            }

            if (weightedAngles.Count == 0) return 0.0;

            double bestAngle = 0.0;
            double bestWeight = -1.0;
            double tol = 2.0 * Math.PI / 180.0;

            for (int i = 0; i < weightedAngles.Count; i++)
            {
                double anchor = weightedAngles[i].Angle;
                double wSum = 0.0;
                double deltaSum = 0.0;

                for (int j = 0; j < weightedAngles.Count; j++)
                {
                    double delta = NormMod90(weightedAngles[j].Angle - anchor);
                    if (Math.Abs(delta) <= tol)
                    {
                        wSum += weightedAngles[j].Weight;
                        deltaSum += delta * weightedAngles[j].Weight;
                    }
                }

                if (wSum > bestWeight)
                {
                    bestWeight = wSum;
                    bestAngle = NormMod90(anchor + (deltaSum / Math.Max(1e-6, wSum)));
                }
            }

            return Math.Abs(bestAngle) < (0.5 * Math.PI / 180.0) ? 0.0 : bestAngle;
        }

        public static bool IsLikelyExteriorWall(Document doc, Wall w)
        {
            if (doc.GetElement(w.GetTypeId()) is not WallType wt) return false;
            if (wt.Kind == WallKind.Curtain) return true;
            if (wt.Function == WallFunction.Exterior) return true;
            if (wt.Function == WallFunction.Interior || wt.Function == WallFunction.Foundation) return false;

            string n = wt.Name ?? string.Empty;
            if (n.Contains("перегород", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("внутр", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("interior", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("partition", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("гкл", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return wt.Width >= MmToFeet(180.0) ||
                   n.Contains("наруж", StringComparison.OrdinalIgnoreCase) ||
                   n.Contains("фасад", StringComparison.OrdinalIgnoreCase) ||
                   n.Contains("exterior", StringComparison.OrdinalIgnoreCase);
        }

        private static bool DetectTerracePresence(Document doc)
        {
            foreach (Element el in new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Rooms)
                .WhereElementIsNotElementType())
            {
                string name = el.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? el.Name ?? string.Empty;
                if (name.Contains("террас", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("крыш", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("кровл", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("terrace", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("балкон", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StairsRailing)
                .WhereElementIsNotElementType()
                .GetElementCount() > 0;
        }

        private static bool DetectDownspoutsPresence(Document doc)
        {
            if (new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Gutter).WhereElementIsNotElementType().GetElementCount() > 0)
                return true;

            foreach (Element el in new FilteredElementCollector(doc)
                .WherePasses(new LogicalOrFilter(new List<ElementFilter>
                {
                    new ElementCategoryFilter(BuiltInCategory.OST_PipeCurves),
                    new ElementCategoryFilter(BuiltInCategory.OST_GenericModel),
                    new ElementCategoryFilter(BuiltInCategory.OST_PlumbingFixtures),
                    new ElementCategoryFilter(BuiltInCategory.OST_Roofs)
                }))
                .WhereElementIsNotElementType())
            {
                string n = (el.Name ?? string.Empty) + " " + (doc.GetElement(el.GetTypeId())?.Name ?? string.Empty);
                if (n.Contains("водосто", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("водоотв", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("downspout", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("rainwater", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("желоб", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static string DetectVisualizationSheetNumber(Document doc)
        {
            foreach (ViewSheet s in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>())
            {
                if (s.IsTemplate) continue;
                string name = s.Name ?? string.Empty;
                if (name.Contains("визуал", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("перспектив", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("3d", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("3д", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("render", StringComparison.OrdinalIgnoreCase))
                {
                    return s.SheetNumber ?? string.Empty;
                }
            }
            return string.Empty;
        }

        #endregion

        #region 2. Создание/поиск вида фасада, масштаб А3, CropBox и графика с RAL

        public static (ViewSection View, bool CreatedNew) FindOrCreateFacadeView(
            Document doc,
            FacadePlanSpec spec,
            ViewPlan hostPlan1stFloor,
            ElementId elevationVftId,
            int initialScale)
        {
            List<ViewSection> existingElevs = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSection))
                .Cast<ViewSection>()
                .Where(v => !v.IsTemplate && v.ViewType == ViewType.Elevation)
                .ToList();

            // 1. Поиск по точному имени (гарантия отсутствия дубликатов при повторном запуске!)
            ViewSection? byName = existingElevs.FirstOrDefault(v =>
                v.Name.Equals(spec.ViewName, StringComparison.OrdinalIgnoreCase) ||
                v.Name.Equals(spec.ViewName.Replace('–', '-'), StringComparison.OrdinalIgnoreCase));

            if (byName != null)
            {
                return (byName, false);
            }

            // 2. Поиск по направлению существующего фасада, если старый фасад имел имя «АР_Фасад...» или совпадает по углу
            ViewSection? byDir = existingElevs.FirstOrDefault(v =>
            {
                try
                {
                    double dotR = v.RightDirection.Normalize().DotProduct(spec.TargetRightDir.Normalize());
                    double dotV = v.ViewDirection.Normalize().DotProduct(spec.TargetViewDir.Normalize());
                    return dotR > 0.96 && dotV > 0.96;
                }
                catch { return false; }
            });

            if (byDir != null)
            {
                try { byDir.Name = spec.ViewName; } catch { }
                return (byDir, false);
            }

            // 3. Создаём новый фасад строго через ElevationMarker.CreateElevationMarker + CreateElevation на плане 1-го этажа
            ElevationMarker marker = ElevationMarker.CreateElevationMarker(doc, elevationVftId, spec.MarkerPoint, initialScale);
            ViewSection created = marker.CreateElevation(doc, hostPlan1stFloor.Id, 0);

            // Поворачиваем маркер точно вдоль оси здания (работает и для повёрнутых на 30° зданий!)
            XYZ curRight = created.RightDirection.Normalize();
            XYZ targetRight = spec.TargetRightDir.Normalize();
            double deltaAngle = Math.Atan2(targetRight.Y, targetRight.X) - Math.Atan2(curRight.Y, curRight.X);
            if (Math.Abs(deltaAngle) > 1e-4)
            {
                Line rotAxis = Line.CreateBound(spec.MarkerPoint, spec.MarkerPoint + XYZ.BasisZ);
                ElementTransformUtils.RotateElement(doc, marker.Id, rotAxis, deltaAngle);
                doc.Regenerate();
            }

            AssignUniqueFacadeViewName(doc, created, spec.ViewName);
            return (created, true);
        }

        /// <summary>
        /// Выбирает оптимальный масштаб фасада под рабочую область листа А3 (с учётом рамки, штампа и цепочек размеров):
        /// сначала PreferredScale (по умолч. 1:100), если не помещается -> 1:150 -> 1:200.
        /// </summary>
        public static (int Scale, string Note) ChooseBestFacadeScaleForA3(
            FacadePlanSpec spec,
            FacadeModelAnalysis analysis,
            FacadesSettings settings)
        {
            if (!settings.AutoAdjustScaleForA3)
            {
                return (settings.PreferredScale, $"Задан вручную 1:{settings.PreferredScale}");
            }

            // Рабочая область листа А3 (420x297 мм) за вычетом рамки (20+5 мм по X, 5+5 мм по Y) и штампа (55 мм снизу)
            const double usableWidthMm = 395.0;  // 420 - 20 - 5
            const double usableHeightMm = 232.0; // 297 - 5 - 5 - 55 (зона над штампом)

            double buildingWidthMm = FeetToMm(spec.FacadeWidthFt);
            double buildingHeightMm = Math.Max(3000.0, FeetToMm(analysis.BuildingMaxZFt - analysis.GroundZFt));

            // Резерв на бумаге под столбик отметок слева, выноски справа, оси и размеры снизу
            const double annoReserveWidthMm = 58.0;
            const double annoReserveHeightMm = 48.0;

            int[] scaleLadder = new[] { settings.PreferredScale, 100, 150, 200 }
                .Where(s => s >= settings.PreferredScale)
                .Distinct()
                .OrderBy(s => s)
                .ToArray();

            foreach (int sc in scaleLadder)
            {
                double paperW = (buildingWidthMm / sc) + annoReserveWidthMm;
                double paperH = (buildingHeightMm / sc) + annoReserveHeightMm;
                if (paperW <= usableWidthMm && paperH <= usableHeightMm)
                {
                    string note = sc == settings.PreferredScale
                        ? $"Помещается на А3 в масштабе 1:{sc} ({paperW:0}×{paperH:0} мм)"
                        : $"Уменьшен до 1:{sc} для размещения на А3 с размерами и выносками ({paperW:0}×{paperH:0} мм)";
                    return (sc, note);
                }
            }

            return (200, "Принят масштаб 1:200 (крупный габарит фасада для листа А3)");
        }

        public static void ConfigureFacadeCropAndScale(
            ViewSection facade,
            FacadePlanSpec spec,
            FacadeModelAnalysis analysis,
            int chosenScale,
            FacadesSettings settings,
            out double uMinModel,
            out double uMaxModel,
            out double vMinModel,
            out double vMaxModel)
        {
            facade.Scale = chosenScale;

            // Отключаем лишнюю обрезку глубины (чтобы фасад целиком попадал в кадр)
            try
            {
                Parameter? farAct = facade.get_Parameter(BuiltInParameter.VIEWER_BOUND_ACTIVE_FAR);
                if (farAct is { IsReadOnly: false }) farAct.Set(1);

                Parameter? farOff = facade.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
                if (farOff is { IsReadOnly: false })
                {
                    farOff.Set(Math.Max(MmToFeet(50000.0), spec.FacadeDepthFt + MmToFeet(20000.0)));
                }
            }
            catch { }

            BoundingBoxXYZ cb = facade.CropBox;
            Transform t = cb.Transform;
            XYZ origin = t.Origin;
            XYZ rightDir = facade.RightDirection.Normalize();
            XYZ upDir = facade.UpDirection.Normalize();

            // Проецируем 8 вершин повёрнутого OBB здания в локальные координаты фасада (u, v)
            XYZ c = analysis.ObbCenterWorld;
            XYZ uVec = analysis.AxisU * (analysis.ObbWidthUFt * 0.5);
            XYZ vVec = analysis.AxisV * (analysis.ObbDepthVFt * 0.5);
            XYZ[] baseCorners =
            [
                c - uVec - vVec,
                c + uVec - vVec,
                c + uVec + vVec,
                c - uVec + vVec
            ];

            uMinModel = double.MaxValue;
            uMaxModel = double.MinValue;
            foreach (XYZ bc in baseCorners)
            {
                double du = (bc - origin).DotProduct(rightDir);
                if (du < uMinModel) uMinModel = du;
                if (du > uMaxModel) uMaxModel = du;
            }

            vMinModel = Math.Min(analysis.GroundZFt, analysis.BuildingMinZFt) - origin.Z;
            vMaxModel = analysis.BuildingMaxZFt - origin.Z;

            double scaleFt = MmToFeet(chosenScale);
            double sidePad = Math.Max(MmToFeet(settings.CropSideMarginMm), 42.0 * scaleFt);
            double topPad = Math.Max(MmToFeet(settings.CropVerticalMarginMm), 22.0 * scaleFt);
            double botPad = Math.Max(MmToFeet(settings.CropVerticalMarginMm), 36.0 * scaleFt);

            double minZ = cb.Min.Z;
            double maxZ = cb.Max.Z;
            if (maxZ <= minZ + 0.1)
            {
                minZ = -Math.Max(MmToFeet(50000.0), spec.FacadeDepthFt + MmToFeet(20000.0));
                maxZ = MmToFeet(1000.0);
            }

            facade.CropBox = new BoundingBoxXYZ
            {
                Transform = t,
                Min = new XYZ(uMinModel - sidePad, vMinModel - botPad, minZ),
                Max = new XYZ(uMaxModel + sidePad, vMaxModel + topPad, maxZ)
            };
            facade.CropBoxActive = true;
            facade.CropBoxVisible = false;

            try
            {
                Parameter? annoCrop = facade.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
                if (annoCrop is { IsReadOnly: false }) annoCrop.Set(1);
            }
            catch { }

            // Заголовок вида по ГОСТ: «Фасад 1–7»
            try
            {
                Parameter? titleOnSheet = facade.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION);
                if (titleOnSheet is { IsReadOnly: false })
                {
                    titleOnSheet.Set($"{spec.ViewName} (М 1:{chosenScale})");
                }
            }
            catch { }
        }

        /// <summary>
        /// Настраивает графику фасада:
        /// - Режим «Цветной» (FlatColors + проверка/назначение RAL-цветов материалов) или «Чертёж» (HLR);
        /// - Толщины линий из настроек (0,35 мм контур / 0,18 мм проёмы / 0,13 мм оси и размеры);
        /// - Детализация Средняя + Высокая для окон и витражей (переплёты);
        /// - Скрытие лишних категорий и внутренних стен, просвечивающих через стекло.
        /// </summary>
        public static void ApplyFacadeGraphicsAndRal(
            Document doc,
            ViewSection facade,
            FacadesSettings settings,
            FacadesBatchResult batchResult,
            HashSet<long> alreadyWarnedNoRalIds)
        {
            if (facade.ViewTemplateId != ElementId.InvalidElementId)
            {
                try { facade.ViewTemplateId = ElementId.InvalidElementId; } catch { }
            }

            try
            {
                facade.DisplayStyle = settings.GraphicsMode == FacadeGraphicsMode.Colored
                    ? DisplayStyle.FlatColors
                    : DisplayStyle.HLR;
            }
            catch { }

            try { facade.DetailLevel = ViewDetailLevel.Medium; } catch { }
            try { facade.SetBackground(null); } catch { }
            try { facade.SunAndShadowSettings.Visible = false; } catch { }

            // 1. Обязательно видимые категории фасада (включая ограждения, водостоки, козырьки, проёмы)
            BuiltInCategory[] visibleCats =
            [
                BuiltInCategory.OST_Walls,
                BuiltInCategory.OST_Windows,
                BuiltInCategory.OST_Doors,
                BuiltInCategory.OST_Roofs,
                BuiltInCategory.OST_Floors,
                BuiltInCategory.OST_StructuralColumns,
                BuiltInCategory.OST_Columns,
                BuiltInCategory.OST_StairsRailing,
                BuiltInCategory.OST_Gutter,
                BuiltInCategory.OST_Fascia,
                BuiltInCategory.OST_RoofSoffit,
                BuiltInCategory.OST_CurtainWallPanels,
                BuiltInCategory.OST_CurtainWallMullions,
                BuiltInCategory.OST_GenericModel,
                BuiltInCategory.OST_Grids,
                BuiltInCategory.OST_Levels,
                BuiltInCategory.OST_Dimensions,
                BuiltInCategory.OST_SpotElevations,
                BuiltInCategory.OST_WindowTags,
                BuiltInCategory.OST_DoorTags,
                BuiltInCategory.OST_MaterialTags
            ];

            foreach (BuiltInCategory cat in visibleCats)
            {
                try
                {
                    ElementId id = new ElementId(cat);
                    if (facade.CanCategoryBeHidden(id) && facade.GetCategoryHidden(id))
                        facade.SetCategoryHidden(id, false);
                }
                catch { }
            }

            // 2. Скрываем лишние категории: мебель, помещения, аннотации планов, разрезы, маркеры фасадов, генплан
            BuiltInCategory[] hiddenCats =
            [
                BuiltInCategory.OST_Furniture,
                BuiltInCategory.OST_FurnitureSystems,
                BuiltInCategory.OST_Rooms,
                BuiltInCategory.OST_RoomTags,
                BuiltInCategory.OST_RoomSeparationLines,
                BuiltInCategory.OST_Sections,
                BuiltInCategory.OST_Elev,
                BuiltInCategory.OST_ElevationMarks,
                BuiltInCategory.OST_Callouts,
                BuiltInCategory.OST_Cameras,
                BuiltInCategory.OST_CLines,
                BuiltInCategory.OST_Site,
                BuiltInCategory.OST_Planting,
                BuiltInCategory.OST_Toposolid,
                BuiltInCategory.OST_Topography,
                BuiltInCategory.OST_Parking,
                BuiltInCategory.OST_PlumbingFixtures,
                BuiltInCategory.OST_Casework
            ];

            foreach (BuiltInCategory cat in hiddenCats)
            {
                try
                {
                    ElementId id = new ElementId(cat);
                    if (facade.CanCategoryBeHidden(id))
                        facade.SetCategoryHidden(id, true);
                }
                catch { }
            }

            // 3. Толщины линий по ГОСТ из настроек: контур 0,35 мм / проёмы 0,18 мм / оси и размеры 0,13 мм
            int penContour = FacadesSettings.MmLineWeightToRevitPen(settings.ContourLineWeightMm);
            int penOpenings = FacadesSettings.MmLineWeightToRevitPen(settings.OpeningsLineWeightMm);
            int penAnno = FacadesSettings.MmLineWeightToRevitPen(settings.AnnotationsLineWeightMm);
            Color black = new Color(0, 0, 0);

            OverrideGraphicSettings contourOgs = new OverrideGraphicSettings();
            contourOgs.SetProjectionLineWeight(penContour);
            contourOgs.SetProjectionLineColor(black);
            foreach (BuiltInCategory cat in new[]
            {
                BuiltInCategory.OST_Walls,
                BuiltInCategory.OST_Roofs,
                BuiltInCategory.OST_Floors,
                BuiltInCategory.OST_StructuralColumns,
                BuiltInCategory.OST_Columns,
                BuiltInCategory.OST_StructuralFoundation
            })
            {
                TrySetCategoryOverride(facade, cat, contourOgs);
            }

            // Проёмы и витражи: линия 0,18 мм + разрешаем Высокую детализацию (переплёты!)
            OverrideGraphicSettings openingFineOgs = new OverrideGraphicSettings();
            openingFineOgs.SetProjectionLineWeight(penOpenings);
            openingFineOgs.SetProjectionLineColor(black);
            try { openingFineOgs.SetDetailLevel(ViewDetailLevel.Fine); } catch { }

            foreach (BuiltInCategory cat in new[]
            {
                BuiltInCategory.OST_Windows,
                BuiltInCategory.OST_CurtainWallPanels,
                BuiltInCategory.OST_CurtainWallMullions
            })
            {
                TrySetCategoryOverride(facade, cat, openingFineOgs);
            }

            OverrideGraphicSettings detailOgs = new OverrideGraphicSettings();
            detailOgs.SetProjectionLineWeight(penOpenings);
            detailOgs.SetProjectionLineColor(black);
            foreach (BuiltInCategory cat in new[]
            {
                BuiltInCategory.OST_Doors,
                BuiltInCategory.OST_StairsRailing,
                BuiltInCategory.OST_Gutter,
                BuiltInCategory.OST_Fascia,
                BuiltInCategory.OST_GenericModel
            })
            {
                TrySetCategoryOverride(facade, cat, detailOgs);
            }

            OverrideGraphicSettings annoOgs = new OverrideGraphicSettings();
            annoOgs.SetProjectionLineWeight(penAnno);
            foreach (BuiltInCategory cat in new[]
            {
                BuiltInCategory.OST_Grids,
                BuiltInCategory.OST_Dimensions,
                BuiltInCategory.OST_Levels
            })
            {
                TrySetCategoryOverride(facade, cat, annoOgs);
            }

            // 4. Скрываем внутренние стены/перегородки, которые могут просвечивать сквозь витражи и окна
            if (settings.HideInteriorWallsThroughGlass)
            {
                List<ElementId> interiorIds = [];
                foreach (Wall w in new FilteredElementCollector(doc, facade.Id)
                    .OfCategory(BuiltInCategory.OST_Walls)
                    .WhereElementIsNotElementType()
                    .OfType<Wall>())
                {
                    if (!IsLikelyExteriorWall(doc, w) && w.CanBeHidden(facade))
                    {
                        interiorIds.Add(w.Id);
                    }
                }
                if (interiorIds.Count > 0)
                {
                    try { facade.HideElements(interiorIds); } catch { }
                }
            }

            // 5. Для цветного режима проверяем RAL-цвета материалов фасада; если RAL не задан — назначаем цвет из настроек и пишем предупреждение
            if (settings.GraphicsMode == FacadeGraphicsMode.Colored)
            {
                EnsureFacadeRalColors(doc, facade, settings, batchResult, alreadyWarnedNoRalIds);
            }
        }

        private static void EnsureFacadeRalColors(
            Document doc,
            ViewSection facade,
            FacadesSettings settings,
            FacadesBatchResult batchResult,
            HashSet<long> alreadyWarnedNoRalIds)
        {
            FillPatternElement? solidPat = new FilteredElementCollector(doc)
                .OfClass(typeof(FillPatternElement))
                .Cast<FillPatternElement>()
                .FirstOrDefault(fp =>
                {
                    try { return fp.GetFillPattern().IsSolidFill; }
                    catch { return false; }
                });

            ElementFilter facadeElemFilter = new LogicalOrFilter(new List<ElementFilter>
            {
                new ElementCategoryFilter(BuiltInCategory.OST_Walls),
                new ElementCategoryFilter(BuiltInCategory.OST_Windows),
                new ElementCategoryFilter(BuiltInCategory.OST_Doors),
                new ElementCategoryFilter(BuiltInCategory.OST_Roofs)
            });

            foreach (Element el in new FilteredElementCollector(doc, facade.Id)
                .WhereElementIsNotElementType()
                .WherePasses(facadeElemFilter))
            {
                FacadeFinishPosition? matchedPos = MatchFinishPositionForElement(doc, el, settings.FinishPositions);
                if (matchedPos == null) continue;

                Color targetRalColor = FacadesSettings.ResolveRalColor(
                    matchedPos.RalCode, matchedPos.FallbackR, matchedPos.FallbackG, matchedPos.FallbackB);

                // Проверяем материалы элемента на наличие цвета RAL / осмысленного цвета (не дефолтный серый 128,128,128)
                ICollection<ElementId> matIds = el.GetMaterialIds(false);
                bool hasExplicitRalColor = false;

                foreach (ElementId mId in matIds)
                {
                    if (doc.GetElement(mId) is not Material mat) continue;
                    string mName = (mat.Name ?? string.Empty);
                    string mComm = mat.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString()
                                   ?? mat.get_Parameter(BuiltInParameter.ALL_MODEL_DESCRIPTION)?.AsString()
                                   ?? string.Empty;

                    if (mName.Contains("стекл", StringComparison.OrdinalIgnoreCase) ||
                        mName.Contains("glass", StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool hasRalTag = mName.Contains("RAL", StringComparison.OrdinalIgnoreCase) ||
                                     mComm.Contains("RAL", StringComparison.OrdinalIgnoreCase);
                    bool isDefaultGray = mat.Color.Red == 128 && mat.Color.Green == 128 && mat.Color.Blue == 128;

                    if (hasRalTag && !isDefaultGray)
                    {
                        hasExplicitRalColor = true;
                    }
                    else
                    {
                        // Задаём цвет RAL из настроек на материал (цвет не пропадает!) и пишем предупреждение один раз на материал
                        try
                        {
                            mat.Color = targetRalColor;
                            Parameter? descP = mat.get_Parameter(BuiltInParameter.ALL_MODEL_DESCRIPTION);
                            if (descP is { IsReadOnly: false } && string.IsNullOrWhiteSpace(descP.AsString()))
                            {
                                descP.Set($"{matchedPos.MaterialLabel}, {matchedPos.RalCode}");
                            }
                        }
                        catch { }

                        if (alreadyWarnedNoRalIds.Add(mat.Id.Value))
                        {
                            batchResult.Warnings.Add(new FacadeIssue
                            {
                                Category = "Не задан RAL у материала",
                                Description = $"Материал «{mat.Name}» (ID {mat.Id.Value}): код RAL не был задан — применён цвет {matchedPos.RalCode} (поз. {matchedPos.PositionNumber}) из настроек.",
                                ElementIds = [el.Id]
                            });
                            batchResult.ProblemElementIds.Add(el.Id);
                        }
                        hasExplicitRalColor = true;
                    }
                }

                // Если у элемента нет материалов (например, Generic <By Category>) — красим через переопределение графики вида!
                if (!hasExplicitRalColor && solidPat != null && el is Wall)
                {
                    try
                    {
                        OverrideGraphicSettings ogs = new OverrideGraphicSettings();
                        ogs.SetSurfaceForegroundPatternId(solidPat.Id);
                        ogs.SetSurfaceForegroundPatternColor(targetRalColor);
                        ogs.SetSurfaceForegroundPatternVisible(true);
                        facade.SetElementOverrides(el.Id, ogs);

                        if (alreadyWarnedNoRalIds.Add(el.Id.Value))
                        {
                            batchResult.Warnings.Add(new FacadeIssue
                            {
                                Category = "Не задан RAL у элемента",
                                Description = $"Элемент ID {el.Id.Value} ({el.Name}): материал без RAL — применён цвет {matchedPos.RalCode} через переопределение графики вида.",
                                ElementIds = [el.Id]
                            });
                            batchResult.ProblemElementIds.Add(el.Id);
                        }
                    }
                    catch { }
                }
            }
        }

        public static FacadeFinishPosition? MatchFinishPositionForElement(
            Document doc,
            Element el,
            List<FacadeFinishPosition> positions)
        {
            if (positions.Count == 0) return null;

            long catVal = el.Category?.Id.Value ?? -1;
            string typeName = doc.GetElement(el.GetTypeId())?.Name ?? string.Empty;
            string matNames = string.Join(" ", el.GetMaterialIds(false)
                .Select(id => doc.GetElement(id)?.Name ?? string.Empty));
            string combined = $"{el.Name} {typeName} {matNames}";

            // Сначала проверяем совпадение по ключевым словам
            foreach (FacadeFinishPosition pos in positions)
            {
                if (string.IsNullOrWhiteSpace(pos.MatchKeywords)) continue;
                string[] kws = pos.MatchKeywords.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries);
                foreach (string kw in kws)
                {
                    string k = kw.Trim();
                    if (k.Length >= 3 && combined.Contains(k, StringComparison.OrdinalIgnoreCase))
                    {
                        // Для цоколя (поз. 2) проверяем, что это действительно цоколь/нижняя стена, а не обычная стена
                        if (pos.PositionNumber == 2 && catVal == (long)BuiltInCategory.OST_Walls &&
                            !combined.Contains("цокол", StringComparison.OrdinalIgnoreCase) &&
                            !combined.Contains("plinth", StringComparison.OrdinalIgnoreCase) &&
                            !combined.Contains("фундамент", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        return pos;
                    }
                }
            }

            // По категории элемента
            if (catVal == (long)BuiltInCategory.OST_Windows || catVal == (long)BuiltInCategory.OST_CurtainWallMullions)
                return positions.FirstOrDefault(p => p.PositionNumber == 3);
            if (catVal == (long)BuiltInCategory.OST_Doors)
                return positions.FirstOrDefault(p => p.PositionNumber == 4);
            if (catVal == (long)BuiltInCategory.OST_Roofs)
                return positions.FirstOrDefault(p => p.PositionNumber == 5);
            if (catVal == (long)BuiltInCategory.OST_Walls)
                return positions.FirstOrDefault(p => p.PositionNumber == 1);

            return null;
        }

        private static void TrySetCategoryOverride(View view, BuiltInCategory cat, OverrideGraphicSettings ogs)
        {
            try
            {
                ElementId id = new ElementId(cat);
                if (view.IsCategoryOverridable(id))
                    view.SetCategoryOverrides(id, ogs);
            }
            catch { }
        }

        private static void AssignUniqueFacadeViewName(Document doc, View view, string desiredName)
        {
            HashSet<string> used = new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .Where(v => v.Id != view.Id)
                .Select(v => v.Name ?? string.Empty)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            string target = desiredName;
            int idx = 2;
            while (used.Contains(target)) target = $"{desiredName} ({idx++})";
            try { view.Name = target; } catch { }
        }

        #endregion
    }
}
