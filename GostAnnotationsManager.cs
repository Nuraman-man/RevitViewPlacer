using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    public sealed class GostAnnotationsOptions
    {
        public bool ReplaceLevelHeads { get; set; } = true;
        public bool ReplaceGridHeads { get; set; } = true;
        public bool ReplaceSectionAndCalloutHeads { get; set; } = true;
        public bool ReplaceSpotElevationSymbols { get; set; } = true;
        public bool ReplaceElevationAndViewTitles { get; set; } = true;
        public bool ReplacePlacedTagsAndDefaults { get; set; } = true;
        public bool ConvertDimensionsToGost { get; set; } = true;
        public string GostFontName { get; set; } = "GOST type A";

        /// <summary>
        /// Папки из встроенной библиотеки Annotations\, все .rfa из которых дополнительно загружаются в проект.
        /// Ключ "" обозначает корневую папку «Общие».
        /// </summary>
        public HashSet<string> ExtraFoldersToLoad { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class GostAnnotationsFolderInfo
    {
        public string FolderKey { get; init; } = string.Empty; // "" для корня, либо имя подпапки
        public string DisplayName { get; init; } = string.Empty;
        public int FileCount { get; init; }
    }

    public sealed class GostAnnotationsResult
    {
        public bool WasCancelled { get; set; }
        public int FamiliesLoadedCount { get; set; }
        public int FamiliesAlreadyPresentCount { get; set; }
        public int LevelTypesUpdated { get; set; }
        public int GridTypesUpdated { get; set; }
        public int SectionTagsUpdated { get; set; }
        public int CalloutTagsUpdated { get; set; }
        public int SpotElevationTypesUpdated { get; set; }
        public int ElevationTagsUpdated { get; set; }
        public int ViewportTypesUpdated { get; set; }
        public int DefaultTagCategoriesSet { get; set; }
        public int PlacedTagsReplaced { get; set; }
        public int DimensionTypesUpdated { get; set; }
        public double ElapsedSeconds { get; set; }
        public List<string> Details { get; } = [];
        public List<string> Errors { get; } = [];
    }

    /// <summary>
    /// Менеджер российской библиотеки аннотаций ГОСТ (184 семейства .rfa в подпапке Annotations\ рядом с DLL):
    /// - Загружает российские обозначения уровней, осей, разрезов, фрагментов, высотных отметок, фасадов,
    ///   названий видов и марок категорий (двери, окна, стены, колонны, ригели, фундаменты, помещения и т.д.).
    /// - Заменяет американские системные головки и размещённые марки на российские по ГОСТ / СПДС.
    /// - Устанавливает русские марки как марки по умолчанию для инструмента «Маркировать по категории» (TG).
    /// - Переводит линейные размеры на миллиметры, засечку 45° и шрифт ГОСТ, а высотные отметки — на метры ±0,000.
    /// - Позволяет пакетно загрузить все 184 .rfa семейства из папки Annotations\ в проект.
    /// </summary>
    public static class GostAnnotationsManager
    {
        public const string AnnotationsSubFolder = "Annotations";

        // Основные российские ГОСТ-семейства для системных головок и символов
        private const string LevelHeadPrimary = "Заголовок уровня - Треугольник.rfa";
        private const string LevelHeadFallback = "Заголовок уровня 1-Верхний.rfa";
        private const string GridHeadPrimary = @"Для России\Заголовок сетки - Окружность 5 мм.rfa";
        private const string GridHeadFallback = "Заголовок сетки - Окружность.rfa";
        private const string SectionHeadPrimary = @"Для России\Заголовок разреза - Вид с листом.rfa";
        private const string SectionHeadFallback = "Заголовок разреза.rfa";
        private const string SectionTailPrimary = @"Для России\Задняя часть разреза - Вид.rfa";
        private const string SectionTailFallback = "Задняя часть разреза.rfa";
        private const string CalloutHeadPrimary = @"Для России\Заголовок фрагмента - Выносной элемент в виде круга 6 мм с листом.rfa";
        private const string CalloutHeadFallback = "Заголовок фрагмента.rfa";
        private const string SpotElevPrimary = @"Для России\Высотная отметка - Стрелка.rfa";
        private const string SpotElevFallback = "Высотная отметка - Наружная.rfa";
        private const string ElevationBodyPrimary = "Марка фасада, основная часть_окружность-10мм.rfa";
        private const string ViewTitlePrimary = "Название вида.rfa";
        private const string ViewTitleFallback = "Название вида с листом.rfa";

        // Сопоставление категорий марок с российскими .rfa файлами из библиотеки Annotations\
        private static readonly (BuiltInCategory Category, string RelativeRfaPath, string Label)[] TagCategoryMappings =
        [
            (BuiltInCategory.OST_DoorTags, @"Архитектурные\Марка двери.rfa", "Двери"),
            (BuiltInCategory.OST_WindowTags, @"Архитектурные\Марка окна.rfa", "Окна"),
            (BuiltInCategory.OST_WallTags, @"Архитектурные\Марка стены.rfa", "Стены"),
            (BuiltInCategory.OST_RoomTags, "Марка помещения.rfa", "Помещения"),
            (BuiltInCategory.OST_AreaTags, "Марка площади.rfa", "Площади"),
            (BuiltInCategory.OST_StructuralColumnTags, @"Несущие конструкции\Марка несущей колонны.rfa", "Несущие колонны"),
            (BuiltInCategory.OST_StructuralFramingTags, @"Несущие конструкции\Марка несущего каркаса.rfa", "Ригели / каркас"),
            (BuiltInCategory.OST_StructuralFoundationTags, @"Несущие конструкции\Марка фундамента несущей конструкции.rfa", "Фундаменты"),
            (BuiltInCategory.OST_FloorTags, @"Несущие конструкции\Марка плиты.rfa", "Перекрытия / плиты"),
            (BuiltInCategory.OST_StairsTags, @"Архитектурные\Марка лестницы.rfa", "Лестницы"),
            (BuiltInCategory.OST_CeilingTags, @"Архитектурные\Марка потолка.rfa", "Потолки"),
            (BuiltInCategory.OST_FurnitureTags, @"Архитектурные\Марка мебели.rfa", "Мебель"),
            (BuiltInCategory.OST_MaterialTags, @"Архитектурные\Марка материала.rfa", "Материалы"),
            (BuiltInCategory.OST_CaseworkTags, @"Архитектурные\Марка шкафов.rfa", "Шкафы"),
            (BuiltInCategory.OST_PlumbingFixtureTags, @"Оборудование\Марка сантехнического прибора.rfa", "Сантехника"),
            (BuiltInCategory.OST_MechanicalEquipmentTags, @"Оборудование\Марка оборудования.rfa", "Оборудование"),
            (BuiltInCategory.OST_LightingFixtureTags, @"Электрооборудование\Марка осветительного прибора.rfa", "Освещение"),
            (BuiltInCategory.OST_ElectricalEquipmentTags, @"Электрооборудование\Марка электрооборудования.rfa", "Электрооборудование"),
            (BuiltInCategory.OST_GenericModelTags, "Марка типовой модели.rfa", "Типовые модели"),
            (BuiltInCategory.OST_DetailComponentTags, "Марка детали.rfa", "Элементы узлов"),
            (BuiltInCategory.OST_KeynoteTags, "Марка ключевой пометки.rfa", "Ключевые пометки"),
            (BuiltInCategory.OST_RevisionCloudTags, @"Для России\Марка изменения - Параллелограмм.rfa", "Пометки изменений"),
            (BuiltInCategory.OST_ParkingTags, @"Гражданский\Марка парковки.rfa", "Парковки"),
            (BuiltInCategory.OST_PlantingTags, @"Гражданский\Марка озеленения.rfa", "Озеленение")
        ];

        public static string? ResolveAnnotationsRootDir()
        {
            List<string> candidates = [];
            string? asmLoc = Assembly.GetExecutingAssembly().Location;
            string? asmDir = string.IsNullOrWhiteSpace(asmLoc) ? null : Path.GetDirectoryName(asmLoc);

            if (!string.IsNullOrWhiteSpace(asmDir))
            {
                candidates.Add(Path.Combine(asmDir, AnnotationsSubFolder));
                candidates.Add(Path.Combine(asmDir, "RevitViewPlacer", AnnotationsSubFolder));

                DirectoryInfo? cur = new DirectoryInfo(asmDir);
                for (int i = 0; i < 4 && cur?.Parent != null; i++)
                {
                    cur = cur.Parent;
                    candidates.Add(Path.Combine(cur.FullName, AnnotationsSubFolder));
                }
            }

            candidates.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Autodesk", "Revit", "Addins", "2026", "RevitViewPlacer", AnnotationsSubFolder));

            // Системная библиотека Autodesk Revit 2026 как последний резерв
            candidates.Add(@"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Аннотации");

            foreach (string dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Directory.Exists(dir) &&
                    Directory.EnumerateFiles(dir, "*.rfa", SearchOption.AllDirectories).Any())
                {
                    return dir;
                }
            }

            return null;
        }

        public static List<GostAnnotationsFolderInfo> GetLibraryFolderSummary(string rootDir)
        {
            List<GostAnnotationsFolderInfo> list = [];
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return list;

            int rootCount = Directory.EnumerateFiles(rootDir, "*.rfa", SearchOption.TopDirectoryOnly).Count();
            if (rootCount > 0)
            {
                list.Add(new GostAnnotationsFolderInfo
                {
                    FolderKey = string.Empty,
                    DisplayName = "Общие (уровни, оси, разрезы, отметки, виды)",
                    FileCount = rootCount
                });
            }

            foreach (string subDir in Directory.EnumerateDirectories(rootDir)
                .OrderByDescending(d => Path.GetFileName(d).Equals("Для России", StringComparison.OrdinalIgnoreCase))
                .ThenBy(d => Path.GetFileName(d), StringComparer.CurrentCultureIgnoreCase))
            {
                int cnt = Directory.EnumerateFiles(subDir, "*.rfa", SearchOption.AllDirectories).Count();
                if (cnt == 0) continue;
                string name = Path.GetFileName(subDir);
                list.Add(new GostAnnotationsFolderInfo
                {
                    FolderKey = name,
                    DisplayName = name,
                    FileCount = cnt
                });
            }

            return list;
        }

        /// <summary>
        /// Быстрое применение базовых российских ГОСТ-головок (уровни, оси, разрезы, высотные отметки)
        /// внутри уже открытой транзакции — вызывается автоматически из SectionGostEngine.
        /// </summary>
        public static void EnsureCoreSectionSymbolsRussianInTransaction(Document doc)
        {
            string? rootDir = ResolveAnnotationsRootDir();
            if (string.IsNullOrWhiteSpace(rootDir)) return;

            try
            {
                Dictionary<string, Family> famCache = BuildFamilyCache(doc);
                GostAnnotationsResult dummy = new GostAnnotationsResult();

                // Уровни -> ГОСТ треугольник
                FamilySymbol? lvlSym = LoadFirstAvailableSymbol(doc, rootDir, [LevelHeadPrimary, LevelHeadFallback], famCache, dummy);
                if (lvlSym != null) ReplaceLevelHeadSymbols(doc, lvlSym, onlyIfAmerican: true, dummy);

                // Оси -> ГОСТ окружность 5 мм
                FamilySymbol? gridSym = LoadFirstAvailableSymbol(doc, rootDir, [GridHeadPrimary, GridHeadFallback], famCache, dummy);
                if (gridSym != null) ReplaceGridHeadSymbols(doc, gridSym, onlyIfAmerican: true, dummy);

                // Разрезы -> российский штрих и стрелка
                FamilySymbol? secHead = LoadFirstAvailableSymbol(doc, rootDir, [SectionHeadPrimary, SectionHeadFallback], famCache, dummy);
                FamilySymbol? secTail = LoadFirstAvailableSymbol(doc, rootDir, [SectionTailPrimary, SectionTailFallback], famCache, dummy);
                if (secHead != null || secTail != null) ReplaceSectionTagSymbols(doc, secHead, secTail, onlyIfAmerican: true, dummy);

                // Высотные отметки -> российская стрелка
                FamilySymbol? spotSym = LoadFirstAvailableSymbol(doc, rootDir, [SpotElevPrimary, SpotElevFallback], famCache, dummy);
                if (spotSym != null) ReplaceSpotElevationSymbols(doc, spotSym, "GOST type A", onlyIfAmerican: true, dummy);
            }
            catch
            {
                // Не прерываем оформление разрезов, если отдельное семейство не загрузилось
            }
        }

        /// <summary>
        /// Полная замена американских стандартов аннотаций на российские ГОСТ и пакетная загрузка
        /// выбранных папок (вплоть до всех 184 семейств .rfa) в одной TransactionGroup (единый Ctrl+Z).
        /// </summary>
        public static GostAnnotationsResult ApplyRussianGostStandards(
            Document doc,
            GostAnnotationsOptions options,
            Action<int, int, string>? reportProgress = null,
            Func<bool>? isCancellationRequested = null)
        {
            Stopwatch sw = Stopwatch.StartNew();
            GostAnnotationsResult result = new GostAnnotationsResult();

            string? rootDir = ResolveAnnotationsRootDir();
            if (string.IsNullOrWhiteSpace(rootDir))
            {
                throw new DirectoryNotFoundException(
                    "Не найдена папка с российскими семействами аннотаций (Annotations\\ рядом с DLL плагина).");
            }

            using (TransactionGroup txGroup = new TransactionGroup(doc, "Замена стандартов аннотаций на ГОСТ"))
            {
                txGroup.Start();

                try
                {
                    Dictionary<string, Family> famCache = BuildFamilyCache(doc);

                    // Транзакция 1: системные головки (уровни, оси, разрезы, фрагменты, высотные отметки, фасады, названия видов)
                    using (Transaction txCore = new Transaction(doc, "Загрузка и замена системных обозначений ГОСТ"))
                    {
                        SheetLayoutEngine.ConfigureSilentTransaction(txCore);
                        txCore.Start();

                        if (options.ReplaceLevelHeads)
                        {
                            reportProgress?.Invoke(5, 100, "Замена заголовков уровней на ГОСТ (треугольник)...");
                            FamilySymbol? sym = LoadFirstAvailableSymbol(doc, rootDir, [LevelHeadPrimary, LevelHeadFallback], famCache, result);
                            if (sym != null) ReplaceLevelHeadSymbols(doc, sym, onlyIfAmerican: false, result);
                        }

                        if (options.ReplaceGridHeads)
                        {
                            reportProgress?.Invoke(12, 100, "Замена заголовков осей на ГОСТ (окружность)...");
                            FamilySymbol? sym = LoadFirstAvailableSymbol(doc, rootDir, [GridHeadPrimary, GridHeadFallback], famCache, result);
                            if (sym != null) ReplaceGridHeadSymbols(doc, sym, onlyIfAmerican: false, result);
                        }

                        if (options.ReplaceSectionAndCalloutHeads)
                        {
                            reportProgress?.Invoke(20, 100, "Замена обозначений разрезов и фрагментов на ГОСТ...");
                            FamilySymbol? secHead = LoadFirstAvailableSymbol(doc, rootDir, [SectionHeadPrimary, SectionHeadFallback], famCache, result);
                            FamilySymbol? secTail = LoadFirstAvailableSymbol(doc, rootDir, [SectionTailPrimary, SectionTailFallback], famCache, result);
                            if (secHead != null || secTail != null) ReplaceSectionTagSymbols(doc, secHead, secTail, onlyIfAmerican: false, result);

                            FamilySymbol? callHead = LoadFirstAvailableSymbol(doc, rootDir, [CalloutHeadPrimary, CalloutHeadFallback], famCache, result);
                            if (callHead != null) ReplaceCalloutTagSymbols(doc, callHead, result);
                        }

                        if (options.ReplaceSpotElevationSymbols)
                        {
                            reportProgress?.Invoke(28, 100, "Замена символов высотных отметок на стрелку ГОСТ...");
                            FamilySymbol? spotSym = LoadFirstAvailableSymbol(doc, rootDir, [SpotElevPrimary, SpotElevFallback], famCache, result);
                            if (spotSym != null) ReplaceSpotElevationSymbols(doc, spotSym, options.GostFontName, onlyIfAmerican: false, result);
                        }

                        if (options.ReplaceElevationAndViewTitles)
                        {
                            reportProgress?.Invoke(35, 100, "Замена марок фасадов и заголовков видов на листах...");
                            FamilySymbol? elevSym = LoadFirstAvailableSymbol(doc, rootDir, [ElevationBodyPrimary], famCache, result);
                            if (elevSym != null) ReplaceElevationTagSymbols(doc, elevSym, result);

                            FamilySymbol? titleSym = LoadFirstAvailableSymbol(doc, rootDir, [ViewTitlePrimary, ViewTitleFallback], famCache, result);
                            if (titleSym != null) ReplaceViewportTitleSymbols(doc, titleSym, result);
                        }

                        if (options.ConvertDimensionsToGost)
                        {
                            reportProgress?.Invoke(42, 100, "Настройка размерных стилей по ГОСТ (мм, засечка 45°, шрифт)...");
                            ConvertLinearDimensionsToGost(doc, options.GostFontName, result);
                        }

                        txCore.Commit();
                    }

                    if (isCancellationRequested?.Invoke() == true)
                    {
                        txGroup.RollBack();
                        result.WasCancelled = true;
                        result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                        return result;
                    }

                    // Транзакция 2: марки категорий (загрузка русских марок, замена американских на видах и назначение по умолчанию)
                    if (options.ReplacePlacedTagsAndDefaults)
                    {
                        using (Transaction txTags = new Transaction(doc, "Замена марок элементов на российские ГОСТ"))
                        {
                            SheetLayoutEngine.ConfigureSilentTransaction(txTags);
                            txTags.Start();

                            int totalCats = TagCategoryMappings.Length;
                            for (int i = 0; i < totalCats; i++)
                            {
                                if (isCancellationRequested?.Invoke() == true)
                                {
                                    txTags.RollBack();
                                    txGroup.RollBack();
                                    result.WasCancelled = true;
                                    result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                                    return result;
                                }

                                var (cat, relPath, label) = TagCategoryMappings[i];
                                reportProgress?.Invoke(
                                    45 + (int)(25.0 * (i + 1) / totalCats),
                                    100,
                                    $"Марки ГОСТ: {label} ({i + 1}/{totalCats})...");

                                FamilySymbol? ruTag = LoadFirstAvailableSymbol(doc, rootDir, [relPath], famCache, result);
                                if (ruTag == null) continue;

                                ElementId catId = new ElementId(cat);

                                // 1. Назначаем марку по умолчанию для категории (для клавиши TG в Revit!)
                                try
                                {
                                    if (doc.IsDefaultFamilyTypeIdValid(catId, ruTag.Id))
                                    {
                                        doc.SetDefaultFamilyTypeId(catId, ruTag.Id);
                                        result.DefaultTagCategoriesSet++;
                                    }
                                }
                                catch { }

                                // 2. Заменяем уже размещённые в проекте американские/английские марки этой категории
                                ReplacePlacedTagsOfCategory(doc, cat, ruTag, result);
                            }

                            txTags.Commit();
                        }
                    }

                    // Транзакция 3: пакетная загрузка всех выбранных папок из библиотеки Annotations\ (до 184 семейств!)
                    if (options.ExtraFoldersToLoad.Count > 0)
                    {
                        List<string> filesToLoad = CollectRfaFilesForFolders(rootDir, options.ExtraFoldersToLoad);
                        if (filesToLoad.Count > 0)
                        {
                            using (Transaction txBulk = new Transaction(doc, "Загрузка библиотеки российских аннотаций"))
                            {
                                SheetLayoutEngine.ConfigureSilentTransaction(txBulk);
                                txBulk.Start();

                                int totalFiles = filesToLoad.Count;
                                for (int i = 0; i < totalFiles; i++)
                                {
                                    if (isCancellationRequested?.Invoke() == true)
                                    {
                                        txBulk.RollBack();
                                        txGroup.RollBack();
                                        result.WasCancelled = true;
                                        result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                                        return result;
                                    }

                                    string rfa = filesToLoad[i];
                                    string fname = Path.GetFileNameWithoutExtension(rfa);
                                    reportProgress?.Invoke(
                                        70 + (int)(30.0 * (i + 1) / totalFiles),
                                        100,
                                        $"Загрузка аннотаций: {i + 1} из {totalFiles} ({fname})...");

                                    if (famCache.ContainsKey(fname))
                                    {
                                        result.FamiliesAlreadyPresentCount++;
                                        continue;
                                    }

                                    TryLoadFamilyCached(doc, rfa, famCache, result);
                                }

                                txBulk.Commit();
                            }
                        }
                    }

                    txGroup.Assimilate();
                }
                catch
                {
                    if (txGroup.HasStarted() && !txGroup.HasEnded())
                    {
                        try { txGroup.RollBack(); } catch { }
                    }
                    throw;
                }
            }

            reportProgress?.Invoke(100, 100, "Готово");
            result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
            return result;
        }

        #region Замена конкретных системных типов и размещённых марок

        private static void ReplaceLevelHeadSymbols(
            Document doc,
            FamilySymbol russianHeadSym,
            bool onlyIfAmerican,
            GostAnnotationsResult result)
        {
            foreach (LevelType lt in new FilteredElementCollector(doc).OfClass(typeof(LevelType)).Cast<LevelType>())
            {
                try
                {
                    Parameter? p = lt.get_Parameter(BuiltInParameter.LEVEL_HEAD_TAG);
                    if (p is not { IsReadOnly: false }) continue;

                    if (onlyIfAmerican && IsCurrentSymbolRussian(doc, p.AsElementId())) continue;
                    if (p.AsElementId() == russianHeadSym.Id) continue;

                    p.Set(russianHeadSym.Id);
                    result.LevelTypesUpdated++;
                }
                catch { }
            }

            if (result.LevelTypesUpdated > 0)
                result.Details.Add($"Уровни: назначен «{russianHeadSym.FamilyName}» ({result.LevelTypesUpdated} тип.)");
        }

        private static void ReplaceGridHeadSymbols(
            Document doc,
            FamilySymbol russianGridSym,
            bool onlyIfAmerican,
            GostAnnotationsResult result)
        {
            foreach (GridType gt in new FilteredElementCollector(doc).OfClass(typeof(GridType)).Cast<GridType>())
            {
                try
                {
                    Parameter? p = gt.get_Parameter(BuiltInParameter.GRID_HEAD_TAG);
                    if (p is not { IsReadOnly: false }) continue;

                    if (onlyIfAmerican && IsCurrentSymbolRussian(doc, p.AsElementId())) continue;
                    if (p.AsElementId() == russianGridSym.Id) continue;

                    p.Set(russianGridSym.Id);
                    result.GridTypesUpdated++;
                }
                catch { }
            }

            if (result.GridTypesUpdated > 0)
                result.Details.Add($"Оси: назначен «{russianGridSym.FamilyName}» ({result.GridTypesUpdated} тип.)");
        }

        private static void ReplaceSectionTagSymbols(
            Document doc,
            FamilySymbol? russianHeadSym,
            FamilySymbol? russianTailSym,
            bool onlyIfAmerican,
            GostAnnotationsResult result)
        {
            foreach (ElementType et in new FilteredElementCollector(doc).OfClass(typeof(ElementType)).Cast<ElementType>())
            {
                Parameter? headP = et.get_Parameter(BuiltInParameter.SECTION_ATTR_HEAD_TAG);
                Parameter? tailP = et.get_Parameter(BuiltInParameter.SECTION_ATTR_TAIL_TAG);
                if (headP == null && tailP == null) continue;

                bool changed = false;
                if (russianHeadSym != null && headP is { IsReadOnly: false })
                {
                    try
                    {
                        if (!onlyIfAmerican || !IsCurrentSymbolRussian(doc, headP.AsElementId()))
                        {
                            if (headP.AsElementId() != russianHeadSym.Id)
                            {
                                headP.Set(russianHeadSym.Id);
                                changed = true;
                            }
                        }
                    }
                    catch { }
                }

                if (russianTailSym != null && tailP is { IsReadOnly: false })
                {
                    try
                    {
                        if (!onlyIfAmerican || !IsCurrentSymbolRussian(doc, tailP.AsElementId()))
                        {
                            if (tailP.AsElementId() != russianTailSym.Id)
                            {
                                tailP.Set(russianTailSym.Id);
                                changed = true;
                            }
                        }
                    }
                    catch { }
                }

                if (changed) result.SectionTagsUpdated++;
            }

            if (result.SectionTagsUpdated > 0)
                result.Details.Add($"Разрезы: назначены российские обозначения ({result.SectionTagsUpdated} тип.)");
        }

        private static void ReplaceCalloutTagSymbols(
            Document doc,
            FamilySymbol russianCalloutSym,
            GostAnnotationsResult result)
        {
            foreach (ElementType et in new FilteredElementCollector(doc).OfClass(typeof(ElementType)).Cast<ElementType>())
            {
                Parameter? headP = et.get_Parameter(BuiltInParameter.CALLOUT_ATTR_HEAD_TAG);
                if (headP is not { IsReadOnly: false }) continue;

                try
                {
                    if (headP.AsElementId() != russianCalloutSym.Id)
                    {
                        headP.Set(russianCalloutSym.Id);
                        result.CalloutTagsUpdated++;
                    }
                }
                catch { }
            }

            if (result.CalloutTagsUpdated > 0)
                result.Details.Add($"Фрагменты: назначен «{russianCalloutSym.FamilyName}» ({result.CalloutTagsUpdated} тип.)");
        }

        private static void ReplaceSpotElevationSymbols(
            Document doc,
            FamilySymbol russianSpotSym,
            string fontName,
            bool onlyIfAmerican,
            GostAnnotationsResult result)
        {
            foreach (SpotDimensionType st in new FilteredElementCollector(doc)
                .OfClass(typeof(SpotDimensionType))
                .Cast<SpotDimensionType>()
                .Where(s => s.StyleType == DimensionStyleType.SpotElevation))
            {
                try
                {
                    Parameter? symP = st.get_Parameter(BuiltInParameter.SPOT_ELEV_SYMBOL);
                    if (symP is { IsReadOnly: false })
                    {
                        if (!onlyIfAmerican || !IsCurrentSymbolRussian(doc, symP.AsElementId()))
                        {
                            if (symP.AsElementId() != russianSpotSym.Id)
                            {
                                symP.Set(russianSpotSym.Id);
                                result.SpotElevationTypesUpdated++;
                            }
                        }
                    }

                    // Формат отметок по ГОСТ: метры с 3 знаками и знаком «+» (+3,600 / ±0,000)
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

                    if (!string.IsNullOrWhiteSpace(fontName))
                    {
                        try { st.get_Parameter(BuiltInParameter.TEXT_FONT)?.Set(fontName); } catch { }
                    }
                }
                catch { }
            }

            if (result.SpotElevationTypesUpdated > 0)
                result.Details.Add($"Высотные отметки: назначена «{russianSpotSym.FamilyName}» ({result.SpotElevationTypesUpdated} тип.)");
        }

        private static void ReplaceElevationTagSymbols(
            Document doc,
            FamilySymbol russianElevBodySym,
            GostAnnotationsResult result)
        {
            foreach (ElementType et in new FilteredElementCollector(doc).OfClass(typeof(ElementType)).Cast<ElementType>())
            {
                Parameter? elevSymP = et.get_Parameter(BuiltInParameter.ELEV_SYMBOL_ID);
                if (elevSymP is not { IsReadOnly: false }) continue;

                try
                {
                    if (elevSymP.AsElementId() != russianElevBodySym.Id)
                    {
                        elevSymP.Set(russianElevBodySym.Id);
                        result.ElevationTagsUpdated++;
                    }
                }
                catch { }
            }

            if (result.ElevationTagsUpdated > 0)
                result.Details.Add($"Фасады: назначена «{russianElevBodySym.FamilyName}» ({result.ElevationTagsUpdated} тип.)");
        }

        private static void ReplaceViewportTitleSymbols(
            Document doc,
            FamilySymbol russianTitleSym,
            GostAnnotationsResult result)
        {
            foreach (ElementType et in new FilteredElementCollector(doc).OfClass(typeof(ElementType)).Cast<ElementType>())
            {
                Parameter? titleP = et.get_Parameter(BuiltInParameter.VIEWPORT_ATTR_LABEL_TAG);
                if (titleP is not { IsReadOnly: false }) continue;

                try
                {
                    if (titleP.AsElementId() != russianTitleSym.Id)
                    {
                        titleP.Set(russianTitleSym.Id);
                        result.ViewportTypesUpdated++;
                    }
                }
                catch { }
            }

            if (result.ViewportTypesUpdated > 0)
                result.Details.Add($"Названия видов на листах: назначено «{russianTitleSym.FamilyName}» ({result.ViewportTypesUpdated} тип.)");
        }

        private static void ReplacePlacedTagsOfCategory(
            Document doc,
            BuiltInCategory tagCategory,
            FamilySymbol russianTagSym,
            GostAnnotationsResult result)
        {
            // Для помещений и зон используются специализированные классы (RoomTag / AreaTag), для остальных — IndependentTag
            List<Element> placedTags = new FilteredElementCollector(doc)
                .OfCategory(tagCategory)
                .WhereElementIsNotElementType()
                .ToList();

            foreach (Element tag in placedTags)
            {
                try
                {
                    ElementId curTypeId = tag.GetTypeId();
                    if (curTypeId == russianTagSym.Id) continue;

                    // Сохраняем уже установленные русские/ADSK марки (например, ADSK_Марка_Помещение_ДваЗначения)
                    if (IsCurrentSymbolRussian(doc, curTypeId)) continue;

                    if (tag.IsValidType(russianTagSym.Id))
                    {
                        tag.ChangeTypeId(russianTagSym.Id);
                        result.PlacedTagsReplaced++;
                    }
                }
                catch { }
            }
        }

        private static void ConvertLinearDimensionsToGost(
            Document doc,
            string fontName,
            GostAnnotationsResult result)
        {
            // Ищем засечку 45° в проекте
            ElementType? diagTick = new FilteredElementCollector(doc)
                .OfClass(typeof(ElementType))
                .Cast<ElementType>()
                .FirstOrDefault(t =>
                    (t.FamilyName.Equals("Arrowhead", StringComparison.OrdinalIgnoreCase) ||
                     t.FamilyName.Equals("Стрелка", StringComparison.OrdinalIgnoreCase)) &&
                    (t.Name.Contains("Diagonal", StringComparison.OrdinalIgnoreCase) ||
                     t.Name.Contains("Засечк", StringComparison.OrdinalIgnoreCase) ||
                     t.Name.Contains("Диагонал", StringComparison.OrdinalIgnoreCase)));

            foreach (DimensionType dt in new FilteredElementCollector(doc)
                .OfClass(typeof(DimensionType))
                .Cast<DimensionType>()
                .Where(d => d.StyleType == DimensionStyleType.Linear))
            {
                bool touched = false;
                try
                {
                    // Засечка 45° вместо стрелок
                    if (diagTick != null)
                    {
                        Parameter? tickP = dt.get_Parameter(BuiltInParameter.DIM_STYLE_INTERIOR_TICK_MARK);
                        if (tickP is { IsReadOnly: false } && tickP.AsElementId() != diagTick.Id)
                        {
                            tickP.Set(diagTick.Id);
                            touched = true;
                        }
                    }

                    // Шрифт Arial -> ГОСТ
                    if (!string.IsNullOrWhiteSpace(fontName))
                    {
                        Parameter? fontP = dt.get_Parameter(BuiltInParameter.TEXT_FONT);
                        if (fontP is { IsReadOnly: false })
                        {
                            string curFont = fontP.AsString() ?? string.Empty;
                            if (curFont.Contains("Arial", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(curFont))
                            {
                                fontP.Set(fontName);
                                touched = true;
                            }
                        }
                    }

                    // Строго миллиметры (ГОСТ 2.307)
                    FormatOptions fo = new FormatOptions(UnitTypeId.Millimeters)
                    {
                        UseDefault = false,
                        Accuracy = 1.0,
                        SuppressTrailingZeros = true
                    };
                    dt.SetUnitsFormatOptions(fo);
                    touched = true;
                }
                catch { }

                if (touched) result.DimensionTypesUpdated++;
            }

            if (result.DimensionTypesUpdated > 0)
                result.Details.Add($"Размеры: переведено на ГОСТ (мм, засечка 45°, {fontName}) — {result.DimensionTypesUpdated} тип.");
        }

        #endregion

        #region Загрузка семейств и вспомогательные функции

        private static Dictionary<string, Family> BuildFamilyCache(Document doc)
        {
            Dictionary<string, Family> map = new(StringComparer.OrdinalIgnoreCase);
            foreach (Family f in new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>())
            {
                if (!string.IsNullOrWhiteSpace(f.Name))
                {
                    map.TryAdd(f.Name, f);
                }
            }
            return map;
        }

        private static FamilySymbol? LoadFirstAvailableSymbol(
            Document doc,
            string rootDir,
            string[] relativeCandidates,
            Dictionary<string, Family> famCache,
            GostAnnotationsResult result)
        {
            foreach (string rel in relativeCandidates)
            {
                string fullPath = Path.Combine(rootDir, rel);
                if (!File.Exists(fullPath)) continue;

                Family? fam = TryLoadFamilyCached(doc, fullPath, famCache, result);
                if (fam == null) continue;

                ElementId? firstId = fam.GetFamilySymbolIds().FirstOrDefault();
                if (firstId != null && doc.GetElement(firstId) is FamilySymbol sym)
                {
                    if (!sym.IsActive)
                    {
                        try { sym.Activate(); } catch { }
                    }
                    return sym;
                }
            }

            return null;
        }

        private static Family? TryLoadFamilyCached(
            Document doc,
            string rfaPath,
            Dictionary<string, Family> famCache,
            GostAnnotationsResult result)
        {
            string famName = Path.GetFileNameWithoutExtension(rfaPath);
            if (famCache.TryGetValue(famName, out Family? existing))
            {
                result.FamiliesAlreadyPresentCount++;
                return existing;
            }

            try
            {
                bool loaded = doc.LoadFamily(rfaPath, new GostFamilyLoadOptions(), out Family? loadedFam);
                if (loaded && loadedFam != null)
                {
                    famCache[loadedFam.Name] = loadedFam;
                    famCache[famName] = loadedFam;
                    result.FamiliesLoadedCount++;
                    return loadedFam;
                }

                // Семейство уже могло быть в документе под близким именем
                Family? fallback = new FilteredElementCollector(doc)
                    .OfClass(typeof(Family))
                    .Cast<Family>()
                    .FirstOrDefault(f => f.Name.Equals(famName, StringComparison.OrdinalIgnoreCase));
                if (fallback != null)
                {
                    famCache[famName] = fallback;
                    result.FamiliesAlreadyPresentCount++;
                    return fallback;
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"{famName}: {ex.Message}");
            }

            return null;
        }

        private static List<string> CollectRfaFilesForFolders(string rootDir, HashSet<string> folderKeys)
        {
            List<string> files = [];
            foreach (string key in folderKeys)
            {
                if (string.IsNullOrEmpty(key))
                {
                    files.AddRange(Directory.EnumerateFiles(rootDir, "*.rfa", SearchOption.TopDirectoryOnly));
                }
                else
                {
                    string sub = Path.Combine(rootDir, key);
                    if (Directory.Exists(sub))
                    {
                        files.AddRange(Directory.EnumerateFiles(sub, "*.rfa", SearchOption.AllDirectories));
                    }
                }
            }

            return files
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        private static bool IsCurrentSymbolRussian(Document doc, ElementId? typeId)
        {
            if (typeId == null || typeId == ElementId.InvalidElementId) return false;
            Element? el = doc.GetElement(typeId);
            if (el == null) return false;

            string name = el is FamilySymbol fs ? (fs.FamilyName ?? fs.Name ?? string.Empty) : (el.Name ?? string.Empty);
            if (string.IsNullOrWhiteSpace(name)) return false;

            // Сохраняем ADSK и любые семейства, уже названные кириллицей (русские/ГОСТ)
            if (name.Contains("ADSK", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("ГОСТ", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("СПДС", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            foreach (char ch in name)
            {
                if (ch >= 'А' && ch <= 'я' || ch == 'Ё' || ch == 'ё')
                {
                    return true;
                }
            }

            return false;
        }

        private sealed class GostFamilyLoadOptions : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
            {
                overwriteParameterValues = false;
                return true;
            }

            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            {
                source = FamilySource.Project;
                overwriteParameterValues = false;
                return true;
            }
        }

        #endregion
    }
}
