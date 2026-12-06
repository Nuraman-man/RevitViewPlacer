using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    /// <summary>
    /// Автоматическое приведение координационных осей и размерных цепочек к стандарту ГОСТ Р 21.101-2020 (СПДС) / ГОСТ 21.501:
    /// 1. Универсальное распознавание геометрии осей (без порчи криволинейных и поворотных систем!):
    ///    - Радиально-кольцевые (полярные) системы: дуговые (Arc) оси группируются по центрам дуг C_k,
    ///      лучевые (радиальные) прямые оси привязываются к своему центру и упорядочиваются по углу;
    ///    - Ортогональные системы: строго вертикальные (|dx| <= sin 3°) и строго горизонтальные (|dy| <= sin 3°);
    ///    - Повёрнутые параллельные семейства: прямые оси под произвольным углом (крылья под 30°/45°).
    /// 2. Маркировка осей по ГОСТ Р 21.101-2020 п. 5.3:
    ///    - Ортогональные: вертикальные — цифры 1, 2, 3... слева направо; горизонтальные — буквы А, Б, В... снизу вверх
    ///      (без Ё, З, Й, О, Х, Ц, Ч, Щ, Ъ, Ы, Ь).
    ///    - Радиально-кольцевые: лучевые — цифры 1, 2, 3... последовательно по дуге; кольцевые (дуговые) — буквы А, Б, В...
    ///      от внутреннего радиуса к наружному.
    ///    - Растягивание 3D-границ всех осей (включая дуговые) на всю высоту здания.
    /// 3. Оформление осей на планах (2D ViewSpecific) и простановка НАТИВНЫХ размеров Revit по ГОСТ:
    ///    - Ортогональные: кружки строго снизу и слева на одной линии, авто-отвод выносок (Leader) при сближении кружков < 9.5 мм,
    ///      2 ряда нативных линейных размеров (межосевые шаги + общий габарит) с засечкой 45° и шрифтом ISOCPEUR 2.5 мм.
    ///    - Радиально-кольцевые: подрезка лучей строго по кольцевой оболочке [R_in - 4мм .. R_out + 28мм] (НИКОГДА не простреливают
    ///      через центр дуги!), кружки лучей на единой внешней дуге, дуговые оси с аккуратными вылетами; нативные угловые размеры
    ///      (AngularDimension) между лучами + общий угол + нативные радиальные линейные размеры между кольцевыми осями!
    ///    - Повёрнутые параллельные: выравнивание и нативные размеры строго в локальной системе координат секции.
    /// </summary>
    public static class GostGridManager
    {
        private const double MmToFeet = 1.0 / 304.8;
        private const string GostAxisDimTag = "GOST_AXIS_DIM";
        private const string GostLinearDimTypeName = "ГОСТ_Оси_Линейный";
        private const string GostAngularDimTypeName = "ГОСТ_Оси_Угловой";

        // Порог слияния дублирующихся параллельных осей (< 280 мм)
        private const double DuplicateGridThresholdFt = 280.0 * MmToFeet;

        // Строгий угловой допуск для признания оси ортогональной (3°)
        private static readonly double OrthoSinTolerance = Math.Sin(3.0 * Math.PI / 180.0);

        // ГОСТ Р 21.101 / ГОСТ 21.101: прописные буквы русского алфавита без Ё, З, Й, О, Х, Ц, Ч, Щ, Ъ, Ы, Ь
        private static readonly string[] GostCyrillicLetters =
        [
            "А", "Б", "В", "Г", "Д", "Е", "Ж", "И", "К", "Л", "М", "Н", "П", "Р", "С", "Т", "У", "Ф", "Ш", "Э", "Ю", "Я"
        ];

        private sealed record GridCandidate(
            Grid Grid,
            Line Line,
            bool IsVertical,
            double Coord,
            bool IsUsed,
            double AlignmentErrorFt);

        private sealed class PolarRayItem
        {
            public Grid Grid { get; init; } = null!;
            public Line Line { get; init; } = null!;
            public XYZ OutwardDir { get; init; } = XYZ.BasisX;
            public double AngleRad { get; init; }
            public double UnwrappedAngle { get; set; }
            public double MinR { get; init; }
            public double MaxR { get; init; }
        }

        private sealed class PolarArcItem
        {
            public Grid Grid { get; init; } = null!;
            public Arc Arc { get; init; } = null!;
            public double Radius { get; init; }
        }

        private sealed class PolarGridSystem
        {
            public XYZ Center { get; set; } = XYZ.Zero;
            public List<PolarArcItem> Arcs { get; } = [];
            public List<PolarRayItem> Rays { get; } = [];
            public double MinRadius { get; set; }
            public double MaxRadius { get; set; }
        }

        private sealed class RotatedParallelFamily
        {
            public XYZ AxisDir { get; init; } = XYZ.BasisX;
            public XYZ PerpDir { get; init; } = XYZ.BasisY;
            public List<(Grid Grid, Line Line, double PerpCoord)> Items { get; } = [];
        }

        private sealed class AnalyzedGridSystems
        {
            public List<PolarGridSystem> PolarSystems { get; } = [];
            public List<(Grid Grid, Line Line, double Coord)> OrthoVert { get; } = [];
            public List<(Grid Grid, Line Line, double Coord)> OrthoHoriz { get; } = [];
            public List<RotatedParallelFamily> RotatedFamilies { get; } = [];
            public List<Grid> AllGrids { get; } = [];
        }

        #region Анализ геометрии системы осей (ортогональные / полярные / поворотные)

        private static AnalyzedGridSystems AnalyzeGridSystems(Document doc)
        {
            AnalyzedGridSystems result = new AnalyzedGridSystems();
            List<Grid> allGrids = new FilteredElementCollector(doc)
                .OfClass(typeof(Grid))
                .Cast<Grid>()
                .Where(g => !g.ViewSpecific && g.Curve != null)
                .ToList();

            result.AllGrids.AddRange(allGrids);
            if (allGrids.Count == 0) return result;

            List<Grid> arcGrids = allGrids.Where(g => g.Curve is Arc).ToList();
            List<Grid> lineGrids = allGrids.Where(g => g.Curve is Line).ToList();

            // 1. Группируем дуговые (Arc) оси по общим центрам C_k (допуск 1.5 м)
            double centerMergeTolFt = 1500.0 * MmToFeet;
            foreach (Grid ag in arcGrids)
            {
                Arc arc = (Arc)ag.Curve;
                XYZ c2d = new XYZ(arc.Center.X, arc.Center.Y, 0.0);

                PolarGridSystem? match = result.PolarSystems
                    .FirstOrDefault(ps => ps.Center.DistanceTo(c2d) <= centerMergeTolFt);

                if (match == null)
                {
                    match = new PolarGridSystem { Center = c2d };
                    result.PolarSystems.Add(match);
                }

                match.Arcs.Add(new PolarArcItem { Grid = ag, Arc = arc, Radius = arc.Radius });
            }

            // Уточняем усредненный центр для каждой дуговой группы
            foreach (PolarGridSystem ps in result.PolarSystems)
            {
                if (ps.Arcs.Count > 0)
                {
                    double sx = ps.Arcs.Average(a => a.Arc.Center.X);
                    double sy = ps.Arcs.Average(a => a.Arc.Center.Y);
                    ps.Center = new XYZ(sx, sy, 0.0);
                    ps.Arcs.Sort((a, b) => a.Radius.CompareTo(b.Radius));
                    ps.MinRadius = ps.Arcs.First().Radius;
                    ps.MaxRadius = ps.Arcs.Last().Radius;
                }
            }

            // 2. Если дуговых осей нет (или есть отдельный чисто-лучевой веер без дуг),
            //    ищем точки сходимости 3+ неортогональных прямых осей
            List<Grid> angledLines = lineGrids.Where(g =>
            {
                Line l = (Line)g.Curve;
                XYZ d = FlattenDir(l.GetEndPoint(1) - l.GetEndPoint(0));
                return Math.Abs(d.X) > OrthoSinTolerance && Math.Abs(d.Y) > OrthoSinTolerance;
            }).ToList();

            if (angledLines.Count >= 3)
            {
                double rayTolFt = 900.0 * MmToFeet;
                for (int i = 0; i < angledLines.Count; i++)
                {
                    Line l1 = (Line)angledLines[i].Curve;
                    for (int j = i + 1; j < angledLines.Count; j++)
                    {
                        Line l2 = (Line)angledLines[j].Curve;
                        if (!TryIntersectLines2D(l1, l2, out XYZ inter)) continue;

                        if (result.PolarSystems.Any(ps => ps.Center.DistanceTo(inter) <= centerMergeTolFt))
                            continue;

                        // Считаем, сколько непараллельных неортогональных лучей проходит через inter
                        List<Grid> converging = [];
                        foreach (Grid cand in angledLines)
                        {
                            if (DistancePointToInfiniteLine2D(inter, (Line)cand.Curve) <= rayTolFt)
                            {
                                converging.Add(cand);
                            }
                        }

                        if (converging.Count >= 3 && CountDistinctDirections(converging) >= 3)
                        {
                            PolarGridSystem ps = new PolarGridSystem { Center = inter };
                            result.PolarSystems.Add(ps);
                        }
                    }
                }
            }

            // 3. Распределяем прямые оси: сначала проверяем принадлежность к радиальным веерам PolarSystems!
            HashSet<ElementId> assignedLineIds = [];
            if (result.PolarSystems.Count > 0)
            {
                double rayPassTolFt = 950.0 * MmToFeet;
                foreach (Grid lg in lineGrids)
                {
                    Line line = (Line)lg.Curve;
                    XYZ p0 = Flatten(line.GetEndPoint(0));
                    XYZ p1 = Flatten(line.GetEndPoint(1));
                    XYZ mid = (p0 + p1) * 0.5;

                    PolarGridSystem? bestPs = null;
                    double bestScore = double.MaxValue;

                    foreach (PolarGridSystem ps in result.PolarSystems)
                    {
                        double perpDist = DistancePointToInfiniteLine2D(ps.Center, line);
                        if (perpDist > rayPassTolFt) continue;

                        // Проверяем, что отрезок оси относится именно к сектору этого центра (а не к соседнему центру)
                        double r0 = p0.DistanceTo(ps.Center);
                        double r1 = p1.DistanceTo(ps.Center);
                        double rMin = Math.Min(r0, r1);
                        double rMid = mid.DistanceTo(ps.Center);

                        double score = perpDist;
                        if (ps.Arcs.Count > 0)
                        {
                            // Если ось целиком далеко за пределами 1.8*MaxRadius этого центра — не её центр
                            if (rMin > ps.MaxRadius * 1.8) continue;

                            // Близость середины луча к кольцевой зоне дуг данного центра
                            double rTarget = (ps.MinRadius + ps.MaxRadius) * 0.5;
                            double rPenalty = Math.Abs(rMid - rTarget) * 0.12;

                            // Если внутренний конец луча практически совпадает с центром дуг — сильный приоритет этому центру
                            if (rMin <= 3.0)
                                rPenalty -= 6.0;
                            else if (rMin > ps.MinRadius + 6.0)
                                rPenalty += (rMin - ps.MinRadius) * 0.25;

                            // Проверяем, попадает ли направление середины луча в угловой сектор дуг данного центра
                            XYZ refPt = rMid > 1.0 ? mid : (r1 >= r0 ? p1 : p0);
                            XYZ outDir = (refPt - ps.Center).Normalize();
                            if (!RayMatchesArcSector(ps, outDir))
                            {
                                rPenalty += 50.0; // сильный штраф, если луч смотрит в противоположную от дуг сторону
                            }

                            score += rPenalty;
                        }
                        else
                        {
                            score += rMid * 0.05;
                        }

                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestPs = ps;
                        }
                    }

                    if (bestPs != null && bestScore < 40.0)
                    {
                        double r0 = p0.DistanceTo(bestPs.Center);
                        double r1 = p1.DistanceTo(bestPs.Center);
                        XYZ dLine = FlattenDir(p1 - p0);
                        XYZ outDir;
                        if (bestPs.Arcs.Count > 0)
                        {
                            bool posMatches = RayMatchesArcSector(bestPs, dLine);
                            bool negMatches = RayMatchesArcSector(bestPs, -dLine);
                            if (posMatches && !negMatches)
                                outDir = dLine;
                            else if (negMatches && !posMatches)
                                outDir = -dLine;
                            else
                            {
                                XYZ farPt = r1 >= r0 ? p1 : p0;
                                outDir = (farPt - bestPs.Center).Normalize();
                            }
                        }
                        else
                        {
                            XYZ farPt = r1 >= r0 ? p1 : p0;
                            outDir = (farPt - bestPs.Center).Normalize();
                        }
                        double ang = Math.Atan2(outDir.Y, outDir.X);

                        bestPs.Rays.Add(new PolarRayItem
                        {
                            Grid = lg,
                            Line = line,
                            OutwardDir = outDir,
                            AngleRad = ang,
                            MinR = Math.Min(r0, r1),
                            MaxR = Math.Max(r0, r1)
                        });
                        assignedLineIds.Add(lg.Id);
                    }
                }

                // Удаляем ложные полярные центры без дуг и с < 3 лучами
                result.PolarSystems.RemoveAll(ps => ps.Arcs.Count == 0 && ps.Rays.Count < 3);
                assignedLineIds = result.PolarSystems.SelectMany(ps => ps.Rays).Select(r => r.Grid.Id).ToHashSet();

                // Упорядочиваем полярные центры слева направо (X), а лучи внутри каждого центра — плавно вдоль дуги
                result.PolarSystems.Sort((a, b) =>
                {
                    int cmpX = a.Center.X.CompareTo(b.Center.X);
                    return Math.Abs(a.Center.X - b.Center.X) > 3.0 ? cmpX : b.Center.Y.CompareTo(a.Center.Y);
                });

                foreach (PolarGridSystem ps in result.PolarSystems)
                {
                    SortPolarRaysContinuously(ps);
                    if (ps.Arcs.Count == 0 && ps.Rays.Count > 0)
                    {
                        ps.MinRadius = ps.Rays.Min(r => r.MinR);
                        ps.MaxRadius = ps.Rays.Max(r => r.MaxR);
                    }
                }
            }

            // 4. Оставшиеся прямые оси делим на строго ортогональные и повёрнутые параллельные семейства
            List<Grid> remainingLines = lineGrids.Where(g => !assignedLineIds.Contains(g.Id)).ToList();
            List<Grid> nonOrthoRemaining = [];

            foreach (Grid g in remainingLines)
            {
                Line line = (Line)g.Curve;
                XYZ p0 = Flatten(line.GetEndPoint(0));
                XYZ p1 = Flatten(line.GetEndPoint(1));
                XYZ dir = FlattenDir(p1 - p0);

                if (Math.Abs(dir.X) <= OrthoSinTolerance)
                {
                    result.OrthoVert.Add((g, line, (p0.X + p1.X) * 0.5));
                }
                else if (Math.Abs(dir.Y) <= OrthoSinTolerance)
                {
                    result.OrthoHoriz.Add((g, line, (p0.Y + p1.Y) * 0.5));
                }
                else
                {
                    nonOrthoRemaining.Add(g);
                }
            }

            result.OrthoVert.Sort((a, b) => a.Coord.CompareTo(b.Coord));
            result.OrthoHoriz.Sort((a, b) => a.Coord.CompareTo(b.Coord));

            // Группируем оставшиеся наклонные прямые оси в параллельные семейства (допуск 2.5°)
            double parallelCosTol = Math.Cos(2.5 * Math.PI / 180.0);
            foreach (Grid g in nonOrthoRemaining)
            {
                Line line = (Line)g.Curve;
                XYZ p0 = Flatten(line.GetEndPoint(0));
                XYZ p1 = Flatten(line.GetEndPoint(1));
                XYZ dir = FlattenDir(p1 - p0);
                // Нормализуем полуплоскость направления (чтобы v и -v попали в одну группу)
                if (dir.X < -1e-6 || (Math.Abs(dir.X) <= 1e-6 && dir.Y < 0))
                {
                    dir = -dir;
                }

                RotatedParallelFamily? fam = result.RotatedFamilies
                    .FirstOrDefault(f => Math.Abs(f.AxisDir.DotProduct(dir)) >= parallelCosTol);

                if (fam == null)
                {
                    XYZ perp = new XYZ(-dir.Y, dir.X, 0.0).Normalize();
                    fam = new RotatedParallelFamily { AxisDir = dir, PerpDir = perp };
                    result.RotatedFamilies.Add(fam);
                }

                XYZ mid = (p0 + p1) * 0.5;
                fam.Items.Add((g, line, mid.DotProduct(fam.PerpDir)));
            }

            foreach (RotatedParallelFamily fam in result.RotatedFamilies)
            {
                fam.Items.Sort((a, b) => a.PerpCoord.CompareTo(b.PerpCoord));
            }

            return result;
        }

        private static bool RayMatchesArcSector(PolarGridSystem ps, XYZ rayDir)
        {
            if (ps.Arcs.Count == 0) return true;
            double rayAng = Math.Atan2(rayDir.Y, rayDir.X);
            double padRad = 22.0 * Math.PI / 180.0;

            foreach (PolarArcItem item in ps.Arcs)
            {
                Arc a = item.Arc;
                XYZ c = new XYZ(a.Center.X, a.Center.Y, 0.0);
                XYZ p0 = Flatten(a.GetEndPoint(0));
                XYZ p1 = Flatten(a.GetEndPoint(1));
                XYZ pm = Flatten(a.Evaluate(0.5, true));

                double a0 = Math.Atan2(p0.Y - c.Y, p0.X - c.X);
                double a1 = Math.Atan2(p1.Y - c.Y, p1.X - c.X);
                double am = Math.Atan2(pm.Y - c.Y, pm.X - c.X);

                if (IsAngleInsideArc(rayAng, a0, a1, am, padRad))
                    return true;
            }
            return false;
        }

        private static bool IsAngleInsideArc(double testAng, double a0, double a1, double am, double padRad)
        {
            // Определяем направление дуги a0 -> am -> a1 в [0, 2pi)
            double d0m = PositiveAngleDelta(a0, am);
            double d01 = PositiveAngleDelta(a0, a1);
            bool ccw = d0m <= d01;

            double span = ccw ? d01 : PositiveAngleDelta(a1, a0);
            double start = ccw ? a0 : a1;
            double rel = PositiveAngleDelta(start, testAng);

            if (rel <= span + padRad) return true;
            if (rel >= (2.0 * Math.PI) - padRad) return true;
            return false;
        }

        private static double PositiveAngleDelta(double fromRad, double toRad)
        {
            double d = (toRad - fromRad) % (2.0 * Math.PI);
            if (d < 0) d += 2.0 * Math.PI;
            return d;
        }

        private static void SortPolarRaysContinuously(PolarGridSystem ps)
        {
            if (ps.Rays.Count <= 1)
            {
                if (ps.Rays.Count == 1) ps.Rays[0].UnwrappedAngle = ps.Rays[0].AngleRad;
                return;
            }

            // Сортируем по углу в [-pi, pi] и находим наибольший угловой разрыв (пустую сторону круга)
            var byAng = ps.Rays.OrderBy(r => r.AngleRad).ToList();
            int maxGapIdx = 0;
            double maxGap = -1.0;

            for (int i = 0; i < byAng.Count; i++)
            {
                double aCur = byAng[i].AngleRad;
                double aNext = i < byAng.Count - 1 ? byAng[i + 1].AngleRad : byAng[0].AngleRad + (2.0 * Math.PI);
                double gap = aNext - aCur;
                if (gap > maxGap)
                {
                    maxGap = gap;
                    maxGapIdx = i;
                }
            }

            // Начинаем сразу ПОСЛЕ наибольшего разрыва — получаем непрерывную последовательность по часовой или против
            int startIdx = (maxGapIdx + 1) % byAng.Count;
            List<PolarRayItem> ordered = [];
            double baseAng = byAng[startIdx].AngleRad;

            for (int k = 0; k < byAng.Count; k++)
            {
                PolarRayItem item = byAng[(startIdx + k) % byAng.Count];
                double a = item.AngleRad;
                while (a < baseAng - 1e-6) a += 2.0 * Math.PI;
                item.UnwrappedAngle = a;
                ordered.Add(item);
            }

            // Выбираем естественный ГОСТ-порядок чтения: слева направо по внешнему контуру дуги
            // (если первый луч правее последнего, разворачиваем, чтобы шло слева направо!)
            XYZ firstOuter = ps.Center + ordered.First().OutwardDir * 10.0;
            XYZ lastOuter = ps.Center + ordered.Last().OutwardDir * 10.0;
            if (firstOuter.X > lastOuter.X + 1.0)
            {
                ordered.Reverse();
            }

            ps.Rays.Clear();
            ps.Rays.AddRange(ordered);
        }

        private static XYZ Flatten(XYZ p) => new XYZ(p.X, p.Y, 0.0);

        private static XYZ FlattenDir(XYZ v)
        {
            XYZ f = new XYZ(v.X, v.Y, 0.0);
            return f.GetLength() > 1e-9 ? f.Normalize() : XYZ.BasisX;
        }

        private static double DistancePointToInfiniteLine2D(XYZ pt, Line line)
        {
            XYZ p0 = Flatten(line.GetEndPoint(0));
            XYZ dir = FlattenDir(line.GetEndPoint(1) - line.GetEndPoint(0));
            XYZ diff = Flatten(pt) - p0;
            return Math.Abs((diff.X * dir.Y) - (diff.Y * dir.X));
        }

        private static bool TryIntersectLines2D(Line l1, Line l2, out XYZ inter)
        {
            inter = XYZ.Zero;
            XYZ p1 = Flatten(l1.GetEndPoint(0));
            XYZ d1 = FlattenDir(l1.GetEndPoint(1) - l1.GetEndPoint(0));
            XYZ p2 = Flatten(l2.GetEndPoint(0));
            XYZ d2 = FlattenDir(l2.GetEndPoint(1) - l2.GetEndPoint(0));

            double cross = (d1.X * d2.Y) - (d1.Y * d2.X);
            if (Math.Abs(cross) < 0.08) return false; // почти параллельны (< ~4.5°)

            XYZ dp = p2 - p1;
            double t = ((dp.X * d2.Y) - (dp.Y * d2.X)) / cross;
            inter = p1 + (t * d1);
            return true;
        }

        private static int CountDistinctDirections(List<Grid> lines)
        {
            List<XYZ> dirs = [];
            foreach (Grid g in lines)
            {
                Line l = (Line)g.Curve;
                XYZ d = FlattenDir(l.GetEndPoint(1) - l.GetEndPoint(0));
                if (!dirs.Any(ex => Math.Abs(ex.DotProduct(d)) > 0.996))
                {
                    dirs.Add(d);
                }
            }
            return dirs.Count;
        }

        #endregion

        #region Маркировка координационных осей по ГОСТ Р 21.101-2020

        /// <summary>
        /// Упорядочивает и подписывает существующие оси проекта по ГОСТ Р 21.101-2020 (поддерживает ортогональные,
        /// радиально-кольцевые/дуговые и повёрнутые сетки осей), а также растягивает их 3D-высоту на все этажи здания.
        /// </summary>
        public static (int renamedNumbers, int renamedLetters) RenumberExistingGridsByGost(
            Document doc,
            BoundingBoxXYZ? buildingWorldBox = null)
        {
            AnalyzedGridSystems systems = AnalyzeGridSystems(doc);
            if (systems.AllGrids.Count == 0)
            {
                return (0, 0);
            }

            BoundingBoxXYZ? bBox = buildingWorldBox ?? SheetLayoutEngine.ComputeBuildingWorldBoundingBox(doc);

            // Собираем конструкции для фильтрации действительно неиспользуемых ортогональных осей
            List<Wall> allWalls = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Walls).WhereElementIsNotElementType().OfType<Wall>()
                .Where(w => !SheetLayoutEngine.IsSitePlanElement(doc, w)).ToList();
            List<Element> allColumns = new FilteredElementCollector(doc)
                .WhereElementIsNotElementType()
                .WherePasses(new LogicalOrFilter(
                    new ElementCategoryFilter(BuiltInCategory.OST_Columns),
                    new ElementCategoryFilter(BuiltInCategory.OST_StructuralColumns)))
                .Where(c => !SheetLayoutEngine.IsSitePlanElement(doc, c)).ToList();
            List<Element> allBeams = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFraming).WhereElementIsNotElementType()
                .Where(b => !SheetLayoutEngine.IsSitePlanElement(doc, b)).ToList();
            List<Element> allSlabs = new FilteredElementCollector(doc)
                .WhereElementIsNotElementType()
                .WherePasses(new LogicalOrFilter(
                    new ElementCategoryFilter(BuiltInCategory.OST_Floors),
                    new ElementCategoryFilter(BuiltInCategory.OST_Roofs)))
                .Where(s => !SheetLayoutEngine.IsSitePlanElement(doc, s)).ToList();

            // Формируем упорядоченные списки числовых и буквенных осей по ГОСТ Р 21.101-2020
            List<Grid> numberGrids = [];
            List<Grid> letterGrids = [];
            HashSet<ElementId> activeIds = [];

            // 1. Радиально-кольцевые системы (ГОСТ Р 21.101-2020 п. 5.3.4):
            //    Лучевые оси -> цифры (1, 2, 3...), Кольцевые (дуговые) оси -> буквы (А, Б, В...)
            foreach (PolarGridSystem ps in systems.PolarSystems)
            {
                foreach (PolarRayItem ray in ps.Rays)
                {
                    if (activeIds.Add(ray.Grid.Id))
                        numberGrids.Add(ray.Grid);
                }
                foreach (PolarArcItem arc in ps.Arcs)
                {
                    if (activeIds.Add(arc.Grid.Id))
                        letterGrids.Add(arc.Grid);
                }
            }

            // 2. Ортогональные оси (ГОСТ Р 21.101-2020 п. 5.3.2):
            //    Вертикальные -> цифры (1, 2, 3...) слева направо; Горизонтальные -> буквы (А, Б, В...) снизу вверх
            if (systems.OrthoVert.Count > 0 || systems.OrthoHoriz.Count > 0)
            {
                List<GridCandidate> vCands = [];
                foreach (var (g, line, coord) in systems.OrthoVert)
                {
                    bool used = EvaluateGridUsage(line, true, coord, bBox, allWalls, allColumns, allBeams, allSlabs, out double errFt);
                    vCands.Add(new GridCandidate(g, line, true, coord, used, errFt));
                }

                List<GridCandidate> hCands = [];
                foreach (var (g, line, coord) in systems.OrthoHoriz)
                {
                    bool used = EvaluateGridUsage(line, false, coord, bBox, allWalls, allColumns, allBeams, allSlabs, out double errFt);
                    hCands.Add(new GridCandidate(g, line, false, coord, used, errFt));
                }

                List<GridCandidate> usedVert = FilterAndDeduplicateGrids(vCands, bBox?.Min.X, bBox?.Max.X, DuplicateGridThresholdFt);
                List<GridCandidate> usedHoriz = FilterAndDeduplicateGrids(hCands, bBox?.Min.Y, bBox?.Max.Y, DuplicateGridThresholdFt);

                foreach (GridCandidate vc in usedVert)
                {
                    if (activeIds.Add(vc.Grid.Id)) numberGrids.Add(vc.Grid);
                }
                foreach (GridCandidate hc in usedHoriz)
                {
                    if (activeIds.Add(hc.Grid.Id)) letterGrids.Add(hc.Grid);
                }
            }

            // 3. Повёрнутые параллельные семейства (например, поворотное крыло здания под 30°/45°):
            //    Никогда не удаляем и не ломаем — аккуратно нумеруем по перпендикулярной координате
            foreach (RotatedParallelFamily fam in systems.RotatedFamilies)
            {
                bool treatAsNumeric = Math.Abs(fam.AxisDir.Y) >= Math.Abs(fam.AxisDir.X);
                foreach (var item in fam.Items)
                {
                    if (!activeIds.Add(item.Grid.Id)) continue;
                    if (treatAsNumeric) numberGrids.Add(item.Grid);
                    else letterGrids.Add(item.Grid);
                }
            }

            List<Grid> unusedGrids = systems.AllGrids.Where(g => !activeIds.Contains(g.Id)).ToList();

            bool ownTransaction = !doc.IsModifiable;
            Transaction? tx = null;

            try
            {
                if (ownTransaction)
                {
                    tx = new Transaction(doc, "Маркировка координационных осей по ГОСТ");
                    SheetLayoutEngine.ConfigureSilentTransaction(tx);
                    tx.Start();
                }

                // Растягиваем 3D вертикальные границы ВСЕХ осей (включая дуговые!) на всю высоту здания
                if (bBox != null)
                {
                    double minZ = bBox.Min.Z - (6000.0 * MmToFeet);
                    double maxZ = bBox.Max.Z + (6000.0 * MmToFeet);
                    foreach (Grid g in systems.AllGrids)
                    {
                        try { g.SetVerticalExtents(minZ, maxZ); } catch { }
                    }
                }

                // Проверяем, нужна ли перенумерация (ускоряет повторные вызовы и исключает лишние переименования)
                bool alreadyNamed = true;
                for (int i = 0; i < numberGrids.Count && alreadyNamed; i++)
                {
                    if (!string.Equals(numberGrids[i].Name, (i + 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                        alreadyNamed = false;
                }
                for (int i = 0; i < letterGrids.Count && alreadyNamed; i++)
                {
                    if (!string.Equals(letterGrids[i].Name, GetGostLetter(i), StringComparison.Ordinal))
                        alreadyNamed = false;
                }
                for (int i = 0; i < unusedGrids.Count && alreadyNamed; i++)
                {
                    if (!string.Equals(unusedGrids[i].Name, $"Доп.{i + 1}", StringComparison.Ordinal))
                        alreadyNamed = false;
                }

                int renamedNumCount = numberGrids.Count;
                int renamedLetCount = letterGrids.Count;

                if (!alreadyNamed)
                {
                    // 1. Временные уникальные имена (исключаем коллизии имен в Revit)
                    int tmpIdx = 1;
                    foreach (Grid g in systems.AllGrids)
                    {
                        try { g.Name = $"__TMP_G_{tmpIdx++}_{g.Id.Value}__"; } catch { }
                    }

                    renamedNumCount = 0;
                    renamedLetCount = 0;

                    // 2. Цифровые оси: 1, 2, 3...
                    for (int i = 0; i < numberGrids.Count; i++)
                    {
                        string targetName = (i + 1).ToString(CultureInfo.InvariantCulture);
                        try
                        {
                            numberGrids[i].Name = targetName;
                            renamedNumCount++;
                        }
                        catch
                        {
                            try { numberGrids[i].Name = $"{targetName}/{i + 1}"; } catch { }
                        }
                    }

                    // 3. Буквенные оси: А, Б, В, Г... (по ГОСТ без Ё, З, Й, О, Х, Ц, Ч, Щ, Ъ, Ы, Ь)
                    for (int i = 0; i < letterGrids.Count; i++)
                    {
                        string targetName = GetGostLetter(i);
                        try
                        {
                            letterGrids[i].Name = targetName;
                            renamedLetCount++;
                        }
                        catch
                        {
                            try { letterGrids[i].Name = $"{targetName}/{i + 1}"; } catch { }
                        }
                    }

                    // 4. Неиспользуемые оси -> Доп.1, Доп.2...
                    for (int i = 0; i < unusedGrids.Count; i++)
                    {
                        try { unusedGrids[i].Name = $"Доп.{i + 1}"; } catch { }
                    }
                }

                if (ownTransaction && tx != null)
                {
                    tx.Commit();
                }

                return (renamedNumCount, renamedLetCount);
            }
            catch
            {
                if (ownTransaction && tx != null && tx.HasStarted() && !tx.HasEnded())
                {
                    try { tx.RollBack(); } catch { }
                }
                return (0, 0);
            }
            finally
            {
                tx?.Dispose();
            }
        }

        public static string GetGostLetter(int index)
        {
            if (index < 0) index = 0;
            if (index < GostCyrillicLetters.Length)
            {
                return GostCyrillicLetters[index];
            }
            int primary = index / GostCyrillicLetters.Length;
            int rem = index % GostCyrillicLetters.Length;
            return $"{GostCyrillicLetters[rem]}/{primary}";
        }

        public static bool IsExtraUnusedGridName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            return name.StartsWith("Доп.", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("__TMP_", StringComparison.OrdinalIgnoreCase);
        }

        #endregion

        #region Оформление осей и нативных ГОСТ-размеров на видах (планы / разрезы / фасады)

        /// <summary>
        /// Комплексная ГОСТ-обработка осей и размеров на виде:
        /// - на ГП-1 скрывает оси по ГОСТ 21.508;
        /// - на планах этажей оформляет ортогональные, радиально-кольцевые и поворотные оси + строит нативные размеры Revit по ГОСТ;
        /// - на разрезах и фасадах скрывает лишние/неиспользуемые оси.
        /// </summary>
        public static void HideUnusedGridsInView(Document doc, View view, BoundingBoxXYZ buildingWorldBox)
        {
            if (view == null || view.IsTemplate || !view.CanBePrinted) return;

            try
            {
                string viewName = view.Name ?? string.Empty;
                if (viewName.StartsWith("ГП_", StringComparison.OrdinalIgnoreCase) ||
                    viewName.Contains("Генеральный план", StringComparison.OrdinalIgnoreCase) ||
                    viewName.Contains("Ситуацион", StringComparison.OrdinalIgnoreCase))
                {
                    ElementId gridCatId = new ElementId(BuiltInCategory.OST_Grids);
                    if (view.CanCategoryBeHidden(gridCatId))
                    {
                        view.SetCategoryHidden(gridCatId, true);
                    }
                    return;
                }

                AnalyzedGridSystems systems = AnalyzeGridSystems(doc);
                if (systems.AllGrids.Count == 0) return;

                int scale = Math.Max(1, view.Scale);
                double scaleFt = scale * MmToFeet;

                if (view is ViewPlan planView &&
                    view.ViewType is ViewType.FloorPlan or ViewType.CeilingPlan or ViewType.EngineeringPlan or ViewType.AreaPlan)
                {
                    ElementId gridCatId = new ElementId(BuiltInCategory.OST_Grids);
                    if (view.CanCategoryBeHidden(gridCatId) && view.GetCategoryHidden(gridCatId))
                    {
                        try { view.SetCategoryHidden(gridCatId, false); } catch { }
                    }

                    ConfigureFloorPlanGridsAndDimensions(doc, planView, systems, buildingWorldBox, scaleFt);
                }
                else if (view is ViewSection vs && view.ViewType is ViewType.Section or ViewType.Elevation)
                {
                    List<Grid> lineGrids = systems.AllGrids.Where(g => g.Curve is Line).ToList();
                    HideUnusedGridsInSectionOrElevation(doc, vs, lineGrids, buildingWorldBox);
                }
            }
            catch
            {
                // Защита от исключений специфических видов
            }
        }

        private static void ConfigureFloorPlanGridsAndDimensions(
            Document doc,
            ViewPlan planView,
            AnalyzedGridSystems systems,
            BoundingBoxXYZ buildingWorldBox,
            double scaleFt)
        {
            // 1. Собираем конструкции именно этого этажа (временно снимая CropBox, чтобы ничего не потерять)
            bool wasCropActive = false;
            try
            {
                wasCropActive = planView.CropBoxActive;
                if (wasCropActive) planView.CropBoxActive = false;
            }
            catch { }

            (List<Wall> viewWalls, List<Element> viewColumns, List<Element> viewBeams, List<Element> viewSlabs) =
                CollectFloorBuildingElements(doc, planView);

            try
            {
                if (wasCropActive) planView.CropBoxActive = true;
            }
            catch { }

            BoundingBoxXYZ levelBBox = ComputeViewBuildingBoundingBox(
                planView, viewWalls, viewColumns, viewBeams, viewSlabs, buildingWorldBox);

            // Очищаем все старые плагинные размеры (и старые 2D-линии, и прошлые нативные ГОСТ-размеры)
            CleanPreviousPlanAxisDimensions(doc, planView);

            DimensionType? gostLinDimType = GetOrCreateGostLinearDimType(doc);
            DimensionType? gostAngDimType = GetOrCreateGostAngularDimType(doc);

            HashSet<ElementId> activeGridIds = [];
            double cropMinX = levelBBox.Min.X;
            double cropMaxX = levelBBox.Max.X;
            double cropMinY = levelBBox.Min.Y;
            double cropMaxY = levelBBox.Max.Y;

            void ExpandCrop(XYZ pt)
            {
                cropMinX = Math.Min(cropMinX, pt.X);
                cropMaxX = Math.Max(cropMaxX, pt.X);
                cropMinY = Math.Min(cropMinY, pt.Y);
                cropMaxY = Math.Max(cropMaxY, pt.Y);
            }

            // Собираем опорные 2D-точки конструкций этажа (стены, колонны) для точной проверки полярных крыльев
            List<XYZ> floorPts = CollectFloorAnchorPoints(viewWalls, viewColumns, viewBeams);

            // 2. ОБРАБОТКА РАДИАЛЬНО-КОЛЬЦЕВЫХ СИСТЕМ (ГОСТ Р 21.101-2020 п. 5.3.4 / Рис. 6–8)
            foreach (PolarGridSystem ps in systems.PolarSystems)
            {
                FormatPolarSystemInPlan(
                    doc, planView, ps, systems.PolarSystems, floorPts, scaleFt,
                    gostLinDimType, gostAngDimType,
                    activeGridIds, ExpandCrop);
            }

            // 3. ОБРАБОТКА ОРТОГОНАЛЬНОЙ СИСТЕМЫ (ГОСТ Р 21.101-2020 п. 5.3.2)
            if (systems.OrthoVert.Count > 0 || systems.OrthoHoriz.Count > 0)
            {
                FormatOrthogonalSystemInPlan(
                    doc, planView, systems, levelBBox,
                    viewWalls, viewColumns, viewBeams, viewSlabs,
                    scaleFt, gostLinDimType, activeGridIds, ExpandCrop);
            }

            // 4. ОБРАБОТКА ПОВЁРНУТЫХ ПАРАЛЛЕЛЬНЫХ СЕМЕЙСТВ
            foreach (RotatedParallelFamily fam in systems.RotatedFamilies)
            {
                FormatRotatedParallelFamilyInPlan(
                    doc, planView, fam, floorPts, scaleFt,
                    gostLinDimType, activeGridIds, ExpandCrop);
            }

            // 5. Показываем активные оси этого этажа и скрываем неиспользуемые на данном этаже
            List<ElementId> toHide = [];
            List<ElementId> toUnhide = [];

            foreach (Grid g in systems.AllGrids)
            {
                if (activeGridIds.Contains(g.Id))
                {
                    if (g.IsHidden(planView)) toUnhide.Add(g.Id);
                }
                else
                {
                    if (!g.IsHidden(planView) && g.CanBeHidden(planView)) toHide.Add(g.Id);
                }
            }

            if (toUnhide.Count > 0) { try { planView.UnhideElements(toUnhide); } catch { } }
            if (toHide.Count > 0) { try { planView.HideElements(toHide); } catch { } }

            // 6. Расширяем (никогда не сжимаем) CropBox, чтобы все кружки осей и угловые/линейные размеры были видны
            ApplyPlanGostCropBox(planView, cropMinX, cropMaxX, cropMinY, cropMaxY, scaleFt);
        }

        #endregion

        #region Оформление радиально-кольцевых систем (ГОСТ Р 21.101-2020)

        private static void FormatPolarSystemInPlan(
            Document doc,
            ViewPlan planView,
            PolarGridSystem ps,
            List<PolarGridSystem> allPolarSystems,
            List<XYZ> floorPts,
            double scaleFt,
            DimensionType? gostLinDimType,
            DimensionType? gostAngDimType,
            HashSet<ElementId> activeGridIds,
            Action<XYZ> expandCrop)
        {
            XYZ c = ps.Center;
            double z = planView.GenLevel?.Elevation ?? 0.0;
            XYZ cPlan = new XYZ(c.X, c.Y, z);

            // 1. Определяем активные лучевые оси на ЭТОМ этаже (проверяем близость конструкций этажа к лучу!)
            double rayHitTolFt = 1800.0 * MmToFeet;
            double arcHitTolFt = 1800.0 * MmToFeet;

            List<PolarRayItem> activeRays = [];
            foreach (PolarRayItem ray in ps.Rays)
            {
                if (IsExtraUnusedGridName(ray.Grid.Name)) continue;

                // Если точек этажа нет (пустой вид), оставляем все лучи; иначе проверяем, есть ли конструкции вдоль этого луча
                bool hasElements = floorPts.Count == 0 || floorPts.Any(p =>
                {
                    XYZ diff = p - c;
                    double r = diff.GetLength();
                    if (r < Math.Max(0.5, ps.MinRadius - 6.0) || r > ps.MaxRadius + 8.0) return false;
                    double along = diff.DotProduct(ray.OutwardDir);
                    if (along <= 0) return false;
                    double perp = Math.Abs((diff.X * ray.OutwardDir.Y) - (diff.Y * ray.OutwardDir.X));
                    return perp <= rayHitTolFt;
                });

                if (hasElements)
                {
                    activeRays.Add(ray);
                }
            }

            // Определяем активные дуговые оси на этом этаже
            List<PolarArcItem> activeArcs = [];
            if (activeRays.Count > 0 || ps.Rays.Count == 0)
            {
                foreach (PolarArcItem arcItem in ps.Arcs)
                {
                    if (IsExtraUnusedGridName(arcItem.Grid.Name)) continue;

                    bool hasElements = floorPts.Count == 0 || floorPts.Any(p =>
                    {
                        double r = p.DistanceTo(c);
                        if (Math.Abs(r - arcItem.Radius) > arcHitTolFt) return false;
                        // Проверяем, что точка находится в угловом секторе именно этой дуги
                        XYZ dir = (p - c).Normalize();
                        return activeRays.Count == 0 || activeRays.Any(ray => ray.OutwardDir.DotProduct(dir) > 0.85);
                    });

                    if (hasElements)
                    {
                        activeArcs.Add(arcItem);
                    }
                }
            }

            // Если крыло вообще отсутствует на данном этаже (например, 4–5 этажи S-хостела без СЗ-крыла),
            // то ничего не добавляем в activeGridIds — оси этого крыла аккуратно скроются только на этом этаже!
            if (activeRays.Count == 0 && activeArcs.Count == 0)
            {
                return;
            }

            // Если лучи есть, но дуги отсеялись из-за больших допусков — оставляем дуги внутри диапазона крыла
            if (activeArcs.Count == 0 && ps.Arcs.Count > 0 && activeRays.Count >= 2)
            {
                activeArcs.AddRange(ps.Arcs.Where(a => !IsExtraUnusedGridName(a.Grid.Name)));
            }

            foreach (PolarRayItem r in activeRays) activeGridIds.Add(r.Grid.Id);
            foreach (PolarArcItem a in activeArcs) activeGridIds.Add(a.Grid.Id);

            // 2. Вычисляем реальный радиальный габарит [rInner, rOuter] крыла на данном этаже
            double rInner = activeArcs.Count > 0 ? activeArcs.Min(a => a.Radius) : ps.MinRadius;
            double rOuter = activeArcs.Count > 0 ? activeArcs.Max(a => a.Radius) : ps.MaxRadius;

            // Уточняем по конструкциям, лежащим в секторе активных лучей
            if (floorPts.Count > 0 && activeRays.Count > 0)
            {
                double maxAllowedR = rOuter + (12.0 / 0.3048); // не захватываем соседнее крыло!
                double minAllowedR = Math.Max(1.0, rInner - (6.0 / 0.3048));
                foreach (XYZ p in floorPts)
                {
                    XYZ diff = p - c;
                    double r = diff.GetLength();
                    if (r < minAllowedR || r > maxAllowedR) continue;
                    XYZ dir = diff / Math.Max(1e-6, r);
                    if (activeRays.Any(ray => ray.OutwardDir.DotProduct(dir) > 0.96))
                    {
                        rInner = Math.Min(rInner, r);
                        rOuter = Math.Max(rOuter, r);
                    }
                }
            }

            // ГОСТ-отступы по радиусу (в масштабе вида):
            // - Внутренний выступ луча внутрь от rInner: 4.5 мм (строго НЕ доходит до центра!)
            // - 1-я дуга угловых размеров (шаги между соседними лучами): rOuter + 11 мм
            // - 2-я дуга угловых размеров (общий угол сектора): rOuter + 19 мм
            // - Положение кружков лучевых осей: rOuter + 28 мм (все кружки на одной аккуратной внешней дуге!)
            double rRayStart = Math.Max(2.0 * MmToFeet * 1000.0, rInner - (4.5 * scaleFt));
            if (rInner < 2.5 / 0.3048) rRayStart = Math.Max(0.5, rInner * 0.5);
            double rDimStep = rOuter + (11.0 * scaleFt);
            double rDimTotal = rOuter + (19.0 * scaleFt);
            double rRayEnd = rOuter + (28.0 * scaleFt);

            // 3. Подрезаем каждую лучевую ось в 2D строго в пределах [rRayStart .. rRayEnd] и ставим кружок СНАРУЖИ
            foreach (PolarRayItem ray in activeRays)
            {
                ConfigureRadialGridInPlan(ray.Grid, planView, cPlan, ray.OutwardDir, rRayStart, rRayEnd);
                expandCrop(cPlan + (ray.OutwardDir * (rRayEnd + (8.0 * scaleFt))));
                expandCrop(cPlan + (ray.OutwardDir * rRayStart));
            }

            // Определяем, с какой стороны веера (у первого или последнего луча) больше свободного пространства
            // (на S-образных зданиях с двумя центрами автоматически выводит кружки дуг и радиальные размеры наружу!)
            bool bubbleAtFirst = ChooseOpenArcSideIsFirst(ps, allPolarSystems, activeRays, rInner, rOuter, floorPts);

            // Угловые отступы для 2 рядов радиальных размеров и кружков дуг (строго по радиусу от центра!)
            double rMidForAng = Math.Max(3.0, (rInner + rOuter) * 0.5);
            double radialStepAng = Math.Min(0.18, (10.0 * scaleFt) / rMidForAng);
            double radialTotalAng = Math.Min(0.32, (19.0 * scaleFt) / rMidForAng);

            // 4. Настраиваем дуговые (кольцевые) оси: аккуратные вылеты за крайние лучи, кружок на открытой стороне
            if (activeArcs.Count > 0)
            {
                ConfigureArcGridsInPlan(planView, cPlan, activeArcs, activeRays, bubbleAtFirst, radialTotalAng, scaleFt, expandCrop);
            }

            // 5. Нативные угловые размеры ГОСТ между соседними лучами + общий угол (ГОСТ Р 21.101-2020 Рис. 6–8)
            if (activeRays.Count >= 2 && gostAngDimType != null)
            {
                DrawPolarAngularDimensions(doc, planView, cPlan, activeRays, rDimStep, rDimTotal, gostAngDimType);
            }

            // 6. Нативные линейные радиальные размеры между кольцевыми (дуговыми) осями строго по радиусу на открытой стороне
            if (activeArcs.Count >= 2 && gostLinDimType != null)
            {
                DrawPolarRadialArcDimensions(
                    doc, planView, cPlan, activeArcs, activeRays,
                    bubbleAtFirst, radialStepAng, radialTotalAng,
                    scaleFt, gostLinDimType, expandCrop);
            }
        }

        private static bool ChooseOpenArcSideIsFirst(
            PolarGridSystem ps,
            List<PolarGridSystem> allPolarSystems,
            List<PolarRayItem> activeRays,
            double rInner,
            double rOuter,
            List<XYZ> floorPts)
        {
            if (activeRays.Count < 2) return true;

            double rProbe = (rInner + rOuter) * 0.5;
            XYZ pFirst = ps.Center + (activeRays.First().OutwardDir * rProbe);
            XYZ pLast = ps.Center + (activeRays.Last().OutwardDir * rProbe);

            // 1. Если есть соседний полярный центр (например, S-образное здание), выбираем край ДАЛЬШЕ от него
            if (allPolarSystems.Count > 1)
            {
                double distFirst = allPolarSystems
                    .Where(o => !ReferenceEquals(o, ps))
                    .Min(o => pFirst.DistanceTo(o.Center));
                double distLast = allPolarSystems
                    .Where(o => !ReferenceEquals(o, ps))
                    .Min(o => pLast.DistanceTo(o.Center));

                if (Math.Abs(distFirst - distLast) > 5.0)
                {
                    return distFirst >= distLast;
                }
            }

            // 2. Иначе проверяем, с какой стороны меньше точек конструкций снаружи крайнего луча
            if (floorPts.Count > 0)
            {
                double probeRad = Math.Max(6.0, (rOuter - rInner) * 0.6);
                int nearFirst = floorPts.Count(pt => pt.DistanceTo(pFirst) < probeRad);
                int nearLast = floorPts.Count(pt => pt.DistanceTo(pLast) < probeRad);
                if (nearFirst != nearLast)
                {
                    return nearFirst <= nearLast;
                }
            }

            return true;
        }

        private static void ConfigureRadialGridInPlan(
            Grid grid,
            ViewPlan planView,
            XYZ centerPlan,
            XYZ outwardDir,
            double rStart,
            double rEnd)
        {
            try
            {
                try { grid.SetDatumExtentType(DatumEnds.End0, planView, DatumExtentType.ViewSpecific); } catch { }
                try { grid.SetDatumExtentType(DatumEnds.End1, planView, DatumExtentType.ViewSpecific); } catch { }

                // Определяем, какой конец 3D-кривой (End0 или End1) смотрит строго вдоль outwardDir (внешний конец!)
                Line? modelLine = grid.Curve as Line;
                if (modelLine == null) return;

                // Проекция центра на реальную 3D-линию оси (сохраняет 100% коллинеарность, иначе Revit отклонит SetCurveInView!)
                XYZ lineP0 = new XYZ(modelLine.GetEndPoint(0).X, modelLine.GetEndPoint(0).Y, centerPlan.Z);
                XYZ lineP1 = new XYZ(modelLine.GetEndPoint(1).X, modelLine.GetEndPoint(1).Y, centerPlan.Z);
                XYZ rawDir = (lineP1 - lineP0).Normalize();
                bool end1IsOuter = rawDir.DotProduct(outwardDir) >= 0.0;
                XYZ exactDir = end1IsOuter ? rawDir : -rawDir;

                // Проецируем centerPlan на точную прямую оси
                XYZ projOrigin = lineP0 + ((centerPlan - lineP0).DotProduct(exactDir) * exactDir);

                XYZ pInner = projOrigin + (exactDir * rStart);
                XYZ pOuter = projOrigin + (exactDir * rEnd);

                XYZ newP0 = end1IsOuter ? pInner : pOuter;
                XYZ newP1 = end1IsOuter ? pOuter : pInner;

                if (newP0.DistanceTo(newP1) > 0.5)
                {
                    Line newLine = Line.CreateBound(newP0, newP1);
                    if (grid.IsCurveValidInView(DatumExtentType.ViewSpecific, planView, newLine))
                    {
                        grid.SetCurveInView(DatumExtentType.ViewSpecific, planView, newLine);
                    }
                }

                DatumEnds outerEnd = end1IsOuter ? DatumEnds.End1 : DatumEnds.End0;
                DatumEnds innerEnd = end1IsOuter ? DatumEnds.End0 : DatumEnds.End1;

                try { grid.ShowBubbleInView(outerEnd, planView); } catch { }
                try { grid.HideBubbleInView(innerEnd, planView); } catch { }
            }
            catch { }
        }

        private static void ConfigureArcGridsInPlan(
            ViewPlan planView,
            XYZ centerPlan,
            List<PolarArcItem> activeArcs,
            List<PolarRayItem> activeRays,
            bool bubbleAtFirst,
            double radialTotalAng,
            double scaleFt,
            Action<XYZ> expandCrop)
        {
            foreach (PolarArcItem item in activeArcs)
            {
                Grid g = item.Grid;
                Arc modelArc = item.Arc;
                try
                {
                    try { g.SetDatumExtentType(DatumEnds.End0, planView, DatumExtentType.ViewSpecific); } catch { }
                    try { g.SetDatumExtentType(DatumEnds.End1, planView, DatumExtentType.ViewSpecific); } catch { }

                    // Если есть активные лучи, аккуратно подрезаем/выносим дугу на открытой стороне за радиальные размеры + кружок,
                    // а на противоположной стороне оставляем аккуратный выступ +5 мм
                    if (activeRays.Count >= 2 && modelArc.Radius > 1.0)
                    {
                        XYZ firstDir = activeRays.First().OutwardDir;
                        XYZ lastDir = activeRays.Last().OutwardDir;
                        XYZ midDir = activeRays[activeRays.Count / 2].OutwardDir;

                        double aFirst = Math.Atan2(firstDir.Y, firstDir.X);
                        double aLast = Math.Atan2(lastDir.Y, lastDir.X);
                        double aMid = Math.Atan2(midDir.Y, midDir.X);

                        // Направление от first к last через mid
                        double dFM = PositiveAngleDelta(aFirst, aMid);
                        double dFL = PositiveAngleDelta(aFirst, aLast);
                        bool ccw = dFM <= dFL;
                        double span = ccw ? dFL : PositiveAngleDelta(aLast, aFirst);

                        // Вылет со стороны кружка гарантированно выходит за 2-й радиальный размер (radialTotalAng) + 10 мм под кружок!
                        double minOverForBubble = Math.Max(radialTotalAng + ((10.0 * scaleFt) / modelArc.Radius), (28.0 * scaleFt) / modelArc.Radius);
                        double overBubbleRad = Math.Min(0.55, minOverForBubble);
                        double overTailRad = Math.Min(0.14, (5.0 * scaleFt) / modelArc.Radius);

                        if (span + overBubbleRad + overTailRad < (2.0 * Math.PI) - 0.15)
                        {
                            double overFirst = bubbleAtFirst ? overBubbleRad : overTailRad;
                            double overLast = bubbleAtFirst ? overTailRad : overBubbleRad;

                            double aStart = ccw ? (aFirst - overFirst) : (aFirst + overFirst);
                            double aEnd = ccw ? (aLast + overLast) : (aLast - overLast);
                            double aCenterMid = ccw ? (aFirst + (span * 0.5)) : (aFirst - (span * 0.5));

                            XYZ ac = new XYZ(modelArc.Center.X, modelArc.Center.Y, centerPlan.Z);
                            double r = modelArc.Radius;

                            XYZ pStart = ac + new XYZ(Math.Cos(aStart) * r, Math.Sin(aStart) * r, 0.0);
                            XYZ pEnd = ac + new XYZ(Math.Cos(aEnd) * r, Math.Sin(aEnd) * r, 0.0);
                            XYZ pMid = ac + new XYZ(Math.Cos(aCenterMid) * r, Math.Sin(aCenterMid) * r, 0.0);

                            // Сохраняем исходную ориентацию End0->End1 (сравниваем близость pStart к End0 модели)
                            XYZ m0 = Flatten(modelArc.GetEndPoint(0));
                            XYZ m1 = Flatten(modelArc.GetEndPoint(1));
                            bool keepDir = Flatten(pStart).DistanceTo(m0) + Flatten(pEnd).DistanceTo(m1) <=
                                           Flatten(pStart).DistanceTo(m1) + Flatten(pEnd).DistanceTo(m0);

                            Arc newArc = keepDir
                                ? Arc.Create(pStart, pEnd, pMid)
                                : Arc.Create(pEnd, pStart, pMid);

                            if (g.IsCurveValidInView(DatumExtentType.ViewSpecific, planView, newArc))
                            {
                                g.SetCurveInView(DatumExtentType.ViewSpecific, planView, newArc);
                            }

                            // Ставим кружок на том конце, где pStart (если bubbleAtFirst) или pEnd (если !bubbleAtFirst)
                            bool pStartIsEnd0 = keepDir;
                            DatumEnds bubbleEnd = bubbleAtFirst
                                ? (pStartIsEnd0 ? DatumEnds.End0 : DatumEnds.End1)
                                : (pStartIsEnd0 ? DatumEnds.End1 : DatumEnds.End0);
                            DatumEnds tailEnd = bubbleEnd == DatumEnds.End0 ? DatumEnds.End1 : DatumEnds.End0;
                            try { g.ShowBubbleInView(bubbleEnd, planView); } catch { }
                            try { g.HideBubbleInView(tailEnd, planView); } catch { }

                            expandCrop(pStart);
                            expandCrop(pEnd);
                            expandCrop(pMid);
                            continue;
                        }
                    }

                    // Запасной вариант — просто показываем кружок только на End0
                    try { g.ShowBubbleInView(DatumEnds.End0, planView); } catch { }
                    try { g.HideBubbleInView(DatumEnds.End1, planView); } catch { }
                    expandCrop(modelArc.GetEndPoint(0));
                    expandCrop(modelArc.GetEndPoint(1));
                }
                catch { }
            }
        }

        private static void DrawPolarAngularDimensions(
            Document doc,
            ViewPlan planView,
            XYZ centerPlan,
            List<PolarRayItem> activeRays,
            double rDimStep,
            double rDimTotal,
            DimensionType angDimType)
        {
            // 1. Пошаговые угловые размеры между каждой парой соседних лучевых осей
            for (int i = 0; i < activeRays.Count - 1; i++)
            {
                PolarRayItem r1 = activeRays[i];
                PolarRayItem r2 = activeRays[i + 1];

                double dot = Math.Max(-1.0, Math.Min(1.0, r1.OutwardDir.DotProduct(r2.OutwardDir)));
                double angBetween = Math.Acos(dot);
                if (angBetween < 0.015 || angBetween > Math.PI - 0.05) continue;

                try
                {
                    XYZ uMid = (r1.OutwardDir + r2.OutwardDir).Normalize();
                    Arc dimArc = Arc.Create(
                        centerPlan + (r1.OutwardDir * rDimStep),
                        centerPlan + (r2.OutwardDir * rDimStep),
                        centerPlan + (uMid * rDimStep));

                    List<Reference> refs = [new Reference(r1.Grid), new Reference(r2.Grid)];
                    AngularDimension.Create(doc, planView, dimArc, refs, angDimType);
                }
                catch { }
            }

            // 2. Общий угловой размер сектора (если >= 3 лучей; при угле >= 165° делим пополам, чтобы Revit не перевернул угол)
            if (activeRays.Count >= 3)
            {
                PolarRayItem first = activeRays.First();
                PolarRayItem last = activeRays.Last();
                PolarRayItem mid = activeRays[activeRays.Count / 2];

                double aFirst = Math.Atan2(first.OutwardDir.Y, first.OutwardDir.X);
                double aLast = Math.Atan2(last.OutwardDir.Y, last.OutwardDir.X);
                double aMid = Math.Atan2(mid.OutwardDir.Y, mid.OutwardDir.X);
                double dFM = PositiveAngleDelta(aFirst, aMid);
                double dFL = PositiveAngleDelta(aFirst, aLast);
                bool ccw = dFM <= dFL;
                double totalSpan = ccw ? dFL : PositiveAngleDelta(aLast, aFirst);

                if (totalSpan > 0.05 && totalSpan < (165.0 * Math.PI / 180.0))
                {
                    try
                    {
                        double halfAng = ccw ? (aFirst + (totalSpan * 0.5)) : (aFirst - (totalSpan * 0.5));
                        XYZ uMid = new XYZ(Math.Cos(halfAng), Math.Sin(halfAng), 0.0);
                        Arc totalArc = Arc.Create(
                            centerPlan + (first.OutwardDir * rDimTotal),
                            centerPlan + (last.OutwardDir * rDimTotal),
                            centerPlan + (uMid * rDimTotal));
                        AngularDimension.Create(doc, planView, totalArc, [new Reference(first.Grid), new Reference(last.Grid)], angDimType);
                    }
                    catch { }
                }
                else if (totalSpan >= (165.0 * Math.PI / 180.0) && activeRays.Count >= 4)
                {
                    // Делим общий угловой габарит на 2 сектора через средний луч (никогда не выворачивается наружу!)
                    TryCreateSingleAngularDim(doc, planView, centerPlan, first, mid, ccw, rDimTotal, angDimType);
                    TryCreateSingleAngularDim(doc, planView, centerPlan, mid, last, ccw, rDimTotal, angDimType);
                }
            }
        }

        private static void TryCreateSingleAngularDim(
            Document doc,
            ViewPlan planView,
            XYZ centerPlan,
            PolarRayItem r1,
            PolarRayItem r2,
            bool ccw,
            double radius,
            DimensionType angDimType)
        {
            try
            {
                double a1 = Math.Atan2(r1.OutwardDir.Y, r1.OutwardDir.X);
                double a2 = Math.Atan2(r2.OutwardDir.Y, r2.OutwardDir.X);
                double span = ccw ? PositiveAngleDelta(a1, a2) : PositiveAngleDelta(a2, a1);
                if (span < 0.03 || span > Math.PI - 0.03) return;

                double midAng = ccw ? (a1 + (span * 0.5)) : (a1 - (span * 0.5));
                XYZ uMid = new XYZ(Math.Cos(midAng), Math.Sin(midAng), 0.0);
                Arc arc = Arc.Create(
                    centerPlan + (r1.OutwardDir * radius),
                    centerPlan + (r2.OutwardDir * radius),
                    centerPlan + (uMid * radius));
                AngularDimension.Create(doc, planView, arc, [new Reference(r1.Grid), new Reference(r2.Grid)], angDimType);
            }
            catch { }
        }

        private static void DrawPolarRadialArcDimensions(
            Document doc,
            ViewPlan planView,
            XYZ centerPlan,
            List<PolarArcItem> activeArcs,
            List<PolarRayItem> activeRays,
            bool bubbleAtFirst,
            double radialStepAng,
            double radialTotalAng,
            double scaleFt,
            DimensionType linDimType,
            Action<XYZ> expandCrop)
        {
            if (activeArcs.Count < 2) return;

            // Обе размерные линии (шаги + общий радиальный габарит) ОБЯЗАТЕЛЬНО проходят строго через centerPlan,
            // иначе Revit отклонит линейный Dimension между концентрическими дугами!
            double stepAng = 0.0;
            double totalAng = 0.12;
            if (activeRays.Count >= 2)
            {
                double aFirst = Math.Atan2(activeRays.First().OutwardDir.Y, activeRays.First().OutwardDir.X);
                double aLast = Math.Atan2(activeRays.Last().OutwardDir.Y, activeRays.Last().OutwardDir.X);
                double aMid = Math.Atan2(activeRays[activeRays.Count / 2].OutwardDir.Y, activeRays[activeRays.Count / 2].OutwardDir.X);
                bool ccw = PositiveAngleDelta(aFirst, aMid) <= PositiveAngleDelta(aFirst, aLast);

                if (bubbleAtFirst)
                {
                    stepAng = ccw ? (aFirst - radialStepAng) : (aFirst + radialStepAng);
                    totalAng = ccw ? (aFirst - radialTotalAng) : (aFirst + radialTotalAng);
                }
                else
                {
                    stepAng = ccw ? (aLast + radialStepAng) : (aLast - radialStepAng);
                    totalAng = ccw ? (aLast + radialTotalAng) : (aLast - radialTotalAng);
                }
            }

            XYZ dirStep = new XYZ(Math.Cos(stepAng), Math.Sin(stepAng), 0.0);
            XYZ dirTotal = new XYZ(Math.Cos(totalAng), Math.Sin(totalAng), 0.0);

            double rStart = Math.Max(0.5, activeArcs.First().Radius - (2.0 * scaleFt));
            double rEnd = activeArcs.Last().Radius + (2.0 * scaleFt);

            try
            {
                Line dimLine = Line.CreateBound(centerPlan + (dirStep * rStart), centerPlan + (dirStep * rEnd));
                ReferenceArray refs = new ReferenceArray();
                foreach (PolarArcItem a in activeArcs)
                {
                    refs.Append(new Reference(a.Grid));
                }
                doc.Create.NewDimension(planView, dimLine, refs, linDimType);
                expandCrop(centerPlan + (dirStep * rEnd));

                // Второй ряд — общий радиальный габарит между внутренней и внешней кольцевой осью (строго по радиусу!)
                if (activeArcs.Count > 2)
                {
                    Line totalLine = Line.CreateBound(centerPlan + (dirTotal * rStart), centerPlan + (dirTotal * rEnd));
                    ReferenceArray totRefs = new ReferenceArray();
                    totRefs.Append(new Reference(activeArcs.First().Grid));
                    totRefs.Append(new Reference(activeArcs.Last().Grid));
                    doc.Create.NewDimension(planView, totalLine, totRefs, linDimType);
                    expandCrop(centerPlan + (dirTotal * rEnd));
                }
            }
            catch { }
        }

        #endregion

        #region Оформление ортогональной системы осей и нативных ГОСТ-размеров

        private static void FormatOrthogonalSystemInPlan(
            Document doc,
            ViewPlan planView,
            AnalyzedGridSystems systems,
            BoundingBoxXYZ levelBBox,
            List<Wall> viewWalls,
            List<Element> viewColumns,
            List<Element> viewBeams,
            List<Element> viewSlabs,
            double scaleFt,
            DimensionType? gostLinDimType,
            HashSet<ElementId> activeGridIds,
            Action<XYZ> expandCrop)
        {
            List<GridCandidate> vertCands = [];
            foreach (var (g, line, coord) in systems.OrthoVert)
            {
                bool isExtra = IsExtraUnusedGridName(g.Name);
                double errFt = 999.0;
                bool used = !isExtra && EvaluateGridUsage(line, true, coord, levelBBox, viewWalls, viewColumns, viewBeams, viewSlabs, out errFt);
                vertCands.Add(new GridCandidate(g, line, true, coord, used, errFt));
            }

            List<GridCandidate> horizCands = [];
            foreach (var (g, line, coord) in systems.OrthoHoriz)
            {
                bool isExtra = IsExtraUnusedGridName(g.Name);
                double errFt = 999.0;
                bool used = !isExtra && EvaluateGridUsage(line, false, coord, levelBBox, viewWalls, viewColumns, viewBeams, viewSlabs, out errFt);
                horizCands.Add(new GridCandidate(g, line, false, coord, used, errFt));
            }

            List<GridCandidate> activeVert = FilterAndDeduplicateGrids(
                vertCands.Where(c => !IsExtraUnusedGridName(c.Grid.Name)).ToList(),
                levelBBox.Min.X, levelBBox.Max.X, DuplicateGridThresholdFt);

            List<GridCandidate> activeHoriz = FilterAndDeduplicateGrids(
                horizCands.Where(c => !IsExtraUnusedGridName(c.Grid.Name)).ToList(),
                levelBBox.Min.Y, levelBBox.Max.Y, DuplicateGridThresholdFt);

            foreach (GridCandidate vc in activeVert) activeGridIds.Add(vc.Grid.Id);
            foreach (GridCandidate hc in activeHoriz) activeGridIds.Add(hc.Grid.Id);

            if (activeVert.Count == 0 && activeHoriz.Count == 0) return;

            double bMinX = levelBBox.Min.X;
            double bMaxX = levelBBox.Max.X;
            double bMinY = levelBBox.Min.Y;
            double bMaxY = levelBBox.Max.Y;

            if (activeVert.Count > 0)
            {
                bMinX = Math.Min(bMinX, activeVert.First().Coord);
                bMaxX = Math.Max(bMaxX, activeVert.Last().Coord);
            }
            if (activeHoriz.Count > 0)
            {
                bMinY = Math.Min(bMinY, activeHoriz.First().Coord);
                bMaxY = Math.Max(bMaxY, activeHoriz.Last().Coord);
            }

            // Отступы строго по ГОСТ Р 21.101-2020 / ГОСТ 21.501:
            // - 1-я размерная линия (межосевые шаги): 12 мм от контура здания
            // - 2-я размерная линия (общий размер между крайними осями): 21 мм (шаг 9 мм между линиями)
            // - Кружки осей (Ø8 мм): 31 мм от контура здания (+10 мм за последней размерной линией)
            // - Хвост с противоположной стороны без кружков: +5 мм за контур здания
            double yDimStep = bMinY - (12.0 * scaleFt);
            double yDimTotal = bMinY - (21.0 * scaleFt);
            double targetBottomY = bMinY - (31.0 * scaleFt);
            double targetTopY = bMaxY + (5.0 * scaleFt);

            double xDimStep = bMinX - (12.0 * scaleFt);
            double xDimTotal = bMinX - (21.0 * scaleFt);
            double targetLeftX = bMinX - (31.0 * scaleFt);
            double targetRightX = bMaxX + (5.0 * scaleFt);

            // Выравниваем вертикальные (цифровые) оси и отводим сближенные кружки
            foreach (GridCandidate vc in activeVert)
            {
                ConfigureOrthoGridInPlan(vc.Grid, planView, isVertical: true, minCoord: targetBottomY, maxCoord: targetTopY);
            }
            ApplyBubbleAntiOverlapLeaders(activeVert, planView, isVertical: true, targetBottomY, scaleFt);

            // Выравниваем горизонтальные (буквенные) оси и отводим сближенные кружки
            foreach (GridCandidate hc in activeHoriz)
            {
                ConfigureOrthoGridInPlan(hc.Grid, planView, isVertical: false, minCoord: targetLeftX, maxCoord: targetRightX);
            }
            ApplyBubbleAntiOverlapLeaders(activeHoriz, planView, isVertical: false, targetLeftX, scaleFt);

            // Нативные линейные размеры Revit по ГОСТ (шаги + общий габарит снизу и слева!)
            double z = planView.GenLevel?.Elevation ?? 0.0;

            if (activeVert.Count >= 2)
            {
                DrawNativeLinearGridChain(doc, planView, activeVert.Select(v => v.Grid).ToList(),
                    new XYZ(bMinX, yDimStep, z), new XYZ(bMaxX, yDimStep, z),
                    new XYZ(bMinX, yDimTotal, z), new XYZ(bMaxX, yDimTotal, z),
                    gostLinDimType);
            }

            if (activeHoriz.Count >= 2)
            {
                DrawNativeLinearGridChain(doc, planView, activeHoriz.Select(h => h.Grid).ToList(),
                    new XYZ(xDimStep, bMinY, z), new XYZ(xDimStep, bMaxY, z),
                    new XYZ(xDimTotal, bMinY, z), new XYZ(xDimTotal, bMaxY, z),
                    gostLinDimType);
            }

            expandCrop(new XYZ(targetLeftX - (8.0 * scaleFt), targetBottomY - (8.0 * scaleFt), z));
            expandCrop(new XYZ(targetRightX + (5.0 * scaleFt), targetTopY + (5.0 * scaleFt), z));
        }

        private static void ConfigureOrthoGridInPlan(
            Grid grid,
            ViewPlan planView,
            bool isVertical,
            double minCoord,
            double maxCoord)
        {
            try
            {
                try { grid.SetDatumExtentType(DatumEnds.End0, planView, DatumExtentType.ViewSpecific); } catch { }
                try { grid.SetDatumExtentType(DatumEnds.End1, planView, DatumExtentType.ViewSpecific); } catch { }

                Line? modelLine = grid.Curve as Line;
                if (modelLine == null) return;

                double z = planView.GenLevel?.Elevation ?? modelLine.GetEndPoint(0).Z;
                XYZ p0 = new XYZ(modelLine.GetEndPoint(0).X, modelLine.GetEndPoint(0).Y, z);
                XYZ p1 = new XYZ(modelLine.GetEndPoint(1).X, modelLine.GetEndPoint(1).Y, z);
                XYZ dir = (p1 - p0).Normalize();

                if (isVertical)
                {
                    DatumEnds bottomEnd = p0.Y <= p1.Y ? DatumEnds.End0 : DatumEnds.End1;
                    DatumEnds topEnd = bottomEnd == DatumEnds.End0 ? DatumEnds.End1 : DatumEnds.End0;

                    try { grid.ShowBubbleInView(bottomEnd, planView); } catch { }
                    try { grid.HideBubbleInView(topEnd, planView); } catch { }

                    if (Math.Abs(dir.Y) > 0.9 && maxCoord > minCoord + 0.5)
                    {
                        double tBottom = (minCoord - p0.Y) / dir.Y;
                        double tTop = (maxCoord - p0.Y) / dir.Y;
                        XYZ newP0 = dir.Y > 0 ? p0 + (tBottom * dir) : p0 + (tTop * dir);
                        XYZ newP1 = dir.Y > 0 ? p0 + (tTop * dir) : p0 + (tBottom * dir);
                        Line newLine = Line.CreateBound(newP0, newP1);
                        if (grid.IsCurveValidInView(DatumExtentType.ViewSpecific, planView, newLine))
                        {
                            grid.SetCurveInView(DatumExtentType.ViewSpecific, planView, newLine);
                        }
                    }
                }
                else
                {
                    DatumEnds leftEnd = p0.X <= p1.X ? DatumEnds.End0 : DatumEnds.End1;
                    DatumEnds rightEnd = leftEnd == DatumEnds.End0 ? DatumEnds.End1 : DatumEnds.End0;

                    try { grid.ShowBubbleInView(leftEnd, planView); } catch { }
                    try { grid.HideBubbleInView(rightEnd, planView); } catch { }

                    if (Math.Abs(dir.X) > 0.9 && maxCoord > minCoord + 0.5)
                    {
                        double tLeft = (minCoord - p0.X) / dir.X;
                        double tRight = (maxCoord - p0.X) / dir.X;
                        XYZ newP0 = dir.X > 0 ? p0 + (tLeft * dir) : p0 + (tRight * dir);
                        XYZ newP1 = dir.X > 0 ? p0 + (tRight * dir) : p0 + (tLeft * dir);
                        Line newLine = Line.CreateBound(newP0, newP1);
                        if (grid.IsCurveValidInView(DatumExtentType.ViewSpecific, planView, newLine))
                        {
                            grid.SetCurveInView(DatumExtentType.ViewSpecific, planView, newLine);
                        }
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Автоматический ГОСТ-отвод кружков осей (AddLeader / SetLeader), если две соседние оси ближе 9.5 мм на листе.
        /// </summary>
        private static void ApplyBubbleAntiOverlapLeaders(
            List<GridCandidate> sortedGrids,
            ViewPlan planView,
            bool isVertical,
            double bubbleLineCoord,
            double scaleFt)
        {
            if (sortedGrids.Count < 2) return;

            double minBubbleDistFt = 9.5 * scaleFt; // Ø8 мм + 1.5 мм зазор
            double elbowOffsetFt = 5.5 * scaleFt;
            double lastBubbleCoord = double.MinValue;
            double z = planView.GenLevel?.Elevation ?? 0.0;

            for (int i = 0; i < sortedGrids.Count; i++)
            {
                Grid g = sortedGrids[i].Grid;
                double coord = sortedGrids[i].Coord;
                Line? l = g.Curve as Line;
                if (l == null) continue;

                DatumEnds bubbleEnd = isVertical
                    ? (l.GetEndPoint(0).Y <= l.GetEndPoint(1).Y ? DatumEnds.End0 : DatumEnds.End1)
                    : (l.GetEndPoint(0).X <= l.GetEndPoint(1).X ? DatumEnds.End0 : DatumEnds.End1);

                if (i == 0 || (coord - lastBubbleCoord) >= minBubbleDistFt)
                {
                    lastBubbleCoord = coord;
                    continue;
                }

                // Слишком близко к предыдущему кружку — отводим текущий кружок вправо (для вертикальных) или вверх (для горизонтальных)
                double shiftedCoord = lastBubbleCoord + minBubbleDistFt;
                try
                {
                    Leader? leader = g.GetLeader(bubbleEnd, planView) ?? g.AddLeader(bubbleEnd, planView);
                    if (leader != null)
                    {
                        XYZ anchor = leader.Anchor;
                        if (isVertical)
                        {
                            leader.Elbow = new XYZ(shiftedCoord, anchor.Y - (3.0 * scaleFt), anchor.Z);
                            leader.End = new XYZ(shiftedCoord, anchor.Y - (6.5 * scaleFt), anchor.Z);
                        }
                        else
                        {
                            leader.Elbow = new XYZ(anchor.X - (3.0 * scaleFt), shiftedCoord, anchor.Z);
                            leader.End = new XYZ(anchor.X - (6.5 * scaleFt), shiftedCoord, anchor.Z);
                        }
                        g.SetLeader(bubbleEnd, planView, leader);
                        lastBubbleCoord = shiftedCoord;
                    }
                }
                catch
                {
                    lastBubbleCoord = coord;
                }
            }
        }

        private static void DrawNativeLinearGridChain(
            Document doc,
            ViewPlan planView,
            List<Grid> orderedGrids,
            XYZ stepP0,
            XYZ stepP1,
            XYZ totalP0,
            XYZ totalP1,
            DimensionType? dimType)
        {
            if (orderedGrids.Count < 2) return;
            if (stepP0.DistanceTo(stepP1) < 0.05) return;

            try
            {
                // 1. Межосевая цепочка (один ассоциативный Dimension по всем рабочим осям)
                ReferenceArray stepRefs = new ReferenceArray();
                foreach (Grid g in orderedGrids)
                {
                    stepRefs.Append(new Reference(g));
                }

                Line stepLine = Line.CreateBound(stepP0, stepP1);
                if (dimType != null)
                    doc.Create.NewDimension(planView, stepLine, stepRefs, dimType);
                else
                    doc.Create.NewDimension(planView, stepLine, stepRefs);

                // 2. Общий габарит между крайними осями (если осей >= 3)
                if (orderedGrids.Count >= 3 && totalP0.DistanceTo(totalP1) >= 0.05)
                {
                    ReferenceArray totRefs = new ReferenceArray();
                    totRefs.Append(new Reference(orderedGrids.First()));
                    totRefs.Append(new Reference(orderedGrids.Last()));

                    Line totLine = Line.CreateBound(totalP0, totalP1);
                    if (dimType != null)
                        doc.Create.NewDimension(planView, totLine, totRefs, dimType);
                    else
                        doc.Create.NewDimension(planView, totLine, totRefs);
                }
            }
            catch { }
        }

        #endregion

        #region Оформление повёрнутых параллельных семейств осей (крылья под углом)

        private static void FormatRotatedParallelFamilyInPlan(
            Document doc,
            ViewPlan planView,
            RotatedParallelFamily fam,
            List<XYZ> floorPts,
            double scaleFt,
            DimensionType? gostLinDimType,
            HashSet<ElementId> activeGridIds,
            Action<XYZ> expandCrop)
        {
            var active = fam.Items.Where(it => !IsExtraUnusedGridName(it.Grid.Name)).ToList();
            if (active.Count == 0) return;

            foreach (var it in active) activeGridIds.Add(it.Grid.Id);

            XYZ uDir = fam.AxisDir;
            XYZ vDir = fam.PerpDir;
            double z = planView.GenLevel?.Elevation ?? 0.0;

            // Определяем локальный диапазон вдоль uDir по самим осям и конструкциям рядом с ними
            double uMin = double.MaxValue, uMax = double.MinValue;
            double vMin = active.First().PerpCoord;
            double vMax = active.Last().PerpCoord;

            foreach (var it in active)
            {
                XYZ p0 = Flatten(it.Line.GetEndPoint(0));
                XYZ p1 = Flatten(it.Line.GetEndPoint(1));
                uMin = Math.Min(uMin, Math.Min(p0.DotProduct(uDir), p1.DotProduct(uDir)));
                uMax = Math.Max(uMax, Math.Max(p0.DotProduct(uDir), p1.DotProduct(uDir)));
            }

            if (floorPts.Count > 0)
            {
                double fMinU = double.MaxValue, fMaxU = double.MinValue;
                bool any = false;
                foreach (XYZ p in floorPts)
                {
                    double v = p.DotProduct(vDir);
                    if (v >= vMin - 6.0 && v <= vMax + 6.0)
                    {
                        double u = p.DotProduct(uDir);
                        fMinU = Math.Min(fMinU, u);
                        fMaxU = Math.Max(fMaxU, u);
                        any = true;
                    }
                }
                if (any && fMaxU - fMinU > 1.0)
                {
                    uMin = fMinU;
                    uMax = fMaxU;
                }
            }

            double uBubble = uMin - (30.0 * scaleFt);
            double uTail = uMax + (5.0 * scaleFt);
            double uDimStep = uMin - (12.0 * scaleFt);
            double uDimTotal = uMin - (21.0 * scaleFt);

            foreach (var it in active)
            {
                Grid g = it.Grid;
                try
                {
                    try { g.SetDatumExtentType(DatumEnds.End0, planView, DatumExtentType.ViewSpecific); } catch { }
                    try { g.SetDatumExtentType(DatumEnds.End1, planView, DatumExtentType.ViewSpecific); } catch { }

                    XYZ p0 = Flatten(it.Line.GetEndPoint(0));
                    XYZ p1 = Flatten(it.Line.GetEndPoint(1));
                    bool end0IsBubble = p0.DotProduct(uDir) <= p1.DotProduct(uDir);

                    XYZ exactDir = FlattenDir(p1 - p0);
                    if (exactDir.DotProduct(uDir) < 0) exactDir = -exactDir;
                    XYZ projBase = p0 - (p0.DotProduct(exactDir) * exactDir);

                    XYZ ptB = projBase + (exactDir * uBubble) + new XYZ(0, 0, z);
                    XYZ ptT = projBase + (exactDir * uTail) + new XYZ(0, 0, z);

                    Line newLine = end0IsBubble ? Line.CreateBound(ptB, ptT) : Line.CreateBound(ptT, ptB);
                    if (g.IsCurveValidInView(DatumExtentType.ViewSpecific, planView, newLine))
                    {
                        g.SetCurveInView(DatumExtentType.ViewSpecific, planView, newLine);
                    }

                    DatumEnds bEnd = end0IsBubble ? DatumEnds.End0 : DatumEnds.End1;
                    DatumEnds tEnd = end0IsBubble ? DatumEnds.End1 : DatumEnds.End0;
                    try { g.ShowBubbleInView(bEnd, planView); } catch { }
                    try { g.HideBubbleInView(tEnd, planView); } catch { }

                    expandCrop(ptB);
                    expandCrop(ptT);
                }
                catch { }
            }

            if (active.Count >= 2)
            {
                XYZ s0 = (uDir * uDimStep) + (vDir * vMin) + new XYZ(0, 0, z);
                XYZ s1 = (uDir * uDimStep) + (vDir * vMax) + new XYZ(0, 0, z);
                XYZ t0 = (uDir * uDimTotal) + (vDir * vMin) + new XYZ(0, 0, z);
                XYZ t1 = (uDir * uDimTotal) + (vDir * vMax) + new XYZ(0, 0, z);
                DrawNativeLinearGridChain(doc, planView, active.Select(a => a.Grid).ToList(), s0, s1, t0, t1, gostLinDimType);
            }
        }

        #endregion

        #region Нативные типы размеров ГОСТ (ISOCPEUR 2.5мм, засечка 45°, мм)

        private static DimensionType? GetOrCreateGostLinearDimType(Document doc)
        {
            List<DimensionType> allLin = new FilteredElementCollector(doc)
                .OfClass(typeof(DimensionType))
                .Cast<DimensionType>()
                .Where(d => d.StyleType == DimensionStyleType.Linear)
                .ToList();

            DimensionType? existing = allLin.FirstOrDefault(d =>
                d.Name.Equals(GostLinearDimTypeName, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;

            DimensionType? baseType = allLin.FirstOrDefault();
            if (baseType == null) return null;

            try
            {
                if (baseType.Duplicate(GostLinearDimTypeName) is DimensionType created)
                {
                    ConfigureGostDimensionTypeStyle(doc, created, preferDiagonalTick: true);
                    return created;
                }
            }
            catch { }

            return baseType;
        }

        private static DimensionType? GetOrCreateGostAngularDimType(Document doc)
        {
            List<DimensionType> allAng = new FilteredElementCollector(doc)
                .OfClass(typeof(DimensionType))
                .Cast<DimensionType>()
                .Where(d => d.StyleType == DimensionStyleType.Angular)
                .ToList();

            DimensionType? existing = allAng.FirstOrDefault(d =>
                d.Name.Equals(GostAngularDimTypeName, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;

            DimensionType? baseType = allAng.FirstOrDefault();
            if (baseType == null) return null;

            try
            {
                if (baseType.Duplicate(GostAngularDimTypeName) is DimensionType created)
                {
                    ConfigureGostDimensionTypeStyle(doc, created, preferDiagonalTick: false);
                    return created;
                }
            }
            catch { }

            return baseType;
        }

        private static void ConfigureGostDimensionTypeStyle(Document doc, DimensionType dt, bool preferDiagonalTick)
        {
            try { dt.get_Parameter(BuiltInParameter.TEXT_FONT)?.Set("ISOCPEUR"); } catch { }
            try { dt.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(2.5 * MmToFeet); } catch { }
            try { dt.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE)?.Set(0.85); } catch { }
            try { dt.get_Parameter(BuiltInParameter.DIM_TEXT_BACKGROUND)?.Set(1); } catch { } // Прозрачный фон
            try { dt.get_Parameter(BuiltInParameter.TEXT_DIST_TO_LINE)?.Set(0.85 * MmToFeet); } catch { }
            try { dt.get_Parameter(BuiltInParameter.WITNS_LINE_EXTENSION)?.Set(2.0 * MmToFeet); } catch { }
            try { dt.get_Parameter(BuiltInParameter.WITNS_LINE_GAP_TO_ELT)?.Set(1.5 * MmToFeet); } catch { }
            try { dt.get_Parameter(BuiltInParameter.DIM_LINE_EXTENSION)?.Set(preferDiagonalTick ? 2.0 * MmToFeet : 0.0); } catch { }
            try { dt.get_Parameter(BuiltInParameter.DIM_STYLE_DIM_LINE_SNAP_DIST)?.Set(8.0 * MmToFeet); } catch { }
            try { dt.get_Parameter(BuiltInParameter.LINE_PEN)?.Set(1); } catch { }
            try { dt.get_Parameter(BuiltInParameter.TICK_MARK_PEN)?.Set(preferDiagonalTick ? 4 : 1); } catch { }

            // Подбираем ГОСТ-засечку 45° (для линейных) или стрелку 15-20° (для угловых)
            try
            {
                List<ElementType> ticks = new FilteredElementCollector(doc)
                    .OfClass(typeof(ElementType))
                    .Cast<ElementType>()
                    .Where(t => t.FamilyName.Equals("Arrowhead", StringComparison.OrdinalIgnoreCase) ||
                                t.FamilyName.Equals("Стрелка", StringComparison.OrdinalIgnoreCase) ||
                                t.Name.Contains("Diagonal", StringComparison.OrdinalIgnoreCase) ||
                                t.Name.Contains("Засечк", StringComparison.OrdinalIgnoreCase) ||
                                t.Name.Contains("Диагонал", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                ElementType? chosenTick = null;
                if (preferDiagonalTick)
                {
                    chosenTick =
                        ticks.FirstOrDefault(t => (t.Name.Contains("Diagonal", StringComparison.OrdinalIgnoreCase) ||
                                                   t.Name.Contains("Засечк", StringComparison.OrdinalIgnoreCase) ||
                                                   t.Name.Contains("Диагонал", StringComparison.OrdinalIgnoreCase)) &&
                                                  (t.Name.Contains("3") || t.Name.Contains("2")))
                        ?? ticks.FirstOrDefault(t => t.Name.Contains("Diagonal", StringComparison.OrdinalIgnoreCase) ||
                                                     t.Name.Contains("Засечк", StringComparison.OrdinalIgnoreCase) ||
                                                     t.Name.Contains("Диагонал", StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    chosenTick =
                        ticks.FirstOrDefault(t => (t.Name.Contains("Arrow", StringComparison.OrdinalIgnoreCase) ||
                                                   t.Name.Contains("Стрелк", StringComparison.OrdinalIgnoreCase)) &&
                                                  (t.Name.Contains("15") || t.Name.Contains("20")))
                        ?? ticks.FirstOrDefault(t => t.Name.Contains("Arrow", StringComparison.OrdinalIgnoreCase) ||
                                                     t.Name.Contains("Стрелк", StringComparison.OrdinalIgnoreCase));
                }

                if (chosenTick != null)
                {
                    // Основная и промежуточная засечки размерной линии (не трогаем Leader Tick Mark!)
                    dt.get_Parameter(BuiltInParameter.DIM_LEADER_ARROWHEAD)?.Set(chosenTick.Id);
                    dt.get_Parameter(BuiltInParameter.DIM_STYLE_INTERIOR_TICK_MARK)?.Set(chosenTick.Id);
                }
            }
            catch { }

            // Для линейных размеров устанавливаем формат в миллиметрах без дробных знаков по ГОСТ
            if (preferDiagonalTick)
            {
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
        }

        #endregion

        #region Сбор элементов этажа, подрезка CropBox, разрезы/фасады и очистка

        private static List<XYZ> CollectFloorAnchorPoints(List<Wall> walls, List<Element> columns, List<Element> beams)
        {
            List<XYZ> pts = [];
            foreach (Wall w in walls)
            {
                if (w.Location is LocationCurve { Curve: Curve c })
                {
                    pts.Add(Flatten(c.GetEndPoint(0)));
                    pts.Add(Flatten(c.GetEndPoint(1)));
                    try { pts.Add(Flatten(c.Evaluate(0.5, true))); } catch { }
                }
            }
            foreach (Element col in columns)
            {
                if (col.Location is LocationPoint lp)
                {
                    pts.Add(Flatten(lp.Point));
                }
                else
                {
                    BoundingBoxXYZ? bb = col.get_BoundingBox(null);
                    if (bb != null) pts.Add(Flatten((bb.Min + bb.Max) * 0.5));
                }
            }
            foreach (Element b in beams)
            {
                if (b.Location is LocationCurve { Curve: Curve c })
                {
                    pts.Add(Flatten(c.GetEndPoint(0)));
                    pts.Add(Flatten(c.GetEndPoint(1)));
                }
            }
            return pts;
        }

        private static (List<Wall> Walls, List<Element> Columns, List<Element> Beams, List<Element> Slabs)
            CollectFloorBuildingElements(Document doc, ViewPlan planView)
        {
            HashSet<ElementId> wallIds = [];
            List<Wall> walls = [];

            foreach (Wall w in new FilteredElementCollector(doc, planView.Id)
                .OfCategory(BuiltInCategory.OST_Walls).WhereElementIsNotElementType().OfType<Wall>()
                .Where(w => !SheetLayoutEngine.IsSitePlanElement(doc, w)))
            {
                if (wallIds.Add(w.Id)) walls.Add(w);
            }

            HashSet<ElementId> colIds = [];
            List<Element> columns = [];
            foreach (Element c in new FilteredElementCollector(doc, planView.Id)
                .WhereElementIsNotElementType()
                .WherePasses(new LogicalOrFilter(
                    new ElementCategoryFilter(BuiltInCategory.OST_Columns),
                    new ElementCategoryFilter(BuiltInCategory.OST_StructuralColumns)))
                .Where(c => !SheetLayoutEngine.IsSitePlanElement(doc, c)))
            {
                if (colIds.Add(c.Id)) columns.Add(c);
            }

            HashSet<ElementId> beamIds = [];
            List<Element> beams = [];
            foreach (Element b in new FilteredElementCollector(doc, planView.Id)
                .OfCategory(BuiltInCategory.OST_StructuralFraming).WhereElementIsNotElementType()
                .Where(b => !SheetLayoutEngine.IsSitePlanElement(doc, b)))
            {
                if (beamIds.Add(b.Id)) beams.Add(b);
            }

            HashSet<ElementId> slabIds = [];
            List<Element> slabs = [];
            foreach (Element s in new FilteredElementCollector(doc, planView.Id)
                .WhereElementIsNotElementType()
                .WherePasses(new LogicalOrFilter(
                    new ElementCategoryFilter(BuiltInCategory.OST_Floors),
                    new ElementCategoryFilter(BuiltInCategory.OST_Roofs)))
                .Where(s => !SheetLayoutEngine.IsSitePlanElement(doc, s)))
            {
                if (slabIds.Add(s.Id)) slabs.Add(s);
            }

            Level? level = planView.GenLevel;
            if (level != null)
            {
                double levelZ = level.Elevation;
                double minZCheck = levelZ - (400.0 * MmToFeet);
                double maxZCheck = levelZ + (2600.0 * MmToFeet);

                foreach (Wall w in new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_Walls).WhereElementIsNotElementType().OfType<Wall>()
                    .Where(w => !SheetLayoutEngine.IsSitePlanElement(doc, w)))
                {
                    if (wallIds.Contains(w.Id)) continue;
                    if (w.LevelId == level.Id)
                    {
                        wallIds.Add(w.Id); walls.Add(w); continue;
                    }
                    BoundingBoxXYZ? bb = w.get_BoundingBox(null);
                    if (bb != null && bb.Min.Z <= maxZCheck && bb.Max.Z >= levelZ + (300.0 * MmToFeet))
                    {
                        wallIds.Add(w.Id); walls.Add(w);
                    }
                }

                foreach (Element c in new FilteredElementCollector(doc)
                    .WhereElementIsNotElementType()
                    .WherePasses(new LogicalOrFilter(
                        new ElementCategoryFilter(BuiltInCategory.OST_Columns),
                        new ElementCategoryFilter(BuiltInCategory.OST_StructuralColumns)))
                    .Where(c => !SheetLayoutEngine.IsSitePlanElement(doc, c)))
                {
                    if (colIds.Contains(c.Id)) continue;
                    BoundingBoxXYZ? bb = c.get_BoundingBox(null);
                    if (bb != null && bb.Min.Z <= maxZCheck && bb.Max.Z >= levelZ + (200.0 * MmToFeet))
                    {
                        colIds.Add(c.Id); columns.Add(c);
                    }
                }

                foreach (Element s in new FilteredElementCollector(doc)
                    .WhereElementIsNotElementType()
                    .WherePasses(new LogicalOrFilter(
                        new ElementCategoryFilter(BuiltInCategory.OST_Floors),
                        new ElementCategoryFilter(BuiltInCategory.OST_Roofs)))
                    .Where(s => !SheetLayoutEngine.IsSitePlanElement(doc, s)))
                {
                    if (slabIds.Contains(s.Id)) continue;
                    if (s.LevelId == level.Id)
                    {
                        slabIds.Add(s.Id); slabs.Add(s); continue;
                    }
                    BoundingBoxXYZ? bb = s.get_BoundingBox(null);
                    if (bb != null && bb.Min.Z <= levelZ + (800.0 * MmToFeet) && bb.Max.Z >= minZCheck)
                    {
                        slabIds.Add(s.Id); slabs.Add(s);
                    }
                }
            }

            return (walls, columns, beams, slabs);
        }

        private static void ApplyPlanGostCropBox(
            ViewPlan planView,
            double bMinX,
            double bMaxX,
            double bMinY,
            double bMaxY,
            double scaleFt)
        {
            try
            {
                if (planView.CropBox == null) return;

                BoundingBoxXYZ curCrop = planView.CropBox;
                Transform t = curCrop.Transform;
                Transform inv = t.Inverse;

                double marginFt = 14.0 * scaleFt;
                XYZ pMinWorld = new XYZ(bMinX - marginFt, bMinY - marginFt, 0.0);
                XYZ pMaxWorld = new XYZ(bMaxX + marginFt, bMaxY + marginFt, 0.0);

                XYZ localA = inv.OfPoint(pMinWorld);
                XYZ localB = inv.OfPoint(pMaxWorld);

                double reqMinX = Math.Min(localA.X, localB.X);
                double reqMaxX = Math.Max(localA.X, localB.X);
                double reqMinY = Math.Min(localA.Y, localB.Y);
                double reqMaxY = Math.Max(localA.Y, localB.Y);

                // Только расширяем (Union), никогда не сжимаем область подрезки пользователя
                double finalMinX = Math.Min(curCrop.Min.X, reqMinX);
                double finalMaxX = Math.Max(curCrop.Max.X, reqMaxX);
                double finalMinY = Math.Min(curCrop.Min.Y, reqMinY);
                double finalMaxY = Math.Max(curCrop.Max.Y, reqMaxY);

                planView.CropBox = new BoundingBoxXYZ
                {
                    Transform = t,
                    Min = new XYZ(finalMinX, finalMinY, curCrop.Min.Z),
                    Max = new XYZ(finalMaxX, finalMaxY, curCrop.Max.Z)
                };
            }
            catch { }
        }

        /// <summary>
        /// Возвращает список активных координационных осей для отрисовки внизу разреза или фасада по ГОСТ 21.501.
        /// Не создает искусственных осей, если их нет в модели!
        /// </summary>
        public static List<GostGridItem> GetUsedGridsForSectionOrElevation(
            Document doc,
            ViewSection view,
            XYZ origin,
            XYZ rightDir,
            double uMin,
            double uMax,
            double scaleFt)
        {
            List<Grid> allGrids = new FilteredElementCollector(doc)
                .OfClass(typeof(Grid))
                .Cast<Grid>()
                .Where(g => !g.ViewSpecific && g.Curve is Line && !IsExtraUnusedGridName(g.Name))
                .ToList();

            if (allGrids.Count == 0) return [];

            XYZ viewDir = view.ViewDirection.Normalize();
            double toleranceFt = 3.0;
            List<(double U, string Name, Grid Grid)> intersecting = [];

            foreach (Grid g in allGrids)
            {
                if (g.Curve is not Line gLine) continue;
                XYZ p1 = gLine.GetEndPoint(0);
                XYZ p2 = gLine.GetEndPoint(1);
                XYZ vLine = p2 - p1;
                double denom = vLine.DotProduct(viewDir);

                if (Math.Abs(denom) > 0.15)
                {
                    double tParam = (origin - p1).DotProduct(viewDir) / denom;
                    XYZ pInt = p1 + (tParam * vLine);
                    double u = (pInt - origin).DotProduct(rightDir);

                    if (u >= uMin - toleranceFt && u <= uMax + toleranceFt)
                    {
                        intersecting.Add((u, g.Name, g));
                    }
                }
            }

            if (intersecting.Count == 0) return [];

            var sorted = intersecting.OrderBy(x => x.U).ToList();
            double minSpacingFt = Math.Max(400.0 * MmToFeet, 8.2 * scaleFt);
            List<GostGridItem> result = [];

            for (int i = 0; i < sorted.Count; i++)
            {
                bool isFirst = i == 0;
                bool isLast = i == sorted.Count - 1;

                if (isFirst)
                {
                    result.Add(new GostGridItem(sorted[i].U, sorted[i].Name));
                }
                else if (isLast)
                {
                    if (result.Count > 1 && Math.Abs(sorted[i].U - result[^1].U) < minSpacingFt)
                        result[^1] = new GostGridItem(sorted[i].U, sorted[i].Name);
                    else if (Math.Abs(sorted[i].U - result[^1].U) >= DuplicateGridThresholdFt)
                        result.Add(new GostGridItem(sorted[i].U, sorted[i].Name));
                }
                else
                {
                    double distFromPrev = Math.Abs(sorted[i].U - result[^1].U);
                    double distToLast = Math.Abs(sorted[^1].U - sorted[i].U);
                    if (distFromPrev >= minSpacingFt && distToLast >= minSpacingFt)
                    {
                        result.Add(new GostGridItem(sorted[i].U, sorted[i].Name));
                    }
                }
            }

            return result;
        }

        private static void HideUnusedGridsInSectionOrElevation(
            Document doc,
            ViewSection vs,
            List<Grid> allGrids,
            BoundingBoxXYZ buildingWorldBox)
        {
            XYZ rightDir = vs.RightDirection.Normalize();
            XYZ origin = vs.Origin;

            XYZ wMin = buildingWorldBox.Min;
            XYZ wMax = buildingWorldBox.Max;
            XYZ[] corners =
            [
                new XYZ(wMin.X, wMin.Y, wMin.Z), new XYZ(wMax.X, wMin.Y, wMin.Z),
                new XYZ(wMax.X, wMax.Y, wMin.Z), new XYZ(wMin.X, wMax.Y, wMin.Z),
                new XYZ(wMin.X, wMin.Y, wMax.Z), new XYZ(wMax.X, wMin.Y, wMax.Z),
                new XYZ(wMax.X, wMax.Y, wMax.Z), new XYZ(wMin.X, wMax.Y, wMax.Z)
            ];

            double uMin = double.MaxValue, uMax = double.MinValue;
            foreach (XYZ corner in corners)
            {
                double u = (corner - origin).DotProduct(rightDir);
                uMin = Math.Min(uMin, u);
                uMax = Math.Max(uMax, u);
            }

            int scale = Math.Max(1, vs.Scale);
            List<GostGridItem> usedInSec = GetUsedGridsForSectionOrElevation(doc, vs, origin, rightDir, uMin, uMax, scale * MmToFeet);
            HashSet<string> allowedNames = usedInSec.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            List<ElementId> toHide = [];
            foreach (Grid g in allGrids)
            {
                if (!allowedNames.Contains(g.Name) && !g.IsHidden(vs) && g.CanBeHidden(vs))
                {
                    toHide.Add(g.Id);
                }
            }

            if (toHide.Count > 0)
            {
                try { vs.HideElements(toHide); } catch { }
            }
        }

        private static bool EvaluateGridUsage(
            Line gridLine,
            bool isVertical,
            double coord,
            BoundingBoxXYZ? bBox,
            List<Wall> walls,
            List<Element> columns,
            List<Element> beams,
            List<Element> slabs,
            out double minAlignErrorFt)
        {
            minAlignErrorFt = double.MaxValue;

            if (bBox != null)
            {
                double bTolFt = 900.0 * MmToFeet;
                if (isVertical)
                {
                    if (coord < bBox.Min.X - bTolFt || coord > bBox.Max.X + bTolFt) return false;
                }
                else
                {
                    if (coord < bBox.Min.Y - bTolFt || coord > bBox.Max.Y + bTolFt) return false;
                }

                double outerEdgeTolFt = 850.0 * MmToFeet;
                double minEdge = isVertical ? bBox.Min.X : bBox.Min.Y;
                double maxEdge = isVertical ? bBox.Max.X : bBox.Max.Y;
                double dOuter = Math.Min(Math.Abs(coord - minEdge), Math.Abs(coord - maxEdge));
                if (dOuter <= outerEdgeTolFt)
                {
                    minAlignErrorFt = Math.Min(minAlignErrorFt, dOuter * 0.5);
                }
            }

            double wallTolFt = 750.0 * MmToFeet;
            double colTolFt = 750.0 * MmToFeet;
            double slabTolFt = 650.0 * MmToFeet;

            foreach (Wall w in walls)
            {
                double halfThick = 0.0;
                try { halfThick = w.Width * 0.5; } catch { }

                if (w.Location is LocationCurve { Curve: Line wLine })
                {
                    XYZ wp0 = wLine.GetEndPoint(0);
                    XYZ wp1 = wLine.GetEndPoint(1);
                    XYZ wDir = FlattenDir(wp1 - wp0);
                    bool wallIsVertical = Math.Abs(wDir.Y) >= Math.Abs(wDir.X);
                    if (wallIsVertical == isVertical)
                    {
                        double wCoord = isVertical ? (wp0.X + wp1.X) * 0.5 : (wp0.Y + wp1.Y) * 0.5;
                        double dFace = Math.Max(0.0, Math.Abs(wCoord - coord) - halfThick);
                        if (dFace <= wallTolFt) minAlignErrorFt = Math.Min(minAlignErrorFt, dFace);
                    }
                    else if (wLine.Length >= 800.0 * MmToFeet)
                    {
                        double c0 = isVertical ? wp0.X : wp0.Y;
                        double c1 = isVertical ? wp1.X : wp1.Y;
                        double dEnd = Math.Min(Math.Abs(c0 - coord), Math.Abs(c1 - coord));
                        if (dEnd <= 550.0 * MmToFeet) minAlignErrorFt = Math.Min(minAlignErrorFt, dEnd);
                    }
                }

                BoundingBoxXYZ? wb = w.get_BoundingBox(null);
                if (wb != null)
                {
                    double cMin = isVertical ? wb.Min.X : wb.Min.Y;
                    double cMax = isVertical ? wb.Max.X : wb.Max.Y;
                    double d = Math.Min(Math.Abs(cMin - coord), Math.Abs(cMax - coord));
                    if (d <= wallTolFt) minAlignErrorFt = Math.Min(minAlignErrorFt, d);
                }
            }

            foreach (Element col in columns)
            {
                XYZ? colPt = col.Location is LocationPoint lp ? lp.Point : null;
                if (colPt == null)
                {
                    BoundingBoxXYZ? cb = col.get_BoundingBox(null);
                    if (cb != null) colPt = (cb.Min + cb.Max) * 0.5;
                }
                if (colPt != null)
                {
                    double d = Math.Abs((isVertical ? colPt.X : colPt.Y) - coord);
                    if (d <= colTolFt) minAlignErrorFt = Math.Min(minAlignErrorFt, d);
                }
            }

            foreach (Element beam in beams)
            {
                if (beam.Location is LocationCurve { Curve: Line bLine })
                {
                    XYZ bp0 = bLine.GetEndPoint(0);
                    XYZ bp1 = bLine.GetEndPoint(1);
                    XYZ bDir = FlattenDir(bp1 - bp0);
                    if ((Math.Abs(bDir.Y) >= Math.Abs(bDir.X)) == isVertical)
                    {
                        double bCoord = isVertical ? (bp0.X + bp1.X) * 0.5 : (bp0.Y + bp1.Y) * 0.5;
                        double d = Math.Abs(bCoord - coord);
                        if (d <= wallTolFt) minAlignErrorFt = Math.Min(minAlignErrorFt, d);
                    }
                }
            }

            foreach (Element slab in slabs)
            {
                BoundingBoxXYZ? sb = slab.get_BoundingBox(null);
                if (sb != null)
                {
                    double sMin = isVertical ? sb.Min.X : sb.Min.Y;
                    double sMax = isVertical ? sb.Max.X : sb.Max.Y;
                    double d = Math.Min(Math.Abs(sMin - coord), Math.Abs(sMax - coord));
                    if (d <= slabTolFt) minAlignErrorFt = Math.Min(minAlignErrorFt, d);
                }
            }

            return minAlignErrorFt <= wallTolFt;
        }

        private static List<GridCandidate> FilterAndDeduplicateGrids(
            List<GridCandidate> candidates,
            double? minBuildingBound,
            double? maxBuildingBound,
            double duplicateThresholdFt)
        {
            if (candidates.Count == 0) return [];

            var sortedAll = candidates.OrderBy(c => c.Coord).ToList();
            var used = sortedAll.Where(c => c.IsUsed).ToList();

            if (minBuildingBound.HasValue && maxBuildingBound.HasValue && sortedAll.Count >= 2)
            {
                double minB = minBuildingBound.Value - (1500.0 * MmToFeet);
                double maxB = maxBuildingBound.Value + (1500.0 * MmToFeet);
                var withinFloor = sortedAll.Where(c => c.Coord >= minB && c.Coord <= maxB).ToList();

                if (withinFloor.Count >= 2)
                {
                    GridCandidate firstFloorGrid = withinFloor.First();
                    GridCandidate lastFloorGrid = withinFloor.Last();
                    if (!used.Any(u => u.Grid.Id == firstFloorGrid.Grid.Id)) used.Insert(0, firstFloorGrid);
                    if (!used.Any(u => u.Grid.Id == lastFloorGrid.Grid.Id)) used.Add(lastFloorGrid);
                    used = used.OrderBy(c => c.Coord).ToList();
                }
            }

            if (used.Count < 2 && sortedAll.Count >= 2)
            {
                used = [sortedAll.First(), sortedAll.Last()];
            }

            if (used.Count <= 1) return used;

            List<GridCandidate> deduplicated = [];
            for (int i = 0; i < used.Count; i++)
            {
                GridCandidate cand = used[i];
                bool isFirst = i == 0;
                bool isLast = i == used.Count - 1;

                if (deduplicated.Count == 0 || isFirst)
                {
                    deduplicated.Add(cand);
                    continue;
                }

                GridCandidate prev = deduplicated[^1];
                if (Math.Abs(cand.Coord - prev.Coord) < duplicateThresholdFt)
                {
                    if (isLast)
                    {
                        if (deduplicated.Count > 1) deduplicated[^1] = cand;
                        else deduplicated.Add(cand);
                    }
                    else if (deduplicated.Count > 1 && cand.AlignmentErrorFt < prev.AlignmentErrorFt)
                    {
                        deduplicated[^1] = cand;
                    }
                }
                else
                {
                    deduplicated.Add(cand);
                }
            }

            return deduplicated;
        }

        private static BoundingBoxXYZ ComputeViewBuildingBoundingBox(
            View view,
            List<Wall> viewWalls,
            List<Element> viewColumns,
            List<Element> viewBeams,
            List<Element> viewSlabs,
            BoundingBoxXYZ fallbackWorldBox)
        {
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            bool found = false;

            void ExpandByElements(IEnumerable<Element> elems)
            {
                foreach (Element el in elems)
                {
                    BoundingBoxXYZ? bb = el.get_BoundingBox(null) ?? el.get_BoundingBox(view);
                    if (bb == null) continue;
                    minX = Math.Min(minX, bb.Min.X); minY = Math.Min(minY, bb.Min.Y); minZ = Math.Min(minZ, bb.Min.Z);
                    maxX = Math.Max(maxX, bb.Max.X); maxY = Math.Max(maxY, bb.Max.Y); maxZ = Math.Max(maxZ, bb.Max.Z);
                    found = true;
                }
            }

            ExpandByElements(viewWalls);
            ExpandByElements(viewColumns);
            ExpandByElements(viewBeams);
            ExpandByElements(viewSlabs);

            if (!found || maxX - minX < 1.0 || maxY - minY < 1.0)
            {
                return fallbackWorldBox;
            }

            return new BoundingBoxXYZ
            {
                Min = new XYZ(minX, minY, minZ),
                Max = new XYZ(maxX, maxY, maxZ)
            };
        }

        public static void CleanPreviousPlanAxisDimensions(Document doc, ViewPlan planView)
        {
            try
            {
                List<ElementId> toDelete = [];

                // 1. Удаляем прошлые нативные ГОСТ-размеры плагина (только наших выделенных типов!)
                var dims = new FilteredElementCollector(doc, planView.Id)
                    .OfClass(typeof(Dimension))
                    .Cast<Dimension>()
                    .ToList();

                foreach (Dimension dim in dims)
                {
                    string dtName = dim.DimensionType?.Name ?? string.Empty;
                    if (dtName.Equals(GostLinearDimTypeName, StringComparison.OrdinalIgnoreCase) ||
                        dtName.Equals(GostAngularDimTypeName, StringComparison.OrdinalIgnoreCase))
                    {
                        toDelete.Add(dim.Id);
                    }
                }

                // 2. Удаляем старые (легаси) 2D текстовые подписи размеров осей
                var notes = new FilteredElementCollector(doc, planView.Id)
                    .OfClass(typeof(TextNote))
                    .Cast<TextNote>()
                    .ToList();

                foreach (TextNote note in notes)
                {
                    TextNoteType? tType = doc.GetElement(note.GetTypeId()) as TextNoteType;
                    string typeName = tType?.Name ?? string.Empty;
                    string text = note.Text?.Trim() ?? string.Empty;

                    bool isGostDimNote =
                        typeName.Equals("ГОСТ_РазмерОсей_2.5мм", StringComparison.OrdinalIgnoreCase) ||
                        typeName.StartsWith("АР_ГОСТ_", StringComparison.OrdinalIgnoreCase) ||
                        (typeName.Contains("Размер", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(text, @"^\d{3,6}$"));

                    if (isGostDimNote)
                    {
                        toDelete.Add(note.Id);
                    }
                }

                // 3. Удаляем старые (легаси) 2D-линии детализации, оставшиеся от старой версии плагина
                var curves = new FilteredElementCollector(doc, planView.Id)
                    .OfClass(typeof(CurveElement))
                    .Cast<CurveElement>()
                    .ToList();

                foreach (CurveElement ce in curves)
                {
                    string styleName = ce.LineStyle?.Name ?? string.Empty;
                    if (styleName.StartsWith("АР_ГОСТ_", StringComparison.OrdinalIgnoreCase))
                    {
                        toDelete.Add(ce.Id);
                        continue;
                    }

                    // Также удаляем 2D-линии, явно помеченные тегом GostAxisDimTag в комментариях
                    string comment = ce.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? string.Empty;
                    if (comment.Contains(GostAxisDimTag, StringComparison.OrdinalIgnoreCase))
                    {
                        toDelete.Add(ce.Id);
                    }
                }

                if (toDelete.Count > 0)
                {
                    doc.Delete(toDelete);
                }
            }
            catch { }
        }

        #endregion
    }
}
