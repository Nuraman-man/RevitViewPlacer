using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    /// <summary>
    /// Единый источник геометрии плавных проездов, концентрических поворотов (R_вн = 3 м, R_нар = 9 м)
    /// и плавных раструбов примыканий въездов для WPF-редактора генплана и 3D-генератора Revit.
    /// Обеспечивает 1:1 совпадение превью в редакторе и итоговой 3D-модели в проекте.
    /// </summary>
    internal static class SiteRoadGeometryHelper
    {
        public const double BlindAreaOffsetM = 1.5;
        public const double RoadWidthM = 6.0;
        public const double RoadOuterOffsetM = BlindAreaOffsetM + RoadWidthM; // 7.5 м
        public const double CurbWidthM = 0.18;
        public const double DefaultInnerTurnRadiusM = 3.0;  // Внутренний радиус поворота (СП РК)
        public const double DefaultDrivewayFlareRadiusM = 4.0; // Радиус раструба примыкания въезда

        private const double MetersToFeet = 1.0 / 0.3048;

        /// <summary>
        /// Вычисляет согласованные концентрические радиусы скругления 4 колец вокруг здания,
        /// гарантирующие постоянную ширину проезда 6.0 м на всех поворотах и отсутствие самопересечений.
        /// </summary>
        public static (double RCurbInnerM, double RBlindM, double RRoadOuterM, double RCurbOuterM)
            ComputeConcentricCornerRadiiM(double buildingWidthM, double buildingLengthM)
        {
            double minDim = Math.Min(Math.Max(1.0, buildingWidthM), Math.Max(1.0, buildingLengthM));
            // Обеспечиваем минимум 1.2 м прямого участка между скруглениями и запас от углов здания
            double maxSafeRBlind = Math.Max(1.5, ((minDim + (2.0 * BlindAreaOffsetM)) * 0.42));
            double rBlind = Math.Clamp(DefaultInnerTurnRadiusM, 1.5, maxSafeRBlind);
            double rCurbInner = Math.Max(0.45, rBlind - CurbWidthM);
            double rRoadOuter = rBlind + RoadWidthM;
            double rCurbOuter = rRoadOuter + CurbWidthM;
            return (rCurbInner, rBlind, rRoadOuter, rCurbOuter);
        }

        /// <summary>
        /// Строит скруглённый прямоугольник в метрах (CCW) для WPF-редактора и расчёта площадей.
        /// </summary>
        public static List<Point2D> BuildRoundedRectPointsM(
            double minX,
            double minY,
            double maxX,
            double maxY,
            double radiusM,
            int arcSegmentsPerCorner = 10)
        {
            double w = maxX - minX;
            double h = maxY - minY;
            if (w <= 1e-4 || h <= 1e-4)
            {
                return [new Point2D(minX, minY), new Point2D(maxX, minY), new Point2D(maxX, maxY), new Point2D(minX, maxY)];
            }

            double r = Math.Clamp(radiusM, 0.0, Math.Min(w, h) * 0.46);
            if (r < 0.05)
            {
                return [new Point2D(minX, minY), new Point2D(maxX, minY), new Point2D(maxX, maxY), new Point2D(minX, maxY)];
            }

            int segs = Math.Max(4, arcSegmentsPerCorner);
            List<Point2D> pts = new(segs * 4 + 4);

            // 4 центра дуг в порядке CCW: SE, NE, NW, SW
            (double cx, double cy, double startAng, double endAng)[] corners =
            [
                (maxX - r, minY + r, -Math.PI * 0.5, 0.0),
                (maxX - r, maxY - r, 0.0, Math.PI * 0.5),
                (minX + r, maxY - r, Math.PI * 0.5, Math.PI),
                (minX + r, minY + r, Math.PI, Math.PI * 1.5)
            ];

            foreach (var c in corners)
            {
                for (int i = 0; i <= segs; i++)
                {
                    double t = (double)i / segs;
                    double ang = c.startAng + ((c.endAng - c.startAng) * t);
                    Point2D p = new(c.cx + (r * Math.Cos(ang)), c.cy + (r * Math.Sin(ang)));
                    if (pts.Count == 0 || Dist2D(pts[^1], p) > 1e-4)
                    {
                        pts.Add(p);
                    }
                }
            }

            if (pts.Count > 2 && Dist2D(pts[0], pts[^1]) <= 1e-4)
            {
                pts.RemoveAt(pts.Count - 1);
            }

            return pts;
        }

        /// <summary>
        /// Строит точный CCW CurveLoop с истинными касательными дугами Revit (Arc.Create) по 4 углам.
        /// </summary>
        public static CurveLoop BuildRoundedRectLoopFt(
            double minX,
            double minY,
            double maxX,
            double maxY,
            double radiusFt,
            double z)
        {
            double w = maxX - minX;
            double h = maxY - minY;
            double r = Math.Clamp(radiusFt, 0.0, Math.Min(w, h) * 0.45);

            if (r < 0.15)
            {
                return BuildSharpRectLoopFt(minX, minY, maxX, maxY, z);
            }

            // 8 точек касания в порядке CCW
            XYZ p0 = new(minX + r, minY, z);
            XYZ p1 = new(maxX - r, minY, z);
            XYZ p2 = new(maxX, minY + r, z);
            XYZ p3 = new(maxX, maxY - r, z);
            XYZ p4 = new(maxX - r, maxY, z);
            XYZ p5 = new(minX + r, maxY, z);
            XYZ p6 = new(minX, maxY - r, z);
            XYZ p7 = new(minX, minY + r, z);

            double diag = r * (1.0 - (Math.Sqrt(2.0) * 0.5));
            XYZ mSE = new(maxX - diag, minY + diag, z);
            XYZ mNE = new(maxX - diag, maxY - diag, z);
            XYZ mNW = new(minX + diag, maxY - diag, z);
            XYZ mSW = new(minX + diag, minY + diag, z);

            CurveLoop loop = new();
            if (p0.DistanceTo(p1) > 0.02) loop.Append(Line.CreateBound(p0, p1));
            loop.Append(Arc.Create(p1, p2, mSE));
            if (p2.DistanceTo(p3) > 0.02) loop.Append(Line.CreateBound(p2, p3));
            loop.Append(Arc.Create(p3, p4, mNE));
            if (p4.DistanceTo(p5) > 0.02) loop.Append(Line.CreateBound(p4, p5));
            loop.Append(Arc.Create(p5, p6, mNW));
            if (p6.DistanceTo(p7) > 0.02) loop.Append(Line.CreateBound(p6, p7));
            loop.Append(Arc.Create(p7, p0, mSW));

            if (!loop.IsCounterclockwise(XYZ.BasisZ))
            {
                loop.Flip();
            }

            return loop;
        }

        /// <summary>
        /// Строит скруглённый полигон в метрах (CCW) из произвольного замкнутого многоугольника,
        /// скругляя все острые и прямые углы касательными дугами заданного радиуса.
        /// </summary>
        public static List<Point2D> BuildFilletedPolygonPointsM(
            IReadOnlyList<Point2D> sourcePoints,
            double filletRadiusM,
            int arcSegmentsPerCorner = 6)
        {
            List<Point2D> clean = CleanPolygonPoints2D(sourcePoints);
            if (clean.Count < 3 || filletRadiusM < 0.05) return clean;

            if (SignedArea2D(clean) < 0)
            {
                clean.Reverse();
            }

            int n = clean.Count;
            List<Point2D> result = [];
            int segs = Math.Max(3, arcSegmentsPerCorner);

            for (int i = 0; i < n; i++)
            {
                Point2D prev = clean[(i - 1 + n) % n];
                Point2D curr = clean[i];
                Point2D next = clean[(i + 1) % n];

                double dx1 = prev.X - curr.X, dy1 = prev.Y - curr.Y;
                double dx2 = next.X - curr.X, dy2 = next.Y - curr.Y;
                double l1 = Hypot(dx1, dy1);
                double l2 = Hypot(dx2, dy2);
                if (l1 < 0.1 || l2 < 0.1)
                {
                    result.Add(curr);
                    continue;
                }

                double ux1 = dx1 / l1, uy1 = dy1 / l1;
                double ux2 = dx2 / l2, uy2 = dy2 / l2;
                double dot = Math.Clamp((ux1 * ux2) + (uy1 * uy2), -1.0, 1.0);
                double angle = Math.Acos(dot); // Внутренний угол в вершине (0..PI)

                // Почти коллинеарный угол — не скругляем
                if (angle > Math.PI - 0.08 || angle < 0.18)
                {
                    result.Add(curr);
                    continue;
                }

                double tanHalf = Math.Tan(angle * 0.5);
                if (tanHalf < 1e-4)
                {
                    result.Add(curr);
                    continue;
                }

                double maxTrim = Math.Min(l1, l2) * 0.42;
                double trim = Math.Min(filletRadiusM / tanHalf, maxTrim);
                double actualR = trim * tanHalf;
                if (actualR < 0.08 || trim < 0.08)
                {
                    result.Add(curr);
                    continue;
                }

                Point2D t1 = new(curr.X + (ux1 * trim), curr.Y + (uy1 * trim));
                Point2D t2 = new(curr.X + (ux2 * trim), curr.Y + (uy2 * trim));

                // Биссектриса угла направлена внутрь дуги
                double bx = ux1 + ux2, by = uy1 + uy2;
                double bLen = Hypot(bx, by);
                if (bLen < 1e-5)
                {
                    result.Add(curr);
                    continue;
                }

                double centerDist = actualR / Math.Sin(angle * 0.5);
                double cx = curr.X + ((bx / bLen) * centerDist);
                double cy = curr.Y + ((by / bLen) * centerDist);

                double aStart = Math.Atan2(t1.Y - cy, t1.X - cx);
                double aEnd = Math.Atan2(t2.Y - cy, t2.X - cx);

                // Кратчайшая дуга между aStart и aEnd
                double delta = aEnd - aStart;
                while (delta > Math.PI) delta -= 2.0 * Math.PI;
                while (delta < -Math.PI) delta += 2.0 * Math.PI;

                for (int s = 0; s <= segs; s++)
                {
                    double a = aStart + (delta * s / segs);
                    Point2D p = new(cx + (actualR * Math.Cos(a)), cy + (actualR * Math.Sin(a)));
                    if (result.Count == 0 || Dist2D(result[^1], p) > 1e-3)
                    {
                        result.Add(p);
                    }
                }
            }

            if (result.Count > 2 && Dist2D(result[0], result[^1]) <= 1e-3)
            {
                result.RemoveAt(result.Count - 1);
            }

            return result.Count >= 3 ? result : clean;
        }

        /// <summary>
        /// Строит скруглённый CurveLoop в футах с истинными дугами Arc.Create по всем углам полигона.
        /// Безопасно откатывается к линейному полигону при вырожденных сегментах.
        /// </summary>
        public static CurveLoop BuildFilletedLoopFt(IReadOnlyList<XYZ> verticesFt, double filletRadiusFt, double z)
        {
            List<XYZ> clean = [];
            foreach (XYZ p in verticesFt)
            {
                XYZ flat = new(p.X, p.Y, z);
                if (clean.Count == 0 || clean[^1].DistanceTo(flat) > 0.05)
                {
                    clean.Add(flat);
                }
            }
            if (clean.Count > 2 && clean[0].DistanceTo(clean[^1]) <= 0.05)
            {
                clean.RemoveAt(clean.Count - 1);
            }
            if (clean.Count < 3) return new CurveLoop();

            // Убеждаемся в CCW
            double area2 = 0.0;
            for (int i = 0; i < clean.Count; i++)
            {
                XYZ a = clean[i];
                XYZ b = clean[(i + 1) % clean.Count];
                area2 += (a.X * b.Y) - (b.X * a.Y);
            }
            if (area2 < 0) clean.Reverse();

            if (filletRadiusFt < 0.15)
            {
                return BuildSharpLoopFt(clean, z);
            }

            try
            {
                int n = clean.Count;
                var corners = new (bool HasArc, XYZ T1, XYZ T2, XYZ Mid, XYZ Corner)[n];

                for (int i = 0; i < n; i++)
                {
                    XYZ prev = clean[(i - 1 + n) % n];
                    XYZ curr = clean[i];
                    XYZ next = clean[(i + 1) % n];

                    XYZ v1 = prev - curr;
                    XYZ v2 = next - curr;
                    double l1 = v1.GetLength();
                    double l2 = v2.GetLength();
                    if (l1 < 0.25 || l2 < 0.25)
                    {
                        corners[i] = (false, curr, curr, curr, curr);
                        continue;
                    }

                    XYZ u1 = v1.Normalize();
                    XYZ u2 = v2.Normalize();
                    double dot = Math.Clamp(u1.DotProduct(u2), -1.0, 1.0);
                    double angle = Math.Acos(dot);

                    if (angle > Math.PI - 0.08 || angle < 0.20)
                    {
                        corners[i] = (false, curr, curr, curr, curr);
                        continue;
                    }

                    double tanHalf = Math.Tan(angle * 0.5);
                    double maxTrim = Math.Min(l1, l2) * 0.42;
                    double trim = Math.Min(filletRadiusFt / tanHalf, maxTrim);
                    double actualR = trim * tanHalf;
                    if (actualR < 0.15 || trim < 0.15)
                    {
                        corners[i] = (false, curr, curr, curr, curr);
                        continue;
                    }

                    XYZ t1 = curr + (u1 * trim);
                    XYZ t2 = curr + (u2 * trim);
                    XYZ bis = (u1 + u2);
                    if (bis.GetLength() < 1e-5)
                    {
                        corners[i] = (false, curr, curr, curr, curr);
                        continue;
                    }
                    bis = bis.Normalize();
                    double centerDist = actualR / Math.Sin(angle * 0.5);
                    XYZ arcCenter = curr + (bis * centerDist);
                    XYZ midPt = arcCenter - (bis * actualR);

                    if (t1.DistanceTo(t2) < 0.08 || t1.DistanceTo(midPt) < 0.04 || t2.DistanceTo(midPt) < 0.04)
                    {
                        corners[i] = (false, curr, curr, curr, curr);
                        continue;
                    }

                    corners[i] = (true, t1, t2, midPt, curr);
                }

                CurveLoop loop = new();
                for (int i = 0; i < n; i++)
                {
                    var curr = corners[i];
                    var next = corners[(i + 1) % n];

                    if (curr.HasArc)
                    {
                        loop.Append(Arc.Create(curr.T1, curr.T2, curr.Mid));
                    }

                    XYZ segStart = curr.HasArc ? curr.T2 : curr.Corner;
                    XYZ segEnd = next.HasArc ? next.T1 : next.Corner;
                    if (segStart.DistanceTo(segEnd) > 0.015)
                    {
                        loop.Append(Line.CreateBound(segStart, segEnd));
                    }
                }

                if (!loop.IsOpen() && loop.NumberOfCurves() >= 3)
                {
                    if (!loop.IsCounterclockwise(XYZ.BasisZ)) loop.Flip();
                    return loop;
                }
            }
            catch
            {
                // Fallback ниже
            }

            return BuildSharpLoopFt(clean, z);
        }

        /// <summary>
        /// Строит плавный раструбный въезд (bell-mouth T-junction) в метрах для WPF-превью:
        /// прямой проезд с плавными вогнутыми скруглениями (раструбами R = flareRadiusM) в месте примыкания
        /// к кольцевому проезду и плавным расширением к улице.
        /// </summary>
        /// <param name="side">Сторона кольцевого проезда: 0=South, 1=North, 2=West, 3=East</param>
        public static List<Point2D> BuildFlaredDrivewayPointsM(
            int side,
            double centerAlongM,
            double widthM,
            double ringEdgeM,
            double outerEdgeM,
            double ringMinAlongM,
            double ringMaxAlongM,
            double ringFlareM = DefaultDrivewayFlareRadiusM,
            double streetFlareM = 2.5,
            int arcSegments = 8)
        {
            double halfW = widthM * 0.5;
            double span = Math.Abs(outerEdgeM - ringEdgeM);
            if (span < 0.5) return [];

            // Ограничиваем радиус раструба, чтобы не выходил за пределы прямолинейного участка кольца
            double availLeft = Math.Max(0.0, (centerAlongM - halfW) - ringMinAlongM);
            double availRight = Math.Max(0.0, ringMaxAlongM - (centerAlongM + halfW));
            double rRingL = Math.Clamp(ringFlareM, 0.0, Math.Min(span * 0.45, availLeft));
            double rRingR = Math.Clamp(ringFlareM, 0.0, Math.Min(span * 0.45, availRight));
            double rStreet = Math.Clamp(streetFlareM, 0.0, span * 0.30);

            // Строим в локальной системе: u — поперёк проезда (0 = центр), v — от ringEdge (0) наружу к улице (span)
            // Заходим внутрь кольца на 0.45 м для бесшовного слияния с асфальтом кольца
            const double overlapM = 0.45;
            List<(double u, double v)> local = [];

            // 1. Внутренняя кромка (внутри кольцевого проезда, справа налево -> в конце замкнётся)
            // Обходим по часовой/против часовой в (u, v):
            // Старт: (-halfW - rRingL, -overlapM) -> (+halfW + rRingR, -overlapM)
            local.Add((-halfW - rRingL, -overlapM));
            local.Add((halfW + rRingR, -overlapM));
            local.Add((halfW + rRingR, 0.0));

            // 2. Правая вогнутая дуга раструба у кольца: центр (halfW + rRingR, rRingR)
            // от угла -PI/2 (halfW + rRingR, 0) до PI (halfW, rRingR)
            if (rRingR > 0.2)
            {
                double cx = halfW + rRingR;
                double cy = rRingR;
                for (int i = 1; i <= arcSegments; i++)
                {
                    double ang = (-Math.PI * 0.5) - (Math.PI * 0.5 * i / arcSegments); // -90° -> -180°
                    local.Add((cx + (rRingR * Math.Cos(ang)), cy + (rRingR * Math.Sin(ang))));
                }
            }
            else
            {
                local.Add((halfW, 0.0));
            }

            // 3. Правая дуга у границы улицы (лёгкий раструб наружу)
            if (rStreet > 0.2)
            {
                double cx = halfW + rStreet;
                double cy = span - rStreet;
                for (int i = 0; i <= arcSegments; i++)
                {
                    double ang = Math.PI - (Math.PI * 0.5 * i / arcSegments); // 180° -> 90°
                    local.Add((cx + (rStreet * Math.Cos(ang)), cy + (rStreet * Math.Sin(ang))));
                }
            }
            else
            {
                local.Add((halfW, span));
            }

            // 4. Левая дуга у границы улицы
            if (rStreet > 0.2)
            {
                double cx = -halfW - rStreet;
                double cy = span - rStreet;
                for (int i = 0; i <= arcSegments; i++)
                {
                    double ang = (Math.PI * 0.5) - (Math.PI * 0.5 * i / arcSegments); // 90° -> 0°
                    local.Add((cx + (rStreet * Math.Cos(ang)), cy + (rStreet * Math.Sin(ang))));
                }
            }
            else
            {
                local.Add((-halfW, span));
            }

            // 5. Левая вогнутая дуга раструба у кольца: центр (-halfW - rRingL, rRingL)
            // от угла 0 (-halfW, rRingL) до -PI/2 (-halfW - rRingL, 0)
            if (rRingL > 0.2)
            {
                double cx = -halfW - rRingL;
                double cy = rRingL;
                for (int i = 0; i <= arcSegments; i++)
                {
                    double ang = 0.0 - (Math.PI * 0.5 * i / arcSegments); // 0° -> -90°
                    local.Add((cx + (rRingL * Math.Cos(ang)), cy + (rRingL * Math.Sin(ang))));
                }
            }
            else
            {
                local.Add((-halfW, 0.0));
            }

            // Переводим (u, v) в мировые координаты (X, Y) по стороне примыкания
            List<Point2D> world = new(local.Count);
            foreach (var (u, v) in local)
            {
                Point2D pt = side switch
                {
                    0 => new Point2D(centerAlongM + u, ringEdgeM - v), // South (v идёт вниз)
                    1 => new Point2D(centerAlongM + u, ringEdgeM + v), // North (v идёт вверх)
                    2 => new Point2D(ringEdgeM - v, centerAlongM + u), // West  (v идёт влево)
                    _ => new Point2D(ringEdgeM + v, centerAlongM + u)  // East  (v идёт вправо)
                };
                if (world.Count == 0 || Dist2D(world[^1], pt) > 1e-3)
                {
                    world.Add(pt);
                }
            }

            if (world.Count > 2 && Dist2D(world[0], world[^1]) <= 1e-3)
            {
                world.RemoveAt(world.Count - 1);
            }

            if (SignedArea2D(world) < 0) world.Reverse();
            return world;
        }

        /// <summary>
        /// Строит плавный CurveLoop раструбного въезда в футах для Revit 3D-экструзии.
        /// </summary>
        public static CurveLoop BuildFlaredDrivewayLoopFt(
            int side,
            double centerAlongFt,
            double widthFt,
            double ringEdgeFt,
            double outerEdgeFt,
            double ringMinAlongFt,
            double ringMaxAlongFt,
            double z,
            double ringFlareFt = DefaultDrivewayFlareRadiusM * MetersToFeet,
            double streetFlareFt = 2.5 * MetersToFeet)
        {
            const double ftToM = 0.3048;
            List<Point2D> ptsM = BuildFlaredDrivewayPointsM(
                side,
                centerAlongFt * ftToM,
                widthFt * ftToM,
                ringEdgeFt * ftToM,
                outerEdgeFt * ftToM,
                ringMinAlongFt * ftToM,
                ringMaxAlongFt * ftToM,
                ringFlareFt * ftToM,
                streetFlareFt * ftToM,
                arcSegments: 10);

            List<XYZ> ptsFt = ptsM.Select(p => new XYZ(p.X * MetersToFeet, p.Y * MetersToFeet, z)).ToList();
            return BuildSharpLoopFt(ptsFt, z);
        }

        /// <summary>
        /// По заданному полигону проезда определяет, примыкает ли он к одной из 4 сторон кольцевого проезда,
        /// и если да — автоматически продлевает его до кольца (убирая зазоры!) и добавляет плавные раструбы примыкания!
        /// Иначе возвращает плавно скруглённый полигон.
        /// </summary>
        public static List<Point2D> SmoothOrFlareAsphaltZoneM(
            IReadOnlyList<Point2D> rawPointsM,
            double ringMinX,
            double ringMinY,
            double ringMaxX,
            double ringMaxY,
            double cornerRadiusM)
        {
            if (rawPointsM == null || rawPointsM.Count < 3) return [];

            // Проверяем, похож ли полигон на осевой въезд (прямоугольник шириной 3.5..9.5 м, примыкающий к кольцу с допуском до 2.5 м)
            if (rawPointsM.Count == 4)
            {
                double minX = rawPointsM.Min(p => p.X);
                double maxX = rawPointsM.Max(p => p.X);
                double minY = rawPointsM.Min(p => p.Y);
                double maxY = rawPointsM.Max(p => p.Y);
                double w = maxX - minX;
                double h = maxY - minY;
                double polyArea = Math.Abs(SignedArea2D(rawPointsM));
                bool isAxisRect = Math.Abs(polyArea - (w * h)) < Math.Max(0.5, w * h * 0.08);

                if (isAxisRect)
                {
                    double straightMinX = ringMinX + cornerRadiusM;
                    double straightMaxX = ringMaxX - cornerRadiusM;
                    double straightMinY = ringMinY + cornerRadiusM;
                    double straightMaxY = ringMaxY - cornerRadiusM;

                    // Южный въезд (ниже кольца, вертикальный)
                    if (w >= 3.0 && w <= 10.0 && h >= 4.0 && maxY <= ringMinY + 2.0 && maxY >= ringMinY - 3.0 && minY < ringMinY - 3.0)
                    {
                        double cx = Math.Clamp((minX + maxX) * 0.5, straightMinX + (w * 0.5), straightMaxX - (w * 0.5));
                        if (straightMaxX - straightMinX >= w)
                        {
                            return BuildFlaredDrivewayPointsM(0, cx, w, ringMinY, minY, straightMinX, straightMaxX);
                        }
                    }
                    // Северный въезд
                    if (w >= 3.0 && w <= 10.0 && h >= 4.0 && minY >= ringMaxY - 2.0 && minY <= ringMaxY + 3.0 && maxY > ringMaxY + 3.0)
                    {
                        double cx = Math.Clamp((minX + maxX) * 0.5, straightMinX + (w * 0.5), straightMaxX - (w * 0.5));
                        if (straightMaxX - straightMinX >= w)
                        {
                            return BuildFlaredDrivewayPointsM(1, cx, w, ringMaxY, maxY, straightMinX, straightMaxX);
                        }
                    }
                    // Западный въезд
                    if (h >= 3.0 && h <= 10.0 && w >= 4.0 && maxX <= ringMinX + 2.0 && maxX >= ringMinX - 3.0 && minX < ringMinX - 3.0)
                    {
                        double cy = Math.Clamp((minY + maxY) * 0.5, straightMinY + (h * 0.5), straightMaxY - (h * 0.5));
                        if (straightMaxY - straightMinY >= h)
                        {
                            return BuildFlaredDrivewayPointsM(2, cy, h, ringMinX, minX, straightMinY, straightMaxY);
                        }
                    }
                    // Восточный въезд
                    if (h >= 3.0 && h <= 10.0 && w >= 4.0 && minX >= ringMaxX - 2.0 && minX <= ringMaxX + 3.0 && maxX > ringMaxX + 3.0)
                    {
                        double cy = Math.Clamp((minY + maxY) * 0.5, straightMinY + (h * 0.5), straightMaxY - (h * 0.5));
                        if (straightMaxY - straightMinY >= h)
                        {
                            return BuildFlaredDrivewayPointsM(3, cy, h, ringMaxX, maxX, straightMinY, straightMaxY);
                        }
                    }
                }
            }

            // Произвольная асфальтированная зона — плавно скругляем углы радиусом 2.5 м
            return BuildFilletedPolygonPointsM(rawPointsM, filletRadiusM: 2.5, arcSegmentsPerCorner: 6);
        }

        /// <summary>
        /// Вычисляет интервал проёма в наружном бордюре кольцевого проезда для заданного полигона проезда.
        /// Возвращает (Side: 0=S, 1=N, 2=W, 3=E, StartAlongFt, EndAlongFt), либо null, если проезд не пересекает бордюр.
        /// </summary>
        public static (int Side, double StartAlongFt, double EndAlongFt)? DetectDrivewayCurbOpeningFt(
            IReadOnlyList<XYZ> drivewayPtsFt,
            double ringMinX,
            double ringMinY,
            double ringMaxX,
            double ringMaxY)
        {
            if (drivewayPtsFt == null || drivewayPtsFt.Count < 3) return null;

            double tol = 1.5; // ~0.45 м допуска для гарантированного захвата стыка
            // Отбираем точки полигона вблизи каждой из 4 границ кольца
            var southXs = drivewayPtsFt.Where(p => Math.Abs(p.Y - ringMinY) <= tol).Select(p => p.X).ToList();
            if (southXs.Count >= 2 && drivewayPtsFt.Min(p => p.Y) < ringMinY - 2.0)
            {
                return (0, southXs.Min(), southXs.Max());
            }

            var northXs = drivewayPtsFt.Where(p => Math.Abs(p.Y - ringMaxY) <= tol).Select(p => p.X).ToList();
            if (northXs.Count >= 2 && drivewayPtsFt.Max(p => p.Y) > ringMaxY + 2.0)
            {
                return (1, northXs.Min(), northXs.Max());
            }

            var westYs = drivewayPtsFt.Where(p => Math.Abs(p.X - ringMinX) <= tol).Select(p => p.Y).ToList();
            if (westYs.Count >= 2 && drivewayPtsFt.Min(p => p.X) < ringMinX - 2.0)
            {
                return (2, westYs.Min(), westYs.Max());
            }

            var eastYs = drivewayPtsFt.Where(p => Math.Abs(p.X - ringMaxX) <= tol).Select(p => p.Y).ToList();
            if (eastYs.Count >= 2 && drivewayPtsFt.Max(p => p.X) > ringMaxX + 2.0)
            {
                return (3, eastYs.Min(), eastYs.Max());
            }

            return null;
        }

        /// <summary>
        /// Строит наружный бордюр кольцевого проезда с чистыми разрывами в местах примыкания въездов,
        /// чтобы бордюрный камень не перегораживал въезд автомобилям.
        /// Возвращает список отдельных замкнутых полос CurveLoop для экструзии.
        /// </summary>
        public static List<CurveLoop> BuildOuterCurbStripLoopsFt(
            double ringMinX,
            double ringMinY,
            double ringMaxX,
            double ringMaxY,
            double roadCornerRadiusFt,
            double curbWidthFt,
            double z,
            IReadOnlyList<(int Side, double StartAlongFt, double EndAlongFt)> openings)
        {
            List<CurveLoop> strips = [];
            if (openings == null || openings.Count == 0)
            {
                return strips;
            }

            double w = ringMaxX - ringMinX;
            double h = ringMaxY - ringMinY;
            double r = Math.Clamp(roadCornerRadiusFt, 0.5, Math.Min(w, h) * 0.45);
            double rOut = r + curbWidthFt;

            // Формируем упорядоченный список малых сегментов вдоль периметра CCW (внутренняя и внешняя точки).
            // Каждому сегменту сопоставляем сторону (0..3) или угол (-1), чтобы отсечь участки внутри проёмов.
            List<(XYZ InPt, XYZ OutPt, bool IsOpen)> samples = [];

            void AddLineSamples(XYZ inA, XYZ inB, XYZ outDir, int side)
            {
                double len = inA.DistanceTo(inB);
                int steps = Math.Max(4, (int)Math.Ceiling(len / 1.5)); // шаг ~0.45 м
                for (int i = 0; i < steps; i++)
                {
                    double t = (double)i / steps;
                    XYZ p = inA + ((inB - inA) * t);
                    double along = side is 0 or 1 ? p.X : p.Y;
                    bool open = openings.Any(o => o.Side == side && along >= o.StartAlongFt && along <= o.EndAlongFt);
                    samples.Add((p, p + (outDir * curbWidthFt), open));
                }
            }

            void AddCornerSamples(double cx, double cy, double startAng, double endAng)
            {
                const int arcSteps = 12;
                for (int i = 0; i < arcSteps; i++)
                {
                    double t = (double)i / arcSteps;
                    double ang = startAng + ((endAng - startAng) * t);
                    double ca = Math.Cos(ang), sa = Math.Sin(ang);
                    XYZ pIn = new(cx + (r * ca), cy + (r * sa), z);
                    XYZ pOut = new(cx + (rOut * ca), cy + (rOut * sa), z);
                    samples.Add((pIn, pOut, false));
                }
            }

            // CCW обход: South -> SE -> East -> NE -> North -> NW -> West -> SW
            AddLineSamples(new XYZ(ringMinX + r, ringMinY, z), new XYZ(ringMaxX - r, ringMinY, z), -XYZ.BasisY, 0);
            AddCornerSamples(ringMaxX - r, ringMinY + r, -Math.PI * 0.5, 0.0);
            AddLineSamples(new XYZ(ringMaxX, ringMinY + r, z), new XYZ(ringMaxX, ringMaxY - r, z), XYZ.BasisX, 3);
            AddCornerSamples(ringMaxX - r, ringMaxY - r, 0.0, Math.PI * 0.5);
            AddLineSamples(new XYZ(ringMaxX - r, ringMaxY, z), new XYZ(ringMinX + r, ringMaxY, z), XYZ.BasisY, 1);
            AddCornerSamples(ringMinX + r, ringMaxY - r, Math.PI * 0.5, Math.PI);
            AddLineSamples(new XYZ(ringMinX, ringMaxY - r, z), new XYZ(ringMinX, ringMinY + r, z), -XYZ.BasisX, 2);
            AddCornerSamples(ringMinX + r, ringMinY + r, Math.PI, Math.PI * 1.5);

            int n = samples.Count;
            if (n < 8 || !samples.Any(s => s.IsOpen)) return strips;

            // Находим первый открытый индекс, чтобы корректно собирать непрерывные цепочки без разрыва на стыке 0/n-1
            int firstOpen = samples.FindIndex(s => s.IsOpen);
            List<(XYZ InPt, XYZ OutPt)> currentRun = [];

            void FlushRun()
            {
                if (currentRun.Count < 3) { currentRun.Clear(); return; }
                List<XYZ> poly = new(currentRun.Count * 2);
                for (int i = 0; i < currentRun.Count; i++) poly.Add(currentRun[i].OutPt);
                for (int i = currentRun.Count - 1; i >= 0; i--) poly.Add(currentRun[i].InPt);

                CurveLoop loop = BuildSharpLoopFt(poly, z);
                if (!loop.IsOpen() && loop.NumberOfCurves() >= 4)
                {
                    strips.Add(loop);
                }
                currentRun.Clear();
            }

            for (int k = 0; k < n; k++)
            {
                var s = samples[(firstOpen + k) % n];
                if (s.IsOpen)
                {
                    FlushRun();
                }
                else
                {
                    currentRun.Add((s.InPt, s.OutPt));
                }
            }
            FlushRun();

            return strips;
        }

        private static CurveLoop BuildSharpRectLoopFt(double minX, double minY, double maxX, double maxY, double z)
        {
            XYZ p0 = new(minX, minY, z);
            XYZ p1 = new(maxX, minY, z);
            XYZ p2 = new(maxX, maxY, z);
            XYZ p3 = new(minX, maxY, z);
            CurveLoop loop = new();
            loop.Append(Line.CreateBound(p0, p1));
            loop.Append(Line.CreateBound(p1, p2));
            loop.Append(Line.CreateBound(p2, p3));
            loop.Append(Line.CreateBound(p3, p0));
            return loop;
        }

        private static CurveLoop BuildSharpLoopFt(IReadOnlyList<XYZ> pts, double z)
        {
            CurveLoop loop = new();
            for (int i = 0; i < pts.Count; i++)
            {
                XYZ a = new(pts[i].X, pts[i].Y, z);
                XYZ b = new(pts[(i + 1) % pts.Count].X, pts[(i + 1) % pts.Count].Y, z);
                if (a.DistanceTo(b) > 0.01)
                {
                    loop.Append(Line.CreateBound(a, b));
                }
            }
            if (!loop.IsOpen() && !loop.IsCounterclockwise(XYZ.BasisZ))
            {
                loop.Flip();
            }
            return loop;
        }

        private static List<Point2D> CleanPolygonPoints2D(IReadOnlyList<Point2D> pts)
        {
            List<Point2D> clean = [];
            foreach (Point2D p in pts)
            {
                if (clean.Count == 0 || Dist2D(clean[^1], p) > 1e-3)
                {
                    clean.Add(p);
                }
            }
            if (clean.Count > 2 && Dist2D(clean[0], clean[^1]) <= 1e-3)
            {
                clean.RemoveAt(clean.Count - 1);
            }
            return clean;
        }

        private static double SignedArea2D(IReadOnlyList<Point2D> pts)
        {
            double s = 0.0;
            for (int i = 0; i < pts.Count; i++)
            {
                Point2D a = pts[i];
                Point2D b = pts[(i + 1) % pts.Count];
                s += (a.X * b.Y) - (b.X * a.Y);
            }
            return s * 0.5;
        }

        /// <summary>
        /// Ищет самый длинный прямой участок проезда в контуре въезда: пару параллельных осевых рёбер на расстоянии
        /// ширины проезда (3.5–7 м), перекрывающихся по длине не менее <paramref name="minLengthM"/>.
        /// Возвращает ось (координата поперёк), ширину и диапазон вдоль оси (в футах). Дуги/раструбы в расчёт не входят.
        /// </summary>
        public static (bool Horizontal, double AxisFt, double WidthFt, double StartFt, double EndFt)? FindStraightDrivewayLegFt(
            IReadOnlyList<XYZ> polygonFt, double minLengthM = 5.0)
        {
            if (polygonFt == null || polygonFt.Count < 4) return null;

            const double Tol = 1e-3;
            double minEdgeFt = 3.0 * MetersToFeet;
            double minWidthFt = 3.5 * MetersToFeet;
            double maxWidthFt = 7.0 * MetersToFeet;
            double minOverlapFt = minLengthM * MetersToFeet;

            // Рёбра: (координата поперёк, от, до)
            List<(double Pos, double From, double To)> horizontal = [];
            List<(double Pos, double From, double To)> vertical = [];
            for (int i = 0; i < polygonFt.Count; i++)
            {
                XYZ a = polygonFt[i];
                XYZ b = polygonFt[(i + 1) % polygonFt.Count];
                if (Math.Abs(a.Y - b.Y) < Tol && Math.Abs(a.X - b.X) >= minEdgeFt)
                    horizontal.Add(((a.Y + b.Y) * 0.5, Math.Min(a.X, b.X), Math.Max(a.X, b.X)));
                else if (Math.Abs(a.X - b.X) < Tol && Math.Abs(a.Y - b.Y) >= minEdgeFt)
                    vertical.Add(((a.X + b.X) * 0.5, Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y)));
            }

            (bool Horizontal, double AxisFt, double WidthFt, double StartFt, double EndFt)? best = null;
            for (int pass = 0; pass < 2; pass++)
            {
                List<(double Pos, double From, double To)> edges = pass == 0 ? horizontal : vertical;
                for (int i = 0; i < edges.Count; i++)
                {
                    for (int j = i + 1; j < edges.Count; j++)
                    {
                        double width = Math.Abs(edges[i].Pos - edges[j].Pos);
                        double start = Math.Max(edges[i].From, edges[j].From);
                        double end = Math.Min(edges[i].To, edges[j].To);
                        if (width < minWidthFt || width > maxWidthFt || end - start < minOverlapFt) continue;
                        if (best == null || end - start > best.Value.EndFt - best.Value.StartFt)
                        {
                            best = (pass == 0, (edges[i].Pos + edges[j].Pos) * 0.5, width, start, end);
                        }
                    }
                }
            }
            return best;
        }

        private static double Hypot(double dx, double dy) => Math.Sqrt((dx * dx) + (dy * dy));
        private static double Dist2D(Point2D a, Point2D b) => Hypot(a.X - b.X, a.Y - b.Y);
    }
}
