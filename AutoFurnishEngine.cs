using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;

namespace RevitViewPlacer
{
    public enum FurnishPreset
    {
        UniversalAuto,
        Hostel,
        Restaurant,
        Office
    }

    public enum PlacementStrategy
    {
        AlongWall,
        CenterGrid,
        CenterSingle,
        WallSingle
    }

    public enum RoomFunctionalRole
    {
        HostelBedroom,
        RestaurantHall,
        OfficeWorkspace,
        LoungeWaiting,
        BathroomWC,
        Kitchen,
        LockerRoom,
        Skip
    }

    public sealed class FurnitureFamilyEntry
    {
        public string Name { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public string FolderName { get; set; } = string.Empty;

        public override string ToString() => $"{Name} ({FolderName})";
    }

    public sealed class AutoFurnishConfig
    {
        public List<string> LibraryFolders { get; set; } = [];
        public double GridSpacingMm { get; set; } = 2400.0;
        public double DoorClearanceMm { get; set; } = 1150.0;
        public double WallItemGapMm { get; set; } = 300.0;
    }

    public sealed class RoomFurnishPlanItem
    {
        public ElementId RoomId { get; set; } = ElementId.InvalidElementId;
        public string RoomNumber { get; set; } = string.Empty;
        public string RoomName { get; set; } = string.Empty;
        public string LevelName { get; set; } = string.Empty;
        public double AreaM2 { get; set; }
        public bool IsSelected { get; set; } = true;
        public RoomFunctionalRole Role { get; set; } = RoomFunctionalRole.Skip;
        public PlacementStrategy Strategy { get; set; } = PlacementStrategy.AlongWall;
        public string? SelectedFamilyPath { get; set; }
    }

    public sealed record AutoFurnishResult(
        int PlacedCount,
        int RoomsFurnishedCount,
        int DeletedPreviousCount,
        List<string> Warnings);

    internal sealed class AutoFurnishFamilyLoadOptions : IFamilyLoadOptions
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
    /// Движок автоматической расстановки мебели и оборудования по помещениям Revit
    /// на основе пользовательских библиотек .rfa и анализа геометрии комнат (стены + двери).
    /// </summary>
    public static class AutoFurnishEngine
    {
        public const string PluginMarkerComment = "AutoFurnish_Plugin";
        private const double MmToFeet = 1.0 / 304.8;
        private const double SqFeetToSqMeters = 0.09290304;

        private static readonly string ConfigFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RevitViewPlacer",
            "AutoFurnishConfig.json");

        public static List<string> GetDefaultRevit2026LibraryFolders()
        {
            string[] candidates =
            [
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Мебель",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Шкафы",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Сантехника",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Оборудование",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Система меблировки",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "RevitFamilies_Restaurant_Hostel")
            ];

            return candidates.Where(Directory.Exists).ToList();
        }

        public static AutoFurnishConfig LoadConfig()
        {
            try
            {
                if (File.Exists(ConfigFilePath))
                {
                    string json = File.ReadAllText(ConfigFilePath);
                    AutoFurnishConfig? cfg = JsonSerializer.Deserialize<AutoFurnishConfig>(json);
                    if (cfg != null)
                    {
                        cfg.LibraryFolders = cfg.LibraryFolders
                            .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        if (cfg.LibraryFolders.Count == 0)
                        {
                            cfg.LibraryFolders = GetDefaultRevit2026LibraryFolders();
                        }

                        return cfg;
                    }
                }
            }
            catch
            {
                // Игнорируем ошибку чтения конфига и возвращаем дефолт
            }

            return new AutoFurnishConfig
            {
                LibraryFolders = GetDefaultRevit2026LibraryFolders()
            };
        }

        public static void SaveConfig(AutoFurnishConfig config)
        {
            try
            {
                string? dir = Path.GetDirectoryName(ConfigFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(ConfigFilePath, json);
            }
            catch
            {
                // Не критично при невозможности записи
            }
        }

        /// <summary>
        /// Сканирует указанные папки и собирает все доступные семейства .rfa.
        /// </summary>
        public static List<FurnitureFamilyEntry> ScanLibraryFolders(IEnumerable<string> folders)
        {
            List<FurnitureFamilyEntry> result = [];
            HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);

            foreach (string folder in folders)
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    continue;
                }

                try
                {
                    foreach (string file in Directory.EnumerateFiles(folder, "*.rfa", SearchOption.AllDirectories))
                    {
                        // Исключаем резервные копии Revit вида Family.0001.rfa
                        string fileName = Path.GetFileNameWithoutExtension(file);
                        if (IsRevitBackupName(fileName))
                        {
                            continue;
                        }

                        if (seenPaths.Add(file))
                        {
                            result.Add(new FurnitureFamilyEntry
                            {
                                Name = fileName,
                                FullPath = file,
                                FolderName = Path.GetFileName(Path.GetDirectoryName(file) ?? folder) ?? string.Empty
                            });
                        }
                    }
                }
                catch
                {
                    // Пропускаем недоступные подпапки
                }
            }

            return result.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool IsRevitBackupName(string nameWithoutExt)
        {
            int dotIdx = nameWithoutExt.LastIndexOf('.');
            if (dotIdx > 0 && dotIdx == nameWithoutExt.Length - 5)
            {
                string suffix = nameWithoutExt.Substring(dotIdx + 1);
                return suffix.All(char.IsDigit);
            }
            return false;
        }

        /// <summary>
        /// Формирует список помещений проекта с автоматическим подбором роли и семейства .rfa.
        /// </summary>
        public static List<RoomFurnishPlanItem> BuildRoomPlan(
            Document doc,
            FurnishPreset preset,
            List<FurnitureFamilyEntry> availableFamilies)
        {
            Dictionary<ElementId, Level> levels = new FilteredElementCollector(doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .ToDictionary(l => l.Id);

            List<Room> rooms = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Rooms)
                .WhereElementIsNotElementType()
                .OfType<Room>()
                .Where(r => r.Area > 0.001 && r.Location != null)
                .OrderBy(r => levels.TryGetValue(r.LevelId, out Level? lvl) ? lvl.Elevation : 0.0)
                .ThenBy(r => r.Number)
                .ToList();

            List<RoomFurnishPlanItem> items = [];

            foreach (Room room in rooms)
            {
                string rawName = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? room.Name;
                string roomNum = room.Number ?? string.Empty;
                string levelName = levels.TryGetValue(room.LevelId, out Level? lvl) ? lvl.Name : string.Empty;
                double areaM2 = Math.Round(room.Area * SqFeetToSqMeters, 1);

                (RoomFunctionalRole role, PlacementStrategy strategy) = InferRoleAndStrategy(rawName, areaM2, preset);
                string? bestFamily = FindBestFamilyForRole(role, availableFamilies);

                items.Add(new RoomFurnishPlanItem
                {
                    RoomId = room.Id,
                    RoomNumber = roomNum,
                    RoomName = rawName,
                    LevelName = levelName,
                    AreaM2 = areaM2,
                    IsSelected = role != RoomFunctionalRole.Skip && bestFamily != null,
                    Role = role,
                    Strategy = strategy,
                    SelectedFamilyPath = bestFamily
                });
            }

            return items;
        }

        public static (RoomFunctionalRole Role, PlacementStrategy Strategy) InferRoleAndStrategy(
            string roomName,
            double areaM2,
            FurnishPreset preset)
        {
            string lower = (roomName ?? string.Empty).ToLowerInvariant();

            // Коридоры, тамбуры, лестницы, технические помещения обычно не меблируем
            if (ContainsAny(lower, "коридор", "тамбур", "лестниц", "лифт", "шахт", "венткамер", "электрощит", "балкон", "террас", "крыльцо", "кладов"))
            {
                return (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall);
            }

            if (ContainsAny(lower, "санузел", "с/у", "туалет", "уборн", "ванн", "душев", "мойк", "wc"))
            {
                return (RoomFunctionalRole.BathroomWC, PlacementStrategy.WallSingle);
            }

            if (ContainsAny(lower, "кухн", "пищеблок", "готов", "горячий цех", "холодный цех"))
            {
                return (RoomFunctionalRole.Kitchen, PlacementStrategy.AlongWall);
            }

            if (ContainsAny(lower, "раздевал", "гардероб", "камера хран"))
            {
                return (RoomFunctionalRole.LockerRoom, PlacementStrategy.AlongWall);
            }

            if (ContainsAny(lower, "спальн", "жилая", "номер", "комната", "хостел", "дормитор", "палат"))
            {
                return (RoomFunctionalRole.HostelBedroom, PlacementStrategy.AlongWall);
            }

            if (ContainsAny(lower, "зал", "ресторан", "кафе", "столовая", "обеден", "бар", "банкет"))
            {
                return (RoomFunctionalRole.RestaurantHall, PlacementStrategy.CenterGrid);
            }

            if (ContainsAny(lower, "офис", "кабинет", "рабоч", "администрат", "переговор", "бухгалтер", "директор"))
            {
                return (RoomFunctionalRole.OfficeWorkspace, PlacementStrategy.AlongWall);
            }

            if (ContainsAny(lower, "холл", "лобби", "вестибюль", "ожидан", "гостин", "ресепшн", "фойе"))
            {
                return (RoomFunctionalRole.LoungeWaiting, PlacementStrategy.AlongWall);
            }

            // Если название не дало точного совпадения — применяем логику пресета
            return preset switch
            {
                FurnishPreset.Hostel => areaM2 >= 8.0
                    ? (RoomFunctionalRole.HostelBedroom, PlacementStrategy.AlongWall)
                    : (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall),
                FurnishPreset.Restaurant => areaM2 >= 18.0
                    ? (RoomFunctionalRole.RestaurantHall, PlacementStrategy.CenterGrid)
                    : (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall),
                FurnishPreset.Office => areaM2 >= 8.0
                    ? (RoomFunctionalRole.OfficeWorkspace, PlacementStrategy.AlongWall)
                    : (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall),
                _ => (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall)
            };
        }

        public static string? FindBestFamilyForRole(RoomFunctionalRole role, List<FurnitureFamilyEntry> families)
        {
            if (families.Count == 0 || role == RoomFunctionalRole.Skip)
            {
                return null;
            }

            string[] keywords = role switch
            {
                RoomFunctionalRole.HostelBedroom => ["двухъярус", "bunk", "кровать-стандарт", "кровать-основание", "кровать", "bed"],
                RoomFunctionalRole.RestaurantHall => ["обеденный круглый со стульями", "обеденн", "dining", "стол-круглый", "стол со стульями", "стол"],
                RoomFunctionalRole.OfficeWorkspace => ["письменный", "рабоч", "desk", "переговоров", "стол"],
                RoomFunctionalRole.LoungeWaiting => ["диван", "sofa", "кресло", "кофейный"],
                RoomFunctionalRole.BathroomWC => ["унитаз", "раковина", "toilet", "sink"],
                RoomFunctionalRole.Kitchen => ["плита", "холодильник", "шкаф", "столешница"],
                RoomFunctionalRole.LockerRoom => ["шкафчики входные", "локер", "locker", "скамья-раздевалка", "шкаф"],
                _ => []
            };

            foreach (string kw in keywords)
            {
                FurnitureFamilyEntry? match = families.FirstOrDefault(f =>
                    f.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0);
                if (match != null)
                {
                    return match.FullPath;
                }
            }

            return null;
        }

        /// <summary>
        /// Выполняет очистку ранее расставленной плагином мебели и расстановку новой по плану.
        /// </summary>
        public static AutoFurnishResult ExecuteFurnishing(
            Document doc,
            List<RoomFurnishPlanItem> planItems,
            AutoFurnishConfig config,
            bool deletePreviousPluginFurniture)
        {
            List<string> warnings = [];
            int deletedCount = 0;
            int placedCount = 0;
            int roomsFurnished = 0;

            if (deletePreviousPluginFurniture)
            {
                deletedCount = DeletePreviousPluginFurniture(doc);
            }

            Dictionary<string, FamilySymbol?> symbolCache = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<ElementId, List<XYZ>> roomDoorsMap = CollectDoorsPerRoom(doc);

            double doorClearanceFt = config.DoorClearanceMm * MmToFeet;
            double gridSpacingFt = Math.Max(1200.0, config.GridSpacingMm) * MmToFeet;
            double wallGapFt = Math.Max(100.0, config.WallItemGapMm) * MmToFeet;

            foreach (RoomFurnishPlanItem item in planItems.Where(p => p.IsSelected && p.Role != RoomFunctionalRole.Skip))
            {
                if (string.IsNullOrWhiteSpace(item.SelectedFamilyPath) || !File.Exists(item.SelectedFamilyPath))
                {
                    warnings.Add($"Помещение {item.RoomNumber} «{item.RoomName}»: не выбран файл семейства .rfa.");
                    continue;
                }

                Room? room = doc.GetElement(item.RoomId) as Room;
                if (room == null || room.Area <= 0.001)
                {
                    continue;
                }

                Level? level = doc.GetElement(room.LevelId) as Level;
                if (level == null)
                {
                    continue;
                }

                if (!symbolCache.TryGetValue(item.SelectedFamilyPath, out FamilySymbol? symbol))
                {
                    symbol = LoadOrFindFamilySymbol(doc, item.SelectedFamilyPath, warnings);
                    symbolCache[item.SelectedFamilyPath] = symbol;
                }

                if (symbol == null)
                {
                    continue;
                }

                if (!symbol.IsActive)
                {
                    symbol.Activate();
                    doc.Regenerate();
                }

                // Получаем геометрический контур помещения и его габариты
                List<XYZ> polygon = ExtractOuterRoomPolygon(room);
                if (polygon.Count < 3)
                {
                    warnings.Add($"Помещение {item.RoomNumber} «{item.RoomName}»: не удалось получить контур границ.");
                    continue;
                }

                (double itemWidthFt, double itemDepthFt) = EstimateSymbolFootprintFt(symbol);
                List<XYZ> doorPoints = roomDoorsMap.TryGetValue(room.Id, out List<XYZ>? pts) ? pts : [];

                int placedInRoom = item.Strategy switch
                {
                    PlacementStrategy.CenterGrid => PlaceCenterGrid(
                        doc, level, symbol, polygon, doorPoints, gridSpacingFt, doorClearanceFt, itemWidthFt, itemDepthFt),
                    PlacementStrategy.CenterSingle => PlaceCenterSingle(
                        doc, level, symbol, room, polygon, doorPoints, doorClearanceFt),
                    PlacementStrategy.WallSingle => PlaceAlongWalls(
                        doc, level, symbol, polygon, doorPoints, doorClearanceFt, wallGapFt, itemWidthFt, itemDepthFt, maxCount: 1),
                    _ => PlaceAlongWalls(
                        doc, level, symbol, polygon, doorPoints, doorClearanceFt, wallGapFt, itemWidthFt, itemDepthFt, maxCount: 24)
                };

                if (placedInRoom > 0)
                {
                    placedCount += placedInRoom;
                    roomsFurnished++;
                }
            }

            return new AutoFurnishResult(placedCount, roomsFurnished, deletedCount, warnings);
        }

        private static int DeletePreviousPluginFurniture(Document doc)
        {
            List<ElementId> toDelete = [];
            BuiltInCategory[] categories =
            [
                BuiltInCategory.OST_Furniture,
                BuiltInCategory.OST_FurnitureSystems,
                BuiltInCategory.OST_Casework,
                BuiltInCategory.OST_PlumbingFixtures,
                BuiltInCategory.OST_SpecialityEquipment
            ];

            ElementMulticategoryFilter filter = new ElementMulticategoryFilter(categories);
            List<FamilyInstance> instances = new FilteredElementCollector(doc)
                .WherePasses(filter)
                .WhereElementIsNotElementType()
                .OfType<FamilyInstance>()
                .ToList();

            foreach (FamilyInstance fi in instances)
            {
                string? comment = fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
                if (string.Equals(comment, PluginMarkerComment, StringComparison.Ordinal))
                {
                    toDelete.Add(fi.Id);
                }
            }

            if (toDelete.Count > 0)
            {
                doc.Delete(toDelete);
            }

            return toDelete.Count;
        }

        private static FamilySymbol? LoadOrFindFamilySymbol(Document doc, string rfaPath, List<string> warnings)
        {
            string familyName = Path.GetFileNameWithoutExtension(rfaPath);

            Family? existing = new FilteredElementCollector(doc)
                .OfClass(typeof(Family))
                .Cast<Family>()
                .FirstOrDefault(f => string.Equals(f.Name, familyName, StringComparison.OrdinalIgnoreCase));

            if (existing == null)
            {
                try
                {
                    bool loaded = doc.LoadFamily(rfaPath, new AutoFurnishFamilyLoadOptions(), out existing);
                    if (!loaded || existing == null)
                    {
                        warnings.Add($"Не удалось загрузить семейство '{familyName}'.");
                        return null;
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add($"Ошибка загрузки '{familyName}': {ex.Message}");
                    return null;
                }
            }

            ElementId? firstSymbolId = existing.GetFamilySymbolIds().FirstOrDefault();
            if (firstSymbolId == null || firstSymbolId == ElementId.InvalidElementId)
            {
                warnings.Add($"У семейства '{familyName}' отсутствуют типоразмеры.");
                return null;
            }

            return doc.GetElement(firstSymbolId) as FamilySymbol;
        }

        private static (double WidthFt, double DepthFt) EstimateSymbolFootprintFt(FamilySymbol symbol)
        {
            try
            {
                BoundingBoxXYZ? bb = symbol.get_BoundingBox(null);
                if (bb != null)
                {
                    double w = Math.Abs(bb.Max.X - bb.Min.X);
                    double d = Math.Abs(bb.Max.Y - bb.Min.Y);
                    if (w > 0.3 && d > 0.3 && w < 30.0 && d < 30.0)
                    {
                        return (w, d);
                    }
                }
            }
            catch
            {
                // Fallback ниже
            }

            string name = symbol.FamilyName.ToLowerInvariant();
            if (ContainsAny(name, "кровать", "bed")) return (2000 * MmToFeet, 950 * MmToFeet);
            if (ContainsAny(name, "диван", "sofa")) return (2000 * MmToFeet, 900 * MmToFeet);
            if (ContainsAny(name, "обеденный", "круглый", "переговоров")) return (1600 * MmToFeet, 1600 * MmToFeet);
            if (ContainsAny(name, "письменный", "desk")) return (1400 * MmToFeet, 750 * MmToFeet);
            if (ContainsAny(name, "шкаф", "locker")) return (1000 * MmToFeet, 550 * MmToFeet);
            return (1000 * MmToFeet, 800 * MmToFeet);
        }

        private static Dictionary<ElementId, List<XYZ>> CollectDoorsPerRoom(Document doc)
        {
            Dictionary<ElementId, List<XYZ>> map = [];

            List<FamilyInstance> doors = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Doors)
                .WhereElementIsNotElementType()
                .OfType<FamilyInstance>()
                .ToList();

            foreach (FamilyInstance door in doors)
            {
                if (door.Location is not LocationPoint lp)
                {
                    continue;
                }

                XYZ pt = lp.Point;
                if (door.FromRoom != null)
                {
                    if (!map.TryGetValue(door.FromRoom.Id, out List<XYZ>? list))
                    {
                        list = [];
                        map[door.FromRoom.Id] = list;
                    }
                    list.Add(pt);
                }

                if (door.ToRoom != null)
                {
                    if (!map.TryGetValue(door.ToRoom.Id, out List<XYZ>? list))
                    {
                        list = [];
                        map[door.ToRoom.Id] = list;
                    }
                    list.Add(pt);
                }
            }

            return map;
        }

        private static List<XYZ> ExtractOuterRoomPolygon(Room room)
        {
            SpatialElementBoundaryOptions opt = new SpatialElementBoundaryOptions
            {
                SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish
            };

            IList<IList<BoundarySegment>> loops = room.GetBoundarySegments(opt);
            if (loops == null || loops.Count == 0)
            {
                return [];
            }

            // Берем самый длинный (внешний) контур
            IList<BoundarySegment> outerLoop = loops.OrderByDescending(l => l.Sum(s => s.GetCurve().Length)).First();
            List<XYZ> points = [];

            foreach (BoundarySegment seg in outerLoop)
            {
                Curve c = seg.GetCurve();
                IList<XYZ> tess = c.Tessellate();
                for (int i = 0; i < tess.Count - 1; i++)
                {
                    points.Add(new XYZ(tess[i].X, tess[i].Y, 0.0));
                }
            }

            return points;
        }

        private static int PlaceAlongWalls(
            Document doc,
            Level level,
            FamilySymbol symbol,
            List<XYZ> polygon,
            List<XYZ> doorPoints,
            double doorClearanceFt,
            double wallGapFt,
            double itemWidthFt,
            double itemDepthFt,
            int maxCount)
        {
            // Строим сегменты стен и сортируем от длинных к коротким
            var segments = new List<(XYZ Start, XYZ End, double Length)>();
            for (int i = 0; i < polygon.Count; i++)
            {
                XYZ a = polygon[i];
                XYZ b = polygon[(i + 1) % polygon.Count];
                double len = a.DistanceTo(b);
                if (len >= itemWidthFt + 0.5)
                {
                    segments.Add((a, b, len));
                }
            }

            segments = segments.OrderByDescending(s => s.Length).ToList();

            List<XYZ> placedPoints = [];
            double minSelfSpacingFt = Math.Max(itemWidthFt, itemDepthFt) * 0.9;
            double cornerMarginFt = 350.0 * MmToFeet;
            double stepFt = itemWidthFt + wallGapFt;
            double insetFt = (itemDepthFt * 0.5) + (80.0 * MmToFeet);
            int placed = 0;

            foreach (var seg in segments)
            {
                if (placed >= maxCount)
                {
                    break;
                }

                XYZ dir = (seg.End - seg.Start).Normalize();
                // Выбираем нормаль, направленную внутрь полигона
                XYZ norm1 = new XYZ(-dir.Y, dir.X, 0.0);
                XYZ norm2 = new XYZ(dir.Y, -dir.X, 0.0);
                XYZ mid = (seg.Start + seg.End) * 0.5;
                XYZ inwardNormal = IsPointInPolygon(mid + norm1 * 0.5, polygon) ? norm1 : norm2;

                double usableStart = cornerMarginFt + (itemWidthFt * 0.5);
                double usableEnd = seg.Length - cornerMarginFt - (itemWidthFt * 0.5);

                for (double dist = usableStart; dist <= usableEnd && placed < maxCount; dist += stepFt)
                {
                    XYZ wallPt = seg.Start + dir * dist;
                    XYZ candidate = wallPt + inwardNormal * insetFt;

                    if (!IsPointInPolygon(candidate, polygon))
                    {
                        continue;
                    }

                    if (IsNearAny(candidate, doorPoints, doorClearanceFt))
                    {
                        continue;
                    }

                    if (IsNearAny(candidate, placedPoints, minSelfSpacingFt))
                    {
                        continue;
                    }

                    PlaceAndOrientInstance(doc, level, symbol, candidate, inwardNormal);
                    placedPoints.Add(candidate);
                    placed++;
                }
            }

            return placed;
        }

        private static int PlaceCenterGrid(
            Document doc,
            Level level,
            FamilySymbol symbol,
            List<XYZ> polygon,
            List<XYZ> doorPoints,
            double gridSpacingFt,
            double doorClearanceFt,
            double itemWidthFt,
            double itemDepthFt)
        {
            double minX = polygon.Min(p => p.X);
            double maxX = polygon.Max(p => p.X);
            double minY = polygon.Min(p => p.Y);
            double maxY = polygon.Max(p => p.Y);

            double wallMarginFt = Math.Max(itemWidthFt, itemDepthFt) * 0.65 + (600.0 * MmToFeet);
            int placed = 0;

            for (double x = minX + wallMarginFt; x <= maxX - wallMarginFt; x += gridSpacingFt)
            {
                for (double y = minY + wallMarginFt; y <= maxY - wallMarginFt; y += gridSpacingFt)
                {
                    XYZ candidate = new XYZ(x, y, 0.0);

                    // Проверяем, что точка и её окрестности находятся внутри помещения
                    if (!IsPointInPolygon(candidate, polygon))
                    {
                        continue;
                    }

                    if (DistanceToPolygonEdges(candidate, polygon) < wallMarginFt * 0.75)
                    {
                        continue;
                    }

                    if (IsNearAny(candidate, doorPoints, doorClearanceFt))
                    {
                        continue;
                    }

                    PlaceAndOrientInstance(doc, level, symbol, candidate, XYZ.BasisY);
                    placed++;
                }
            }

            return placed;
        }

        private static int PlaceCenterSingle(
            Document doc,
            Level level,
            FamilySymbol symbol,
            Room room,
            List<XYZ> polygon,
            List<XYZ> doorPoints,
            double doorClearanceFt)
        {
            XYZ center = room.Location is LocationPoint lp
                ? new XYZ(lp.Point.X, lp.Point.Y, 0.0)
                : new XYZ(polygon.Average(p => p.X), polygon.Average(p => p.Y), 0.0);

            if (!IsPointInPolygon(center, polygon) || IsNearAny(center, doorPoints, doorClearanceFt * 0.7))
            {
                return 0;
            }

            PlaceAndOrientInstance(doc, level, symbol, center, XYZ.BasisY);
            return 1;
        }

        private static void PlaceAndOrientInstance(
            Document doc,
            Level level,
            FamilySymbol symbol,
            XYZ locationXY,
            XYZ targetFacingNormal)
        {
            XYZ pt = new XYZ(locationXY.X, locationXY.Y, level.Elevation);
            FamilyInstance inst = doc.Create.NewFamilyInstance(pt, symbol, level, StructuralType.NonStructural);

            // Поворачиваем семейство так, чтобы его лицевая сторона смотрела по targetFacingNormal
            XYZ currentFacing = inst.FacingOrientation;
            XYZ targetDir = new XYZ(targetFacingNormal.X, targetFacingNormal.Y, 0.0);
            if (!targetDir.IsZeroLength() && currentFacing != null)
            {
                XYZ cur2d = new XYZ(currentFacing.X, currentFacing.Y, 0.0);
                if (!cur2d.IsZeroLength())
                {
                    double angle = Math.Atan2(targetDir.Y, targetDir.X) - Math.Atan2(cur2d.Y, cur2d.X);
                    if (Math.Abs(angle) > 1e-4)
                    {
                        Line axis = Line.CreateBound(pt, pt + XYZ.BasisZ);
                        ElementTransformUtils.RotateElement(doc, inst.Id, axis, angle);
                    }
                }
            }

            Parameter? commentParam = inst.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
            if (commentParam != null && !commentParam.IsReadOnly)
            {
                commentParam.Set(PluginMarkerComment);
            }
        }

        private static bool IsNearAny(XYZ pt, List<XYZ> others, double minDistanceFt)
        {
            double minSq = minDistanceFt * minDistanceFt;
            foreach (XYZ o in others)
            {
                double dx = pt.X - o.X;
                double dy = pt.Y - o.Y;
                if ((dx * dx + dy * dy) < minSq)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsPointInPolygon(XYZ pt, List<XYZ> polygon)
        {
            bool inside = false;
            int j = polygon.Count - 1;
            for (int i = 0; i < polygon.Count; i++)
            {
                if (((polygon[i].Y > pt.Y) != (polygon[j].Y > pt.Y)) &&
                    (pt.X < (polygon[j].X - polygon[i].X) * (pt.Y - polygon[i].Y) / (polygon[j].Y - polygon[i].Y + 1e-12) + polygon[i].X))
                {
                    inside = !inside;
                }
                j = i;
            }
            return inside;
        }

        private static double DistanceToPolygonEdges(XYZ pt, List<XYZ> polygon)
        {
            double minDist = double.MaxValue;
            for (int i = 0; i < polygon.Count; i++)
            {
                XYZ a = polygon[i];
                XYZ b = polygon[(i + 1) % polygon.Count];
                double d = PointToSegmentDistance2D(pt, a, b);
                if (d < minDist)
                {
                    minDist = d;
                }
            }
            return minDist;
        }

        private static double PointToSegmentDistance2D(XYZ p, XYZ a, XYZ b)
        {
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double lenSq = dx * dx + dy * dy;
            if (lenSq < 1e-10)
            {
                return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
            }

            double t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq;
            t = Math.Max(0.0, Math.Min(1.0, t));
            double projX = a.X + t * dx;
            double projY = a.Y + t * dy;
            return Math.Sqrt((p.X - projX) * (p.X - projX) + (p.Y - projY) * (p.Y - projY));
        }

        private static bool ContainsAny(string text, params string[] terms)
        {
            foreach (string term in terms)
            {
                if (text.Contains(term, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
