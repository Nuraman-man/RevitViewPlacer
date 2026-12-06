using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.DB;
using RevitApp = Autodesk.Revit.ApplicationServices.Application;

namespace RevitViewPlacer
{
    public enum CatalogItemKind
    {
        FoundationFamilySymbol,
        FoundationSlabType,
        FoundationWallType,
        WallFoundationSystemType,
        OtherFloorType,
        OtherWallType,
        RoofType,
        CeilingType,
        OtherFamilySymbol
    }

    public sealed class CatalogElementItem
    {
        public ElementId SourceElementId { get; init; } = ElementId.InvalidElementId;
        public CatalogItemKind Kind { get; init; }
        public string GroupName { get; init; } = string.Empty;
        public string FamilyName { get; init; } = string.Empty;
        public string TypeName { get; init; } = string.Empty;
        public string CategoryName { get; init; } = string.Empty;
        public double ThicknessOrWidthMm { get; init; }
        public bool IsFoundationRelated { get; init; }
        public bool IsFoundationSlabFlag { get; init; }
        public bool AlreadyInProject { get; init; }
        public bool IsSelected { get; set; }

        public string DisplayTitle
        {
            get
            {
                string main = string.IsNullOrWhiteSpace(FamilyName) ||
                              FamilyName.Equals(TypeName, StringComparison.OrdinalIgnoreCase)
                    ? TypeName
                    : $"{FamilyName} : {TypeName}";

                if (ThicknessOrWidthMm > 0.5)
                {
                    main += $" ({ThicknessOrWidthMm:0} мм)";
                }

                return main;
            }
        }
    }

    public sealed class TechnonicolImportResult
    {
        public int ImportedTotal { get; set; }
        public int ImportedFoundationFamilies { get; set; }
        public int ImportedSlabTypes { get; set; }
        public int ImportedWallTypes { get; set; }
        public int ImportedWallFoundations { get; set; }
        public int ImportedOtherTypes { get; set; }
        public int SkippedAlreadyExisting { get; set; }
        public List<string> Errors { get; } = [];

        public ElementId? FirstImportedIsolatedSymbolId { get; set; }
        public ElementId? FirstImportedSlabTypeId { get; set; }
        public ElementId? FirstImportedWallTypeId { get; set; }
    }

    /// <summary>
    /// Сервис работы со встроенным каталогом систем ТЕХНОНИКОЛЬ (.rvt в подпапке Catalogs\ рядом с плагином):
    /// - Поиск файла каталога рядом с DLL / в папке проекта / в Addins 2026.
    /// - Безопасное фоновое открытие .rvt (с проверкой BasicFileInfo.IsWorkshared).
    /// - Сканирование всех семейств фундаментов (OST_StructuralFoundation), плит, стен и систем каталога.
    /// - Импорт выбранных типов в активный документ через ElementTransformUtils.CopyElements
    ///   (с резервным копированием загружаемых семейств через EditFamily -> LoadFamily) в одной TransactionGroup.
    /// </summary>
    public static class TechnonicolCatalogService
    {
        public const string CatalogSubFolder = "Catalogs";
        public const string DefaultCatalogFileName = "TN_Katalog-sistem-TECHNONICOL_v6.1_Revit_v23_15.07.26_249141.rvt";

        private static readonly string[] FoundationKeywords =
        [
            "фундамент",
            "foundation",
            "тн-фундамент",
            "ушп",
            "ростверк",
            "свая",
            "свай",
            "цокол",
            "подвал",
            "подбетон",
            "бетонная подготовка",
            "подготовка",
            "фбс",
            "фл-",
            "фл ",
            "фм-",
            "фм "
        ];

        public static string? ResolveCatalogFilePath()
        {
            List<string> candidateDirs = [];
            string? asmLoc = Assembly.GetExecutingAssembly().Location;
            string? asmDir = string.IsNullOrWhiteSpace(asmLoc) ? null : Path.GetDirectoryName(asmLoc);

            if (!string.IsNullOrWhiteSpace(asmDir))
            {
                candidateDirs.Add(Path.Combine(asmDir, CatalogSubFolder));
                candidateDirs.Add(Path.Combine(asmDir, "RevitViewPlacer", CatalogSubFolder));

                // При запуске из bin\Release\net8.0-windows поднимаемся до корня репозитория
                DirectoryInfo? cur = new DirectoryInfo(asmDir);
                for (int i = 0; i < 4 && cur?.Parent != null; i++)
                {
                    cur = cur.Parent;
                    candidateDirs.Add(Path.Combine(cur.FullName, CatalogSubFolder));
                }
            }

            string appData2026 = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Autodesk", "Revit", "Addins", "2026", "RevitViewPlacer", CatalogSubFolder);
            candidateDirs.Add(appData2026);

            foreach (string dir in candidateDirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(dir)) continue;

                string exact = Path.Combine(dir, DefaultCatalogFileName);
                if (File.Exists(exact)) return exact;

                string? tnMatch = Directory.EnumerateFiles(dir, "*TECHNONICOL*.rvt", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(tnMatch)) return tnMatch;

                string? anyRvt = Directory.EnumerateFiles(dir, "*.rvt", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(anyRvt)) return anyRvt;
            }

            return null;
        }

        public static string GetCatalogDisplaySummary(string? catalogPath)
        {
            if (string.IsNullOrWhiteSpace(catalogPath) || !File.Exists(catalogPath))
            {
                return "Файл каталога ТЕХНОНИКОЛЬ не найден в папке Catalogs\\ рядом с плагином.";
            }

            try
            {
                FileInfo fi = new FileInfo(catalogPath);
                double mb = fi.Length / (1024.0 * 1024.0);
                return $"{fi.Name} ({mb:0.0} МБ)";
            }
            catch
            {
                return Path.GetFileName(catalogPath);
            }
        }

        public static bool MatchesFoundationKeyword(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (string kw in FoundationKeywords)
            {
                if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static Document OpenCatalogDocument(RevitApp app, string catalogPath)
        {
            if (string.IsNullOrWhiteSpace(catalogPath) || !File.Exists(catalogPath))
            {
                throw new FileNotFoundException($"Файл каталога не найден: {catalogPath}");
            }

            bool isWorkshared = false;
            try
            {
                using BasicFileInfo info = BasicFileInfo.Extract(catalogPath);
                isWorkshared = info.IsWorkshared;
            }
            catch
            {
                // Если BasicFileInfo недоступен, открываем как обычный файл
            }

            OpenOptions opts = new OpenOptions
            {
                Audit = false,
                AllowOpeningLocalByWrongUser = true
            };

            if (isWorkshared)
            {
                opts.DetachFromCentralOption = DetachFromCentralOption.DetachAndPreserveWorksets;
            }

            ModelPath modelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(catalogPath);
            return app.OpenDocumentFile(modelPath, opts);
        }

        public static List<CatalogElementItem> ScanCatalog(Document catalogDoc, Document targetDoc)
        {
            HashSet<string> existingFloors = new FilteredElementCollector(targetDoc)
                .OfClass(typeof(FloorType))
                .Cast<FloorType>()
                .Select(x => x.Name ?? string.Empty)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            HashSet<string> existingWalls = new FilteredElementCollector(targetDoc)
                .OfClass(typeof(WallType))
                .Cast<WallType>()
                .Select(x => x.Name ?? string.Empty)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            HashSet<string> existingRoofs = new FilteredElementCollector(targetDoc)
                .OfClass(typeof(RoofType))
                .Cast<RoofType>()
                .Select(x => x.Name ?? string.Empty)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            HashSet<string> existingCeilings = new FilteredElementCollector(targetDoc)
                .OfClass(typeof(CeilingType))
                .Cast<CeilingType>()
                .Select(x => x.Name ?? string.Empty)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            HashSet<string> existingWallFoundations = new FilteredElementCollector(targetDoc)
                .OfClass(typeof(WallFoundationType))
                .Cast<WallFoundationType>()
                .Select(x => x.Name ?? string.Empty)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            HashSet<string> existingSymbols = new FilteredElementCollector(targetDoc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .Select(BuildSymbolKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            List<CatalogElementItem> items = [];

            // 1. Загружаемые семейства категории OST_StructuralFoundation
            long structFoundCatVal = (long)BuiltInCategory.OST_StructuralFoundation;
            foreach (FamilySymbol sym in new FilteredElementCollector(catalogDoc)
                .OfCategory(BuiltInCategory.OST_StructuralFoundation)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>())
            {
                bool exists = existingSymbols.Contains(BuildSymbolKey(sym));
                items.Add(new CatalogElementItem
                {
                    SourceElementId = sym.Id,
                    Kind = CatalogItemKind.FoundationFamilySymbol,
                    GroupName = "Семейства фундаментов (OST_StructuralFoundation)",
                    FamilyName = sym.FamilyName ?? string.Empty,
                    TypeName = sym.Name ?? string.Empty,
                    CategoryName = sym.Category?.Name ?? "Фундамент несущей конструкции",
                    IsFoundationRelated = true,
                    AlreadyInProject = exists,
                    IsSelected = !exists
                });
            }

            // 2. Фундаментные плиты и перекрытия (FloorType)
            foreach (FloorType ft in new FilteredElementCollector(catalogDoc)
                .OfClass(typeof(FloorType))
                .Cast<FloorType>())
            {
                string name = ft.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                double thkMm = GetCompoundThicknessMm(ft);
                bool isFound = ft.IsFoundationSlab || MatchesFoundationKeyword(name);
                bool exists = existingFloors.Contains(name);

                items.Add(new CatalogElementItem
                {
                    SourceElementId = ft.Id,
                    Kind = isFound ? CatalogItemKind.FoundationSlabType : CatalogItemKind.OtherFloorType,
                    GroupName = ft.IsFoundationSlab
                        ? "Фундаментные плиты (IsFoundationSlab)"
                        : (isFound ? "Фундаментные плиты и подготовка (FloorType)" : "Полы и перекрытия"),
                    FamilyName = ft.FamilyName ?? "Перекрытие",
                    TypeName = name,
                    CategoryName = ft.IsFoundationSlab ? "Фундаментная плита" : "Перекрытие",
                    ThicknessOrWidthMm = thkMm,
                    IsFoundationRelated = isFound,
                    IsFoundationSlabFlag = ft.IsFoundationSlab,
                    AlreadyInProject = exists,
                    IsSelected = isFound && !exists
                });
            }

            // 3. Фундаментные и прочие стены (WallType, WallKind.Basic)
            foreach (WallType wt in new FilteredElementCollector(catalogDoc)
                .OfClass(typeof(WallType))
                .Cast<WallType>())
            {
                if (wt.Kind != WallKind.Basic) continue;
                string name = wt.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                double widthMm = UnitUtils.ConvertFromInternalUnits(wt.Width, UnitTypeId.Millimeters);
                bool isFound = MatchesFoundationKeyword(name);
                bool exists = existingWalls.Contains(name);

                items.Add(new CatalogElementItem
                {
                    SourceElementId = wt.Id,
                    Kind = isFound ? CatalogItemKind.FoundationWallType : CatalogItemKind.OtherWallType,
                    GroupName = isFound ? "Фундаментные и цокольные стены" : "Стены и фасады",
                    FamilyName = wt.FamilyName ?? "Базовая стена",
                    TypeName = name,
                    CategoryName = "Стена",
                    ThicknessOrWidthMm = widthMm,
                    IsFoundationRelated = isFound,
                    AlreadyInProject = exists,
                    IsSelected = isFound && !exists
                });
            }

            // 4. Системные ленточные фундаменты под стены (WallFoundationType)
            foreach (WallFoundationType wft in new FilteredElementCollector(catalogDoc)
                .OfClass(typeof(WallFoundationType))
                .Cast<WallFoundationType>())
            {
                string name = wft.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                double widthMm = 0.0;
                try
                {
                    Parameter? wp = wft.get_Parameter(BuiltInParameter.STRUCTURAL_FOUNDATION_WIDTH);
                    if (wp is { HasValue: true })
                    {
                        widthMm = UnitUtils.ConvertFromInternalUnits(wp.AsDouble(), UnitTypeId.Millimeters);
                    }
                }
                catch { }

                bool exists = existingWallFoundations.Contains(name);
                items.Add(new CatalogElementItem
                {
                    SourceElementId = wft.Id,
                    Kind = CatalogItemKind.WallFoundationSystemType,
                    GroupName = "Ленточные фундаменты (WallFoundationType)",
                    FamilyName = wft.FamilyName ?? "Ленточный фундамент",
                    TypeName = name,
                    CategoryName = "Фундамент под стену",
                    ThicknessOrWidthMm = widthMm,
                    IsFoundationRelated = true,
                    AlreadyInProject = exists,
                    IsSelected = !exists
                });
            }

            // 5. Кровли (RoofType)
            foreach (RoofType rt in new FilteredElementCollector(catalogDoc)
                .OfClass(typeof(RoofType))
                .Cast<RoofType>())
            {
                string name = rt.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                double thkMm = GetCompoundThicknessMm(rt);
                bool exists = existingRoofs.Contains(name);
                items.Add(new CatalogElementItem
                {
                    SourceElementId = rt.Id,
                    Kind = CatalogItemKind.RoofType,
                    GroupName = "Кровли",
                    FamilyName = rt.FamilyName ?? "Базовая крыша",
                    TypeName = name,
                    CategoryName = "Крыша",
                    ThicknessOrWidthMm = thkMm,
                    IsFoundationRelated = false,
                    AlreadyInProject = exists,
                    IsSelected = false
                });
            }

            // 6. Потолки (CeilingType)
            foreach (CeilingType ct in new FilteredElementCollector(catalogDoc)
                .OfClass(typeof(CeilingType))
                .Cast<CeilingType>())
            {
                string name = ct.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                double thkMm = GetCompoundThicknessMm(ct);
                bool exists = existingCeilings.Contains(name);
                items.Add(new CatalogElementItem
                {
                    SourceElementId = ct.Id,
                    Kind = CatalogItemKind.CeilingType,
                    GroupName = "Потолки",
                    FamilyName = ct.FamilyName ?? "Потолок",
                    TypeName = name,
                    CategoryName = "Потолок",
                    ThicknessOrWidthMm = thkMm,
                    IsFoundationRelated = false,
                    AlreadyInProject = exists,
                    IsSelected = false
                });
            }

            // 7. Прочие загружаемые семейства конструктивных/обобщённых категорий (на случай фундаментов в GenericModel и т.п.)
            long[] extraCats =
            [
                (long)BuiltInCategory.OST_StructuralColumns,
                (long)BuiltInCategory.OST_StructuralFraming,
                (long)BuiltInCategory.OST_GenericModel
            ];
            HashSet<long> extraCatSet = new HashSet<long>(extraCats);

            foreach (FamilySymbol sym in new FilteredElementCollector(catalogDoc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>())
            {
                long catVal = sym.Category?.Id.Value ?? -1;
                if (catVal == structFoundCatVal) continue;
                if (!extraCatSet.Contains(catVal)) continue;

                string famName = sym.FamilyName ?? string.Empty;
                string typeName = sym.Name ?? string.Empty;
                bool isFound = MatchesFoundationKeyword(famName) || MatchesFoundationKeyword(typeName);
                bool exists = existingSymbols.Contains(BuildSymbolKey(sym));

                items.Add(new CatalogElementItem
                {
                    SourceElementId = sym.Id,
                    Kind = isFound ? CatalogItemKind.FoundationFamilySymbol : CatalogItemKind.OtherFamilySymbol,
                    GroupName = isFound ? "Прочие семейства фундаментов" : $"Прочие семейства ({sym.Category?.Name ?? "Модель"})",
                    FamilyName = famName,
                    TypeName = typeName,
                    CategoryName = sym.Category?.Name ?? "Семейство",
                    IsFoundationRelated = isFound,
                    AlreadyInProject = exists,
                    IsSelected = isFound && !exists
                });
            }

            return items
                .OrderByDescending(i => i.IsFoundationRelated)
                .ThenBy(i => GetKindSortOrder(i.Kind))
                .ThenByDescending(i => i.IsFoundationSlabFlag)
                .ThenBy(i => i.AlreadyInProject)
                .ThenBy(i => i.FamilyName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(i => i.TypeName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        public static TechnonicolImportResult ImportItems(
            Document catalogDoc,
            Document targetDoc,
            List<CatalogElementItem> selectedItems,
            Action<int, int, string>? reportProgress = null)
        {
            TechnonicolImportResult result = new TechnonicolImportResult();
            if (selectedItems.Count == 0) return result;

            CopyPasteOptions cpOptions = new CopyPasteOptions();
            cpOptions.SetDuplicateTypeNamesHandler(new CatalogDuplicateTypesHandler());

            List<FamilySymbol> fallbackSymbols = [];

            using (TransactionGroup txGroup = new TransactionGroup(targetDoc, "Загрузка систем из каталога ТЕХНОНИКОЛЬ"))
            {
                txGroup.Start();

                try
                {
                    using (Transaction tx = new Transaction(targetDoc, "Копирование типов ТЕХНОНИКОЛЬ"))
                    {
                        SheetLayoutEngine.ConfigureSilentTransaction(tx);
                        tx.Start();

                        int total = selectedItems.Count;
                        int processed = 0;

                        // Группируем по типу, чтобы пакетно копировать совместимые элементы и не срывать весь импорт при одной ошибке
                        foreach (IGrouping<CatalogItemKind, CatalogElementItem> group in selectedItems.GroupBy(i => i.Kind))
                        {
                            List<CatalogElementItem> batch = group.ToList();
                            reportProgress?.Invoke(processed, total, $"Копирование: {batch[0].GroupName} ({batch.Count})...");

                            List<ElementId> batchIds = batch.Select(b => b.SourceElementId).ToList();
                            bool batchOk = false;

                            try
                            {
                                ICollection<ElementId> copied = ElementTransformUtils.CopyElements(
                                    catalogDoc, batchIds, targetDoc, Transform.Identity, cpOptions);
                                RegisterCopiedElements(targetDoc, copied, group.Key, result);
                                batchOk = true;
                            }
                            catch
                            {
                                // Поэлементный откат при сбое одного элемента в пакете
                            }

                            if (!batchOk)
                            {
                                foreach (CatalogElementItem item in batch)
                                {
                                    try
                                    {
                                        ICollection<ElementId> copied = ElementTransformUtils.CopyElements(
                                            catalogDoc, [item.SourceElementId], targetDoc, Transform.Identity, cpOptions);
                                        RegisterCopiedElements(targetDoc, copied, item.Kind, result);
                                    }
                                    catch (Exception ex)
                                    {
                                        if (catalogDoc.GetElement(item.SourceElementId) is FamilySymbol sym && sym.Family != null)
                                        {
                                            fallbackSymbols.Add(sym);
                                        }
                                        else
                                        {
                                            result.Errors.Add($"{item.DisplayTitle}: {ex.Message}");
                                        }
                                    }
                                }
                            }

                            processed += batch.Count;
                            reportProgress?.Invoke(processed, total, $"Обработано {processed} из {total}...");
                        }

                        tx.Commit();
                    }

                    // Резервная загрузка загружаемых семейств через EditFamily -> LoadFamily (выполняется ВНЕ открытой транзакции targetDoc)
                    if (fallbackSymbols.Count > 0)
                    {
                        HashSet<long> handledFamilyIds = [];
                        CatalogFamilyLoadOptions loadOpts = new CatalogFamilyLoadOptions();

                        foreach (FamilySymbol sym in fallbackSymbols)
                        {
                            Family? fam = sym.Family;
                            if (fam == null || !handledFamilyIds.Add(fam.Id.Value)) continue;

                            reportProgress?.Invoke(95, 100, $"Загрузка семейства {fam.Name}...");
                            Document? famDoc = null;
                            try
                            {
                                famDoc = catalogDoc.EditFamily(fam);
                                Family? loadedFam = famDoc.LoadFamily(targetDoc, loadOpts);
                                if (loadedFam != null)
                                {
                                    ICollection<ElementId> loadedSymIds = loadedFam.GetFamilySymbolIds();
                                    result.ImportedTotal += Math.Max(1, loadedSymIds.Count);
                                    result.ImportedFoundationFamilies += Math.Max(1, loadedSymIds.Count);
                                    if (result.FirstImportedIsolatedSymbolId == null)
                                    {
                                        foreach (ElementId sid in loadedSymIds)
                                        {
                                            if (targetDoc.GetElement(sid) is FamilySymbol targetSym &&
                                                targetSym.Category?.Id.Value == (long)BuiltInCategory.OST_StructuralFoundation)
                                            {
                                                result.FirstImportedIsolatedSymbolId = sid;
                                                break;
                                            }
                                        }
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                result.Errors.Add($"Семейство {fam.Name}: {ex.Message}");
                            }
                            finally
                            {
                                try { famDoc?.Close(false); } catch { }
                            }
                        }
                    }

                    txGroup.Assimilate();
                }
                catch
                {
                    if (txGroup.HasStarted()) txGroup.RollBack();
                    throw;
                }
            }

            return result;
        }

        private static void RegisterCopiedElements(
            Document targetDoc,
            ICollection<ElementId> copiedIds,
            CatalogItemKind kind,
            TechnonicolImportResult result)
        {
            if (copiedIds == null || copiedIds.Count == 0) return;

            foreach (ElementId id in copiedIds)
            {
                Element? el = targetDoc.GetElement(id);
                if (el == null) continue;

                if (el is FamilySymbol fs)
                {
                    result.ImportedTotal++;
                    if (fs.Category?.Id.Value == (long)BuiltInCategory.OST_StructuralFoundation ||
                        kind == CatalogItemKind.FoundationFamilySymbol)
                    {
                        result.ImportedFoundationFamilies++;
                        if (result.FirstImportedIsolatedSymbolId == null &&
                            fs.Category?.Id.Value == (long)BuiltInCategory.OST_StructuralFoundation)
                        {
                            result.FirstImportedIsolatedSymbolId = fs.Id;
                        }
                    }
                    else
                    {
                        result.ImportedOtherTypes++;
                    }
                }
                else if (el is FloorType ft)
                {
                    result.ImportedTotal++;
                    if (ft.IsFoundationSlab || MatchesFoundationKeyword(ft.Name) || kind == CatalogItemKind.FoundationSlabType)
                    {
                        result.ImportedSlabTypes++;
                        if (result.FirstImportedSlabTypeId == null ||
                            (ft.IsFoundationSlab &&
                             targetDoc.GetElement(result.FirstImportedSlabTypeId) is FloorType prev &&
                             !prev.IsFoundationSlab))
                        {
                            result.FirstImportedSlabTypeId = ft.Id;
                        }
                    }
                    else
                    {
                        result.ImportedOtherTypes++;
                    }
                }
                else if (el is WallType wt)
                {
                    result.ImportedTotal++;
                    if (MatchesFoundationKeyword(wt.Name) || kind == CatalogItemKind.FoundationWallType)
                    {
                        result.ImportedWallTypes++;
                        result.FirstImportedWallTypeId ??= wt.Id;
                    }
                    else
                    {
                        result.ImportedOtherTypes++;
                    }
                }
                else if (el is WallFoundationType)
                {
                    result.ImportedTotal++;
                    result.ImportedWallFoundations++;
                }
                else if (el is RoofType || el is CeilingType)
                {
                    result.ImportedTotal++;
                    result.ImportedOtherTypes++;
                }
            }
        }

        private static double GetCompoundThicknessMm(HostObjAttributes hostType)
        {
            try
            {
                CompoundStructure? cs = hostType.GetCompoundStructure();
                if (cs != null)
                {
                    double w = cs.GetWidth();
                    if (w > 1e-5) return UnitUtils.ConvertFromInternalUnits(w, UnitTypeId.Millimeters);
                }
            }
            catch { }

            return 0.0;
        }

        private static string BuildSymbolKey(FamilySymbol sym) =>
            $"{sym.FamilyName ?? string.Empty}|{sym.Name ?? string.Empty}|{sym.Category?.Id.Value ?? -1}";

        private static int GetKindSortOrder(CatalogItemKind kind) => kind switch
        {
            CatalogItemKind.FoundationFamilySymbol => 0,
            CatalogItemKind.FoundationSlabType => 1,
            CatalogItemKind.FoundationWallType => 2,
            CatalogItemKind.WallFoundationSystemType => 3,
            CatalogItemKind.RoofType => 4,
            CatalogItemKind.OtherWallType => 5,
            CatalogItemKind.OtherFloorType => 6,
            CatalogItemKind.CeilingType => 7,
            _ => 8
        };

        private sealed class CatalogDuplicateTypesHandler : IDuplicateTypeNamesHandler
        {
            public DuplicateTypeAction OnDuplicateTypeNamesFound(DuplicateTypeNamesHandlerArgs args)
                => DuplicateTypeAction.UseDestinationTypes;
        }

        private sealed class CatalogFamilyLoadOptions : IFamilyLoadOptions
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
    }
}
