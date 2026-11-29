using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace RevitViewPlacer
{
    public enum SitePlantKind
    {
        DeciduousLarge,
        DeciduousMedium,
        ConiferPine,
        ShrubBush
    }

    public sealed class SiteTreeItem
    {
        public Point2D Position { get; set; } = new Point2D(0, 0);
        public SitePlantKind Kind { get; set; } = SitePlantKind.DeciduousLarge;
        public double CrownRadiusM { get; set; } = 2.4;
        public double RotationRad { get; set; } = 0.0;

        public SiteTreeItem Clone() => new SiteTreeItem
        {
            Position = new Point2D(Position.X, Position.Y),
            Kind = Kind,
            CrownRadiusM = CrownRadiusM,
            RotationRad = RotationRad
        };
    }

    internal sealed class SitePlantFamilyLoadOptions : IFamilyLoadOptions
    {
        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            overwriteParameterValues = false;
            return true;
        }

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
        {
            source = FamilySource.Family;
            overwriteParameterValues = false;
            return true;
        }
    }

    /// <summary>
    /// Менеджер семейств озеленения (.rfa) для генерального плана ГП-1:
    /// 1) Умная ландшафтная расстановка деревьев, хвойных сосен и кустарников в зелёных зонах (без попадания на асфальт, плитку, проезды и здание);
    /// 2) Автозагрузка скачанных семейств .rfa из папки 07_Деревья_и_Озеленение (measuredsurvey365) и локальной библиотеки Revit;
    /// 3) Отрисовка детальных крон по ГОСТ 21.508 на 2D-плане ГП-1 и 3D-экземпляров в модели.
    /// </summary>
    internal static class SiteTreeFamilyManager
    {
        private const double MmToFeet = 1.0 / 304.8;

        public static List<string> GetPlantLibraryDirectories()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string[] candidates =
            [
                Path.Combine(docs, "RevitFamilies_Restaurant_Hostel", "07_Деревья_и_Озеленение"),
                @"C:\Users\gygly\Documents\RevitFamilies_Restaurant_Hostel\07_Деревья_и_Озеленение",
                Path.Combine(docs, "RevitFamilies_Restaurant_Hostel"),
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Озеленение"
            ];

            return candidates
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Генерирует красивую многослойную ландшафтную композицию деревьев и кустарников в метрах (относительно центра здания):
        /// 1) Периметральная защитная аллея (внутри красной линии с проверкой внутренней нормали);
        /// 2) Бульварное озеленение вдоль кольцевого проезда и парковок;
        /// 3) Живописные парковые группы (боскеты: лиственное + сосна + кустарники) на свободных газонах.
        /// densityLevel: 0 = Умеренно, 1 = Стандарт ГОСТ, 2 = Пышный эко-парк.
        /// </summary>
        public static List<SiteTreeItem> GenerateSmartLandscapeMeters(
            List<Point2D> boundaryPoints,
            double buildingWidthM,
            double buildingLengthM,
            bool hasBlindArea,
            bool hasRingRoad,
            List<SiteZonePolygon> asphaltZones,
            List<SiteZonePolygon> pavingZones,
            List<(double MinX, double MinY, double MaxX, double MaxY)> extraBlockedRects,
            int densityLevel = 1,
            int randomSeed = 0)
        {
            List<SiteTreeItem> trees = [];
            if (boundaryPoints == null || boundaryPoints.Count < 3)
            {
                return trees;
            }

            Random rng = randomSeed == 0 ? new Random() : new Random(randomSeed);

            double halfW = buildingWidthM / 2.0;
            double halfL = buildingLengthM / 2.0;
            double coreExcludeHalfW = halfW + (hasRingRoad ? 8.2 : (hasBlindArea ? 2.2 : 1.0));
            double coreExcludeHalfL = halfL + (hasRingRoad ? 8.2 : (hasBlindArea ? 2.2 : 1.0));

            double perimStepM = densityLevel switch
            {
                0 => 9.5,
                2 => 5.2,
                _ => 6.8
            };

            bool IsSpotFreeForPlant(double x, double y, double crownRadiusM, double extraBoundaryPadM = 1.6)
            {
                if (!IsPointInPolygon(x, y, boundaryPoints))
                {
                    return false;
                }

                if (DistanceToPolygonEdges(x, y, boundaryPoints) < Math.Max(1.3, extraBoundaryPadM))
                {
                    return false;
                }

                // Не попадаем внутрь здания, отмостки и кольцевого проезда
                if (Math.Abs(x) < coreExcludeHalfW + (crownRadiusM * 0.65) &&
                    Math.Abs(y) < coreExcludeHalfL + (crownRadiusM * 0.65))
                {
                    return false;
                }

                // Не попадаем на пользовательские зоны асфальта и мощения (кроме дефолтных колец, учтенных выше)
                double zonePad = Math.Max(1.0, crownRadiusM * 0.75);
                foreach (SiteZonePolygon z in asphaltZones)
                {
                    if (z.IsDefaultPerimeterRing || z.Points.Count < 3) continue;
                    if (IsPointInPolygon(x, y, z.Points) || DistanceToPolygonEdges(x, y, z.Points) < zonePad)
                    {
                        return false;
                    }
                }

                foreach (SiteZonePolygon z in pavingZones)
                {
                    if (z.IsDefaultPerimeterRing || z.Points.Count < 3) continue;
                    if (IsPointInPolygon(x, y, z.Points) || DistanceToPolygonEdges(x, y, z.Points) < zonePad * 0.85)
                    {
                        return false;
                    }
                }

                // Не попадаем на функциональные площадки и въезды
                foreach (var r in extraBlockedRects)
                {
                    if (x >= r.MinX - zonePad && x <= r.MaxX + zonePad &&
                        y >= r.MinY - zonePad && y <= r.MaxY + zonePad)
                    {
                        return false;
                    }
                }

                // Не пересекаемся с уже посаженными деревьями
                foreach (SiteTreeItem existing in trees)
                {
                    double minDist = (crownRadiusM + existing.CrownRadiusM) * 0.82;
                    double dx = x - existing.Position.X;
                    double dy = y - existing.Position.Y;
                    if ((dx * dx) + (dy * dy) < minDist * minDist)
                    {
                        return false;
                    }
                }

                return true;
            }

            // СЛОЙ 1: Периметральная защитная зелёная полоса вдоль границ участка (всегда строго ВНУТРЬ контура!)
            int edgeCounter = 0;
            for (int i = 0; i < boundaryPoints.Count; i++)
            {
                Point2D p0 = boundaryPoints[i];
                Point2D p1 = boundaryPoints[(i + 1) % boundaryPoints.Count];
                double dx = p1.X - p0.X;
                double dy = p1.Y - p0.Y;
                double len = Math.Sqrt((dx * dx) + (dy * dy));
                if (len < 5.0) continue;

                double ux = dx / len;
                double uy = dy / len;

                // Проверяем обе нормали и выбираем ту, которая гарантированно смотрит ВНУТРЬ участка
                double n1x = -uy, n1y = ux;
                double n2x = uy, n2y = -ux;
                double midX = (p0.X + p1.X) * 0.5;
                double midY = (p0.Y + p1.Y) * 0.5;
                bool n1Inside = IsPointInPolygon(midX + (n1x * 0.8), midY + (n1y * 0.8), boundaryPoints);
                double inX = n1Inside ? n1x : n2x;
                double inY = n1Inside ? n1y : n2y;

                for (double t = 3.2; t <= len - 3.2; t += perimStepM)
                {
                    edgeCounter++;
                    SitePlantKind kind = (edgeCounter % 3 == 0)
                        ? SitePlantKind.ConiferPine
                        : (edgeCounter % 2 == 0 ? SitePlantKind.DeciduousMedium : SitePlantKind.DeciduousLarge);

                    double crownR = kind switch
                    {
                        SitePlantKind.ConiferPine => 2.0 + (rng.NextDouble() * 0.4),
                        SitePlantKind.DeciduousMedium => 2.1 + (rng.NextDouble() * 0.4),
                        _ => 2.5 + (rng.NextDouble() * 0.5)
                    };

                    double insetM = 2.6 + ((edgeCounter % 2) * 0.55);
                    double px = p0.X + (ux * t) + (inX * insetM);
                    double py = p0.Y + (uy * t) + (inY * insetM);

                    if (IsSpotFreeForPlant(px, py, crownR, 1.8))
                    {
                        trees.Add(new SiteTreeItem
                        {
                            Position = new Point2D(Math.Round(px, 2), Math.Round(py, 2)),
                            Kind = kind,
                            CrownRadiusM = Math.Round(crownR, 2),
                            RotationRad = rng.NextDouble() * Math.PI * 2.0
                        });

                        // В стандартном и пышном режимах добавляем декоративный кустарник между деревьями аллеи
                        if (densityLevel >= 1 && t + (perimStepM * 0.5) <= len - 3.0)
                        {
                            double bx = p0.X + (ux * (t + perimStepM * 0.5)) + (inX * 2.0);
                            double by = p0.Y + (uy * (t + perimStepM * 0.5)) + (inY * 2.0);
                            if (IsSpotFreeForPlant(bx, by, 1.05, 1.4))
                            {
                                trees.Add(new SiteTreeItem
                                {
                                    Position = new Point2D(Math.Round(bx, 2), Math.Round(by, 2)),
                                    Kind = SitePlantKind.ShrubBush,
                                    CrownRadiusM = 1.05,
                                    RotationRad = rng.NextDouble() * Math.PI * 2.0
                                });
                            }
                        }
                    }
                }
            }

            // СЛОЙ 2: Бульварная посадка вдоль внешнего края кольцевого проезда (если включен Стандарт или Пышный парк)
            if (densityLevel >= 1)
            {
                double blvdOffsetX = coreExcludeHalfW + 2.4;
                double blvdOffsetY = coreExcludeHalfL + 2.4;
                double blvdStep = densityLevel == 2 ? 6.5 : 8.5;

                // Вдоль западной и восточной сторон проезда
                for (double y = -coreExcludeHalfL + 2.0; y <= coreExcludeHalfL - 2.0; y += blvdStep)
                {
                    foreach (double sideSign in new[] { -1.0, 1.0 })
                    {
                        double px = sideSign * blvdOffsetX;
                        if (IsSpotFreeForPlant(px, y, 1.9, 2.0))
                        {
                            trees.Add(new SiteTreeItem
                            {
                                Position = new Point2D(Math.Round(px, 2), Math.Round(y, 2)),
                                Kind = SitePlantKind.DeciduousMedium,
                                CrownRadiusM = 1.95,
                                RotationRad = rng.NextDouble() * Math.PI * 2.0
                            });
                        }
                    }
                }

                // Вдоль северной и южной сторон проезда
                for (double x = -coreExcludeHalfW + 2.0; x <= coreExcludeHalfW - 2.0; x += blvdStep)
                {
                    foreach (double sideSign in new[] { -1.0, 1.0 })
                    {
                        double py = sideSign * blvdOffsetY;
                        if (IsSpotFreeForPlant(x, py, 1.9, 2.0))
                        {
                            trees.Add(new SiteTreeItem
                            {
                                Position = new Point2D(Math.Round(x, 2), Math.Round(py, 2)),
                                Kind = SitePlantKind.ConiferPine,
                                CrownRadiusM = 1.85,
                                RotationRad = rng.NextDouble() * Math.PI * 2.0
                            });
                        }
                    }
                }
            }

            // СЛОЙ 3: Живописные парковые группы (боскеты) на открытых газонах участка
            if (densityLevel >= 1)
            {
                double minX = boundaryPoints.Min(p => p.X) + 5.0;
                double maxX = boundaryPoints.Max(p => p.X) - 5.0;
                double minY = boundaryPoints.Min(p => p.Y) + 5.0;
                double maxY = boundaryPoints.Max(p => p.Y) - 5.0;
                double gridStep = densityLevel == 2 ? 8.5 : 12.5;

                int cellIdx = 0;
                for (double gx = minX; gx <= maxX; gx += gridStep)
                {
                    for (double gy = minY; gy <= maxY; gy += gridStep)
                    {
                        cellIdx++;
                        double jx = gx + ((rng.NextDouble() - 0.5) * 3.0);
                        double jy = gy + ((rng.NextDouble() - 0.5) * 3.0);

                        SitePlantKind mainKind = (cellIdx % 3 == 0) ? SitePlantKind.ConiferPine : SitePlantKind.DeciduousLarge;
                        double mainR = mainKind == SitePlantKind.ConiferPine ? 2.1 : 2.5;

                        if (IsSpotFreeForPlant(jx, jy, mainR, 3.0))
                        {
                            trees.Add(new SiteTreeItem
                            {
                                Position = new Point2D(Math.Round(jx, 2), Math.Round(jy, 2)),
                                Kind = mainKind,
                                CrownRadiusM = mainR,
                                RotationRad = rng.NextDouble() * Math.PI * 2.0
                            });

                            // Рядом в боскете подсаживаем спутник-кустарник
                            double angle = rng.NextDouble() * Math.PI * 2.0;
                            double sx = jx + Math.Cos(angle) * (mainR + 1.35);
                            double sy = jy + Math.Sin(angle) * (mainR + 1.35);
                            if (IsSpotFreeForPlant(sx, sy, 1.1, 2.0))
                            {
                                trees.Add(new SiteTreeItem
                                {
                                    Position = new Point2D(Math.Round(sx, 2), Math.Round(sy, 2)),
                                    Kind = SitePlantKind.ShrubBush,
                                    CrownRadiusM = 1.1,
                                    RotationRad = rng.NextDouble() * Math.PI * 2.0
                                });
                            }
                        }
                    }
                }
            }

            return trees;
        }

        /// <summary>
        /// Загружает реальные .rfa семейства деревьев и кустарников и размещает их на генплане (в 3D + детальные кроны на 2D-плане ГП-1).
        /// </summary>
        public static int PlaceSiteTreesInRevit(
            Document doc,
            Level level,
            ViewPlan? sitePlanView,
            IReadOnlyList<SiteTreeItem> treeItemsMeters,
            XYZ buildingCenterFt,
            double groundZFt,
            ElementId trunkMatId,
            ElementId foliageMatId,
            ElementId shrubMatId,
            Func<XYZ, List<GeometryObject>> fallbackTreeSolidBuilder)
        {
            if (treeItemsMeters == null || treeItemsMeters.Count == 0)
            {
                return 0;
            }

            Dictionary<SitePlantKind, List<FamilySymbol>> loadedSymbols = LoadPlantSymbolsByKind(doc);
            ElementId plantingCatId = new ElementId(BuiltInCategory.OST_Planting);
            List<GeometryObject> fallbackSolids = [];
            List<(XYZ PosFt, SiteTreeItem Item)> placedFor2D = [];
            int placedCount = 0;

            foreach (SiteTreeItem item in treeItemsMeters)
            {
                XYZ posFt = new XYZ(
                    buildingCenterFt.X + (item.Position.X / 0.3048),
                    buildingCenterFt.Y + (item.Position.Y / 0.3048),
                    groundZFt);

                bool placedRfa = false;
                if (loadedSymbols.TryGetValue(item.Kind, out List<FamilySymbol>? syms) && syms != null && syms.Count > 0)
                {
                    FamilySymbol sym = syms[placedCount % syms.Count];
                    placedRfa = TryPlacePlantFamilyInstance(doc, level, sym, posFt, item.RotationRad, item.Kind);
                }

                if (!placedRfa)
                {
                    if (item.Kind == SitePlantKind.ShrubBush)
                    {
                        fallbackSolids.AddRange(CreateShrubSolid(posFt, item.CrownRadiusM / 0.3048, shrubMatId));
                    }
                    else
                    {
                        fallbackSolids.AddRange(fallbackTreeSolidBuilder(posFt));
                    }
                }

                placedFor2D.Add((posFt, item));
                placedCount++;
            }

            if (fallbackSolids.Count > 0)
            {
                try
                {
                    DirectShape ds = DirectShape.CreateElement(doc, plantingCatId);
                    ds.SetShape(fallbackSolids);
                    ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("ГП_3D: Озеленение территории (резервная 3D-геометрия)");
                    ds.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set("ГП-ДЕРЕВЬЯ");
                }
                catch { }
            }

            // Отрисовываем выразительные архитектурные обозначения крон деревьев и кустарников по ГОСТ 21.508 прямо на виде ГП-1
            if (sitePlanView != null && placedFor2D.Count > 0)
            {
                DrawGost2DTreeCrownsOnSitePlan(doc, sitePlanView, placedFor2D);
            }

            return placedCount;
        }

        private static Dictionary<SitePlantKind, List<FamilySymbol>> LoadPlantSymbolsByKind(Document doc)
        {
            Dictionary<SitePlantKind, List<FamilySymbol>> map = [];
            List<string> dirs = GetPlantLibraryDirectories();
            List<string> allRfas = [];

            foreach (string d in dirs)
            {
                try
                {
                    allRfas.AddRange(Directory.EnumerateFiles(d, "*.rfa", SearchOption.AllDirectories));
                }
                catch { }
            }

            (SitePlantKind Kind, string[] PreferredNames)[] specs =
            [
                (SitePlantKind.DeciduousLarge, ["3D_Large Tree", "3D_JONATHAN_FURLONG39S_ADVANCED_3D2D_TRESS_2789", "3D_Planting_-_Solid_and_RPC_16077", "RPC Дерево - листопадное"]),
                (SitePlantKind.DeciduousMedium, ["3D_3d_tree", "3D_Leopard tree", "3D_Jonathan_Furlongs_2D_3D_tree_2767", "RPC Дерево - Осень"]),
                (SitePlantKind.ConiferPine, ["3D_Scotch pine tree", "RPC Дерево - Хвойное"]),
                (SitePlantKind.ShrubBush, ["3D_Bush", "3D_Planter_with_shrub", "RPC Кустарник"])
            ];

            foreach (var (kind, names) in specs)
            {
                List<FamilySymbol> foundList = [];
                foreach (string targetName in names)
                {
                    if (foundList.Count >= 2) break;

                    Family? existingFam = new FilteredElementCollector(doc)
                        .OfClass(typeof(Family))
                        .Cast<Family>()
                        .FirstOrDefault(f => f.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase));

                    if (existingFam == null)
                    {
                        string? rfaPath = allRfas.FirstOrDefault(p =>
                            Path.GetFileNameWithoutExtension(p).Equals(targetName, StringComparison.OrdinalIgnoreCase));

                        if (!string.IsNullOrEmpty(rfaPath) && File.Exists(rfaPath))
                        {
                            try
                            {
                                doc.LoadFamily(rfaPath, new SitePlantFamilyLoadOptions(), out existingFam);
                            }
                            catch
                            {
                                existingFam = null;
                            }
                        }
                    }

                    if (existingFam != null)
                    {
                        ElementId? symId = existingFam.GetFamilySymbolIds().FirstOrDefault();
                        if (symId != null && symId != ElementId.InvalidElementId &&
                            doc.GetElement(symId) is FamilySymbol fs &&
                            fs.Family.FamilyPlacementType == FamilyPlacementType.OneLevelBased)
                        {
                            if (!fs.IsActive)
                            {
                                try { fs.Activate(); } catch { }
                            }
                            foundList.Add(fs);
                        }
                    }
                }

                map[kind] = foundList;
            }

            return map;
        }

        private static bool TryPlacePlantFamilyInstance(
            Document doc,
            Level level,
            FamilySymbol symbol,
            XYZ posFt,
            double rotationRad,
            SitePlantKind kind)
        {
            try
            {
                double levelOffsetFt = posFt.Z - level.Elevation;
                XYZ basePt = new XYZ(posFt.X, posFt.Y, level.Elevation);
                FamilyInstance inst = doc.Create.NewFamilyInstance(basePt, symbol, level, StructuralType.NonStructural);

                Parameter? elevParam = inst.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM)
                                       ?? inst.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM);
                if (elevParam is { IsReadOnly: false })
                {
                    try { elevParam.Set(levelOffsetFt); } catch { }
                }

                if (Math.Abs(rotationRad) > 1e-3)
                {
                    Line axis = Line.CreateBound(basePt, basePt + XYZ.BasisZ);
                    ElementTransformUtils.RotateElement(doc, inst.Id, axis, rotationRad);
                }

                inst.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("ГП_3D: Семейство озеленения (.rfa)");
                inst.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(kind == SitePlantKind.ShrubBush ? "ГП-КУСТ" : "ГП-ДЕРЕВЬЯ");
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static List<GeometryObject> CreateShrubSolid(XYZ pos, double radiusFt, ElementId matId)
        {
            List<GeometryObject> solids = [];
            try
            {
                int sides = 12;
                List<XYZ> pts = new List<XYZ>(sides);
                for (int i = 0; i < sides; i++)
                {
                    double a = (2.0 * Math.PI * i) / sides;
                    pts.Add(new XYZ(pos.X + (radiusFt * Math.Cos(a)), pos.Y + (radiusFt * Math.Sin(a)), pos.Z));
                }
                CurveLoop loop = new CurveLoop();
                for (int i = 0; i < sides; i++)
                {
                    loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % sides]));
                }
                solids.Add(GeometryCreationUtilities.CreateExtrusionGeometry(
                    [loop], XYZ.BasisZ, Math.Max(2.2, radiusFt * 0.85),
                    new SolidOptions(matId, ElementId.InvalidElementId)));
            }
            catch { }
            return solids;
        }

        /// <summary>
        /// Рисует на 2D-плане генплана ГП-1 выразительные архитектурные обозначения деревьев, хвойных и кустарников по ГОСТ 21.508
        /// (полупрозрачная или сочная заливка кроны, внутреннее кольцо/лучи хвои и точка ствола).
        /// </summary>
        private static void DrawGost2DTreeCrownsOnSitePlan(
            Document doc,
            ViewPlan view,
            List<(XYZ PosFt, SiteTreeItem Item)> placedItems)
        {
            double viewZ = view.GenLevel?.Elevation ?? 0.0;
            if (view.SketchPlane == null)
            {
                try
                {
                    Plane plane = Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, viewZ));
                    view.SketchPlane = SketchPlane.Create(doc, plane);
                }
                catch { }
            }

            ElementId decTypeId = GetOrCreateCanopyRegionType(doc, "ГП_Крона_Лиственная_2D", new Color(74, 175, 68));
            ElementId pineTypeId = GetOrCreateCanopyRegionType(doc, "ГП_Крона_Хвойная_2D", new Color(42, 128, 62));
            ElementId shrubTypeId = GetOrCreateCanopyRegionType(doc, "ГП_Крона_Кустарник_2D", new Color(112, 196, 86));

            foreach (var (posFt, item) in placedItems)
            {
                double rFt = Math.Max(0.8, item.CrownRadiusM) / 0.3048;
                XYZ c = new XYZ(posFt.X, posFt.Y, viewZ);

                ElementId regType = item.Kind switch
                {
                    SitePlantKind.ConiferPine => pineTypeId,
                    SitePlantKind.ShrubBush => shrubTypeId,
                    _ => decTypeId
                };

                if (regType != ElementId.InvalidElementId)
                {
                    try
                    {
                        CurveLoop crownLoop = item.Kind == SitePlantKind.DeciduousLarge || item.Kind == SitePlantKind.DeciduousMedium
                            ? CreateScallopedCrownLoop(c, rFt, lobes: 10)
                            : CreateCircleArcLoop(c, rFt);

                        FilledRegion reg = FilledRegion.Create(doc, regType, view.Id, [crownLoop]);
                        OverrideGraphicSettings ogs = new OverrideGraphicSettings();
                        ogs.SetSurfaceTransparency(item.Kind == SitePlantKind.ShrubBush ? 15 : 22);
                        ogs.SetProjectionLineColor(new Color(22, 82, 32));
                        view.SetElementOverrides(reg.Id, ogs);
                    }
                    catch { }
                }

                // Внутренняя графика кроны по ГОСТ: крестик/звезда для хвойного, малое кольцо ствола для лиственного
                try
                {
                    if (item.Kind == SitePlantKind.ConiferPine)
                    {
                        for (int k = 0; k < 4; k++)
                        {
                            double ang = (Math.PI * k / 4.0) + item.RotationRad;
                            double rRay = rFt * 0.72;
                            XYZ a = new XYZ(c.X - Math.Cos(ang) * rRay, c.Y - Math.Sin(ang) * rRay, viewZ);
                            XYZ b = new XYZ(c.X + Math.Cos(ang) * rRay, c.Y + Math.Sin(ang) * rRay, viewZ);
                            doc.Create.NewDetailCurve(view, Line.CreateBound(a, b));
                        }
                    }
                    else if (item.Kind != SitePlantKind.ShrubBush)
                    {
                        double trunkR = Math.Max(0.35, rFt * 0.14);
                        doc.Create.NewDetailCurve(view, Arc.Create(c, trunkR, 0.0, Math.PI, XYZ.BasisX, XYZ.BasisY));
                        doc.Create.NewDetailCurve(view, Arc.Create(c, trunkR, Math.PI, 2.0 * Math.PI, XYZ.BasisX, XYZ.BasisY));
                    }
                }
                catch { }
            }
        }

        private static CurveLoop CreateCircleArcLoop(XYZ center, double radius)
        {
            CurveLoop loop = new CurveLoop();
            loop.Append(Arc.Create(center, radius, 0.0, Math.PI, XYZ.BasisX, XYZ.BasisY));
            loop.Append(Arc.Create(center, radius, Math.PI, 2.0 * Math.PI, XYZ.BasisX, XYZ.BasisY));
            return loop;
        }

        private static CurveLoop CreateScallopedCrownLoop(XYZ center, double radius, int lobes)
        {
            int totalPts = lobes * 2;
            List<XYZ> pts = new List<XYZ>(totalPts);
            for (int i = 0; i < totalPts; i++)
            {
                double ang = (2.0 * Math.PI * i) / totalPts;
                double r = (i % 2 == 0) ? radius : (radius * 0.89);
                pts.Add(new XYZ(center.X + (r * Math.Cos(ang)), center.Y + (r * Math.Sin(ang)), center.Z));
            }

            CurveLoop loop = new CurveLoop();
            for (int i = 0; i < totalPts; i++)
            {
                loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % totalPts]));
            }
            return loop;
        }

        private static ElementId GetOrCreateCanopyRegionType(Document doc, string typeName, Color fillColor)
        {
            List<FilledRegionType> types = new FilteredElementCollector(doc)
                .OfClass(typeof(FilledRegionType))
                .Cast<FilledRegionType>()
                .ToList();

            FilledRegionType? existing = types.FirstOrDefault(t => t.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                return existing.Id;
            }

            FilledRegionType? baseType = types.FirstOrDefault();
            if (baseType == null)
            {
                return ElementId.InvalidElementId;
            }

            ElementId solidId = new FilteredElementCollector(doc)
                .OfClass(typeof(FillPatternElement))
                .Cast<FillPatternElement>()
                .FirstOrDefault(f =>
                {
                    FillPattern fp = f.GetFillPattern();
                    return fp.IsSolidFill && fp.Target == FillPatternTarget.Drafting;
                })?.Id ?? ElementId.InvalidElementId;

            try
            {
                FilledRegionType created = (FilledRegionType)baseType.Duplicate(typeName);
                try { created.IsMasking = true; } catch { }
                if (solidId != ElementId.InvalidElementId)
                {
                    try { created.ForegroundPatternId = solidId; } catch { }
                }
                try { created.ForegroundPatternColor = fillColor; } catch { }
                try { created.BackgroundPatternId = ElementId.InvalidElementId; } catch { }
                return created.Id;
            }
            catch
            {
                return baseType.Id;
            }
        }

        public static bool IsPointInPolygon(double x, double y, List<Point2D> polygon)
        {
            bool inside = false;
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            {
                Point2D a = polygon[i];
                Point2D b = polygon[j];
                if (((a.Y > y) != (b.Y > y)) &&
                    (x < ((b.X - a.X) * (y - a.Y) / ((b.Y - a.Y) + 1e-12)) + a.X))
                {
                    inside = !inside;
                }
            }
            return inside;
        }

        public static double DistanceToPolygonEdges(double x, double y, List<Point2D> polygon)
        {
            double minDist = double.MaxValue;
            for (int i = 0; i < polygon.Count; i++)
            {
                Point2D a = polygon[i];
                Point2D b = polygon[(i + 1) % polygon.Count];
                double d = PointToSegmentDistance(x, y, a.X, a.Y, b.X, b.Y);
                if (d < minDist) minDist = d;
            }
            return minDist;
        }

        private static double PointToSegmentDistance(double px, double py, double ax, double ay, double bx, double by)
        {
            double dx = bx - ax;
            double dy = by - ay;
            double lenSq = (dx * dx) + (dy * dy);
            if (lenSq < 1e-10)
            {
                return Math.Sqrt(((px - ax) * (px - ax)) + ((py - ay) * (py - ay)));
            }

            double t = Math.Clamp((((px - ax) * dx) + ((py - ay) * dy)) / lenSq, 0.0, 1.0);
            double projX = ax + (t * dx);
            double projY = ay + (t * dy);
            return Math.Sqrt(((px - projX) * (px - projX)) + ((py - projY) * (py - projY)));
        }
    }
}
