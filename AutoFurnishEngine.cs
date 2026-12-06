using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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

    public enum RestroomSubMode
    {
        StandardWC,
        ToiletStallOnly,
        WashroomSinksOnly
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
        public int ConfigVersion { get; set; } = 3;
        public List<string> LibraryFolders { get; set; } = [];
        public List<CustomRoomNameRule> CustomRules { get; set; } = [];
        public double GridSpacingMm { get; set; } = 2400.0;
        public double DoorClearanceMm { get; set; } = 1150.0;
        public double WallItemGapMm { get; set; } = 250.0;
    }

    public sealed class RoomFurnishPlanItem
    {
        public ElementId RoomId { get; set; } = ElementId.InvalidElementId;
        public ElementId LevelId { get; set; } = ElementId.InvalidElementId;
        public double LevelElevationFt { get; set; }
        public string RoomNumber { get; set; } = string.Empty;
        public string RoomName { get; set; } = string.Empty;
        public string SuggestedRoomName { get; set; } = string.Empty;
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
        int SpellFixedCount,
        List<RoomSpellFixItem> SpellFixes,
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
        public double SameSlotGapMm { get; init; } = 250.0;
        public double WallBackGapMm { get; init; } = 30.0;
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
        public int SlotIndex { get; init; }
        public double SameSlotGapFt { get; init; }
    }

    /// <summary>
    /// Интеллектуальный движок автоматической расстановки мебели и оборудования по названиям помещений Revit.
    /// Поддерживает ГОСТ-обозначения (С/У, С/У М, С/У Ж, КУИ, ЛК, ЭЩ, ИТП), исправляет смешение латиницы/кириллицы,
    /// распознаёт топологию общественных санузлов (умывальная зона + кабинки С/У) и выравнивает спинки приборов по стенам.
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
            string userPackDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "RevitFamilies_Restaurant_Hostel");

            string[] candidates =
            [
                userPackDir,
                @"C:\Users\gygly\Documents\RevitFamilies_Restaurant_Hostel",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Мебель",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Шкафы",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Сантехника",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Оборудование",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Специальное оборудование",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Система меблировки"
            ];

            return candidates
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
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

                        if (cfg.ConfigVersion < 3)
                        {
                            List<string> defaults = GetDefaultRevit2026LibraryFolders();
                            for (int i = defaults.Count - 1; i >= 0; i--)
                            {
                                string defFolder = defaults[i];
                                if (!cfg.LibraryFolders.Contains(defFolder, StringComparer.OrdinalIgnoreCase))
                                {
                                    cfg.LibraryFolders.Insert(0, defFolder);
                                }
                            }
                            cfg.ConfigVersion = 3;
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
                ConfigVersion = 3,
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

        /// <summary>
        /// Нормализует название помещения и приводит латинские буквы-двойники (C/У, C/Y, M, H, P, O, A, E, T, X, B, K) к кириллице.
        /// </summary>
        public static string NormalizeRoomName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return string.Empty;
            }

            return ToCyrillicLookalikes(name.Trim().ToLowerInvariant().Replace('ё', 'е'));
        }

        private static string ToCyrillicLookalikes(string lower)
        {
            StringBuilder sb = new StringBuilder(lower.Length);
            foreach (char ch in lower)
            {
                char mapped = ch switch
                {
                    'a' => 'а',
                    'b' => 'в',
                    'c' => 'с',
                    'e' => 'е',
                    'h' => 'н',
                    'k' => 'к',
                    'm' => 'м',
                    'o' => 'о',
                    'p' => 'р',
                    't' => 'т',
                    'x' => 'х',
                    'y' => 'у',
                    _ => ch
                };
                sb.Append(mapped);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Формирует план расстановки мебели строго на основе названий помещений проекта, топологии санузлов и пользовательских правил.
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

            // Сначала исправляем опечатки в памяти для точного распознавания ролей и анализируем связность санузлов
            var tempInfos = new List<(Room Room, string RawName, string CorrectedName, double AreaM2, RoomFunctionalRole Role, PlacementStrategy Strategy, CustomRoomNameRule? Custom)>();
            foreach (Room room in rooms)
            {
                string rawName = (room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? room.Name ?? string.Empty).Trim();
                string correctedName = RoomNameSpellChecker.SuggestCorrectedRoomName(rawName);
                double areaM2 = Math.Round(room.Area * SqFeetToSqMeters, 2);
                CustomRoomNameRule? matchedCustom = MatchCustomRule(correctedName, customRules) ?? MatchCustomRule(rawName, customRules);

                RoomFunctionalRole role;
                PlacementStrategy strategy;
                if (matchedCustom != null)
                {
                    role = matchedCustom.Role;
                    strategy = matchedCustom.Strategy;
                }
                else
                {
                    (role, strategy) = InferRoleAndStrategyByRoomName(correctedName, areaM2, preset);
                }

                tempInfos.Add((room, rawName, correctedName, areaM2, role, strategy, matchedCustom));
            }

            Dictionary<ElementId, RestroomSubMode> restroomModes = AnalyzeRestroomSubModes(
                doc,
                tempInfos.Select(t => (t.Room, t.AreaM2, t.Role)).ToList());

            List<RoomFurnishPlanItem> items = [];

            foreach (var info in tempInfos)
            {
                string roomNum = info.Room.Number ?? string.Empty;
                string levelName = levels.TryGetValue(info.Room.LevelId, out Level? lvl) ? lvl.Name : string.Empty;
                RestroomSubMode subMode = restroomModes.TryGetValue(info.Room.Id, out RestroomSubMode sm)
                    ? sm
                    : RestroomSubMode.StandardWC;

                bool useFullKit = info.Custom?.UseFullKit ?? true;
                string? primaryFamily;
                if (info.Custom != null && !string.IsNullOrWhiteSpace(info.Custom.PrimaryFamilyPath) && File.Exists(info.Custom.PrimaryFamilyPath))
                {
                    primaryFamily = info.Custom.PrimaryFamilyPath;
                }
                else
                {
                    primaryFamily = FindPrimaryFamilyForRole(info.Role, availableFamilies, subMode, info.CorrectedName, info.AreaM2);
                }

                string kitSummary = BuildKitPreviewText(
                    info.Role, info.CorrectedName, info.AreaM2, primaryFamily, useFullKit, availableFamilies, subMode);

                items.Add(new RoomFurnishPlanItem
                {
                    RoomId = info.Room.Id,
                    LevelId = info.Room.LevelId,
                    LevelElevationFt = lvl?.Elevation ?? 0.0,
                    RoomNumber = roomNum,
                    RoomName = info.RawName,
                    SuggestedRoomName = info.CorrectedName,
                    LevelName = levelName,
                    AreaM2 = info.AreaM2,
                    IsSelected = info.Role != RoomFunctionalRole.Skip && primaryFamily != null,
                    Role = info.Role,
                    Strategy = info.Strategy,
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
        /// Определяет функциональное назначение и стратегию расстановки по названию помещения (с поддержкой ГОСТ-сокращений и опечаток).
        /// </summary>
        public static (RoomFunctionalRole Role, PlacementStrategy Strategy) InferRoleAndStrategyByRoomName(
            string roomName,
            double areaM2,
            FurnishPreset preset)
        {
            if (string.IsNullOrWhiteSpace(roomName))
            {
                return (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall);
            }

            string rawLower = roomName.Trim().ToLowerInvariant().Replace('ё', 'е');
            string cyr = ToCyrillicLookalikes(rawLower);

            // 1. Транзитные, коридорные (включая опечатки «коридо», «корридор», «коридо туалета»), тамбуры, шлюзы и тех. помещения — ВСЕГДА ПРОПУСКАЕМ
            if (ContainsAny(cyr,
                    "корид", "коррид", "корр.", "проход", "переход", "галере", "тамбур", "шлюз", "предбан",
                    "лестниц", "лестнич", "лифт", "шахт", "венткамер", "вентиляц", "электрощит", "щитов",
                    "теплов", "котельн", "насосн", "водомер", "мусорокам", "технич", "тех. пом", "техпом",
                    "чердак", "кровл", "балкон", "лоджи", "террас", "крыльц", "пандус", "рамп", "дебаркадер",
                    "серверн", "кроссов", "слаботоч") ||
                HasWholeToken(cyr, "лк", "ллу", "эщ", "итп", "тп", "ву") ||
                ContainsAny(rawLower,
                    "corridor", "hallway", "passage", "vestibule", "stair", "shaft", "elevator", "lift", "balcony", "terrace", "mech"))
            {
                return (RoomFunctionalRole.Skip, PlacementStrategy.AlongWall);
            }

            // 2. Моечная посуды (проверяем ДО санузлов и кухонь, чтобы «Общ. мойка» не попадала в санузлы)
            if (ContainsAny(cyr,
                    "моечн", "общ. мойк", "общ.мойк", "общая мойк", "мойка посуд", "мойка столов",
                    "мойка кухон", "мойка тар", "посудомо") ||
                cyr == "мойка" ||
                ContainsAny(rawLower, "dishwash", "scullery"))
            {
                return (RoomFunctionalRole.Dishwashing, PlacementStrategy.AlongWall);
            }

            // 3. Постирочная / Прачечная / Гладильная
            if (ContainsAny(cyr, "постироч", "прачеч", "гладиль", "сушильн") ||
                ContainsAny(rawLower, "laundry"))
            {
                return (RoomFunctionalRole.LaundryRoom, PlacementStrategy.AlongWall);
            }

            // 4. Кладовые / КУИ / ПУИ / Склады / Холодильные камеры (проверяем ДО «уборной», чтобы «уборочного инвентаря» не попало в туалет!)
            if (ContainsAny(cyr,
                    "кладов", "склад", "хранен", "инвентар", "убороч", "бельев", "архив", "книгохран",
                    "холодильн", "морозильн", "охлаждаем", "загрузоч", "тарн") ||
                HasWholeToken(cyr, "куи", "пуи") ||
                ContainsAny(rawLower, "storage", "pantry", "closet", "archive"))
            {
                return (RoomFunctionalRole.StoragePantry, PlacementStrategy.AlongWall);
            }

            // 5. Ванная / Душевая / Санузел (включая ГОСТ: «С/У», «C/У», «С/У М», «С/У Ж», «С.У.», «СУ», «Уборная», «WC»)
            if (ContainsAny(cyr, "ванн", "совмещенный с/у", "совмещенный санузел") ||
                ContainsAny(rawLower, "bathroom"))
            {
                return (RoomFunctionalRole.BathroomFull, PlacementStrategy.AlongWall);
            }

            if (ContainsAny(cyr, "душев", "преддушев") ||
                HasWholeToken(cyr, "душ") ||
                ContainsAny(rawLower, "shower"))
            {
                return (RoomFunctionalRole.ShowerRoom, PlacementStrategy.AlongWall);
            }

            if (IsGostSanuzelName(cyr) ||
                ContainsAny(cyr, "санузел", "сан. узел", "сан.узел", "сан узел", "туалет", "уборн", "умывальн", "писсуар") ||
                HasWholeToken(rawLower, "wc") ||
                ContainsAny(rawLower, "restroom", "toilet", "lavatory", "washroom"))
            {
                return (RoomFunctionalRole.BathroomWC, PlacementStrategy.AlongWall);
            }

            // 6. Гардеробные / Раздевалки
            if (ContainsAny(cyr, "гардероб", "раздевал", "камера хран", "вешалк") ||
                ContainsAny(rawLower, "locker", "wardrobe", "dressing", "changing"))
            {
                return (RoomFunctionalRole.LockerWardrobe, PlacementStrategy.AlongWall);
            }

            // 7. Холодный / Заготовочный цех vs Горячий цех / Кухня
            if (ContainsAny(cyr,
                    "холодный цех", "мясо-рыб", "мясной", "рыбный", "овощной", "заготовоч",
                    "раздаточ", "сервировоч", "фасовоч", "нарезк", "холодной обраб") ||
                ContainsAny(rawLower, "prep"))
            {
                return (RoomFunctionalRole.KitchenColdPrep, PlacementStrategy.AlongWall);
            }

            if (ContainsAny(cyr,
                    "кухн", "пищеблок", "горячий цех", "доготовоч", "пекарн", "кондитер", "выпечк",
                    "варочн", "мучной", "кулинар") ||
                ContainsAny(rawLower, "kitchen"))
            {
                return (RoomFunctionalRole.KitchenHot, PlacementStrategy.AlongWall);
            }

            // 8. Переговорные / Конференц-залы и Аудитории / Учебные классы (ДО общего слова «зал»)
            if (ContainsAny(cyr, "переговор", "конференц", "совещан", "брифинг", "заседаний") ||
                ContainsAny(rawLower, "conference", "meeting", "boardroom"))
            {
                return (RoomFunctionalRole.MeetingRoom, PlacementStrategy.CenterSingle);
            }

            if (ContainsAny(cyr, "аудитор", "учебн", "лекцион", "класс", "актовый", "семинар") ||
                ContainsAny(rawLower, "lecture", "classroom", "auditorium"))
            {
                return (RoomFunctionalRole.LectureClassroom, PlacementStrategy.CenterGrid);
            }

            if (ContainsAny(cyr, "торгов", "магазин", "маркет", "выставоч"))
            {
                return (RoomFunctionalRole.StoragePantry, PlacementStrategy.AlongWall);
            }

            // 9. Обеденный зал / Ресторан / Кафе / Столовая / Бар
            if (ContainsAny(cyr,
                    "зал", "ресторан", "кафе", "столов", "обеден", "банкет", "буфет", "кофейн",
                    "бар", "трапезн", "фудкорт", "приема пищи", "прием пищи", "чайная", "пиццер") ||
                ContainsAny(rawLower, "dining", "restaurant", "cafe", "canteen", "bar"))
            {
                return (RoomFunctionalRole.RestaurantHall, PlacementStrategy.CenterGridAndWalls);
            }

            // 10. Медпункт / Палата / Процедурная
            if (ContainsAny(cyr, "медпункт", "медицин", "врач", "процедур", "палат", "изолятор", "прививоч", "перевязоч") ||
                ContainsAny(rawLower, "medical", "nurse", "ward"))
            {
                return (RoomFunctionalRole.MedicalRoom, PlacementStrategy.AlongWall);
            }

            // 11. Хостел / Дормиторий / Многоместные спальни
            int parsedBeds = ParseCapacityFromRoomName(cyr);
            if (ContainsAny(cyr, "хостел", "дормитор", "общежит", "многомест", "казарм") ||
                ContainsAny(rawLower, "dorm", "hostel") ||
                parsedBeds >= 4)
            {
                return (RoomFunctionalRole.HostelDorm, PlacementStrategy.AlongWall);
            }

            // 12. Жилые комнаты / Спальни / Номера отеля
            if (ContainsAny(cyr, "спальн", "жилая", "жилое", "номер", "люкс", "полулюкс", "апартамент", "гостев", "детск", "комната матер") ||
                ContainsAny(rawLower, "bedroom", "guest room", "suite"))
            {
                return (RoomFunctionalRole.BedroomHotel, PlacementStrategy.AlongWall);
            }

            // 13. Офисы / Кабинеты / Администрация / Персонал / Ресепшн / Охрана
            if (ContainsAny(cyr,
                    "кабинет", "офис", "коворкинг", "читальн", "библиотек", "администра", "директор",
                    "руководит", "управляющ", "бухгалтер", "персонал", "бытов", "охран", "диспетчер",
                    "дежурн", "комендант", "секретар", "приемн", "ресепш", "рецепш", "касс", "регистратур") ||
                ContainsAny(rawLower, "office", "study", "reception", "staff", "security", "admin"))
            {
                return (RoomFunctionalRole.OfficeCabinet, PlacementStrategy.AlongWall);
            }

            // 14. Холл / Вестибюль / Гостиная / Зона отдыха / Ожидание
            if (ContainsAny(cyr,
                    "гостин", "общая комнат", "отдых", "ожидан", "вестибюл", "фойе", "лобби",
                    "лаунж", "холл", "рекреац", "кулуа", "кальян", "каминн") ||
                ContainsAny(rawLower, "living", "lounge", "lobby", "waiting", "foyer"))
            {
                return (RoomFunctionalRole.LoungeLobby, PlacementStrategy.AlongWall);
            }

            if (ContainsAny(cyr, "комнат") || ContainsAny(rawLower, "room"))
            {
                return preset == FurnishPreset.OfficeFallback
                    ? (RoomFunctionalRole.OfficeCabinet, PlacementStrategy.AlongWall)
                    : (RoomFunctionalRole.BedroomHotel, PlacementStrategy.AlongWall);
            }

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

        private static bool IsGostSanuzelName(string cyrNormalized)
        {
            // Ловит: "с/у", "с/у м", "с/у ж", "с/у мгн", "с/у 1", "с.у.", "с-у", "с\у", "су", "су м", "су ж"
            return Regex.IsMatch(cyrNormalized, @"(^|[\s.,;:(])с\s*[/\\.\-]\s*у($|[\s.,;:)\dа-я])") ||
                   HasWholeToken(cyrNormalized, "су");
        }

        private static bool HasWholeToken(string text, params string[] tokens)
        {
            foreach (string token in tokens)
            {
                if (Regex.IsMatch(text, $@"(^|[\s.,;:/\\\-()]){Regex.Escape(token)}($|[\s.,;:/\\\-()\d])"))
                {
                    return true;
                }
            }
            return false;
        }

        private static int ParseCapacityFromRoomName(string normalizedName)
        {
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

        /// <summary>
        /// Определяет связь между общими умывальными («С/У М», «С/У Ж») и примыкающими к ним индивидуальными кабинками («С/У» до 3.8 м²).
        /// В маленьких кабинках ставится только унитаз напротив двери, а в общей зоне перед кабинками — только раковины (без открытых унитазов).
        /// </summary>
        private static Dictionary<ElementId, RestroomSubMode> AnalyzeRestroomSubModes(
            Document doc,
            List<(Room Room, double AreaM2, RoomFunctionalRole Role)> roomInfos)
        {
            Dictionary<ElementId, RestroomSubMode> modes = [];
            var wcRooms = roomInfos.Where(r => r.Role == RoomFunctionalRole.BathroomWC).ToList();
            if (wcRooms.Count == 0)
            {
                return modes;
            }

            Dictionary<ElementId, List<XYZ>> polygons = [];
            foreach (var wc in wcRooms)
            {
                (List<XYZ> poly, _) = ExtractOuterRoomGeometry(doc, wc.Room);
                if (poly.Count >= 3)
                {
                    polygons[wc.Room.Id] = poly;
                }
            }

            // Собираем двери и определяем, какие санузлы соединены дверями друг с другом
            List<FamilyInstance> doors = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Doors)
                .WhereElementIsNotElementType()
                .OfType<FamilyInstance>()
                .ToList();

            double proximityFt = 480.0 * MmToFeet;
            HashSet<(ElementId, ElementId)> connectedPairs = [];

            foreach (FamilyInstance door in doors)
            {
                XYZ? doorPt = GetDoorPoint(door);
                if (doorPt == null)
                {
                    continue;
                }

                HashSet<ElementId> touchingWcIds = [];
                if (door.FromRoom != null && polygons.ContainsKey(door.FromRoom.Id))
                {
                    touchingWcIds.Add(door.FromRoom.Id);
                }
                if (door.ToRoom != null && polygons.ContainsKey(door.ToRoom.Id))
                {
                    touchingWcIds.Add(door.ToRoom.Id);
                }

                foreach (var wc in wcRooms)
                {
                    if (wc.Room.LevelId != door.LevelId && door.LevelId != ElementId.InvalidElementId)
                    {
                        continue;
                    }

                    if (polygons.TryGetValue(wc.Room.Id, out List<XYZ>? poly) &&
                        DistanceToPolygonEdges(doorPt, poly) <= proximityFt)
                    {
                        touchingWcIds.Add(wc.Room.Id);
                    }
                }

                List<ElementId> ids = touchingWcIds.ToList();
                for (int i = 0; i < ids.Count; i++)
                {
                    for (int j = i + 1; j < ids.Count; j++)
                    {
                        connectedPairs.Add((ids[i], ids[j]));
                        connectedPairs.Add((ids[j], ids[i]));
                    }
                }
            }

            Dictionary<ElementId, double> areaById = wcRooms.ToDictionary(w => w.Room.Id, w => w.AreaM2);

            foreach (var wc in wcRooms)
            {
                ElementId id = wc.Room.Id;
                string norm = NormalizeRoomName(wc.Room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? wc.Room.Name);

                if (norm.Contains("умывальн"))
                {
                    modes[id] = RestroomSubMode.WashroomSinksOnly;
                    continue;
                }

                // Очень маленькая кабинка С/У (до 2.5 м²) — физически помещает только 1 унитаз
                if (wc.AreaM2 <= 2.55)
                {
                    modes[id] = RestroomSubMode.ToiletStallOnly;
                    continue;
                }

                // Кабинка С/У до 3.8 м², открывающаяся в более крупное помещение С/У (С/У М / С/У Ж)
                if (wc.AreaM2 <= 3.85)
                {
                    bool opensToLargerWc = connectedPairs.Any(p =>
                        p.Item1 == id && areaById.TryGetValue(p.Item2, out double otherArea) && otherArea > 4.2);
                    if (opensToLargerWc)
                    {
                        modes[id] = RestroomSubMode.ToiletStallOnly;
                        continue;
                    }
                }

                // Крупное помещение С/У (например, С/У М 9.07 м², С/У Ж 10.24 м²), в которое выходят маленькие кабинки С/У
                if (wc.AreaM2 > 4.2)
                {
                    bool hasAttachedStalls = connectedPairs.Any(p =>
                        p.Item1 == id && areaById.TryGetValue(p.Item2, out double stallArea) && stallArea <= 3.85);
                    if (hasAttachedStalls)
                    {
                        modes[id] = RestroomSubMode.WashroomSinksOnly;
                        continue;
                    }
                }

                modes[id] = RestroomSubMode.StandardWC;
            }

            return modes;
        }

        public static string? FindPrimaryFamilyForRole(
            RoomFunctionalRole role,
            List<FurnitureFamilyEntry> families,
            RestroomSubMode restroomSubMode = RestroomSubMode.StandardWC,
            string? roomName = null,
            double areaM2 = 15.0)
        {
            if (families.Count == 0 || role == RoomFunctionalRole.Skip)
            {
                return null;
            }

            string norm = NormalizeRoomName(roomName);
            bool isDisabledMgn = ContainsAny(norm, "мгн", "инвалид", "универсальн");

            if (role == RoomFunctionalRole.BathroomWC && restroomSubMode == RestroomSubMode.WashroomSinksOnly)
            {
                return FindBestFamilyByKeywords(
                    families,
                    "туалетный столик с раковиной-квадратный",
                    "sink bathroom modern - shelf (1)",
                    "sink cloakroom - modern",
                    "туалетный столик с раковиной",
                    "двухдверный модуль с раковиной",
                    "раковина-одиночная",
                    "раковина")?.FullPath;
            }

            if (role == RoomFunctionalRole.BathroomWC && isDisabledMgn)
            {
                string? mgnWc = FindBestFamilyByKeywords(families, "3d disabled toilet", "туалет-домашний-3d", "wc with cistern (1)")?.FullPath;
                if (mgnWc != null) return mgnWc;
            }

            if (role == RoomFunctionalRole.ShowerRoom && isDisabledMgn)
            {
                string? mgnSh = FindBestFamilyByKeywords(families, "3d disabled shower", "basin shower - stall", "душевая кабинка")?.FullPath;
                if (mgnSh != null) return mgnSh;
            }

            if (role == RoomFunctionalRole.OfficeCabinet && ContainsAny(norm, "ресепш", "рецепш", "регистратур", "администратор"))
            {
                string? rec = FindBestFamilyByKeywords(families, "reception desk", "desk - reception (1)", "desk - reception", "стол-прямоугольный")?.FullPath;
                if (rec != null) return rec;
            }

            if (role == RoomFunctionalRole.BedroomHotel && areaM2 >= 13.5 &&
                ContainsAny(norm, "люкс", "полулюкс", "спальн", "двуспаль", "апартамент"))
            {
                string? dbl = FindBestFamilyByKeywords(families, "bed double", "bed with padded back", "bed with wooden back", "кровать-стандарт")?.FullPath;
                if (dbl != null) return dbl;
            }

            if (role == RoomFunctionalRole.RestaurantHall && (areaM2 >= 75.0 || norm.Contains("банкет")))
            {
                string? bnq = FindBestFamilyByKeywords(
                    families,
                    "furn-dining circular 8 seater",
                    "table - dining w chairs (1)",
                    "dining circular 4 seater",
                    "обеденный круглый со стульями")?.FullPath;
                if (bnq != null) return bnq;
            }

            string[] keywords = role switch
            {
                RoomFunctionalRole.HostelDorm => ["двухъярус", "bed - bunk", "bed bunk", "bed-bunk", "bunk", "кровать-стандарт", "bed-standard", "кровать", "bed"],
                RoomFunctionalRole.BedroomHotel => ["bed with wooden back", "bed with padded back", "кровать-стандарт", "bed-standard", "кровать-спальное", "кровать", "bed"],
                RoomFunctionalRole.RestaurantHall => ["table - dining w chairs (1)", "dining circular 4 seater", "обеденный круглый со стульями", "table - cafe", "dining table", "стол-обеденный", "стол"],
                RoomFunctionalRole.KitchenHot => ["электрическая-кухонная-плита", "кухонная плита", "кухонная_плита", "кухонная-плита", "мини-кухня", "base - double door for sink", "плита"],
                RoomFunctionalRole.KitchenColdPrep => ["холодильник-дверь_нержавеющая", "холодильник-side", "холодильник", "base - double door for sink", "базовый шкаф-двухдверный модуль с мойкой", "стол-прямоугольный"],
                RoomFunctionalRole.Dishwashing => ["двухдверный модуль с мойкой", "base - double door for sink", "посудомоечная машина", "sink kitchen - large 2 basins", "кухонная мойка", "мойка"],
                RoomFunctionalRole.StoragePantry => ["стеллажи с разделителями", "shelving unit", "стеллажи", "rack01", "book shelving01", "стеллаж", "высокий шкаф"],
                RoomFunctionalRole.LaundryRoom => ["мойка-с_фронтальной_загрузкой", "мойка-сушилка", "стиральн", "сушилка"],
                RoomFunctionalRole.LockerWardrobe => ["locker 4x3", "locker 4x2", "шкафчики входные", "locker x3 row", "lockers 1x3", "локер", "locker", "wardrobe", "шкаф"],
                RoomFunctionalRole.OfficeCabinet => ["письменный", "стол-прямоугольный", "table - rectangular", "рабочая-поверхность-прямоугольная", "desk", "стол"],
                RoomFunctionalRole.MeetingRoom => ["переговоров", "large meeting table", "meeting table", "board table", "стол-эллиптический", "table - ellipse", "стол-обеденный овальный"],
                RoomFunctionalRole.LectureClassroom => ["chair - tablet arm", "chair - auditorium", "стул-лекционный", "стул-стол", "места для сидения-аудитория", "стул"],
                RoomFunctionalRole.LoungeLobby => ["sofa - waiting room", "sofa three seater", "couch - viper", "диван-corbu", "диван", "couch01", "sofa"],
                RoomFunctionalRole.BathroomWC => ["туалет-домашний-3d", "wc with cistern (1)", "wc combination (1)", "унитаз", "туалет", "wc (1)"],
                RoomFunctionalRole.BathroomFull => ["tub bath (1)", "ванна-прямоугольная-3d", "ванна-свободно стоящая-3d", "ванна", "tub bath"],
                RoomFunctionalRole.ShowerRoom => ["basin shower - stall", "shower (1)", "floor shower tray", "душевая кабинка", "душев", "shower"],
                RoomFunctionalRole.MedicalRoom => ["bed - hospital", "кровать-больница", "bed-hospital", "кушетк", "кровать-стандарт"],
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

                bool kwWantsWall = kw.Contains("стена") || kw.Contains("настен") || kw.Contains("wall");
                FurnitureFamilyEntry best = candidates
                    .OrderByDescending(c =>
                    {
                        string n = c.Name.ToLowerInvariant();
                        int score = 0;
                        if (!kwWantsWall &&
                            !n.Contains("стена") && !n.Contains("настенн") && !n.Contains("подвесн") &&
                            !n.Contains("wall based") && !n.Contains("wall-based") && !n.Contains("wall hung") &&
                            !n.Contains("tap ") && !n.Contains("handle") && !n.Contains("grab "))
                        {
                            score += 12;
                        }
                        // Приоритет пользовательскому паку RevitFamilies_Restaurant_Hostel
                        if (c.FullPath.Contains("RevitFamilies_Restaurant_Hostel", StringComparison.OrdinalIgnoreCase))
                        {
                            score += 4;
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

        public static string BuildKitPreviewText(
            RoomFunctionalRole role,
            string roomName,
            double areaM2,
            string? primaryFamilyPath,
            bool useFullKit,
            List<FurnitureFamilyEntry> availableFamilies,
            RestroomSubMode restroomSubMode = RestroomSubMode.StandardWC)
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
                availableFamilies,
                restroomSubMode);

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

        private static List<RoomKitSlot> BuildKitSlotsForRoom(
            RoomFunctionalRole role,
            string roomName,
            double areaM2,
            PlacementStrategy strategy,
            string primaryPath,
            bool useFullKit,
            List<FurnitureFamilyEntry> families,
            RestroomSubMode restroomSubMode)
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

            string? chairOffice = FindBestFamilyByKeywords(families, "chair - office", "chair - desk (1)", "стул-кресло рабочее (с подлокотниками)", "стул-кресло рабочее", "стул-администратор", "стул")?.FullPath;
            string? coffeeTable = FindBestFamilyByKeywords(families, "table - coffee (1)", "стол-кофейный", "table - end", "стол-концевой")?.FullPath;
            string? nightstand = FindBestFamilyByKeywords(families, "table - night stand", "table-night stand", "стол-прикроватный", "тумб")?.FullPath;
            string? wardrobe = FindBestFamilyByKeywords(families, "wardrobe with loft", "wardrobe", "высокий шкаф-две двери", "высокий шкаф-2 двери", "cabinet - storage", "шкаф")?.FullPath;
            string? dresser = FindBestFamilyByKeywords(families, "chest of drawers - 3 doors", "dresser - detailed", "комод", "dresser")?.FullPath;
            string? desk = FindBestFamilyByKeywords(families, "письменный", "стол-прямоугольный", "table - rectangular", "стол")?.FullPath;
            string? receptionDesk = FindBestFamilyByKeywords(families, "reception desk", "desk - reception (1)", "desk - reception")?.FullPath;
            string? buffetUnit = FindBestFamilyByKeywords(families, "buffet01", "buffet02", "sideboard01", "sideboard", "credenza")?.FullPath;
            string? lockers = FindBestFamilyByKeywords(families, "locker 4x2", "locker x2 row", "шкафчики входные", "lockers 1x2", "локер", "locker")?.FullPath;
            string? bench = FindBestFamilyByKeywords(families, "bench - locker room", "скамья-раздевалка", "contemporary bench", "скамья")?.FullPath;
            string? shelves = FindBestFamilyByKeywords(families, "shelving unit", "стеллажи с разделителями", "rack01", "book shelving01", "стеллажи", "стеллаж")?.FullPath;
            string? filingCab = FindBestFamilyByKeywords(families, "cabinet file - lateral 4 drawer", "шкаф-картотека с 4 ящиками", "filing cabinet (1)", "шкаф-картотека")?.FullPath;
            string? sofa = FindBestFamilyByKeywords(families, "couch - viper", "sofa - waiting room", "sofa three seater", "диван-corbu", "couch01", "диван")?.FullPath;
            string? armchair = FindBestFamilyByKeywords(families, "armchair - crescent", "armchair - viper", "кресло-oonyu", "кресло")?.FullPath;
            string? tvUnit = FindBestFamilyByKeywords(families, "entertainment center", "центр развлечений", "wall unit02")?.FullPath;
            string? sinkVanity = FindBestFamilyByKeywords(families, "туалетный столик с раковиной-квадратный", "sink bathroom modern - shelf (1)", "sink cloakroom - modern", "туалетный столик с раковиной", "раковина-одиночная")?.FullPath;
            string? toilet3d = FindBestFamilyByKeywords(families, "туалет-домашний-3d", "wc with cistern (1)", "wc combination (1)", "унитаз", "туалет")?.FullPath;
            string? kitchenSinkCab = FindBestFamilyByKeywords(families, "base - double door for sink", "базовый шкаф-двухдверный модуль с мойкой", "sink kitchen - large 2 basins", "кухонная мойка")?.FullPath;
            string? dishwasher = FindBestFamilyByKeywords(families, "посудомоечная машина")?.FullPath;
            string? fridgeComm = FindBestFamilyByKeywords(families, "холодильник-дверь_нержавеющая", "холодильник-side", "холодильник")?.FullPath;
            string? freezer = FindBestFamilyByKeywords(families, "камера_морозильная-дверь-нержавеющая", "камера_морозильная", "холодильник")?.FullPath;
            string? baseCab = FindBestFamilyByKeywords(families, "base - 3 drawers (1)", "базовый шкаф-2 секции", "base - double door", "базовый шкаф")?.FullPath;
            string? kitchenCart = FindBestFamilyByKeywords(families, "cart01", "cart02")?.FullPath;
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

                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = bedsCount, SameSlotGapMm = 800.0 });
                    AddIfValid(slots, lockers ?? wardrobe, ClampInt((bedsCount + 1) / 2, 1, 5), sameGapMm: 100.0);
                    if (areaM2 >= 12.0)
                    {
                        AddIfValid(slots, desk, 1, chairOffice, 650.0);
                    }
                    AddIfValid(slots, nightstand, ClampInt(bedsCount / 2, 1, 4), sameGapMm: 400.0);
                    break;
                }

                case RoomFunctionalRole.BedroomHotel:
                {
                    int cap = ParseCapacityFromRoomName(normName);
                    int bedsCount = cap > 0 ? ClampInt(cap, 1, 4) : (areaM2 >= 16.0 ? 2 : 1);
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = bedsCount, SameSlotGapMm = 800.0 });
                    AddIfValid(slots, nightstand, bedsCount, sameGapMm: 400.0);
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

                    if (areaM2 >= 20.0)
                    {
                        AddIfValid(slots, sofa, ClampInt((int)Math.Floor(areaM2 / 25.0), 1, 6), sameGapMm: 450.0);
                        AddIfValid(slots, buffetUnit, areaM2 >= 45.0 ? 2 : 1, sameGapMm: 300.0);
                    }
                    if (ContainsAny(normName, "бар", "буфет", "кофейн", "кафе"))
                    {
                        AddIfValid(slots, coffeeSys ?? baseCab, 1, sameGapMm: 80.0);
                        AddIfValid(slots, fridgeComm, 1, sameGapMm: 80.0);
                    }
                    break;
                }

                case RoomFunctionalRole.KitchenHot:
                {
                    if (areaM2 < 9.0 || normName.Contains("ниша"))
                    {
                        slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = 1, SameSlotGapMm = 80.0 });
                        AddIfValid(slots, kitchenSinkCab, 1, sameGapMm: 80.0);
                        AddIfValid(slots, fridgeComm, 1, sameGapMm: 80.0);
                    }
                    else
                    {
                        int stoves = ClampInt((int)Math.Floor(areaM2 / 14.0), 1, 3);
                        slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = stoves, SameSlotGapMm = 120.0 });
                        AddIfValid(slots, kitchenSinkCab, 1, sameGapMm: 100.0);
                        AddIfValid(slots, fridgeComm, areaM2 >= 20.0 ? 2 : 1, sameGapMm: 120.0);
                        AddIfValid(slots, desk ?? baseCab, ClampInt((int)Math.Floor(areaM2 / 9.0), 1, 4), sameGapMm: 150.0);
                        AddIfValid(slots, shelves, areaM2 >= 18.0 ? 2 : 1, sameGapMm: 100.0);
                        if (areaM2 >= 16.0)
                        {
                            AddIfValid(slots, kitchenCart, 1, sameGapMm: 200.0);
                        }
                    }
                    break;
                }

                case RoomFunctionalRole.KitchenColdPrep:
                {
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = areaM2 >= 18.0 ? 2 : 1, SameSlotGapMm = 120.0 });
                    AddIfValid(slots, kitchenSinkCab, 1, sameGapMm: 100.0);
                    AddIfValid(slots, desk ?? baseCab, ClampInt((int)Math.Floor(areaM2 / 7.5), 1, 4), sameGapMm: 150.0);
                    AddIfValid(slots, shelves, 1, sameGapMm: 100.0);
                    break;
                }

                case RoomFunctionalRole.Dishwashing:
                {
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = areaM2 >= 14.0 ? 2 : 1, SameSlotGapMm = 80.0 });
                    if (!string.Equals(primaryPath, dishwasher, StringComparison.OrdinalIgnoreCase))
                    {
                        AddIfValid(slots, dishwasher, areaM2 >= 16.0 ? 2 : 1, sameGapMm: 80.0);
                    }
                    AddIfValid(slots, shelves, ClampInt((int)Math.Floor(areaM2 / 6.0), 1, 3), sameGapMm: 100.0);
                    AddIfValid(slots, desk, 1, sameGapMm: 120.0);
                    break;
                }

                case RoomFunctionalRole.StoragePantry:
                {
                    if (ContainsAny(normName, "холодильн", "морозильн", "охлаждаем"))
                    {
                        AddIfValid(slots, freezer ?? fridgeComm, ClampInt((int)Math.Floor(areaM2 / 6.0), 1, 3), sameGapMm: 120.0);
                        slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = ClampInt((int)Math.Floor(areaM2 / 4.0), 1, 6), SameSlotGapMm = 100.0 });
                    }
                    else
                    {
                        int rackCount = ClampInt((int)Math.Floor(areaM2 / 2.8), 2, 12);
                        slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = rackCount, SameSlotGapMm = 100.0 });
                        if (ContainsAny(normName, "убороч") || HasWholeToken(normName, "куи", "пуи"))
                        {
                            AddIfValid(slots, kitchenSinkCab ?? sinkVanity, 1, sameGapMm: 150.0);
                        }
                    }
                    break;
                }

                case RoomFunctionalRole.LaundryRoom:
                {
                    int washers = ClampInt((int)Math.Floor(areaM2 / 6.0), 1, 3);
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = washers, SameSlotGapMm = 100.0 });
                    AddIfValid(slots, dryer, Math.Max(1, washers - 1), sameGapMm: 100.0);
                    AddIfValid(slots, kitchenSinkCab, 1, sameGapMm: 100.0);
                    AddIfValid(slots, shelves, 2, sameGapMm: 100.0);
                    break;
                }

                case RoomFunctionalRole.LockerWardrobe:
                {
                    int cabCount = ClampInt((int)Math.Floor(areaM2 / 2.8), 2, 10);
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = cabCount, SameSlotGapMm = 60.0 });
                    AddIfValid(slots, bench, ClampInt((int)Math.Floor(areaM2 / 6.0), 1, 4), sameGapMm: 300.0);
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
                        SameSlotGapMm = 450.0,
                        CompanionInFrontPath = chairOffice,
                        CompanionDistanceMm = 650.0,
                        CompanionFaceParent = true
                    });
                    AddIfValid(slots, filingCab ?? wardrobe, ClampInt((int)Math.Ceiling(desksCount * 0.6), 1, 4), sameGapMm: 80.0);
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
                    if (areaM2 >= 18.0 && ContainsAny(normName, "вестибюл", "лобби", "холл", "фойе"))
                    {
                        AddIfValid(slots, receptionDesk, 1, chairOffice, 650.0, sameGapMm: 400.0);
                    }

                    int sofas = ClampInt((int)Math.Floor(areaM2 / 10.0), 1, 5);
                    slots.Add(new RoomKitSlot
                    {
                        FamilyPath = primaryPath,
                        TargetCount = sofas,
                        SameSlotGapMm = 500.0,
                        CompanionInFrontPath = coffeeTable,
                        CompanionDistanceMm = 850.0,
                        CompanionFaceParent = true
                    });
                    AddIfValid(slots, armchair, ClampInt((int)Math.Floor(areaM2 / 12.0), 1, 4), sameGapMm: 350.0);
                    if (ContainsAny(normName, "гостин", "отдых"))
                    {
                        AddIfValid(slots, tvUnit, 1);
                    }
                    break;
                }

                case RoomFunctionalRole.BathroomWC:
                {
                    if (restroomSubMode == RestroomSubMode.ToiletStallOnly)
                    {
                        // Индивидуальная кабинка С/У (1.7 - 3.8 м²) — 1 унитаз строго у дальней от двери стены
                        string wcPath = toilet3d ?? primaryPath;
                        slots.Add(new RoomKitSlot
                        {
                            FamilyPath = wcPath,
                            TargetCount = 1,
                            WallBackGapMm = 20.0
                        });
                    }
                    else if (restroomSubMode == RestroomSubMode.WashroomSinksOnly || normName.Contains("умывальн"))
                    {
                        // Общая зона С/У М / С/У Ж перед кабинками — аккуратный ряд раковин (без открытых унитазов в проходе!)
                        string sinkPath = sinkVanity ?? primaryPath;
                        int sinkCount = ClampInt((int)Math.Floor(areaM2 / 3.0), 2, 5);
                        slots.Add(new RoomKitSlot
                        {
                            FamilyPath = sinkPath,
                            TargetCount = sinkCount,
                            SameSlotGapMm = 280.0,
                            WallBackGapMm = 15.0
                        });
                    }
                    else
                    {
                        // Автономный санузел (унитаз + раковина)
                        int wcCount = areaM2 < 6.5 ? 1 : ClampInt((int)Math.Floor(areaM2 / 4.0), 2, 4);
                        int sinkCount = areaM2 < 6.5 ? 1 : ClampInt((int)Math.Floor(areaM2 / 4.8), 1, 4);
                        slots.Add(new RoomKitSlot
                        {
                            FamilyPath = primaryPath,
                            TargetCount = wcCount,
                            SameSlotGapMm = 350.0,
                            WallBackGapMm = 20.0
                        });
                        if (!string.Equals(primaryPath, sinkVanity, StringComparison.OrdinalIgnoreCase))
                        {
                            AddIfValid(slots, sinkVanity, sinkCount, sameGapMm: 280.0, wallBackGapMm: 15.0);
                        }
                    }
                    break;
                }

                case RoomFunctionalRole.BathroomFull:
                {
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = 1, WallBackGapMm = 20.0 });
                    AddIfValid(slots, toilet3d, 1, wallBackGapMm: 20.0);
                    AddIfValid(slots, sinkVanity, 1, wallBackGapMm: 15.0);
                    break;
                }

                case RoomFunctionalRole.ShowerRoom:
                {
                    int showers = areaM2 < 5.5 ? 1 : ClampInt((int)Math.Floor(areaM2 / 4.0), 1, 6);
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = showers, SameSlotGapMm = 200.0, WallBackGapMm = 20.0 });
                    AddIfValid(slots, sinkVanity, 1, wallBackGapMm: 15.0);
                    if (areaM2 >= 6.5)
                    {
                        AddIfValid(slots, bench, 1);
                    }
                    break;
                }

                case RoomFunctionalRole.MedicalRoom:
                {
                    int beds = areaM2 >= 18.0 ? 2 : 1;
                    slots.Add(new RoomKitSlot { FamilyPath = primaryPath, TargetCount = beds, SameSlotGapMm = 900.0 });
                    AddIfValid(slots, desk, 1, chairOffice, 650.0);
                    AddIfValid(slots, wardrobe ?? filingCab, 1);
                    AddIfValid(slots, sinkVanity, 1, wallBackGapMm: 15.0);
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
            double companionDistMm = 650.0,
            double sameGapMm = 250.0,
            double wallBackGapMm = 30.0)
        {
            if (string.IsNullOrWhiteSpace(path) || count <= 0 || !File.Exists(path))
            {
                return;
            }

            slots.Add(new RoomKitSlot
            {
                FamilyPath = path,
                TargetCount = count,
                SameSlotGapMm = sameGapMm,
                WallBackGapMm = wallBackGapMm,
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
            bool deletePreviousPluginFurniture,
            bool fixRoomSpelling = true,
            ISet<ElementId>? targetLevelIds = null)
        {
            List<string> warnings = [];
            List<string> roomSummaries = [];
            int deletedCount = 0;
            int placedCount = 0;
            int roomsFurnished = 0;
            RoomSpellCheckResult spellResult = new RoomSpellCheckResult(0, []);

            if (fixRoomSpelling)
            {
                spellResult = RoomNameSpellChecker.FixAllRoomNamesInDocument(doc);
            }

            if (deletePreviousPluginFurniture)
            {
                deletedCount = DeletePreviousPluginFurniture(doc, targetLevelIds);
            }

            List<FurnitureFamilyEntry> scannedFamilies = ScanLibraryFolders(config.LibraryFolders);
            Dictionary<string, FamilySymbol?> symbolCache = new(StringComparer.OrdinalIgnoreCase);

            // Подготавливаем реальные комнаты для анализа топологии санузлов и сбора дверей
            var allRoomElements = new List<(Room Room, double AreaM2, RoomFunctionalRole Role)>();
            foreach (RoomFurnishPlanItem pi in planItems)
            {
                if (doc.GetElement(pi.RoomId) is Room r && r.Area > 0.001)
                {
                    allRoomElements.Add((r, pi.AreaM2, pi.Role));
                }
            }

            Dictionary<ElementId, RestroomSubMode> restroomModes = AnalyzeRestroomSubModes(doc, allRoomElements);
            List<(XYZ Point, ElementId LevelId, ElementId? FromId, ElementId? ToId)> allDoors = CollectAllDoorInfos(doc);
            List<(XYZ Center, double RadiusFt, ElementId LevelId)> columns = CollectColumns(doc);

            double doorClearanceFt = config.DoorClearanceMm * MmToFeet;
            double baseGridSpacingFt = Math.Max(1200.0, config.GridSpacingMm) * MmToFeet;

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

                // Собираем все двери этой комнаты (как по свойствам FromRoom/ToRoom, так и по геометрическому примыканию к стенам!)
                List<XYZ> doorPoints = GetDoorsForRoom(room, polygon, allDoors);
                List<(XYZ Center, double RadiusFt)> levelColumns = columns
                    .Where(c => c.LevelId == level.Id || c.LevelId == ElementId.InvalidElementId)
                    .Select(c => (c.Center, c.RadiusFt))
                    .ToList();

                RestroomSubMode subMode = restroomModes.TryGetValue(room.Id, out RestroomSubMode sm)
                    ? sm
                    : RestroomSubMode.StandardWC;

                List<RoomKitSlot> kitSlots = BuildKitSlotsForRoom(
                    item.Role,
                    item.RoomName,
                    item.AreaM2,
                    item.Strategy,
                    item.SelectedFamilyPath,
                    item.UseFullKit,
                    scannedFamilies,
                    subMode);

                List<PlacedBox2D> placedBoxes = [];
                int placedInRoom = 0;

                for (int slotIdx = 0; slotIdx < kitSlots.Count; slotIdx++)
                {
                    RoomKitSlot slot = kitSlots[slotIdx];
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
                            doorClearanceFt, wFt, dFt, slotIdx, warnings);
                    }
                    else if (slot.PlaceInCenterGrid)
                    {
                        double effSpacingFt = item.Role == RoomFunctionalRole.LectureClassroom
                            ? Math.Min(baseGridSpacingFt, 1350.0 * MmToFeet)
                            : baseGridSpacingFt;

                        placedInRoom += PlaceCenterGridInRoom(
                            doc, level, symbol, polygon, doorPoints, levelColumns, placedBoxes,
                            effSpacingFt, doorClearanceFt, wFt, dFt, slot.TargetCount, slotIdx, warnings);
                    }
                    else
                    {
                        placedInRoom += PlaceSlotAlongWalls(
                            doc, level, symbol, companionSym, slot.CompanionDistanceMm * MmToFeet, slot.CompanionFaceParent,
                            polygon, wallSegments, doorPoints, levelColumns, placedBoxes,
                            item.AreaM2, doorClearanceFt, slot.SameSlotGapMm * MmToFeet, slot.WallBackGapMm * MmToFeet,
                            wFt, dFt, slot.TargetCount, slotIdx, warnings);
                    }
                }

                if (placedInRoom > 0)
                {
                    placedCount += placedInRoom;
                    roomsFurnished++;
                    string shownName = !string.IsNullOrWhiteSpace(item.SuggestedRoomName) ? item.SuggestedRoomName : item.RoomName;
                    roomSummaries.Add($"№{item.RoomNumber} «{shownName}» ({item.AreaM2} м²): {placedInRoom} шт.");
                }
            }

            return new AutoFurnishResult(
                placedCount,
                roomsFurnished,
                deletedCount,
                spellResult.FixedCount,
                spellResult.Fixes,
                roomSummaries,
                warnings);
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

        private static readonly BuiltInCategory[] PluginFurnitureCategories =
        [
            BuiltInCategory.OST_Furniture,
            BuiltInCategory.OST_FurnitureSystems,
            BuiltInCategory.OST_Casework,
            BuiltInCategory.OST_PlumbingFixtures,
            BuiltInCategory.OST_SpecialityEquipment,
            BuiltInCategory.OST_MechanicalEquipment,
            BuiltInCategory.OST_GenericModel
        ];

        private static readonly HashSet<long> GeneralFurnitureCategoryIds =
        [
            (long)BuiltInCategory.OST_Furniture,
            (long)BuiltInCategory.OST_FurnitureSystems,
            (long)BuiltInCategory.OST_Casework,
            (long)BuiltInCategory.OST_PlumbingFixtures,
            (long)BuiltInCategory.OST_SpecialityEquipment
        ];

        private static bool IsPluginMarkedFurniture(FamilyInstance fi)
        {
            string? comment = fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
            return string.Equals(comment, PluginMarkerComment, StringComparison.Ordinal);
        }

        private static bool IsGeneralFurnitureInstance(Document doc, FamilyInstance fi)
        {
            if (fi.SuperComponent != null) return false;
            if (fi.Category == null) return false;
            if (!GeneralFurnitureCategoryIds.Contains(fi.Category.Id.Value)) return false;
            if (SheetLayoutEngine.IsSitePlanElement(doc, fi)) return false;
            return true;
        }

        public static (int TotalCount, int PluginCount, int OtherFurnitureCount) CountDeletableFurniture(Document doc)
        {
            ElementMulticategoryFilter filter = new ElementMulticategoryFilter(PluginFurnitureCategories);
            List<FamilyInstance> instances = new FilteredElementCollector(doc)
                .WherePasses(filter)
                .WhereElementIsNotElementType()
                .OfType<FamilyInstance>()
                .Where(fi => fi.SuperComponent == null)
                .ToList();

            int pluginCount = 0;
            int otherCount = 0;

            foreach (FamilyInstance fi in instances)
            {
                if (IsPluginMarkedFurniture(fi))
                {
                    pluginCount++;
                }
                else if (IsGeneralFurnitureInstance(doc, fi))
                {
                    otherCount++;
                }
            }

            return (pluginCount + otherCount, pluginCount, otherCount);
        }

        public static int DeleteAllFurniture(Document doc, bool onlyPluginFurniture)
        {
            if (onlyPluginFurniture)
            {
                return DeletePreviousPluginFurniture(doc, targetLevelIds: null);
            }

            ElementMulticategoryFilter filter = new ElementMulticategoryFilter(PluginFurnitureCategories);
            List<FamilyInstance> instances = new FilteredElementCollector(doc)
                .WherePasses(filter)
                .WhereElementIsNotElementType()
                .OfType<FamilyInstance>()
                .Where(fi => fi.SuperComponent == null)
                .ToList();

            List<ElementId> toDelete = [];
            foreach (FamilyInstance fi in instances)
            {
                if (IsPluginMarkedFurniture(fi) || IsGeneralFurnitureInstance(doc, fi))
                {
                    if (fi.Pinned)
                    {
                        try { fi.Pinned = false; } catch { }
                    }
                    toDelete.Add(fi.Id);
                }
            }

            if (toDelete.Count == 0)
            {
                return 0;
            }

            try
            {
                doc.Delete(toDelete);
                return toDelete.Count;
            }
            catch
            {
                int deleted = 0;
                foreach (ElementId id in toDelete)
                {
                    try
                    {
                        if (doc.GetElement(id) != null)
                        {
                            doc.Delete(id);
                            deleted++;
                        }
                    }
                    catch { }
                }
                return deleted;
            }
        }

        private static int DeletePreviousPluginFurniture(Document doc, ISet<ElementId>? targetLevelIds = null)
        {
            List<ElementId> toDelete = [];

            ElementMulticategoryFilter filter = new ElementMulticategoryFilter(PluginFurnitureCategories);
            List<FamilyInstance> instances = new FilteredElementCollector(doc)
                .WherePasses(filter)
                .WhereElementIsNotElementType()
                .OfType<FamilyInstance>()
                .Where(fi => fi.SuperComponent == null)
                .ToList();

            foreach (FamilyInstance fi in instances)
            {
                if (!IsPluginMarkedFurniture(fi))
                {
                    continue;
                }

                if (targetLevelIds != null)
                {
                    ElementId fiLevelId = fi.LevelId;
                    if (fiLevelId == ElementId.InvalidElementId)
                    {
                        fiLevelId = fi.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM)?.AsElementId()
                                    ?? fi.get_Parameter(BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM)?.AsElementId()
                                    ?? ElementId.InvalidElementId;
                    }

                    if (fiLevelId != ElementId.InvalidElementId && !targetLevelIds.Contains(fiLevelId))
                    {
                        continue;
                    }
                }

                if (fi.Pinned)
                {
                    try { fi.Pinned = false; } catch { }
                }
                toDelete.Add(fi.Id);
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
            // 1. В редакторе семейств Revit ось X — вдоль стены (Слева-Справа), ось Y — глубина от стены в комнату (Сзади-Спереди)
            try
            {
                BoundingBoxXYZ? bb = symbol.get_BoundingBox(null);
                if (bb != null)
                {
                    double w = Math.Abs(bb.Max.X - bb.Min.X);
                    double d = Math.Abs(bb.Max.Y - bb.Min.Y);
                    if (w > 0.35 && d > 0.35 && w < 25.0 && d < 25.0)
                    {
                        return (w, d);
                    }
                }
            }
            catch
            {
                // Переходим к параметрам типоразмера
            }

            // 2. Fallback по параметрам типоразмера
            double paramW = ReadDoubleParamFt(symbol, "Ширина", "Width", "Диаметр", "Diameter");
            double paramD = ReadDoubleParamFt(symbol, "Глубина", "Длина", "Depth", "Length", "Диаметр", "Diameter");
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

            if (paramW > 0.35 && paramW < 25.0 && paramD > 0.35 && paramD < 25.0)
            {
                return (paramW, paramD);
            }

            string name = NormalizeRoomName(symbol.FamilyName);
            if (ContainsAny(name, "кровать", "bed")) return (1050 * MmToFeet, 2050 * MmToFeet);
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
            if (ContainsAny(name, "душев")) return (900 * MmToFeet, 900 * MmToFeet);
            if (ContainsAny(name, "туалет", "унитаз", "раковина")) return (550 * MmToFeet, 680 * MmToFeet);
            if (ContainsAny(name, "плита", "холодильник", "морозильн", "посудомо", "мойка", "сушилка")) return (850 * MmToFeet, 750 * MmToFeet);
            return (900 * MmToFeet, 700 * MmToFeet);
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

        private static XYZ? GetDoorPoint(FamilyInstance door)
        {
            XYZ? pt = (door.Location as LocationPoint)?.Point;
            if (pt == null)
            {
                BoundingBoxXYZ? bb = door.get_BoundingBox(null);
                if (bb != null) pt = (bb.Min + bb.Max) * 0.5;
            }
            return pt != null ? new XYZ(pt.X, pt.Y, 0.0) : null;
        }

        private static List<(XYZ Point, ElementId LevelId, ElementId? FromId, ElementId? ToId)> CollectAllDoorInfos(Document doc)
        {
            List<(XYZ Point, ElementId LevelId, ElementId? FromId, ElementId? ToId)> result = [];
            List<FamilyInstance> doors = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Doors)
                .WhereElementIsNotElementType()
                .OfType<FamilyInstance>()
                .ToList();

            foreach (FamilyInstance door in doors)
            {
                XYZ? pt = GetDoorPoint(door);
                if (pt == null)
                {
                    continue;
                }

                result.Add((pt, door.LevelId, door.FromRoom?.Id, door.ToRoom?.Id));
            }

            return result;
        }

        private static List<XYZ> GetDoorsForRoom(
            Room room,
            List<XYZ> polygon,
            List<(XYZ Point, ElementId LevelId, ElementId? FromId, ElementId? ToId)> allDoors)
        {
            List<XYZ> pts = [];
            double maxEdgeDistFt = 480.0 * MmToFeet;

            foreach (var d in allDoors)
            {
                bool matchesId = d.FromId == room.Id || d.ToId == room.Id;
                bool matchesGeom = (d.LevelId == room.LevelId || d.LevelId == ElementId.InvalidElementId) &&
                                   DistanceToPolygonEdges(d.Point, polygon) <= maxEdgeDistFt;

                if (matchesId || matchesGeom)
                {
                    pts.Add(d.Point);
                }
            }

            return pts;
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
            double roomAreaM2,
            double doorClearanceFt,
            double sameSlotGapFt,
            double wallBackGapFt,
            double itemWidthFt,
            double itemDepthFt,
            int targetCount,
            int slotIndex,
            List<string> warnings)
        {
            bool isCompactRoom = roomAreaM2 <= 4.5;
            double cornerMarginFt = (isCompactRoom ? 100.0 : 200.0) * MmToFeet;
            double minReqWallLen = itemWidthFt + (cornerMarginFt * 1.5);

            // Оцениваем стены: в компактных помещениях (кабинках С/У) приоритет отдаём стене без двери, расположенной напротив входа!
            var scoredWalls = new List<(WallSegmentInfo Seg, XYZ Dir, XYZ Inward, bool HasDoor, double Score)>();
            foreach (WallSegmentInfo seg in wallSegments)
            {
                if (seg.Length < minReqWallLen)
                {
                    continue;
                }

                XYZ dir = (seg.End - seg.Start).Normalize();
                XYZ norm1 = new XYZ(-dir.Y, dir.X, 0.0);
                XYZ norm2 = new XYZ(dir.Y, -dir.X, 0.0);
                XYZ mid = (seg.Start + seg.End) * 0.5;
                XYZ inward = IsPointInPolygon(mid + norm1 * 0.35, polygon) ? norm1 : norm2;

                bool hasDoorOnSeg = doorPoints.Any(dp => PointToSegmentDistance2D(dp, seg.Start, seg.End) < (420.0 * MmToFeet));

                double score = seg.Length;
                if (hasDoorOnSeg)
                {
                    score -= isCompactRoom ? 50.0 : 4.0;
                }
                else if (isCompactRoom && doorPoints.Count > 0)
                {
                    XYZ toDoor = doorPoints[0] - mid;
                    XYZ toDoor2D = new XYZ(toDoor.X, toDoor.Y, 0.0);
                    if (!toDoor2D.IsZeroLength())
                    {
                        double facingDoorDot = toDoor2D.Normalize().DotProduct(inward);
                        score += facingDoorDot * 15.0;
                    }
                }

                scoredWalls.Add((seg, dir, inward, hasDoorOnSeg, score));
            }

            scoredWalls = scoredWalls.OrderByDescending(w => w.Score).ToList();

            double crossSlotPadFt = 110.0 * MmToFeet;
            int placed = 0;

            (double compWFt, double compDFt) = companionSym != null
                ? EstimateSymbolFootprintFt(companionSym)
                : (0.0, 0.0);

            foreach (var w in scoredWalls)
            {
                if (placed >= targetCount)
                {
                    break;
                }

                // В маленькой кабинке С/У никогда не ставим прибор прямо на стену с дверью
                if (isCompactRoom && w.HasDoor)
                {
                    continue;
                }

                // В маленькой кабинке (1.7 - 4.5 м²) на стене напротив двери достаточно 380 мм от точки двери до центра прибора
                double effDoorClearFt = (isCompactRoom && !w.HasDoor)
                    ? Math.Min(doorClearanceFt, 380.0 * MmToFeet)
                    : doorClearanceFt;

                double usableStart = Math.Min(w.Seg.Length * 0.5, cornerMarginFt + (itemWidthFt * 0.5));
                double usableEnd = Math.Max(usableStart, w.Seg.Length - cornerMarginFt - (itemWidthFt * 0.5));

                List<double> candidateDists = GenerateSymmetricalWallCandidates(
                    usableStart, usableEnd, itemWidthFt + sameSlotGapFt, targetCount - placed);

                foreach (double dist in candidateDists)
                {
                    if (placed >= targetCount)
                    {
                        break;
                    }

                    XYZ wallPt = w.Seg.Start + w.Dir * dist;
                    XYZ initCenter = wallPt + w.Inward * ((itemDepthFt * 0.5) + wallBackGapFt);

                    PlacedBox2D estBox = new PlacedBox2D
                    {
                        Center = initCenter,
                        AxisAlong = w.Dir,
                        AxisInward = w.Inward,
                        HalfWidth = itemWidthFt * 0.5,
                        HalfDepth = itemDepthFt * 0.5,
                        SlotIndex = slotIndex,
                        SameSlotGapFt = sameSlotGapFt
                    };

                    if (!IsBoxInsideRoomAndClear(estBox, polygon, doorPoints, columns, placedBoxes, effDoorClearFt, crossSlotPadFt))
                    {
                        continue;
                    }

                    if (!TryPlaceAndSnapInstance(
                            doc, level, symbol, initCenter, wallPt, w.Dir, w.Inward, wallBackGapFt,
                            w.Seg.HostWall, snapToWall: true, slotIndex, sameSlotGapFt,
                            polygon, doorPoints, columns, placedBoxes, effDoorClearFt, crossSlotPadFt,
                            warnings, out PlacedBox2D actualBox))
                    {
                        continue;
                    }

                    placedBoxes.Add(actualBox);
                    placed++;

                    // Размещаем парный элемент напротив (например, рабочее кресло перед столом или кофейный столик перед диваном)
                    if (companionSym != null)
                    {
                        XYZ compPt = actualBox.Center + w.Inward * (actualBox.HalfDepth + companionDistFt);
                        XYZ compFacing = companionFaceParent ? -w.Inward : w.Inward;
                        PlacedBox2D compEst = new PlacedBox2D
                        {
                            Center = compPt,
                            AxisAlong = w.Dir,
                            AxisInward = w.Inward,
                            HalfWidth = compWFt * 0.5,
                            HalfDepth = compDFt * 0.5,
                            SlotIndex = slotIndex + 1000,
                            SameSlotGapFt = 150.0 * MmToFeet
                        };

                        if (IsBoxInsideRoomAndClear(compEst, polygon, doorPoints, columns, placedBoxes, effDoorClearFt * 0.85, 60.0 * MmToFeet))
                        {
                            if (TryPlaceAndSnapInstance(
                                    doc, level, companionSym, compPt, compPt, w.Dir, compFacing, 0.0,
                                    null, snapToWall: false, slotIndex + 1000, 150.0 * MmToFeet,
                                    polygon, doorPoints, columns, placedBoxes, effDoorClearFt * 0.85, 60.0 * MmToFeet,
                                    warnings, out PlacedBox2D actualCompBox))
                            {
                                placedBoxes.Add(actualCompBox);
                                placed++;
                            }
                        }
                    }
                }
            }

            return placed;
        }

        /// <summary>
        /// Генерирует позиции вдоль стены от центра наружу:
        /// 1 прибор встанет ровно по оси стены, 2–3 прибора выстроятся симметрично относительно центра,
        /// а дополнительные элементы комплекта (тумбы рядом с кроватью) аккуратно заполнят свободные места по бокам.
        /// </summary>
        private static List<double> GenerateSymmetricalWallCandidates(
            double usableStart,
            double usableEnd,
            double preferredStepFt,
            int remainingCount)
        {
            List<double> result = [];
            double span = usableEnd - usableStart;
            double mid = (usableStart + usableEnd) * 0.5;

            if (span < 0.05)
            {
                result.Add(mid);
                return result;
            }

            // Для чётного числа одинаковых приборов (2 раковины, 2 кровати) начинаем симметрично вокруг середины,
            // затем добавляем плотную сетку от центра к краям на случай, если середина уже занята предыдущим слотом.
            if (remainingCount >= 2 && remainingCount % 2 == 0 && preferredStepFt * (remainingCount - 1) <= span + 0.01)
            {
                int pairs = remainingCount / 2;
                for (int p = 0; p < pairs; p++)
                {
                    double offset = preferredStepFt * (0.5 + p);
                    if (mid - offset >= usableStart - 1e-4) result.Add(mid - offset);
                    if (mid + offset <= usableEnd + 1e-4) result.Add(mid + offset);
                }
            }

            result.Add(mid);
            double fineStep = Math.Max(220.0 * MmToFeet, Math.Min(preferredStepFt * 0.5, 350.0 * MmToFeet));
            for (double offset = fineStep; offset <= (span * 0.5) + 1e-4; offset += fineStep)
            {
                double left = mid - offset;
                double right = mid + offset;
                if (left >= usableStart - 1e-4) result.Add(left);
                if (right <= usableEnd + 1e-4) result.Add(right);
            }

            return result;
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
            int slotIndex,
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

                    PlacedBox2D estBox = new PlacedBox2D
                    {
                        Center = candidate,
                        AxisAlong = XYZ.BasisX,
                        AxisInward = XYZ.BasisY,
                        HalfWidth = itemWidthFt * 0.5,
                        HalfDepth = itemDepthFt * 0.5,
                        SlotIndex = slotIndex,
                        SameSlotGapFt = padFt
                    };

                    if (!IsBoxInsideRoomAndClear(estBox, polygon, doorPoints, columns, placedBoxes, doorClearanceFt, padFt))
                    {
                        continue;
                    }

                    if (!TryPlaceAndSnapInstance(
                            doc, level, symbol, candidate, candidate, XYZ.BasisX, new XYZ(0.0, -1.0, 0.0), 0.0,
                            null, snapToWall: false, slotIndex, padFt,
                            polygon, doorPoints, columns, placedBoxes, doorClearanceFt, padFt,
                            warnings, out PlacedBox2D actualBox))
                    {
                        continue;
                    }

                    placedBoxes.Add(actualBox);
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
            int slotIndex,
            List<string> warnings)
        {
            XYZ center = room.Location is LocationPoint lp
                ? new XYZ(lp.Point.X, lp.Point.Y, 0.0)
                : new XYZ(polygon.Average(p => p.X), polygon.Average(p => p.Y), 0.0);

            double spanX = polygon.Max(p => p.X) - polygon.Min(p => p.X);
            double spanY = polygon.Max(p => p.Y) - polygon.Min(p => p.Y);
            XYZ along = spanX >= spanY ? XYZ.BasisX : XYZ.BasisY;
            XYZ inward = spanX >= spanY ? new XYZ(0.0, -1.0, 0.0) : XYZ.BasisX;

            if (!IsPointInPolygon(center, polygon))
            {
                return 0;
            }

            if (!TryPlaceAndSnapInstance(
                    doc, level, symbol, center, center, along, inward, 0.0,
                    null, snapToWall: false, slotIndex, 200.0 * MmToFeet,
                    polygon, doorPoints, columns, placedBoxes, doorClearanceFt * 0.65, 150.0 * MmToFeet,
                    warnings, out PlacedBox2D actualBox))
            {
                return 0;
            }

            placedBoxes.Add(actualBox);
            return 1;
        }

        /// <summary>
        /// Создаёт экземпляр семейства, поворачивает его лицевым фасадом (Спереди = -Y в редакторе семейств) внутрь помещения,
        /// прижимает заднюю грань реального BoundingBox к стене с точным зазором wallBackGapFt и проверяет отсутствие коллизий.
        /// </summary>
        private static bool TryPlaceAndSnapInstance(
            Document doc,
            Level level,
            FamilySymbol symbol,
            XYZ locationXY,
            XYZ wallProjectionXY,
            XYZ wallDir,
            XYZ targetFacingNormal,
            double wallBackGapFt,
            Wall? hostWall,
            bool snapToWall,
            int slotIndex,
            double sameSlotGapFt,
            List<XYZ> polygon,
            List<XYZ> doorPoints,
            List<(XYZ Center, double RadiusFt)> columns,
            List<PlacedBox2D> placedBoxes,
            double doorClearanceFt,
            double crossSlotPadFt,
            List<string> warnings,
            out PlacedBox2D finalBox)
        {
            finalBox = default;
            FamilyInstance? inst = null;

            try
            {
                FamilyPlacementType placementType = symbol.Family.FamilyPlacementType;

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

                    // В стандартных шаблонах семейств Revit (Мебель, Сантехника, Шкафы, Оборудование)
                    // опорная плоскость «Сзади» (стена) = +Y (0, +1, 0), а «Спереди» (фасад в комнату) = -Y (0, -1, 0).
                    XYZ targetDir = new XYZ(targetFacingNormal.X, targetFacingNormal.Y, 0.0);
                    if (!targetDir.IsZeroLength())
                    {
                        double angle = Math.Atan2(targetDir.Y, targetDir.X) + (Math.PI * 0.5);
                        if (Math.Abs(angle) > 1e-4)
                        {
                            Line axis = Line.CreateBound(pt, pt + XYZ.BasisZ);
                            ElementTransformUtils.RotateElement(doc, inst.Id, axis, angle);
                        }
                    }
                }

                if (inst == null)
                {
                    return false;
                }

                BoundingBoxXYZ? bb = inst.get_BoundingBox(null);
                if (bb == null)
                {
                    doc.Regenerate();
                    bb = inst.get_BoundingBox(null);
                }

                if (bb != null)
                {
                    ReadOnlySpan<XYZ> corners =
                    [
                        new XYZ(bb.Min.X, bb.Min.Y, 0.0),
                        new XYZ(bb.Min.X, bb.Max.Y, 0.0),
                        new XYZ(bb.Max.X, bb.Min.Y, 0.0),
                        new XYZ(bb.Max.X, bb.Max.Y, 0.0)
                    ];

                    XYZ inward = targetFacingNormal.IsZeroLength() ? XYZ.BasisY : new XYZ(targetFacingNormal.X, targetFacingNormal.Y, 0.0).Normalize();
                    XYZ along = wallDir.IsZeroLength() ? new XYZ(inward.Y, -inward.X, 0.0) : new XYZ(wallDir.X, wallDir.Y, 0.0).Normalize();

                    double minInward = double.MaxValue, maxInward = double.MinValue;
                    double minAlong = double.MaxValue, maxAlong = double.MinValue;

                    foreach (XYZ c in corners)
                    {
                        XYZ rel = c - wallProjectionXY;
                        double pIn = rel.X * inward.X + rel.Y * inward.Y;
                        double pAl = rel.X * along.X + rel.Y * along.Y;
                        if (pIn < minInward) minInward = pIn;
                        if (pIn > maxInward) maxInward = pIn;
                        if (pAl < minAlong) minAlong = pAl;
                        if (pAl > maxAlong) maxAlong = pAl;
                    }

                    double actualWidth = Math.Max(0.3, maxAlong - minAlong);
                    double actualDepth = Math.Max(0.3, maxInward - minInward);

                    if (snapToWall && placementType != FamilyPlacementType.OneLevelBasedHosted)
                    {
                        // Прижимаем реальную заднюю грань (бачок унитаза, край раковины, спинку кровати/шкафа) к стене
                        double shiftInward = wallBackGapFt - minInward;
                        double shiftAlong = -0.5 * (minAlong + maxAlong);
                        XYZ shiftVec = inward * shiftInward + along * shiftAlong;
                        if (shiftVec.GetLength() > 1e-3)
                        {
                            ElementTransformUtils.MoveElement(doc, inst.Id, shiftVec);
                        }

                        finalBox = new PlacedBox2D
                        {
                            Center = wallProjectionXY + inward * (wallBackGapFt + actualDepth * 0.5),
                            AxisAlong = along,
                            AxisInward = inward,
                            HalfWidth = actualWidth * 0.5,
                            HalfDepth = actualDepth * 0.5,
                            SlotIndex = slotIndex,
                            SameSlotGapFt = sameSlotGapFt
                        };
                    }
                    else
                    {
                        XYZ bbCenter = new XYZ((bb.Min.X + bb.Max.X) * 0.5, (bb.Min.Y + bb.Max.Y) * 0.5, 0.0);
                        finalBox = new PlacedBox2D
                        {
                            Center = bbCenter,
                            AxisAlong = along,
                            AxisInward = inward,
                            HalfWidth = actualWidth * 0.5,
                            HalfDepth = actualDepth * 0.5,
                            SlotIndex = slotIndex,
                            SameSlotGapFt = sameSlotGapFt
                        };
                    }

                    // Проверяем реальные габариты после выравнивания к стене: если не поместилось в контур комнаты — аккуратно откатываем этот экземпляр
                    if (!IsBoxInsideRoomAndClear(finalBox, polygon, doorPoints, columns, placedBoxes, doorClearanceFt, crossSlotPadFt))
                    {
                        doc.Delete(inst.Id);
                        return false;
                    }
                }
                else
                {
                    (double wFt, double dFt) = EstimateSymbolFootprintFt(symbol);
                    finalBox = new PlacedBox2D
                    {
                        Center = locationXY,
                        AxisAlong = wallDir,
                        AxisInward = targetFacingNormal,
                        HalfWidth = wFt * 0.5,
                        HalfDepth = dFt * 0.5,
                        SlotIndex = slotIndex,
                        SameSlotGapFt = sameSlotGapFt
                    };
                }

                Parameter? commentParam = inst.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (commentParam != null && !commentParam.IsReadOnly)
                {
                    commentParam.Set(PluginMarkerComment);
                }

                return true;
            }
            catch (Exception ex)
            {
                if (inst != null)
                {
                    try { doc.Delete(inst.Id); } catch { }
                }

                string msg = $"Семейство '{symbol.FamilyName}' пропущено ({ex.Message.Split('\n')[0]}).";
                if (!warnings.Contains(msg))
                {
                    warnings.Add(msg);
                }
                return false;
            }
        }

        private static bool IsBoxInsideRoomAndClear(
            PlacedBox2D box,
            List<XYZ> polygon,
            List<XYZ> doorPoints,
            List<(XYZ Center, double RadiusFt)> columns,
            List<PlacedBox2D> placedBoxes,
            double doorClearanceFt,
            double crossSlotPadFt)
        {
            if (!IsPointInPolygon(box.Center, polygon))
            {
                return false;
            }

            double hw = Math.Max(0.08, box.HalfWidth * 0.88);
            double hd = Math.Max(0.08, box.HalfDepth * 0.88);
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
                double reqPad = box.SlotIndex == existing.SlotIndex
                    ? Math.Max(crossSlotPadFt, box.SameSlotGapFt)
                    : crossSlotPadFt;

                if (DoBoxesOverlap2D(box, existing, reqPad))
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
