using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;

namespace RevitViewPlacer
{
    public enum FurnishPreset
    {
        ByRoomNameStrict,
        HostelFallback,
        RestaurantFallback,
        OfficeFallback
    }

    public enum PlacementStrategy
    {
        AlongWall,
        CenterGridAndWalls,
        CenterGrid,
        CenterSingle,
        WallSingle
    }

    public enum RoomFunctionalRole
    {
        HostelDorm,
        BedroomHotel,
        RestaurantHall,
        KitchenHot,
        KitchenColdPrep,
        Dishwashing,
        StoragePantry,
        LaundryRoom,
        LockerWardrobe,
        OfficeCabinet,
        MeetingRoom,
        LectureClassroom,
        LoungeLobby,
        BathroomWC,
        BathroomFull,
        ShowerRoom,
        MedicalRoom,
        Skip
    }

    public sealed class FurnitureFamilyEntry
    {
        public string Name { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public string FolderName { get; set; } = string.Empty;

        public override string ToString() => $"{Name} ({FolderName})";
    }

    /// <summary>
    /// Пользовательское правило сопоставления названия помещения с ролью и семейством .rfa.
    /// </summary>
    public sealed class CustomRoomNameRule
    {
        public string NameKeywords { get; set; } = string.Empty;
        public RoomFunctionalRole Role { get; set; } = RoomFunctionalRole.BedroomHotel;
        public PlacementStrategy Strategy { get; set; } = PlacementStrategy.AlongWall;
        public string? PrimaryFamilyPath { get; set; }
        public bool UseFullKit { get; set; } = true;
    }

    public sealed class AutoFurnishConfig
    {
        public int ConfigVersion { get; set; } = 2;
        public List<string> LibraryFolders { get; set; } = [];
        public List<CustomRoomNameRule> CustomRules { get; set; } = [];
        public double GridSpacingMm { get; set; } = 2400.0;
        public double DoorClearanceMm { get; set; } = 1150.0;
        public double WallItemGapMm { get; set; } = 220.0;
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
        public bool UseFullKit { get; set; } = true;
        public string KitSummary { get; set; } = string.Empty;
    }

    public sealed record AutoFurnishResult(
        int PlacedCount,
        int RoomsFurnishedCount,
        int DeletedPreviousCount,
        List<string> FurnishedRoomSummaries,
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

    internal sealed class RoomKitSlot
    {
        public string FamilyPath { get; init; } = string.Empty;
        public int TargetCount { get; init; } = 1;
        public bool PlaceInCenterGrid { get; init; }
        public bool PlaceInCenterSingle { get; init; }
        public string? CompanionInFrontPath { get; init; }
        public double CompanionDistanceMm { get; init; } = 650.0;
        public bool CompanionFaceParent { get; init; } = true;
    }

    internal readonly struct WallSegmentInfo
    {
        public XYZ Start { get; init; }
        public XYZ End { get; init; }
        public double Length { get; init; }
        public Wall? HostWall { get; init; }
    }

    internal readonly struct PlacedBox2D
    {
        public XYZ Center { get; init; }
        public XYZ AxisAlong { get; init; }
        public XYZ AxisInward { get; init; }
        public double HalfWidth { get; init; }
        public double HalfDepth { get; init; }
    }

    /// <summary>
    /// Интеллектуальный движок автоматической расстановки мебели и оборудования по названиям помещений Revit.
    /// Распознаёт более 80 русских и английских наименований помещений, собирает комплекты мебели под площадь
    /// комнаты, учитывает двери, колонны и криволинейные стены.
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
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Специальное оборудование",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Система меблировки"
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
                        cfg.LibraryFolders = (cfg.LibraryFolders ?? [])
                            .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        cfg.CustomRules ??= [];

                        // Миграция со старой версии конфига: добавляем «Специальное оборудование», если его еще не было
                        if (cfg.ConfigVersion < 2)
                        {
                            foreach (string defFolder in GetDefaultRevit2026LibraryFolders())
                            {
                                if (!cfg.LibraryFolders.Contains(defFolder, StringComparer.OrdinalIgnoreCase))
                                {
                                    cfg.LibraryFolders.Add(defFolder);
                                }
                            }
                            cfg.ConfigVersion = 2;
                            SaveConfig(cfg);
                        }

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
                // Возврат дефолтного конфига при ошибке чтения
            }

            return new AutoFurnishConfig
            {
                ConfigVersion = 2,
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

        public static string NormalizeRoomName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return string.Empty;
            }

            return name.Trim().ToLowerInvariant().Replace('ё', 'е');
        }

        /// <summary>
        /// Формирует план расстановки мебели строго на основе названий помещений проекта и пользовательских правил.
        /// </summary>
        public static List<RoomFurnishPlanItem> BuildRoomPlan(
            Document doc,
            FurnishPreset preset,
            List<FurnitureFamilyEntry> availableFamilies,
            List<CustomRoomNameRule>? customRules = null)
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
                string rawName = (room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? room.Name ?? string.Empty).Trim();
                string roomNum = room.Number ?? string.Empty;
                string levelName = levels.TryGetValue(room.LevelId, out Level? lvl) ? lvl.Name : string.Empty;
                double areaM2 = Math.Round(room.Area * SqFeetToSqMeters, 1);

                // 1. Сначала проверяем пользовательские правила по названию помещения
                CustomRoomNameRule? matchedCustom = MatchCustomRule(rawName, customRules);

                RoomFunctionalRole role;
                PlacementStrategy strategy;
                string? primaryFamily;
                bool useFullKit = true;

                if (matchedCustom != null)
                {
                    role = matchedCustom.Role;
                    strategy = matchedCustom.Strategy;
                    useFullKit = matchedCustom.UseFullKit;
                    primaryFamily = !string.IsNullOrWhiteSpace(matchedCustom.PrimaryFamilyPath) && File.Exists(matchedCustom.PrimaryFamilyPath)
                        ? matchedCustom.PrimaryFamilyPath
                        : FindPrimaryFamilyForRole(role, availableFamilies);
                }
                else
                {
                    (role, strategy) = InferRoleAndStrategyByRoomName(rawName, areaM2, preset);
                    primaryFamily = FindPrimaryFamilyForRole(role, availableFamilies);
                }

                string kitSummary = BuildKitPreviewText(role, rawName, areaM2, primaryFamily, useFullKit, availableFamilies);

                items.Add(new RoomFurnishPlanItem
                {
                    RoomId = room.Id,
                    RoomNumber = roomNum,
                    RoomName = rawName,
                    LevelName = levelName,
                    AreaM2 = areaM2,
                    IsSelected = role != RoomFunctionalRole.Skip && primaryFamily != null,
                    Role = role,
                    Strategy = strategy,
                    SelectedFamilyPath = primaryFamily,
                    UseFullKit = useFullKit,
                    KitSummary = kitSummary
                });
            }

            return items;
        }

        private static CustomRoomNameRule? MatchCustomRule(string roomName, List<CustomRoomNameRule>? customRules)
        {
            if (customRules == null || customRules.Count == 0 || string.IsNullOrWhiteSpace(roomName))
            {
                return null;
            }

            string normName = NormalizeRoomName(roomName);
            foreach (CustomRoomNameRule rule in customRules)
            {
                if (string.IsNullOrWhiteSpace(rule.NameKeywords))
                {
                    continue;
                }

                string[] parts = rule.NameKeywords.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries);
                foreach (string rawKw in parts)
                {
                    string kw = NormalizeRoomName(rawKw);
                    if (kw.Length > 0 && normName.Contains(kw, StringComparison.Ordinal))
                    {
                        return rule;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Определяет функциональное назначение и стратегию расстановки по названию помещения (русский + английский словарь).
        /// </summary>
        public static (RoomFunctionalRole Role, PlacementStrategy Strategy) InferRoleAndStrategyByRoomName(
            string roomName,
            double areaM2,
            FurnishPreset preset)
        {
            string lower = NormalizeRoomName(roomName);

            // 1. Транзитные, технические и наружные зоны — всегда пропускаем
            if (ContainsAny(lower,
                "коридор", "переход", "галере", "тамбур", "лестниц", "лестнич", "лифт", "шахт",
                "венткамер", "вентиляц", "электрощит", "щитов", "теплов", "итп", "котельн", "насосн",
                "водомер", "мусорокам", "технич", "чердак", "кровл", "балкон", "лоджи", "террас",
                "крыльц", "пандус", "рамп", "дебаркадер", "вестибюль лифт",
                "corridor", "hallway", "stair", "shaft", "elevator", "lift", "balcony", "terrace", "mech"))
            {
                return (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall);
            }

            // 2. Моечная посуды (важно проверять ДО санузлов, чтобы «Общ. мойка» не стала туалетом!)
            if (ContainsAny(lower,
                "моечн", "общ. мойк", "общая мойк", "мойка посуд", "мойка столов", "мойка кухон",
                "посудомо", "dishwash", "scullery"))
            {
                return (RoomFunctionalRole.Dishwashing, PlacementStrategy.AlongWall);
            }

            // 3. Постирочная / Прачечная / Гладильная
            if (ContainsAny(lower, "постироч", "прачеч", "гладиль", "сушильн", "laundry"))
            {
                return (RoomFunctionalRole.LaundryRoom, PlacementStrategy.AlongWall);
            }

            // 4. Ванная / Душевая / Санузел
            if (ContainsAny(lower, "ванн", "совмещенный с/у", "совмещенный санузел", "bathroom"))
            {
                return (RoomFunctionalRole.BathroomFull, PlacementStrategy.AlongWall);
            }

            if (ContainsAny(lower, "душев", "душ ", "душ.", "преддушев", "shower") || lower == "душ")
            {
                return (RoomFunctionalRole.ShowerRoom, PlacementStrategy.AlongWall);
            }

            if (ContainsAny(lower,
                "санузел", "сан. узел", "сан.узел", "с/у", "с.у", "туалет", "уборн", "умывальн",
                "писсуар", "wc", "restroom", "toilet", "lavatory") || lower == "су")
            {
                return (RoomFunctionalRole.BathroomWC, PlacementStrategy.AlongWall);
            }

            // 5. Кладовые / Склады / Холодильные камеры / Инвентарные / Бельевые
            if (ContainsAny(lower,
                "кладов", "склад", "хранен", "инвентар", "куи", "бельев", "архив", "книгохран",
                "холодильн", "морозильн", "охлаждаем", "загрузоч", "тарн",
                "storage", "pantry", "closet", "archive"))
            {
                return (RoomFunctionalRole.StoragePantry, PlacementStrategy.AlongWall);
            }

            // 6. Гардеробные / Раздевалки
            if (ContainsAny(lower,
                "гардероб", "раздевал", "камера хран", "вешалк",
                "locker", "wardrobe", "dressing", "changing"))
            {
                return (RoomFunctionalRole.LockerWardrobe, PlacementStrategy.AlongWall);
            }

            // 7. Горячий цех / Кухня / Пекарня vs Холодный / Заготовочный цех / Раздаточная
            if (ContainsAny(lower,
                "холодный цех", "мясо-рыб", "мясной", "рыбный", "овощной", "заготовоч",
                "раздаточ", "сервировоч", "фасовоч", "нарезк", "холодной обраб", "prep"))
            {
                return (RoomFunctionalRole.KitchenColdPrep, PlacementStrategy.AlongWall);
            }

            if (ContainsAny(lower,
                "кухн", "пищеблок", "горячий цех", "доготовоч", "пекарн", "кондитер", "выпечк",
                "варочн", "мучной", "кулинар", "kitchen"))
            {
                return (RoomFunctionalRole.KitchenHot, PlacementStrategy.AlongWall);
            }

            // 8. Переговорные / Конференц-залы и Аудитории / Учебные классы (проверяем ДО общего слова «зал»!)
            if (ContainsAny(lower,
                "переговор", "конференц", "совещан", "брифинг", "заседаний",
                "conference", "meeting", "boardroom"))
            {
                return (RoomFunctionalRole.MeetingRoom, PlacementStrategy.CenterSingle);
            }

            if (ContainsAny(lower,
                "аудитор", "учебн", "лекцион", "класс", "актовый", "семинар",
                "lecture", "classroom", "auditorium"))
            {
                return (RoomFunctionalRole.LectureClassroom, PlacementStrategy.CenterGrid);
            }

            if (ContainsAny(lower, "торгов", "магазин", "маркет", "выставоч"))
            {
                return (RoomFunctionalRole.StoragePantry, PlacementStrategy.AlongWall);
            }

            // 9. Обеденный зал / Ресторан / Кафе / Столовая / Бар
            if (ContainsAny(lower,
                "зал", "ресторан", "кафе", "столов", "обеден", "банкет", "буфет", "кофейн",
                "бар", "трапезн", "фудкорт", "приема пищи", "прием пищи", "чайная", "пиццер",
                "dining", "restaurant", "cafe", "canteen", "bar"))
            {
                return (RoomFunctionalRole.RestaurantHall, PlacementStrategy.CenterGridAndWalls);
            }

            // 10. Медпункт / Палата / Процедурная
            if (ContainsAny(lower,
                "медпункт", "медицин", "врач", "процедур", "палат", "изолятор", "прививоч", "перевязоч",
                "medical", "nurse", "ward"))
            {
                return (RoomFunctionalRole.MedicalRoom, PlacementStrategy.AlongWall);
            }

            // 11. Хостел / Дормиторий / Многоместные спальни
            int parsedBeds = ParseCapacityFromRoomName(lower);
            if (ContainsAny(lower, "хостел", "дормитор", "общежит", "многомест", "казарм", "dorm", "hostel") ||
                parsedBeds >= 4)
            {
                return (RoomFunctionalRole.HostelDorm, PlacementStrategy.AlongWall);
            }

            // 12. Жилые комнаты / Спальни / Номера отеля
            if (ContainsAny(lower,
                "спальн", "жилая", "жилое", "номер", "люкс", "полулюкс", "апартамент",
                "гостев", "детск", "комната матер",
                "bedroom", "guest room", "suite"))
            {
                return (RoomFunctionalRole.BedroomHotel, PlacementStrategy.AlongWall);
            }

            // 13. Офисы / Кабинеты / Администрация / Персонал / Ресепшн / Охрана
            if (ContainsAny(lower,
                "кабинет", "офис", "коворкинг", "читальн", "библиотек", "администра", "директор",
                "руководит", "управляющ", "бухгалтер", "персонал", "бытов", "охран", "диспетчер",
                "дежурн", "комендант", "секретар", "приемн", "ресепш", "рецепш", "касс", "регистратур",
                "office", "study", "reception", "staff", "security", "admin"))
            {
                return (RoomFunctionalRole.OfficeCabinet, PlacementStrategy.AlongWall);
            }

            // 14. Холл / Вестибюль / Гостиная / Зона отдыха / Ожидание
            if (ContainsAny(lower,
                "гостин", "общая комнат", "отдых", "ожидан", "вестибюл", "фойе", "лобби",
                "лаунж", "холл", "рекреац", "кулуа", "кальян", "каминн",
                "living", "lounge", "lobby", "waiting", "foyer"))
            {
                return (RoomFunctionalRole.LoungeLobby, PlacementStrategy.AlongWall);
            }

            // Просто слово «Комната» без уточнений
            if (ContainsAny(lower, "комнат", "room"))
            {
                return preset == FurnishPreset.OfficeFallback
                    ? (RoomFunctionalRole.OfficeCabinet, PlacementStrategy.AlongWall)
                    : (RoomFunctionalRole.BedroomHotel, PlacementStrategy.AlongWall);
            }

            // Если название нестандартное и выбран резервный профиль объекта:
            return preset switch
            {
                FurnishPreset.HostelFallback => areaM2 >= 8.0
                    ? (RoomFunctionalRole.HostelDorm, PlacementStrategy.AlongWall)
                    : (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall),
                FurnishPreset.RestaurantFallback => areaM2 >= 18.0
                    ? (RoomFunctionalRole.RestaurantHall, PlacementStrategy.CenterGridAndWalls)
                    : (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall),
                FurnishPreset.OfficeFallback => areaM2 >= 8.0
                    ? (RoomFunctionalRole.OfficeCabinet, PlacementStrategy.AlongWall)
                    : (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall),
                _ => (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall)
            };
        }

        private static int ParseCapacityFromRoomName(string normalizedName)
        {
            // Ищет паттерны вроде "на 4 чел", "на 6 мест", "8-мест", "4 чел."
            Match m1 = Regex.Match(normalizedName, @"на\s+(\d{1,2})\s*(чел|мест|койк|персон)");
            if (m1.Success && int.TryParse(m1.Groups[1].Value, out int n1))
            {
                return n1;
            }

            Match m2 = Regex.Match(normalizedName, @"(\d{1,2})\s*[-хx]?\s*(местн|чел|койк)");
            if (m2.Success && int.TryParse(m2.Groups[1].Value, out int n2))
            {
                return n2;
            }

            return 0;
        }

        public static string? FindPrimaryFamilyForRole(RoomFunctionalRole role, List<FurnitureFamilyEntry> families)
        {
            if (families.Count == 0 || role == RoomFunctionalRole.Skip)
            {
                return null;
            }

            string[] keywords = role switch
            {
                RoomFunctionalRole.HostelDorm => ["двухъярус", "bunk", "кровать-стандарт", "кровать-спальное", "кровать-основание", "кровать", "bed"],
                RoomFunctionalRole.BedroomHotel => ["кровать-стандарт", "кровать-спальное", "кровать-основание", "кровать", "bed"],
                RoomFunctionalRole.RestaurantHall => ["обеденный круглый со стульями", "обеденный со стульями", "dining", "стол-обеденный", "стол-круглый", "стол"],
                RoomFunctionalRole.KitchenHot => ["электрическая-кухонная-плита", "кухонная плита", "кухонная_плита", "кухонная-плита", "мини-кухня", "плита"],
                RoomFunctionalRole.KitchenColdPrep => ["холодильник-дверь_нержавеющая", "холодильник-side", "холодильник", "базовый шкаф-двухдверный модуль с мойкой", "стол-прямоугольный"],
                RoomFunctionalRole.Dishwashing => ["двухдверный модуль с мойкой", "посудомоечная машина", "кухонная мойка", "мойка"],
                RoomFunctionalRole.StoragePantry => ["стеллажи с разделителями", "стеллажи", "стеллаж", "высокий шкаф"],
                RoomFunctionalRole.LaundryRoom => ["мойка-с_фронтальной_загрузкой", "мойка-сушилка", "стиральн", "сушилка"],
                RoomFunctionalRole.LockerWardrobe => ["шкафчики входные", "локер", "locker", "высокий шкаф-две двери", "шкаф"],
                RoomFunctionalRole.OfficeCabinet => ["письменный", "стол-прямоугольный", "рабочая-поверхность-прямоугольная", "desk", "стол"],
                RoomFunctionalRole.MeetingRoom => ["переговоров", "стол-эллиптический", "стол-обеденный овальный", "стол-прямоугольный"],
                RoomFunctionalRole.LectureClassroom => ["стул-лекционный", "стул-стол", "места для сидения-аудитория", "стул"],
                RoomFunctionalRole.LoungeLobby => ["диван-corbu", "диван-pensi", "диван", "sofa", "кресло-oonyu"],
                RoomFunctionalRole.BathroomWC => ["туалет-домашний-3d", "унитаз", "туалет", "toilet"],
                RoomFunctionalRole.BathroomFull => ["ванна-прямоугольная-3d", "ванна-свободно стоящая-3d", "ванна", "bath"],
                RoomFunctionalRole.ShowerRoom => ["душевая кабинка", "душев", "поддон", "shower"],
                RoomFunctionalRole.MedicalRoom => ["кровать-больница", "кушетк", "кровать-стандарт"],
                _ => []
            };

            return FindBestFamilyByKeywords(families, keywords)?.FullPath;
        }

        public static FurnitureFamilyEntry? FindBestFamilyByKeywords(
            List<FurnitureFamilyEntry> families,
            params string[] keywords)
        {
            if (families.Count == 0 || keywords.Length == 0)
            {
                return null;
            }

            foreach (string rawKw in keywords)
            {
                string kw = rawKw.ToLowerInvariant().Replace('ё', 'е');
                List<FurnitureFamilyEntry> candidates = families
                    .Where(f => f.Name.ToLowerInvariant().Replace('ё', 'е').Contains(kw, StringComparison.Ordinal))
                    .ToList();

                if (candidates.Count == 0)
                {
                    continue;
                }

                // Предпочитаем напольные 3D-семейства настенным и плоским 2D, если ключевое слово само их не просит
                bool kwWantsWall = kw.Contains("стена") || kw.Contains("настен");
                FurnitureFamilyEntry best = candidates
                    .OrderByDescending(c =>
                    {
                        string n = c.Name.ToLowerInvariant();
                        int score = 0;
                        if (!kwWantsWall && !n.Contains("стена") && !n.Contains("настенн") && !n.Contains("подвесн"))
                        {
                            score += 10;
                        }
                        if (n.Contains("3d"))
                        {
                            score += 5;
                        }
                        if (!n.Contains("2d"))
                        {
                            score += 3;
                        }
                        return score;
                    })
                    .ThenBy(c => c.Name.Length)
                    .First();

                return best;
            }

            return null;
        }

        /// <summary>
        /// Строит текстовое описание комплекта мебели для отображения в таблице предпросмотра.
        /// </summary>
        public static string BuildKitPreviewText(
            RoomFunctionalRole role,
            string roomName,
            double areaM2,
            string? primaryFamilyPath,
            bool useFullKit,
            List<FurnitureFamilyEntry> availableFamilies)
        {
            if (role == RoomFunctionalRole.Skip || string.IsNullOrWhiteSpace(primaryFamilyPath))
            {
                return "—";
            }

            List<RoomKitSlot> slots = BuildKitSlotsForRoom(
                role,
                roomName,
                areaM2,
                PlacementStrategy.AlongWall,
                primaryFamilyPath,
                useFullKit,
                availableFamilies);

            if (slots.Count == 0)
            {
                return Path.GetFileNameWithoutExtension(primaryFamilyPath);
            }

            List<string> parts = [];
            foreach (RoomKitSlot s in slots)
            {
                string baseName = Path.GetFileNameWithoutExtension(s.FamilyPath);
                string label = s.TargetCount > 1 ? $"{baseName} (до {s.TargetCount})" : baseName;
                if (!string.IsNullOrEmpty(s.CompanionInFrontPath))
                {
                    label += $" + {Path.GetFileNameWithoutExtension(s.CompanionInFrontPath)}";
                }
                parts.Add(label);
            }

            return string.Join(", ", parts);
        }

        /// <summary>
        /// Собирает полный функциональный комплект мебели под конкретное помещение с учетом его названия и площади.
        /// </summary>
        private static List<RoomKitSlot> BuildKitSlotsForRoom(
            RoomFunctionalRole role,
            string roomName,
            double areaM2,
            PlacementStrategy strategy,
            string primaryPath,
            bool useFullKit,
            List<FurnitureFamilyEntry> families)
        {
            List<RoomKitSlot> slots = [];
            string normName = NormalizeRoomName(roomName);

            bool primaryInGrid = strategy is PlacementStrategy.CenterGrid or PlacementStrategy.CenterGridAndWalls;
            bool primarySingleCenter = strategy == PlacementStrategy.CenterSingle;
            bool primaryWallSingle = strategy == PlacementStrategy.WallSingle;

            if (!useFullKit || primaryWallSingle || primarySingleCenter || strategy == PlacementStrategy.CenterGrid)
            {
                int singleOrManyCount = primaryWallSingle || primarySingleCenter
                    ? 1
                    : ClampInt((int)Math.Floor(areaM2 / 4.5), 1, 20);

                slots.Add(new RoomKitSlot
                {
                    FamilyPath = primaryPath,
                    TargetCount = singleOrManyCount,
                    PlaceInCenterGrid = strategy == PlacementStrategy.CenterGrid,
                    PlaceInCenterSingle = primarySingleCenter
                });
                return slots;
            }

            string? chairOffice = FindBestFamilyByKeywords(families, "стул-кресло рабочее (с подлокотниками)", "стул-кресло рабочее", "стул-администратор", "стул")?.FullPath;
            string? coffeeTable = FindBestFamilyByKeywords(families, "стол-кофейный", "стол-концевой")?.FullPath;
            string? nightstand = FindBestFamilyByKeywords(families, "стол-прикроватный", "тумб")?.FullPath;
            string? wardrobe = FindBestFamilyByKeywords(families, "высокий шкаф-две двери", "высокий шкаф-2 двери", "шкаф")?.FullPath;
            string? dresser = FindBestFamilyByKeywords(families, "комод")?.FullPath;
            string? desk = FindBestFamilyByKeywords(families, "письменный", "стол-прямоугольный", "стол")?.FullPath;
            string? lockers = FindBestFamilyByKeywords(families, "шкафчики входные", "локер", "locker")?.FullPath;
            string? bench = FindBestFamilyByKeywords(families, "скамья-раздевалка", "скамья")?.FullPath;
            string? shelves = FindBestFamilyByKeywords(families, "стеллажи с разделителями", "стеллажи", "стеллаж")?.FullPath;
            string? filingCab = FindBestFamilyByKeywords(families, "шкаф-картотека с 4 ящиками", "шкаф-картотека")?.FullPath;
            string? sofa = FindBestFamilyByKeywords(families, "диван-corbu", "диван-pensi", "диван")?.FullPath;
            string? armchair = FindBestFamilyByKeywords(families, "кресло-oonyu", "кресло")?.FullPath;
            string? tvUnit = FindBestFamilyByKeywords(families, "центр развлечений")?.FullPath;
            string? sinkVanity = FindBestFamilyByKeywords(families, "туалетный столик с раковиной-квадратный", "туалетный столик с раковиной", "двухдверный модуль с раковиной", "раковина-одиночная")?.FullPath;
            string? toilet3d = FindBestFamilyByKeywords(families, "туалет-домашний-3d", "унитаз", "туалет")?.FullPath;
            string? kitchenSinkCab = FindBestFamilyByKeywords(families, "базовый шкаф-двухдверный модуль с мойкой", "кухонная мойка")?.FullPath;
            string? dishwasher = FindBestFamilyByKeywords(families, "посудомоечная машина")?.FullPath;
            string? fridgeComm = FindBestFamilyByKeywords(families, "холодильник-дверь_нержавеющая", "холодильник-side", "холодильник")?.FullPath;
            string? freezer = FindBestFamilyByKeywords(families, "камера_морозильная-дверь-нержавеющая", "камера_морозильная", "холодильник")?.FullPath;
            string? baseCab = FindBestFamilyByKeywords(families, "базовый шкаф-2 секции", "базовый шкаф-4 ящика", "базовый шкаф")?.FullPath;
            string? dryer = FindBestFamilyByKeywords(families, "сушилка-с-загрузкой-спереди", "сушилка")?.FullPath;
            string? coffeeSys = FindBestFamilyByKeywords(families, "система_кофеварки", "шкаф_для_напитков_под_столешницей")?.FullPath;

            switch (role)
            {
                case RoomFunctionalRole.HostelDorm:
                {
                    int cap = ParseCapacityFromRoomName(normName);
                    bool isBunk = Path.GetFileNameWithoutExtension(primaryPath).Contains("двухъярус", StringComparison.OrdinalIgnoreCase) ||
                                  Path.GetFileNameWithoutExtension(primaryPath).Contains("bunk", StringComparison.OrdinalIgnoreCase);
                    int bedsCount = cap > 0
                        ? (isBunk ? Math.Max(1, (cap + 1) / 2) : cap)
                        : ClampInt((int)Math.Floor(areaM2 / 4.5), 2, 10);

                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = bedsCount });
                    AddIfValid(slots, lockers ?? wardrobe, ClampInt((bedsCount + 1) / 2, 1, 5));
                    if (areaM2 >= 12.0)
                    {
                        AddIfValid(slots, desk, 1, chairOffice, 650.0);
                    }
                    AddIfValid(slots, nightstand, ClampInt(bedsCount / 2, 1, 4));
                    break;
                }

                case RoomFunctionalRole.BedroomHotel:
                {
                    int cap = ParseCapacityFromRoomName(normName);
                    int bedsCount = cap > 0 ? ClampInt(cap, 1, 4) : (areaM2 >= 16.0 ? 2 : 1);
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = bedsCount });
                    AddIfValid(slots, nightstand, bedsCount);
                    AddIfValid(slots, wardrobe, 1);
                    if (areaM2 >= 11.0)
                    {
                        AddIfValid(slots, desk, 1, chairOffice, 650.0);
                    }
                    if (areaM2 >= 14.0)
                    {
                        AddIfValid(slots, dresser, 1);
                    }
                    break;
                }

                case RoomFunctionalRole.RestaurantHall:
                {
                    slots.Add(new RoomKitSlot
                    {
                        FamilyPath = primaryPath,
                        TargetCount = 50,
                        PlaceInCenterGrid = primaryInGrid || strategy == PlacementStrategy.AlongWall
                    });

                    if (areaM2 >= 22.0)
                    {
                        AddIfValid(slots, sofa, ClampInt((int)Math.Floor(areaM2 / 25.0), 1, 6));
                    }
                    if (ContainsAny(normName, "бар", "буфет", "кофейн", "кафе"))
                    {
                        AddIfValid(slots, coffeeSys ?? baseCab, 1);
                        AddIfValid(slots, fridgeComm, 1);
                    }
                    break;
                }

                case RoomFunctionalRole.KitchenHot:
                {
                    if (areaM2 < 9.0 || normName.Contains("ниша"))
                    {
                        slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = 1 });
                        AddIfValid(slots, kitchenSinkCab, 1);
                        AddIfValid(slots, fridgeComm, 1);
                    }
                    else
                    {
                        int stoves = ClampInt((int)Math.Floor(areaM2 / 14.0), 1, 3);
                        slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = stoves });
                        AddIfValid(slots, kitchenSinkCab, 1);
                        AddIfValid(slots, fridgeComm, areaM2 >= 20.0 ? 2 : 1);
                        AddIfValid(slots, desk ?? baseCab, ClampInt((int)Math.Floor(areaM2 / 9.0), 1, 4));
                        AddIfValid(slots, shelves, areaM2 >= 18.0 ? 2 : 1);
                    }
                    break;
                }

                case RoomFunctionalRole.KitchenColdPrep:
                {
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = areaM2 >= 18.0 ? 2 : 1 });
                    AddIfValid(slots, kitchenSinkCab, 1);
                    AddIfValid(slots, desk ?? baseCab, ClampInt((int)Math.Floor(areaM2 / 7.5), 1, 4));
                    AddIfValid(slots, shelves, 1);
                    break;
                }

                case RoomFunctionalRole.Dishwashing:
                {
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = areaM2 >= 14.0 ? 2 : 1 });
                    if (!string.Equals(primaryPath, dishwasher, StringComparison.OrdinalIgnoreCase))
                    {
                        AddIfValid(slots, dishwasher, areaM2 >= 16.0 ? 2 : 1);
                    }
                    AddIfValid(slots, shelves, ClampInt((int)Math.Floor(areaM2 / 6.0), 1, 3));
                    AddIfValid(slots, desk, 1);
                    break;
                }

                case RoomFunctionalRole.StoragePantry:
                {
                    if (ContainsAny(normName, "холодильн", "морозильн", "охлаждаем"))
                    {
                        AddIfValid(slots, freezer ?? fridgeComm, ClampInt((int)Math.Floor(areaM2 / 6.0), 1, 3));
                        slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = ClampInt((int)Math.Floor(areaM2 / 4.0), 1, 6) });
                    }
                    else
                    {
                        int rackCount = ClampInt((int)Math.Floor(areaM2 / 2.8), 2, 12);
                        slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = rackCount });
                        if (ContainsAny(normName, "убороч", "куи"))
                        {
                            AddIfValid(slots, kitchenSinkCab ?? sinkVanity, 1);
                        }
                    }
                    break;
                }

                case RoomFunctionalRole.LaundryRoom:
                {
                    int washers = ClampInt((int)Math.Floor(areaM2 / 6.0), 1, 3);
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = washers });
                    AddIfValid(slots, dryer, Math.Max(1, washers - 1));
                    AddIfValid(slots, kitchenSinkCab, 1);
                    AddIfValid(slots, shelves, 2);
                    break;
                }

                case RoomFunctionalRole.LockerWardrobe:
                {
                    int cabCount = ClampInt((int)Math.Floor(areaM2 / 2.8), 2, 10);
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = cabCount });
                    AddIfValid(slots, bench, ClampInt((int)Math.Floor(areaM2 / 6.0), 1, 4));
                    break;
                }

                case RoomFunctionalRole.OfficeCabinet:
                {
                    bool singleExec = ContainsAny(normName, "директор", "руководит", "управляющ", "охран", "касс", "комендант");
                    int desksCount = singleExec ? 1 : ClampInt((int)Math.Floor(areaM2 / 7.5), 1, 8);
                    slots.Add(new RoomKitSlot
                    {
                        FamilyPath = primaryPath,
                        TargetCount = desksCount,
                        CompanionInFrontPath = chairOffice,
                        CompanionDistanceMm = 650.0,
                        CompanionFaceParent = true
                    });
                    AddIfValid(slots, filingCab ?? wardrobe, ClampInt((int)Math.Ceiling(desksCount * 0.6), 1, 4));
                    if (areaM2 >= 14.0 && (singleExec || ContainsAny(normName, "приемн", "ресепш", "персонал")))
                    {
                        AddIfValid(slots, sofa, 1, coffeeTable, 800.0);
                    }
                    break;
                }

                case RoomFunctionalRole.MeetingRoom:
                {
                    slots.Add(new RoomKitSlot
                    {
                        FamilyPath = primaryPath,
                        TargetCount = 1,
                        PlaceInCenterSingle = true
                    });
                    AddIfValid(slots, filingCab ?? tvUnit, 1);
                    break;
                }

                case RoomFunctionalRole.LectureClassroom:
                {
                    slots.Add(new RoomKitSlot
                    {
                        FamilyPath = primaryPath,
                        TargetCount = 60,
                        PlaceInCenterGrid = true
                    });
                    AddIfValid(slots, desk, 1, chairOffice, 650.0);
                    break;
                }

                case RoomFunctionalRole.LoungeLobby:
                {
                    int sofas = ClampInt((int)Math.Floor(areaM2 / 10.0), 1, 5);
                    slots.Add(new RoomKitSlot
                    {
                        FamilyPath = primaryPath,
                        TargetCount = sofas,
                        CompanionInFrontPath = coffeeTable,
                        CompanionDistanceMm = 850.0,
                        CompanionFaceParent = true
                    });
                    AddIfValid(slots, armchair, ClampInt((int)Math.Floor(areaM2 / 12.0), 1, 4));
                    if (ContainsAny(normName, "гостин", "отдых"))
                    {
                        AddIfValid(slots, tvUnit, 1);
                    }
                    break;
                }

                case RoomFunctionalRole.BathroomWC:
                {
                    if (normName.Contains("умывальн"))
                    {
                        AddIfValid(slots, sinkVanity ?? primaryPath, ClampInt((int)Math.Floor(areaM2 / 2.5), 1, 5));
                    }
                    else
                    {
                        int wcCount = areaM2 < 6.0 ? 1 : ClampInt((int)Math.Floor(areaM2 / 3.8), 2, 5);
                        int sinkCount = areaM2 < 6.0 ? 1 : ClampInt((int)Math.Floor(areaM2 / 4.8), 1, 4);
                        slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = wcCount });
                        if (!string.Equals(primaryPath, sinkVanity, StringComparison.OrdinalIgnoreCase))
                        {
                            AddIfValid(slots, sinkVanity, sinkCount);
                        }
                    }
                    break;
                }

                case RoomFunctionalRole.BathroomFull:
                {
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = 1 });
                    AddIfValid(slots, toilet3d, 1);
                    AddIfValid(slots, sinkVanity, 1);
                    break;
                }

                case RoomFunctionalRole.ShowerRoom:
                {
                    int showers = areaM2 < 5.5 ? 1 : ClampInt((int)Math.Floor(areaM2 / 4.0), 1, 6);
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = showers });
                    AddIfValid(slots, sinkVanity, 1);
                    if (areaM2 >= 6.5)
                    {
                        AddIfValid(slots, bench, 1);
                    }
                    break;
                }

                case RoomFunctionalRole.MedicalRoom:
                {
                    int beds = areaM2 >= 18.0 ? 2 : 1;
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = beds });
                    AddIfValid(slots, desk, 1, chairOffice, 650.0);
                    AddIfValid(slots, wardrobe ?? filingCab, 1);
                    AddIfValid(slots, sinkVanity, 1);
                    break;
                }

                default:
                {
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = 1 });
                    break;
                }
            }

            return slots;
        }

        private static void AddIfValid(
            List<RoomKitSlot> slots,
            string? path,
            int count,
            string? companionPath = null,
            double companionDistMm = 650.0)
        {
            if (string.IsNullOrWhiteSpace(path) || count <= 0 || !File.Exists(path))
            {
                return;
            }

            slots.Add(new RoomKitSlot
            {
                FamilyPath = path,
                TargetCount = count,
                CompanionInFrontPath = !string.IsNullOrWhiteSpace(companionPath) && File.Exists(companionPath) ? companionPath : null,
                CompanionDistanceMm = companionDistMm,
                CompanionFaceParent = true
            });
        }

        /// <summary>
        /// Выполняет очистку старой автомебели и комплексную расстановку мебели по названиям помещений.
        /// </summary>
        public static AutoFurnishResult ExecuteFurnishing(
            Document doc,
            List<RoomFurnishPlanItem> planItems,
            AutoFurnishConfig config,
            bool deletePreviousPluginFurniture)
        {
            List<string> warnings = [];
            List<string> roomSummaries = [];
            int deletedCount = 0;
            int placedCount = 0;
            int roomsFurnished = 0;

            if (deletePreviousPluginFurniture)
            {
                deletedCount = DeletePreviousPluginFurniture(doc);
            }

            List<FurnitureFamilyEntry> scannedFamilies = ScanLibraryFolders(config.LibraryFolders);
            Dictionary<string, FamilySymbol?> symbolCache = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<ElementId, List<XYZ>> roomDoorsMap = CollectDoorsPerRoom(doc);
            List<(XYZ Center, double RadiusFt, ElementId LevelId)> columns = CollectColumns(doc);

            double doorClearanceFt = config.DoorClearanceMm * MmToFeet;
            double baseGridSpacingFt = Math.Max(1200.0, config.GridSpacingMm) * MmToFeet;
            double wallGapFt = Math.Max(100.0, config.WallItemGapMm) * MmToFeet;

            foreach (RoomFurnishPlanItem item in planItems.Where(p => p.IsSelected && p.Role != RoomFunctionalRole.Skip))
            {
                if (string.IsNullOrWhiteSpace(item.SelectedFamilyPath) || !File.Exists(item.SelectedFamilyPath))
                {
                    warnings.Add($"Помещение {item.RoomNumber} «{item.RoomName}»: не найдено подходящее семейство .rfa.");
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

                (List<XYZ> polygon, List<WallSegmentInfo> wallSegments) = ExtractOuterRoomGeometry(doc, room);
                if (polygon.Count < 3)
                {
                    warnings.Add($"Помещение {item.RoomNumber} «{item.RoomName}»: не удалось считать замкнутый контур стен.");
                    continue;
                }

                List<XYZ> doorPoints = roomDoorsMap.TryGetValue(room.Id, out List<XYZ>? dPts) ? dPts : [];
                List<(XYZ Center, double RadiusFt)> levelColumns = columns
                    .Where(c => c.LevelId == level.Id || c.LevelId == ElementId.InvalidElementId)
                    .Select(c => (c.Center, c.RadiusFt))
                    .ToList();

                List<RoomKitSlot> kitSlots = BuildKitSlotsForRoom(
                    item.Role,
                    item.RoomName,
                    item.AreaM2,
                    item.Strategy,
                    item.SelectedFamilyPath,
                    item.UseFullKit,
                    scannedFamilies);

                List<PlacedBox2D> placedBoxes = [];
                int placedInRoom = 0;

                foreach (RoomKitSlot slot in kitSlots)
                {
                    FamilySymbol? symbol = GetOrLoadActivatedSymbol(doc, slot.FamilyPath, symbolCache, warnings);
                    if (symbol == null)
                    {
                        continue;
                    }

                    FamilySymbol? companionSym = null;
                    if (!string.IsNullOrWhiteSpace(slot.CompanionInFrontPath))
                    {
                        companionSym = GetOrLoadActivatedSymbol(doc, slot.CompanionInFrontPath, symbolCache, warnings);
                    }

                    (double wFt, double dFt) = EstimateSymbolFootprintFt(symbol);

                    if (slot.PlaceInCenterSingle)
                    {
                        placedInRoom += PlaceCenterSingleInRoom(
                            doc, level, symbol, room, polygon, doorPoints, levelColumns, placedBoxes,
                            doorClearanceFt, wFt, dFt, warnings);
                    }
                    else if (slot.PlaceInCenterGrid)
                    {
                        double effSpacingFt = item.Role == RoomFunctionalRole.LectureClassroom
                            ? Math.Min(baseGridSpacingFt, 1350.0 * MmToFeet)
                            : baseGridSpacingFt;

                        placedInRoom += PlaceCenterGridInRoom(
                            doc, level, symbol, polygon, doorPoints, levelColumns, placedBoxes,
                            effSpacingFt, doorClearanceFt, wFt, dFt, slot.TargetCount, warnings);
                    }
                    else
                    {
                        placedInRoom += PlaceSlotAlongWalls(
                            doc, level, symbol, companionSym, slot.CompanionDistanceMm * MmToFeet, slot.CompanionFaceParent,
                            polygon, wallSegments, doorPoints, levelColumns, placedBoxes,
                            doorClearanceFt, wallGapFt, wFt, dFt, slot.TargetCount, warnings);
                    }
                }

                if (placedInRoom > 0)
                {
                    placedCount += placedInRoom;
                    roomsFurnished++;
                    roomSummaries.Add($"№{item.RoomNumber} «{item.RoomName}» ({item.AreaM2} м²): {placedInRoom} шт.");
                }
            }

            return new AutoFurnishResult(placedCount, roomsFurnished, deletedCount, roomSummaries, warnings);
        }

        private static FamilySymbol? GetOrLoadActivatedSymbol(
            Document doc,
            string rfaPath,
            Dictionary<string, FamilySymbol?> cache,
            List<string> warnings)
        {
            if (!cache.TryGetValue(rfaPath, out FamilySymbol? symbol))
            {
                symbol = LoadOrFindFamilySymbol(doc, rfaPath, warnings);
                cache[rfaPath] = symbol;
            }

            if (symbol != null && !symbol.IsActive)
            {
                symbol.Activate();
                doc.Regenerate();
            }

            return symbol;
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
                BuiltInCategory.OST_SpecialityEquipment,
                BuiltInCategory.OST_MechanicalEquipment,
                BuiltInCategory.OST_GenericModel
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
            // 1. Сначала пробуем считать точные параметры типоразмера (Ширина/Длина и Глубина/Диаметр)
            double paramW = ReadDoubleParamFt(symbol, "Ширина", "Длина", "Width", "Length", "Диаметр", "Diameter");
            double paramD = ReadDoubleParamFt(symbol, "Глубина", "Depth", "Диаметр", "Diameter");
            if (paramW <= 0.05)
            {
                Parameter? bw = symbol.get_Parameter(BuiltInParameter.FURNITURE_WIDTH);
                if (bw != null && bw.StorageType == StorageType.Double) paramW = bw.AsDouble();
            }
            if (paramD <= 0.05)
            {
                Parameter? bd = symbol.get_Parameter(BuiltInParameter.CASEWORK_DEPTH);
                if (bd != null && bd.StorageType == StorageType.Double) paramD = bd.AsDouble();
            }

            if (paramW > 0.4 && paramW < 25.0 && paramD > 0.4 && paramD < 25.0)
            {
                return (paramW, paramD);
            }

            // 2. Fallback: BoundingBox типоразмера
            try
            {
                BoundingBoxXYZ? bb = symbol.get_BoundingBox(null);
                if (bb != null)
                {
                    double w = Math.Abs(bb.Max.X - bb.Min.X);
                    double d = Math.Abs(bb.Max.Y - bb.Min.Y);
                    if (w > 0.4 && d > 0.4 && w < 25.0 && d < 25.0)
                    {
                        return (w, d);
                    }
                }
            }
            catch
            {
                // Переходим к эвристике по имени
            }

            // 3. Fallback: типичные габариты мебели по названию
            string name = NormalizeRoomName(symbol.FamilyName);
            if (ContainsAny(name, "кровать", "bed")) return (1100 * MmToFeet, 2050 * MmToFeet);
            if (ContainsAny(name, "диван", "sofa")) return (2000 * MmToFeet, 900 * MmToFeet);
            if (ContainsAny(name, "кресло-oonyu", "кресло")) return (800 * MmToFeet, 800 * MmToFeet);
            if (ContainsAny(name, "обеденный круглый со стульями")) return (1800 * MmToFeet, 1800 * MmToFeet);
            if (ContainsAny(name, "переговоров", "эллиптический", "овальный")) return (2400 * MmToFeet, 1200 * MmToFeet);
            if (ContainsAny(name, "обеденный", "круглый")) return (1300 * MmToFeet, 1300 * MmToFeet);
            if (ContainsAny(name, "прикроватный", "кофейный", "концевой")) return (550 * MmToFeet, 550 * MmToFeet);
            if (ContainsAny(name, "письменный", "прямоугольный", "desk")) return (1400 * MmToFeet, 750 * MmToFeet);
            if (ContainsAny(name, "стул")) return (550 * MmToFeet, 550 * MmToFeet);
            if (ContainsAny(name, "стеллаж")) return (1200 * MmToFeet, 500 * MmToFeet);
            if (ContainsAny(name, "шкафчики входные", "высокий шкаф", "картотека", "комод", "шкаф")) return (1000 * MmToFeet, 550 * MmToFeet);
            if (ContainsAny(name, "ванна")) return (1700 * MmToFeet, 750 * MmToFeet);
            if (ContainsAny(name, "душев")) return (950 * MmToFeet, 950 * MmToFeet);
            if (ContainsAny(name, "туалет", "унитаз", "раковина")) return (650 * MmToFeet, 650 * MmToFeet);
            if (ContainsAny(name, "плита", "холодильник", "морозильн", "посудомо", "мойка", "сушилка")) return (850 * MmToFeet, 750 * MmToFeet);
            return (950 * MmToFeet, 750 * MmToFeet);
        }

        private static double ReadDoubleParamFt(Element elem, params string[] names)
        {
            foreach (string n in names)
            {
                Parameter? p = elem.LookupParameter(n);
                if (p != null && p.StorageType == StorageType.Double)
                {
                    double val = p.AsDouble();
                    if (val > 0.05)
                    {
                        return val;
                    }
                }
            }
            return 0.0;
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
                XYZ? pt = (door.Location as LocationPoint)?.Point;
                if (pt == null)
                {
                    BoundingBoxXYZ? bb = door.get_BoundingBox(null);
                    if (bb != null) pt = (bb.Min + bb.Max) * 0.5;
                }

                if (pt == null)
                {
                    continue;
                }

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

        private static List<(XYZ Center, double RadiusFt, ElementId LevelId)> CollectColumns(Document doc)
        {
            List<(XYZ Center, double RadiusFt, ElementId LevelId)> result = [];
            BuiltInCategory[] colCats = [BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns];
            ElementMulticategoryFilter filter = new ElementMulticategoryFilter(colCats);

            foreach (Element col in new FilteredElementCollector(doc).WherePasses(filter).WhereElementIsNotElementType())
            {
                BoundingBoxXYZ? bb = col.get_BoundingBox(null);
                if (bb == null)
                {
                    continue;
                }

                XYZ center = new XYZ((bb.Min.X + bb.Max.X) * 0.5, (bb.Min.Y + bb.Max.Y) * 0.5, 0.0);
                double rx = Math.Abs(bb.Max.X - bb.Min.X) * 0.5;
                double ry = Math.Abs(bb.Max.Y - bb.Min.Y) * 0.5;
                double rad = Math.Max(0.4, Math.Sqrt(rx * rx + ry * ry));
                result.Add((center, rad, col.LevelId));
            }

            return result;
        }

        private static (List<XYZ> Polygon, List<WallSegmentInfo> Segments) ExtractOuterRoomGeometry(Document doc, Room room)
        {
            SpatialElementBoundaryOptions opt = new SpatialElementBoundaryOptions
            {
                SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish
            };

            IList<IList<BoundarySegment>> loops = room.GetBoundarySegments(opt);
            if (loops == null || loops.Count == 0)
            {
                return ([], []);
            }

            IList<BoundarySegment> outerLoop = loops.OrderByDescending(l => l.Sum(s => s.GetCurve().Length)).First();
            List<XYZ> points = [];
            List<WallSegmentInfo> segments = [];

            foreach (BoundarySegment seg in outerLoop)
            {
                Curve c = seg.GetCurve();
                Wall? hostWall = doc.GetElement(seg.ElementId) as Wall;
                IList<XYZ> tess = c.Tessellate();
                for (int i = 0; i < tess.Count - 1; i++)
                {
                    XYZ a = new XYZ(tess[i].X, tess[i].Y, 0.0);
                    XYZ b = new XYZ(tess[i + 1].X, tess[i + 1].Y, 0.0);
                    points.Add(a);
                    double len = a.DistanceTo(b);
                    if (len > 0.2)
                    {
                        segments.Add(new WallSegmentInfo
                        {
                            Start = a,
                            End = b,
                            Length = len,
                            HostWall = hostWall
                        });
                    }
                }
            }

            return (points, segments);
        }

        private static int PlaceSlotAlongWalls(
            Document doc,
            Level level,
            FamilySymbol symbol,
            FamilySymbol? companionSym,
            double companionDistFt,
            bool companionFaceParent,
            List<XYZ> polygon,
            List<WallSegmentInfo> wallSegments,
            List<XYZ> doorPoints,
            List<(XYZ Center, double RadiusFt)> columns,
            List<PlacedBox2D> placedBoxes,
            double doorClearanceFt,
            double wallGapFt,
            double itemWidthFt,
            double itemDepthFt,
            int targetCount,
            List<string> warnings)
        {
            List<WallSegmentInfo> sortedSegs = wallSegments
                .Where(s => s.Length >= itemWidthFt + (250.0 * MmToFeet))
                .OrderByDescending(s => s.Length)
                .ToList();

            double cornerMarginFt = 220.0 * MmToFeet;
            double stepFt = Math.Max(0.8, itemWidthFt + wallGapFt);
            double insetFt = (itemDepthFt * 0.5) + (60.0 * MmToFeet);
            double padFt = 120.0 * MmToFeet;
            int placed = 0;

            (double compWFt, double compDFt) = companionSym != null
                ? EstimateSymbolFootprintFt(companionSym)
                : (0.0, 0.0);

            foreach (WallSegmentInfo seg in sortedSegs)
            {
                if (placed >= targetCount)
                {
                    break;
                }

                XYZ dir = (seg.End - seg.Start).Normalize();
                XYZ norm1 = new XYZ(-dir.Y, dir.X, 0.0);
                XYZ norm2 = new XYZ(dir.Y, -dir.X, 0.0);
                XYZ mid = (seg.Start + seg.End) * 0.5;
                XYZ inwardNormal = IsPointInPolygon(mid + norm1 * 0.4, polygon) ? norm1 : norm2;

                double usableStart = Math.Min(seg.Length * 0.5, cornerMarginFt + (itemWidthFt * 0.5));
                double usableEnd = Math.Max(usableStart, seg.Length - cornerMarginFt - (itemWidthFt * 0.5));

                for (double dist = usableStart; dist <= usableEnd + 1e-4 && placed < targetCount; dist += stepFt)
                {
                    XYZ wallPt = seg.Start + dir * dist;
                    XYZ candidate = wallPt + inwardNormal * insetFt;

                    PlacedBox2D box = new PlacedBox2D
                    {
                        Center = candidate,
                        AxisAlong = dir,
                        AxisInward = inwardNormal,
                        HalfWidth = itemWidthFt * 0.5,
                        HalfDepth = itemDepthFt * 0.5
                    };

                    if (!IsBoxInsideRoomAndClear(box, polygon, doorPoints, columns, placedBoxes, doorClearanceFt, padFt))
                    {
                        continue;
                    }

                    if (!TryPlaceAndOrientInstance(doc, level, symbol, candidate, wallPt, seg.HostWall, inwardNormal, warnings))
                    {
                        break;
                    }

                    placedBoxes.Add(box);
                    placed++;

                    // Размещаем парный элемент перед основным (например, рабочее кресло перед столом или столик перед диваном)
                    if (companionSym != null)
                    {
                        XYZ compPt = candidate + inwardNormal * ((itemDepthFt * 0.5) + companionDistFt);
                        XYZ compFacing = companionFaceParent ? -inwardNormal : inwardNormal;
                        PlacedBox2D compBox = new PlacedBox2D
                        {
                            Center = compPt,
                            AxisAlong = dir,
                            AxisInward = inwardNormal,
                            HalfWidth = compWFt * 0.5,
                            HalfDepth = compDFt * 0.5
                        };

                        if (IsBoxInsideRoomAndClear(compBox, polygon, doorPoints, columns, placedBoxes, doorClearanceFt * 0.85, 60.0 * MmToFeet))
                        {
                            if (TryPlaceAndOrientInstance(doc, level, companionSym, compPt, compPt, null, compFacing, warnings))
                            {
                                placedBoxes.Add(compBox);
                                placed++;
                            }
                        }
                    }
                }
            }

            return placed;
        }

        private static int PlaceCenterGridInRoom(
            Document doc,
            Level level,
            FamilySymbol symbol,
            List<XYZ> polygon,
            List<XYZ> doorPoints,
            List<(XYZ Center, double RadiusFt)> columns,
            List<PlacedBox2D> placedBoxes,
            double gridSpacingFt,
            double doorClearanceFt,
            double itemWidthFt,
            double itemDepthFt,
            int maxCount,
            List<string> warnings)
        {
            double minX = polygon.Min(p => p.X);
            double maxX = polygon.Max(p => p.X);
            double minY = polygon.Min(p => p.Y);
            double maxY = polygon.Max(p => p.Y);

            double wallMarginFt = Math.Max(itemWidthFt, itemDepthFt) * 0.6 + (650.0 * MmToFeet);
            double padFt = 200.0 * MmToFeet;
            int placed = 0;

            for (double x = minX + wallMarginFt; x <= maxX - wallMarginFt && placed < maxCount; x += gridSpacingFt)
            {
                for (double y = minY + wallMarginFt; y <= maxY - wallMarginFt && placed < maxCount; y += gridSpacingFt)
                {
                    XYZ candidate = new XYZ(x, y, 0.0);
                    if (DistanceToPolygonEdges(candidate, polygon) < wallMarginFt * 0.8)
                    {
                        continue;
                    }

                    PlacedBox2D box = new PlacedBox2D
                    {
                        Center = candidate,
                        AxisAlong = XYZ.BasisX,
                        AxisInward = XYZ.BasisY,
                        HalfWidth = itemWidthFt * 0.5,
                        HalfDepth = itemDepthFt * 0.5
                    };

                    if (!IsBoxInsideRoomAndClear(box, polygon, doorPoints, columns, placedBoxes, doorClearanceFt, padFt))
                    {
                        continue;
                    }

                    if (!TryPlaceAndOrientInstance(doc, level, symbol, candidate, candidate, null, XYZ.BasisY, warnings))
                    {
                        return placed;
                    }

                    placedBoxes.Add(box);
                    placed++;
                }
            }

            return placed;
        }

        private static int PlaceCenterSingleInRoom(
            Document doc,
            Level level,
            FamilySymbol symbol,
            Room room,
            List<XYZ> polygon,
            List<XYZ> doorPoints,
            List<(XYZ Center, double RadiusFt)> columns,
            List<PlacedBox2D> placedBoxes,
            double doorClearanceFt,
            double itemWidthFt,
            double itemDepthFt,
            List<string> warnings)
        {
            XYZ center = room.Location is LocationPoint lp
                ? new XYZ(lp.Point.X, lp.Point.Y, 0.0)
                : new XYZ(polygon.Average(p => p.X), polygon.Average(p => p.Y), 0.0);

            double spanX = polygon.Max(p => p.X) - polygon.Min(p => p.X);
            double spanY = polygon.Max(p => p.Y) - polygon.Min(p => p.Y);
            XYZ along = spanX >= spanY ? XYZ.BasisX : XYZ.BasisY;
            XYZ inward = spanX >= spanY ? XYZ.BasisY : new XYZ(-1.0, 0.0, 0.0);

            PlacedBox2D box = new PlacedBox2D
            {
                Center = center,
                AxisAlong = along,
                AxisInward = inward,
                HalfWidth = itemWidthFt * 0.5,
                HalfDepth = itemDepthFt * 0.5
            };

            if (!IsPointInPolygon(center, polygon) || IsNearAny(center, doorPoints, doorClearanceFt * 0.65) ||
                IsNearColumn(box, columns))
            {
                return 0;
            }

            if (!TryPlaceAndOrientInstance(doc, level, symbol, center, center, null, inward, warnings))
            {
                return 0;
            }

            placedBoxes.Add(box);
            return 1;
        }

        private static bool TryPlaceAndOrientInstance(
            Document doc,
            Level level,
            FamilySymbol symbol,
            XYZ locationXY,
            XYZ wallProjectionXY,
            Wall? hostWall,
            XYZ targetFacingNormal,
            List<string> warnings)
        {
            try
            {
                FamilyPlacementType placementType = symbol.Family.FamilyPlacementType;
                FamilyInstance? inst = null;

                if (placementType == FamilyPlacementType.OneLevelBasedHosted)
                {
                    if (hostWall == null)
                    {
                        return false;
                    }

                    XYZ wallPt = new XYZ(wallProjectionXY.X, wallProjectionXY.Y, level.Elevation);
                    inst = doc.Create.NewFamilyInstance(wallPt, symbol, hostWall, level, StructuralType.NonStructural);
                }
                else
                {
                    XYZ pt = new XYZ(locationXY.X, locationXY.Y, level.Elevation);
                    inst = doc.Create.NewFamilyInstance(pt, symbol, level, StructuralType.NonStructural);

                    XYZ? currentFacing = inst.FacingOrientation;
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
                }

                if (inst != null)
                {
                    Parameter? commentParam = inst.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                    if (commentParam != null && !commentParam.IsReadOnly)
                    {
                        commentParam.Set(PluginMarkerComment);
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                string msg = $"Семейство '{symbol.FamilyName}' не удалось разместить без специальной основы ({ex.Message.Split('\n')[0]}).";
                if (!warnings.Contains(msg))
                {
                    warnings.Add(msg);
                }
            }

            return false;
        }

        private static bool IsBoxInsideRoomAndClear(
            PlacedBox2D box,
            List<XYZ> polygon,
            List<XYZ> doorPoints,
            List<(XYZ Center, double RadiusFt)> columns,
            List<PlacedBox2D> placedBoxes,
            double doorClearanceFt,
            double padFt)
        {
            if (!IsPointInPolygon(box.Center, polygon))
            {
                return false;
            }

            // Проверяем все 4 угла габарита мебели, чтобы углы не вылезали за дугообразные или косые стены
            double hw = Math.Max(0.1, box.HalfWidth * 0.9);
            double hd = Math.Max(0.1, box.HalfDepth * 0.9);
            XYZ c1 = box.Center + box.AxisAlong * hw + box.AxisInward * hd;
            XYZ c2 = box.Center - box.AxisAlong * hw + box.AxisInward * hd;
            XYZ c3 = box.Center + box.AxisAlong * hw - box.AxisInward * hd;
            XYZ c4 = box.Center - box.AxisAlong * hw - box.AxisInward * hd;

            if (!IsPointInPolygon(c1, polygon) || !IsPointInPolygon(c2, polygon) ||
                !IsPointInPolygon(c3, polygon) || !IsPointInPolygon(c4, polygon))
            {
                return false;
            }

            if (IsNearAny(box.Center, doorPoints, doorClearanceFt))
            {
                return false;
            }

            if (IsNearColumn(box, columns))
            {
                return false;
            }

            foreach (PlacedBox2D existing in placedBoxes)
            {
                if (DoBoxesOverlap2D(box, existing, padFt))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsNearColumn(PlacedBox2D box, List<(XYZ Center, double RadiusFt)> columns)
        {
            double boxRad = Math.Sqrt(box.HalfWidth * box.HalfWidth + box.HalfDepth * box.HalfDepth);
            foreach (var col in columns)
            {
                double minDist = boxRad + col.RadiusFt + (200.0 * MmToFeet);
                double dx = box.Center.X - col.Center.X;
                double dy = box.Center.Y - col.Center.Y;
                if ((dx * dx + dy * dy) < minDist * minDist)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool DoBoxesOverlap2D(PlacedBox2D a, PlacedBox2D b, double padFt)
        {
            XYZ diff = b.Center - a.Center;
            ReadOnlySpan<XYZ> axes = [a.AxisAlong, a.AxisInward, b.AxisAlong, b.AxisInward];

            foreach (XYZ axis in axes)
            {
                double distProj = Math.Abs(diff.X * axis.X + diff.Y * axis.Y);
                double projA = Math.Abs(a.AxisAlong.X * axis.X + a.AxisAlong.Y * axis.Y) * (a.HalfWidth + padFt * 0.5)
                             + Math.Abs(a.AxisInward.X * axis.X + a.AxisInward.Y * axis.Y) * (a.HalfDepth + padFt * 0.5);
                double projB = Math.Abs(b.AxisAlong.X * axis.X + b.AxisAlong.Y * axis.Y) * (b.HalfWidth + padFt * 0.5)
                             + Math.Abs(b.AxisInward.X * axis.X + b.AxisInward.Y * axis.Y) * (b.HalfDepth + padFt * 0.5);

                if (distProj >= projA + projB)
                {
                    return false;
                }
            }

            return true;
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

        private static int ClampInt(int val, int min, int max) => Math.Max(min, Math.Min(max, val));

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
