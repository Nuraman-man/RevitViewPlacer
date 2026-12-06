using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace RevitViewPlacer
{
    /// <summary>
    /// Ядро команды «Фундаменты по колоннам» (Revit 2026 / .NET 8):
    /// - Режим 1: Столбчатые (автоподбор размеров по сечению + отступ с округлением до 100 мм, типы ФМ-1/ФМ-2...,
    ///   повторение поворота колонны, проверка OBB-пересечений с 3 вариантами разрешения).
    /// - Режим 2: Ленточные (ортогональные пары ближайших соседей, структурная стена или семейство OST_StructuralFoundation).
    /// - Режим 3: Плита (выпуклая оболочка центров колонн с точным оффсетом, Floor.Create с IsFoundationSlab = true).
    /// - Общее: отметка верха (по умолч. -550 мм от 0.000), опция удлинения колонн, бетонная подготовка 100 мм,
    ///   JoinGeometry с приоритетом колонны, защита от дубликатов, единая TransactionGroup (Ctrl+Z откатывает всё).
    /// </summary>
    public static class ColumnFoundationsEngine
    {
        private const double MinSpanMm = 150.0;
        private const double CollinearCosTol = 0.996194698; // cos(5°)

        public static double MmToFeet(double mm) =>
            UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);

        public static double FeetToMm(double feet) =>
            UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Millimeters);

        private sealed class IsolatedPlanItem
        {
            public FoundationColumnInfo Col { get; init; } = null!;
            public double LengthMm { get; set; }
            public double WidthMm { get; set; }
            public double ThicknessMm { get; set; }
            public string SizeKey => $"{Math.Round(LengthMm):0}x{Math.Round(WidthMm):0}x{Math.Round(ThicknessMm):0}";
        }

        private sealed class CreatedFoundationBinding
        {
            public Element Foundation { get; init; } = null!;
            public List<FoundationColumnInfo> Columns { get; init; } = [];
        }

        #region Сбор доступных типов для WPF-окна

        public static List<FoundationFamilyOption> CollectIsolatedFoundationTypes(Document doc)
        {
            return new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFoundation)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .Where(s => s.Family == null ||
                            (s.Family.FamilyPlacementType != FamilyPlacementType.CurveBased &&
                             s.Family.FamilyPlacementType != FamilyPlacementType.CurveDrivenStructural))
                .Select(s => new FoundationFamilyOption
                {
                    SymbolId = s.Id,
                    FamilyName = s.FamilyName ?? string.Empty,
                    TypeName = s.Name ?? string.Empty
                })
                .OrderBy(o => o.FamilyName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(o => o.TypeName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        public static List<FoundationFamilyOption> CollectLineBasedFoundationTypes(Document doc)
        {
            return new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFoundation)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .Where(s => s.Family != null &&
                            (s.Family.FamilyPlacementType == FamilyPlacementType.CurveBased ||
                             s.Family.FamilyPlacementType == FamilyPlacementType.CurveDrivenStructural))
                .Select(s => new FoundationFamilyOption
                {
                    SymbolId = s.Id,
                    FamilyName = s.FamilyName ?? string.Empty,
                    TypeName = s.Name ?? string.Empty
                })
                .OrderBy(o => o.FamilyName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(o => o.TypeName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        public static bool IsFoundationLikeFloorType(FloorType ft)
        {
            if (ft.IsFoundationSlab) return true;
            string name = ft.Name ?? string.Empty;
            return name.Contains("фундамент", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("foundation", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("ушп", StringComparison.OrdinalIgnoreCase);
        }

        public static List<FoundationSlabTypeOption> CollectFoundationSlabTypes(Document doc, bool foundationSlabsOnly)
        {
            List<FoundationSlabTypeOption> list = [];
            foreach (FloorType ft in new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>())
            {
                if (foundationSlabsOnly && !IsFoundationLikeFloorType(ft)) continue;

                double thkMm = 0.0;
                try
                {
                    CompoundStructure? cs = ft.GetCompoundStructure();
                    if (cs != null) thkMm = FeetToMm(cs.GetWidth());
                }
                catch { }

                list.Add(new FoundationSlabTypeOption
                {
                    FloorTypeId = ft.Id,
                    Name = ft.Name ?? string.Empty,
                    ThicknessMm = thkMm,
                    IsFoundationSlab = ft.IsFoundationSlab
                });
            }

            return list
                .OrderByDescending(x => x.IsFoundationSlab)
                .ThenByDescending(x => x.Name.Contains("фундамент", StringComparison.OrdinalIgnoreCase) ||
                                       x.Name.Contains("foundation", StringComparison.OrdinalIgnoreCase))
                .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        public static List<FoundationWallTypeOption> CollectStructuralWallTypes(Document doc)
        {
            List<FoundationWallTypeOption> list = [];
            foreach (WallType wt in new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>())
            {
                if (wt.Kind != WallKind.Basic) continue;
                list.Add(new FoundationWallTypeOption
                {
                    WallTypeId = wt.Id,
                    Name = wt.Name ?? string.Empty,
                    WidthMm = FeetToMm(wt.Width)
                });
            }

            return list
                .OrderByDescending(w => w.Name.Contains("фундамент", StringComparison.OrdinalIgnoreCase) ||
                                        w.Name.Contains("foundation", StringComparison.OrdinalIgnoreCase) ||
                                        w.Name.Contains("железобетон", StringComparison.OrdinalIgnoreCase) ||
                                        w.Name.Contains("бетон", StringComparison.OrdinalIgnoreCase))
                .ThenBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        #endregion

        #region Главная точка входа (TransactionGroup)

        public static ColumnFoundationsResult Execute(
            Document doc,
            ICollection<ElementId> selectedIds,
            View? activeView,
            ColumnFoundationsSettings settings,
            ElementId? selectedIsolatedSymbolId,
            ElementId? selectedStripWallTypeId,
            ElementId? selectedStripFamilySymbolId,
            ElementId? selectedSlabTypeId,
            ElementId? selectedLeanConcreteTypeId,
            Func<List<IsolatedOverlapConflict>, double, (OverlapResolutionAction Action, double SuggestedMarginMm)>? overlapResolver = null,
            Action<int, int, string>? reportProgress = null,
            Func<bool>? isCancellationRequested = null)
        {
            Stopwatch sw = Stopwatch.StartNew();
            settings.Normalize();

            ColumnFoundationsResult result = new ColumnFoundationsResult
            {
                EffectiveMode = settings.Mode
            };

            List<Level> allLevels = new FilteredElementCollector(doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .OrderBy(l => l.Elevation)
                .ToList();

            if (allLevels.Count == 0)
            {
                throw new InvalidOperationException("В проекте не найдено ни одного уровня (Level).");
            }

            // Определяем нулевой уровень проекта (ближайший к 0.000) для расчёта целевой отметки верха фундамента
            Level zeroLevel = allLevels.OrderBy(l => Math.Abs(l.Elevation)).First();
            double targetTopZFt = zeroLevel.Elevation + MmToFeet(settings.TopElevationMm);
            Level refLevel = FindNearestLevel(allLevels, targetTopZFt);

            // 1. Поиск вертикальных несущих колонн (игнорируем связи и наклонные)
            reportProgress?.Invoke(5, 100, "Поиск несущих колонн...");
            List<FoundationColumnInfo> columns = CollectHostStructuralColumns(
                doc, selectedIds, activeView, settings, allLevels, result);

            if (isCancellationRequested?.Invoke() == true)
            {
                result.WasCancelled = true;
                result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                return result;
            }

            if (columns.Count == 0)
            {
                result.Notes.Add("Подходящих вертикальных несущих колонн (OST_StructuralColumns) не найдено.");
                result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                return result;
            }

            // Проверяем бетонную подготовку (если включена)
            FloorType? leanFloorType = null;
            if (settings.CreateLeanConcrete)
            {
                if (selectedLeanConcreteTypeId != null && selectedLeanConcreteTypeId != ElementId.InvalidElementId)
                {
                    leanFloorType = doc.GetElement(selectedLeanConcreteTypeId) as FloorType;
                }
                if (leanFloorType == null)
                {
                    result.Notes.Add("Бетонная подготовка пропущена: в проекте не найден или не выбран подходящий тип плиты/пола.");
                }
            }

            FoundationMode effectiveMode = settings.Mode;
            double activeIsolatedMarginMm = settings.IsolatedMarginMm;

            // 2. Для режима 1 (Столбчатые) заранее проверяем пересечения подошв и при необходимости спрашиваем пользователя
            //    (если в проекте нет семейства OST_StructuralFoundation — оно создастся автоматически внутри транзакции)
            if (effectiveMode == FoundationMode.Isolated)
            {
                List<IsolatedPlanItem> previewItems = BuildIsolatedPlan(columns, activeIsolatedMarginMm, settings.IsolatedRoundingModuleMm, settings.IsolatedThicknessMm);
                List<IsolatedOverlapConflict> conflicts = DetectIsolatedOverlaps(previewItems);

                if (conflicts.Count > 0)
                {
                    result.OverlapConflictsCount = conflicts.Count;
                    double suggestedMarginMm = ComputeNonOverlappingMarginMm(columns, activeIsolatedMarginMm);

                    OverlapResolutionAction choice = OverlapResolutionAction.KeepAndWarn;
                    if (overlapResolver != null)
                    {
                        (choice, double newMargin) = overlapResolver(conflicts, suggestedMarginMm);
                        if (choice == OverlapResolutionAction.ReduceMargin)
                        {
                            activeIsolatedMarginMm = Math.Max(0.0, newMargin);
                        }
                    }

                    if (choice == OverlapResolutionAction.Cancel)
                    {
                        result.WasCancelled = true;
                        result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                        return result;
                    }
                    else if (choice == OverlapResolutionAction.MergeToSlab)
                    {
                        if (selectedSlabTypeId == null || doc.GetElement(selectedSlabTypeId) is not FloorType)
                        {
                            List<FloorType> allFts = new FilteredElementCollector(doc)
                                .OfClass(typeof(FloorType))
                                .Cast<FloorType>()
                                .ToList();
                            FloorType? fallbackSlab = allFts.FirstOrDefault(ft => ft.IsFoundationSlab)
                                                      ?? allFts.FirstOrDefault(IsFoundationLikeFloorType);
                            if (fallbackSlab != null)
                            {
                                selectedSlabTypeId = fallbackSlab.Id;
                            }
                            else if (allFts.Count == 0)
                            {
                                result.Notes.Add("Невозможно объединить в плиту: в проекте нет ни одного типа перекрытия FloorType. Оставлен столбчатый режим.");
                                choice = OverlapResolutionAction.KeepAndWarn;
                            }
                            // Иначе при входе в транзакцию автоматически создастся «ФП_400мм_Авто (Фундаментная плита)»
                        }

                        if (choice == OverlapResolutionAction.MergeToSlab)
                        {
                            effectiveMode = FoundationMode.Slab;
                            result.EffectiveMode = FoundationMode.Slab;
                            result.Notes.Add($"Из-за {conflicts.Count} пересечений столбчатых фундаментов режим переключён на общую фундаментную плиту.");
                        }
                    }
                    else if (choice == OverlapResolutionAction.ReduceMargin)
                    {
                        result.Notes.Add($"Отступ столбчатых фундаментов уменьшен с {settings.IsolatedMarginMm:0} мм до {activeIsolatedMarginMm:0} мм для устранения пересечений.");
                        // Пересчитываем остаточные пересечения после уменьшения отступа
                        previewItems = BuildIsolatedPlan(columns, activeIsolatedMarginMm, settings.IsolatedRoundingModuleMm, settings.IsolatedThicknessMm);
                        conflicts = DetectIsolatedOverlaps(previewItems);
                        result.OverlapConflictsCount = conflicts.Count;
                    }

                    // Если остались пересечения (режим «Оставить» или слишком тесные колонны) — пишем в отчёт с ID!
                    if (effectiveMode == FoundationMode.Isolated && conflicts.Count > 0)
                    {
                        foreach (IsolatedOverlapConflict conf in conflicts)
                        {
                            AddIssue(
                                result,
                                "Пересечение столбчатых фундаментов",
                                [conf.ColA, conf.ColB],
                                $"Колонны [{conf.ColA.ColumnId.Value} — {conf.ColB.ColumnId.Value}]: расстояние между центрами {conf.CenterDistMm:0} мм, перекрытие подошв ~{conf.OverlapDepthMm:0} мм.");
                        }
                    }
                }
            }

            // Проверка валидности режима Плита до открытия транзакции
            if (effectiveMode == FoundationMode.Slab)
            {
                bool hasSelectedSlab = selectedSlabTypeId != null &&
                                       doc.GetElement(selectedSlabTypeId) is FloorType slabFt &&
                                       IsFoundationLikeFloorType(slabFt);
                if (!hasSelectedSlab && new FilteredElementCollector(doc).OfClass(typeof(FloorType)).GetElementCount() == 0)
                {
                    throw new InvalidOperationException(
                        "В проекте нет ни одного типа перекрытия (FloorType) для создания фундаментной плиты.\n" +
                        "Загрузите фундаментную плиту из каталога ТЕХНОНИКОЛЬ в окне команды.");
                }

                if (!TryBuildSlabContour(columns, MmToFeet(settings.SlabMarginMm), targetTopZFt, out _, out string? hullErr))
                {
                    throw new InvalidOperationException(hullErr ?? "Недостаточно колонн или контур вырожден для построения плиты.");
                }
            }

            // 3. Основное выполнение в ОДНОЙ TransactionGroup (Ctrl+Z откатывает всё целиком!)
            using (TransactionGroup txGroup = new TransactionGroup(doc, "Фундаменты по колоннам"))
            {
                txGroup.Start();

                try
                {
                    List<CreatedFoundationBinding> joinBindings = [];

                    // Транзакция 1: автосоздание недостающего семейства/типа, фундаментов, бетонной подготовки и удлинение колонн
                    using (Transaction txCreate = new Transaction(doc, "Создание фундаментов"))
                    {
                        SheetLayoutEngine.ConfigureSilentTransaction(txCreate);
                        txCreate.Start();

                        if (effectiveMode == FoundationMode.Isolated)
                        {
                            FamilySymbol? baseIsoSym = (selectedIsolatedSymbolId != null && selectedIsolatedSymbolId != ElementId.InvalidElementId)
                                ? doc.GetElement(selectedIsolatedSymbolId) as FamilySymbol
                                : null;

                            if (baseIsoSym == null)
                            {
                                reportProgress?.Invoke(10, 100, "Автосоздание параметрического семейства столбчатого фундамента...");
                                baseIsoSym = AutoFoundationFamilyBuilder.EnsureIsolatedFoundationFamily(doc, settings.IsolatedThicknessMm);
                                doc.Regenerate();
                                result.Notes.Add($"В проекте не было семейства столбчатого фундамента — автоматически создано и загружено семейство «{baseIsoSym.FamilyName}».");
                            }

                            ExecuteIsolatedMode(
                                doc, columns, refLevel, targetTopZFt,
                                baseIsoSym,
                                activeIsolatedMarginMm, settings, leanFloorType,
                                joinBindings, result, reportProgress, isCancellationRequested);
                        }
                        else if (effectiveMode == FoundationMode.Strip)
                        {
                            if (settings.StripKind == StripElementKind.LineBasedFoundationFamily &&
                                (selectedStripFamilySymbolId == null ||
                                 selectedStripFamilySymbolId == ElementId.InvalidElementId ||
                                 doc.GetElement(selectedStripFamilySymbolId) is not FamilySymbol))
                            {
                                reportProgress?.Invoke(10, 100, "Автосоздание линейного семейства ленточного фундамента...");
                                FamilySymbol autoStripSym = AutoFoundationFamilyBuilder.EnsureLineBasedStripFoundationFamily(
                                    doc, settings.StripWidthMm, settings.StripHeightMm);
                                selectedStripFamilySymbolId = autoStripSym.Id;
                                doc.Regenerate();
                                result.Notes.Add($"В проекте не было линейного семейства фундамента — автоматически создано и загружено «{autoStripSym.FamilyName}».");
                            }

                            ExecuteStripMode(
                                doc, columns, refLevel, targetTopZFt,
                                selectedStripWallTypeId, selectedStripFamilySymbolId,
                                settings, leanFloorType,
                                joinBindings, result, reportProgress, isCancellationRequested);
                        }
                        else
                        {
                            FloorType? slabType = (selectedSlabTypeId != null && selectedSlabTypeId != ElementId.InvalidElementId)
                                ? doc.GetElement(selectedSlabTypeId) as FloorType
                                : null;

                            if (slabType == null || !IsFoundationLikeFloorType(slabType))
                            {
                                reportProgress?.Invoke(10, 100, "Автосоздание типа фундаментной плиты (400 мм)...");
                                slabType = AutoFoundationFamilyBuilder.EnsureFoundationSlabFloorType(doc, 400.0);
                                doc.Regenerate();
                                result.Notes.Add($"В проекте не было типа фундаментной плиты — автоматически создан тип «{slabType.Name}».");
                            }

                            ExecuteSlabMode(
                                doc, columns, refLevel, targetTopZFt,
                                slabType,
                                settings, leanFloorType,
                                joinBindings, result, reportProgress, isCancellationRequested);
                        }

                        if (isCancellationRequested?.Invoke() == true)
                        {
                            txCreate.RollBack();
                            txGroup.RollBack();
                            result.WasCancelled = true;
                            result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                            return result;
                        }

                        // Опционально: удлиняем основания задействованных колонн до верха фундамента
                        if (settings.ExtendColumnsToFoundation && joinBindings.Count > 0)
                        {
                            HashSet<long> extendedColIds = [];
                            foreach (CreatedFoundationBinding b in joinBindings)
                            {
                                foreach (FoundationColumnInfo col in b.Columns)
                                {
                                    if (extendedColIds.Add(col.ColumnId.Value))
                                    {
                                        TryExtendColumnBaseToElevation(doc, col, targetTopZFt, refLevel, result);
                                    }
                                }
                            }
                        }

                        txCreate.Commit();
                    }

                    // Транзакция 2: JoinGeometry между колоннами и фундаментами (приоритет у колонны!)
                    if (settings.JoinGeometryWithColumns && joinBindings.Count > 0)
                    {
                        using (Transaction txJoin = new Transaction(doc, "Соединение колонн с фундаментами"))
                        {
                            SheetLayoutEngine.ConfigureSilentTransaction(txJoin);
                            txJoin.Start();

                            int total = joinBindings.Count;
                            for (int i = 0; i < total; i++)
                            {
                                if (isCancellationRequested?.Invoke() == true)
                                {
                                    txJoin.RollBack();
                                    txGroup.RollBack();
                                    result.WasCancelled = true;
                                    result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                                    return result;
                                }

                                reportProgress?.Invoke(
                                    75 + (int)(25.0 * (i + 1) / total),
                                    100,
                                    $"Соединение геометрии: {i + 1} из {total}...");

                                CreatedFoundationBinding b = joinBindings[i];
                                foreach (FoundationColumnInfo col in b.Columns)
                                {
                                    TryJoinColumnAndFoundation(doc, col, b.Foundation, result);
                                }
                            }

                            txJoin.Commit();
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

        #endregion

        #region Поиск колонн (OST_StructuralColumns, только хост, пропуск наклонных)

        private static List<FoundationColumnInfo> CollectHostStructuralColumns(
            Document doc,
            ICollection<ElementId> selectedIds,
            View? activeView,
            ColumnFoundationsSettings settings,
            List<Level> allLevels,
            ColumnFoundationsResult result)
        {
            List<FamilyInstance> candidates = [];
            HashSet<long> seenIds = [];

            // 1. Выделение имеет приоритет
            if (selectedIds != null && selectedIds.Count > 0)
            {
                foreach (ElementId id in selectedIds)
                {
                    if (doc.GetElement(id) is FamilyInstance fi &&
                        fi.Category != null &&
                        fi.Category.Id.Value == (long)BuiltInCategory.OST_StructuralColumns)
                    {
                        if (seenIds.Add(fi.Id.Value))
                            candidates.Add(fi);
                    }
                }

                if (candidates.Count > 0)
                {
                    result.UsedSelection = true;
                }
            }

            // 2. Иначе по активному виду или всей модели (связанные файлы всегда игнорируются!)
            if (!result.UsedSelection)
            {
                FilteredElementCollector collector =
                    (settings.SearchScope == ColumnSearchScope.ActiveView && activeView != null && !activeView.IsTemplate)
                        ? new FilteredElementCollector(doc, activeView.Id)
                        : new FilteredElementCollector(doc);

                foreach (FamilyInstance fi in collector
                    .OfCategory(BuiltInCategory.OST_StructuralColumns)
                    .OfClass(typeof(FamilyInstance))
                    .Cast<FamilyInstance>())
                {
                    if (seenIds.Add(fi.Id.Value))
                        candidates.Add(fi);
                }
            }

            Dictionary<ElementId, Level> levelById = allLevels.ToDictionary(l => l.Id);
            List<FoundationColumnInfo> allVertical = [];

            foreach (FamilyInstance fi in candidates)
            {
                result.ColumnsFoundTotal++;
                if (TryExtractColumnInfo(fi, levelById, out FoundationColumnInfo? info, out string? skipReason))
                {
                    if (info != null) allVertical.Add(info);
                }
                else if (!string.IsNullOrEmpty(skipReason))
                {
                    result.SlantedSkippedCount++;
                    AddIssue(
                        result,
                        "Наклонная / некорректная колонна",
                        [new FoundationColumnInfo { ColumnId = fi.Id, Element = fi }],
                        $"Колонна ID {fi.Id.Value}: {skipReason}");
                }
            }

            // Если включена фильтрация по вертикальным стекам (многоэтажные здания), берём самую нижнюю колонну в каждой (X,Y)!
            if (settings.LowestColumnPerStackOnly && allVertical.Count > 1)
            {
                double stackTolFt = MmToFeet(120.0);
                List<FoundationColumnInfo> lowest = [];
                foreach (FoundationColumnInfo col in allVertical.OrderBy(c => c.BaseElevationFt))
                {
                    bool alreadyHasLower = lowest.Any(l => Distance2D(l.Location, col.Location) <= stackTolFt);
                    if (alreadyHasLower)
                    {
                        result.StackedUpperColumnsSkipped++;
                    }
                    else
                    {
                        lowest.Add(col);
                    }
                }
                result.ColumnsProcessed = lowest.Count;
                return lowest;
            }

            result.ColumnsProcessed = allVertical.Count;
            return allVertical;
        }

        private static bool TryExtractColumnInfo(
            FamilyInstance fi,
            Dictionary<ElementId, Level> levelById,
            out FoundationColumnInfo? info,
            out string? skipReason)
        {
            info = null;
            skipReason = null;

            if (fi.Location is LocationCurve)
            {
                skipReason = "наклонная колонна (LocationCurve) — пропущена.";
                return false;
            }
            if (fi.Location is not LocationPoint locPt)
            {
                skipReason = "отсутствует LocationPoint — пропущена.";
                return false;
            }

            Parameter? slanted = fi.get_Parameter(BuiltInParameter.SLANTED_COLUMN_TYPE_PARAM);
            if (slanted != null && slanted.HasValue && slanted.AsInteger() != 0)
            {
                skipReason = "наклонная колонна (SlantedColumnType != Vertical) — пропущена.";
                return false;
            }

            Transform tr = fi.GetTransform();
            if (Math.Abs(tr.BasisZ.Normalize().Z) < Math.Cos(1.0 * Math.PI / 180.0))
            {
                skipReason = "ось колонны отклонена от вертикали > 1° — пропущена.";
                return false;
            }

            double rotRad = NormalizeAngleZeroToPi(Math.Atan2(tr.BasisX.Y, tr.BasisX.X));

            ElementId baseLvlId = ReadLevelId(fi, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, BuiltInParameter.SCHEDULE_BASE_LEVEL_PARAM);
            if (baseLvlId == ElementId.InvalidElementId) baseLvlId = fi.LevelId;
            double baseOff = fi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM)?.AsDouble() ?? 0.0;
            double baseElev = levelById.TryGetValue(baseLvlId, out Level? bl)
                ? bl.Elevation + baseOff
                : (fi.get_BoundingBox(null)?.Min.Z ?? locPt.Point.Z);

            (double secW, double secD) = ReadColumnSectionFt(fi);

            info = new FoundationColumnInfo
            {
                ColumnId = fi.Id,
                Element = fi,
                Location = new XYZ(locPt.Point.X, locPt.Point.Y, baseElev),
                RotationRad = rotRad,
                SectionWidthFt = secW,
                SectionDepthFt = secD,
                BaseLevelId = baseLvlId,
                BaseOffsetFt = baseOff,
                BaseElevationFt = baseElev
            };
            return true;
        }

        private static (double WidthFt, double DepthFt) ReadColumnSectionFt(FamilyInstance fi)
        {
            double? w = ReadFirstPositiveDouble(fi, fi.Symbol,
                [BuiltInParameter.STRUCTURAL_SECTION_COMMON_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.STRUCTURAL_SECTION_COMMON_DIAMETER],
                ["b", "width", "ширина", "adsk_размер_ширина", "ширина колонны", "диаметр", "diameter"]);

            double? d = ReadFirstPositiveDouble(fi, fi.Symbol,
                [BuiltInParameter.STRUCTURAL_SECTION_COMMON_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, BuiltInParameter.STRUCTURAL_SECTION_COMMON_DIAMETER],
                ["h", "d", "depth", "height", "глубина", "высота", "длина", "adsk_размер_высота", "adsk_размер_длина", "диаметр", "diameter"]);

            if (w.HasValue && d.HasValue) return (w.Value, d.Value);

            BoundingBoxXYZ? bb = fi.get_BoundingBox(null);
            if (bb != null)
            {
                double dx = Math.Abs(bb.Max.X - bb.Min.X);
                double dy = Math.Abs(bb.Max.Y - bb.Min.Y);
                if (dx > 1e-4 && dy > 1e-4)
                    return (w ?? dx, d ?? dy);
            }

            double fb = w ?? d ?? MmToFeet(400.0);
            return (fb, fb);
        }

        #endregion

        #region РЕЖИМ 1. СТОЛБЧАТЫЕ ФУНДАМЕНТЫ (ФМ-1, ФМ-2..., поворот, OBB-пересечения)

        private static List<IsolatedPlanItem> BuildIsolatedPlan(
            List<FoundationColumnInfo> columns,
            double marginMm,
            double roundModMm,
            double thicknessMm)
        {
            List<IsolatedPlanItem> items = [];
            foreach (FoundationColumnInfo col in columns)
            {
                double colWMm = FeetToMm(col.SectionWidthFt);
                double colDMm = FeetToMm(col.SectionDepthFt);

                double lenMm = RoundUpToModule(colWMm + (2.0 * marginMm), roundModMm);
                double widMm = RoundUpToModule(colDMm + (2.0 * marginMm), roundModMm);

                items.Add(new IsolatedPlanItem
                {
                    Col = col,
                    LengthMm = lenMm,
                    WidthMm = widMm,
                    ThicknessMm = thicknessMm
                });
            }
            return items;
        }

        private static double RoundUpToModule(double valueMm, double moduleMm)
        {
            if (moduleMm <= 0.1) return Math.Ceiling(valueMm);
            return Math.Ceiling((valueMm - 1e-6) / moduleMm) * moduleMm;
        }

        /// <summary>
        /// Точная проверка попарного пересечения ориентированных прямоугольников подошв (2D OBB SAT).
        /// </summary>
        private static List<IsolatedOverlapConflict> DetectIsolatedOverlaps(List<IsolatedPlanItem> items)
        {
            List<IsolatedOverlapConflict> conflicts = [];
            for (int i = 0; i < items.Count; i++)
            {
                for (int j = i + 1; j < items.Count; j++)
                {
                    IsolatedPlanItem a = items[i];
                    IsolatedPlanItem b = items[j];
                    if (CheckObbOverlapMm(a, b, out double depthMm))
                    {
                        double centerDistMm = FeetToMm(Distance2D(a.Col.Location, b.Col.Location));
                        conflicts.Add(new IsolatedOverlapConflict
                        {
                            ColA = a.Col,
                            ColB = b.Col,
                            CenterDistMm = centerDistMm,
                            OverlapDepthMm = depthMm
                        });
                    }
                }
            }
            return conflicts;
        }

        private static bool CheckObbOverlapMm(IsolatedPlanItem a, IsolatedPlanItem b, out double minOverlapMm)
        {
            minOverlapMm = 0.0;
            double ax = FeetToMm(a.Col.Location.X), ay = FeetToMm(a.Col.Location.Y);
            double bx = FeetToMm(b.Col.Location.X), by = FeetToMm(b.Col.Location.Y);
            double dx = bx - ax, dy = by - ay;

            double haL = a.LengthMm * 0.5, haW = a.WidthMm * 0.5;
            double hbL = b.LengthMm * 0.5, hbW = b.WidthMm * 0.5;

            // Быстрая окружностная отсечка
            double rSum = Math.Sqrt((haL * haL) + (haW * haW)) + Math.Sqrt((hbL * hbL) + (hbW * hbW));
            if ((dx * dx) + (dy * dy) >= (rSum * rSum)) return false;

            double ca = Math.Cos(a.Col.RotationRad), sa = Math.Sin(a.Col.RotationRad);
            double cb = Math.Cos(b.Col.RotationRad), sb = Math.Sin(b.Col.RotationRad);

            (double Ux, double Uy)[] axes =
            [
                (ca, sa), (-sa, ca),
                (cb, sb), (-sb, cb)
            ];

            double smallestPenetration = double.MaxValue;
            foreach (var (ux, uy) in axes)
            {
                double distProj = Math.Abs((dx * ux) + (dy * uy));
                double rA = haL * Math.Abs((ca * ux) + (sa * uy)) + haW * Math.Abs((-sa * ux) + (ca * uy));
                double rB = hbL * Math.Abs((cb * ux) + (sb * uy)) + hbW * Math.Abs((-sb * ux) + (cb * uy));
                double pen = (rA + rB) - distProj;
                if (pen <= 1.0) // зазор >= 1 мм — не пересекаются
                    return false;
                if (pen < smallestPenetration)
                    smallestPenetration = pen;
            }

            minOverlapMm = smallestPenetration;
            return true;
        }

        private static double ComputeNonOverlappingMarginMm(List<FoundationColumnInfo> columns, double initialMarginMm)
        {
            double bestMargin = initialMarginMm;
            for (int i = 0; i < columns.Count; i++)
            {
                for (int j = i + 1; j < columns.Count; j++)
                {
                    double distMm = FeetToMm(Distance2D(columns[i].Location, columns[j].Location));
                    double halfA = FeetToMm(Math.Max(columns[i].SectionWidthFt, columns[i].SectionDepthFt)) * 0.5;
                    double halfB = FeetToMm(Math.Max(columns[j].SectionWidthFt, columns[j].SectionDepthFt)) * 0.5;
                    double clearHalf = (distMm - halfA - halfB - 20.0) * 0.5;
                    if (clearHalf < bestMargin) bestMargin = clearHalf;
                }
            }
            return Math.Max(50.0, Math.Floor(bestMargin / 10.0) * 10.0);
        }

        private static void ExecuteIsolatedMode(
            Document doc,
            List<FoundationColumnInfo> columns,
            Level refLevel,
            double targetTopZFt,
            FamilySymbol baseSymbol,
            double marginMm,
            ColumnFoundationsSettings settings,
            FloorType? leanFloorType,
            List<CreatedFoundationBinding> joinBindings,
            ColumnFoundationsResult result,
            Action<int, int, string>? reportProgress,
            Func<bool>? isCancellationRequested)
        {
            List<IsolatedPlanItem> plan = BuildIsolatedPlan(columns, marginMm, settings.IsolatedRoundingModuleMm, settings.IsolatedThicknessMm);

            // Группируем уникальные размеры подошв и создаём типы ФМ-1, ФМ-2... по убыванию площади
            var sizeGroups = plan
                .GroupBy(p => p.SizeKey)
                .OrderByDescending(g => g.First().LengthMm * g.First().WidthMm)
                .ThenBy(g => g.Key)
                .ToList();

            Dictionary<string, FamilySymbol> symbolBySizeKey = [];
            int fmIdx = 1;
            foreach (var grp in sizeGroups)
            {
                IsolatedPlanItem sample = grp.First();
                string fmName = $"ФМ-{fmIdx++} ({Math.Round(sample.LengthMm):0}x{Math.Round(sample.WidthMm):0}x{Math.Round(sample.ThicknessMm):0})";
                FamilySymbol fmSym = GetOrCreateIsolatedType(
                    doc, baseSymbol, fmName,
                    MmToFeet(sample.LengthMm), MmToFeet(sample.WidthMm), MmToFeet(sample.ThicknessMm),
                    settings);

                if (!fmSym.IsActive) fmSym.Activate();
                symbolBySizeKey[grp.Key] = fmSym;
            }
            doc.Regenerate();

            List<Element> existingFoundations = CollectExistingFoundations(doc);
            double thicknessFt = MmToFeet(settings.IsolatedThicknessMm);
            double leanExtraFt = MmToFeet(settings.LeanConcreteExtraMarginMm);

            int total = plan.Count;
            for (int i = 0; i < total; i++)
            {
                if (isCancellationRequested?.Invoke() == true) return;

                IsolatedPlanItem item = plan[i];
                reportProgress?.Invoke(
                    15 + (int)(55.0 * (i + 1) / total),
                    100,
                    $"Создание столбчатых фундаментов: {i + 1} из {total}...");

                try
                {
                    // Проверка дубликатов под колонной (по 3D BoundingBox в зоне фундамента)
                    List<Element> overlapping = FindExistingFoundationsUnderPoint(
                        existingFoundations, item.Col.Location,
                        MmToFeet(item.LengthMm) * 0.45, MmToFeet(item.WidthMm) * 0.45,
                        targetTopZFt - thicknessFt - MmToFeet(200.0), targetTopZFt + MmToFeet(200.0));

                    if (overlapping.Count > 0)
                    {
                        if (!settings.ReplaceExisting)
                        {
                            result.DuplicatesSkippedCount++;
                            continue;
                        }
                        foreach (Element oldF in overlapping)
                        {
                            try
                            {
                                doc.Delete(oldF.Id);
                                existingFoundations.Remove(oldF);
                                result.ReplacedExistingCount++;
                            }
                            catch { }
                        }
                    }

                    FamilySymbol sym = symbolBySizeKey[item.SizeKey];
                    XYZ placePt = new XYZ(item.Col.Location.X, item.Col.Location.Y, refLevel.Elevation);
                    FamilyInstance inst = doc.Create.NewFamilyInstance(placePt, sym, refLevel, StructuralType.Footing);

                    // Выставляем отметку верха фундамента относительно опорного уровня
                    double levelOffFt = targetTopZFt - refLevel.Elevation;
                    SetFoundationVerticalOffset(inst, levelOffFt);

                    // Повторяем поворот колонны
                    if (Math.Abs(item.Col.RotationRad) > 1e-4)
                    {
                        try
                        {
                            Transform instTr = inst.GetTransform();
                            double curRot = NormalizeAngleZeroToPi(Math.Atan2(instTr.BasisX.Y, instTr.BasisX.X));
                            double deltaAng = item.Col.RotationRad - curRot;
                            if (Math.Abs(deltaAng) > 1e-4)
                            {
                                Line rotAxis = Line.CreateBound(placePt, placePt + XYZ.BasisZ);
                                ElementTransformUtils.RotateElement(doc, inst.Id, rotAxis, deltaAng);
                            }
                        }
                        catch { }
                    }

                    // Проверяем реальную отметку верха (если семейство имеет точку вставки внизу, а не сверху — дотягиваем!)
                    AdjustInstanceTopElevationIfNeeded(doc, inst, targetTopZFt);

                    result.FoundationsCreatedCount++;
                    result.CreatedFoundationIds.Add(inst.Id);
                    IncrementTypeCounter(result, sym.Name);
                    existingFoundations.Add(inst);

                    joinBindings.Add(new CreatedFoundationBinding
                    {
                        Foundation = inst,
                        Columns = [item.Col]
                    });

                    // Бетонная подготовка под столбчатым фундаментом
                    if (leanFloorType != null)
                    {
                        double leanL = MmToFeet(item.LengthMm) + (2.0 * leanExtraFt);
                        double leanW = MmToFeet(item.WidthMm) + (2.0 * leanExtraFt);
                        double leanTopZ = targetTopZFt - thicknessFt;
                        CurveLoop rectLoop = CreateOrientedRectLoop(item.Col.Location, item.Col.RotationRad, leanL, leanW, leanTopZ);
                        if (TryCreateLeanConcreteFloor(doc, rectLoop, leanFloorType, refLevel, leanTopZ))
                        {
                            result.LeanConcreteCreatedCount++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    result.CreationErrorsCount++;
                    AddIssue(result, "Ошибка создания столбчатого фундамента", [item.Col],
                        $"Колонна ID {item.Col.ColumnId.Value}: {ex.Message}");
                }
            }
        }

        private static FamilySymbol GetOrCreateIsolatedType(
            Document doc,
            FamilySymbol baseSymbol,
            string targetName,
            double lengthFt,
            double widthFt,
            double thicknessFt,
            ColumnFoundationsSettings settings)
        {
            // Ищем уже существующий тип в том же семействе с тем же именем
            FamilySymbol? existing = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFoundation)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .FirstOrDefault(s => s.Family.Id == baseSymbol.Family.Id &&
                                     s.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase));

            FamilySymbol sym = existing ?? (baseSymbol.Duplicate(targetName) as FamilySymbol ?? baseSymbol);

            // Задаём размеры с учётом пользовательского маппинга имён параметров + автофоллбэка
            SetDimensionParameter(sym, settings.ParamLengthName, lengthFt,
                [BuiltInParameter.STRUCTURAL_FOUNDATION_LENGTH, BuiltInParameter.FAMILY_HEIGHT_PARAM],
                ["Длина", "Length", "длина фундамента", "adsk_размер_длина", "l", "a", "h"]);

            SetDimensionParameter(sym, settings.ParamWidthName, widthFt,
                [BuiltInParameter.STRUCTURAL_FOUNDATION_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM],
                ["Ширина", "Width", "ширина фундамента", "adsk_размер_ширина", "b"]);

            SetDimensionParameter(sym, settings.ParamThicknessName, thicknessFt,
                [BuiltInParameter.STRUCTURAL_FOUNDATION_THICKNESS],
                ["Толщина фундамента", "Толщина", "Foundation Thickness", "Thickness", "Высота", "adsk_размер_высота", "t"]);

            return sym;
        }

        #endregion

        #region РЕЖИМ 2. ЛЕНТОЧНЫЕ ФУНДАМЕНТЫ (ортогональные пары соседей)

        private static void ExecuteStripMode(
            Document doc,
            List<FoundationColumnInfo> columns,
            Level refLevel,
            double targetTopZFt,
            ElementId? stripWallTypeId,
            ElementId? stripFamilySymbolId,
            ColumnFoundationsSettings settings,
            FloorType? leanFloorType,
            List<CreatedFoundationBinding> joinBindings,
            ColumnFoundationsResult result,
            Action<int, int, string>? reportProgress,
            Func<bool>? isCancellationRequested)
        {
            if (columns.Count < 2)
            {
                result.Notes.Add("Для ленточного фундамента требуется минимум 2 колонны.");
                return;
            }

            double alignTolFt = MmToFeet(settings.StripAlignmentToleranceMm);
            double minSpanFt = MmToFeet(MinSpanMm);
            double maxSpanFt = MmToFeet(settings.StripMaxSpanMm);
            double stripWidthFt = MmToFeet(settings.StripWidthMm);
            double stripHeightFt = MmToFeet(settings.StripHeightMm);

            // Ищем ортогональные пары ближайших соседей (аналогично «Ригелям по колоннам»!)
            List<double> gridAngles = CollectProjectGridAngles(doc);
            List<(FoundationColumnInfo A, FoundationColumnInfo B)> pairs =
                FindOrthogonalColumnPairs(columns, settings.StripDirectionMode, gridAngles, alignTolFt, minSpanFt, maxSpanFt);

            if (pairs.Count == 0)
            {
                result.Notes.Add("Не найдено ортогональных пар колонн в пределах заданного допуска и максимального шага.");
                return;
            }

            bool useWall = settings.StripKind == StripElementKind.StructuralWall;
            WallType? wallType = null;
            FamilySymbol? stripSym = null;

            if (useWall)
            {
                WallType? baseWt = (stripWallTypeId != null ? doc.GetElement(stripWallTypeId) as WallType : null)
                                   ?? new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                                       .FirstOrDefault(w => w.Kind == WallKind.Basic);
                if (baseWt == null)
                {
                    throw new InvalidOperationException("В проекте не найден базовый тип стены (WallType) для построения ленточного фундамента.");
                }
                wallType = GetOrCreateStripWallType(doc, baseWt, stripWidthFt, settings.StripWidthMm);
            }
            else
            {
                stripSym = stripFamilySymbolId != null ? doc.GetElement(stripFamilySymbolId) as FamilySymbol : null;
                if (stripSym == null)
                {
                    throw new InvalidOperationException("Не выбрано линейное семейство OST_StructuralFoundation для ленточного фундамента.");
                }
                if (!stripSym.IsActive) { stripSym.Activate(); doc.Regenerate(); }
            }

            // Кэшируем существующие ленты (структурные стены в зоне фундамента + линейные OST_StructuralFoundation)
            List<(Element Elem, XYZ P0, XYZ P1, double MinZ, double MaxZ)> existingStrips = CollectExistingStripElements(doc);
            double leanExtraFt = MmToFeet(settings.LeanConcreteExtraMarginMm);

            int total = pairs.Count;
            for (int i = 0; i < total; i++)
            {
                if (isCancellationRequested?.Invoke() == true) return;

                (FoundationColumnInfo colA, FoundationColumnInfo colB) = pairs[i];
                reportProgress?.Invoke(
                    15 + (int)(55.0 * (i + 1) / total),
                    100,
                    $"Создание ленточных фундаментов: {i + 1} из {total}...");

                try
                {
                    List<Element> dups = FindDuplicateStripsOnAxis(
                        existingStrips, colA.Location, colB.Location,
                        targetTopZFt - stripHeightFt, targetTopZFt, Math.Max(alignTolFt, stripWidthFt * 0.6));

                    if (dups.Count > 0)
                    {
                        if (!settings.ReplaceExisting)
                        {
                            result.DuplicatesSkippedCount++;
                            continue;
                        }
                        foreach (Element oldEl in dups)
                        {
                            try
                            {
                                doc.Delete(oldEl.Id);
                                existingStrips.RemoveAll(x => x.Elem.Id == oldEl.Id);
                                result.ReplacedExistingCount++;
                            }
                            catch { }
                        }
                    }

                    double baseZFt = targetTopZFt - stripHeightFt;
                    XYZ pA = new XYZ(colA.Location.X, colA.Location.Y, baseZFt);
                    XYZ pB = new XYZ(colB.Location.X, colB.Location.Y, baseZFt);
                    Line axisLine = Line.CreateBound(pA, pB);

                    Element? created = null;
                    string typeLabel;

                    if (useWall && wallType != null)
                    {
                        double baseOffset = baseZFt - refLevel.Elevation;
                        Wall w = Wall.Create(doc, axisLine, wallType.Id, refLevel.Id, stripHeightFt, baseOffset, flip: false, structural: true);
                        try { w.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_USAGE_PARAM)?.Set(1); } catch { } // Bearing
                        created = w;
                        typeLabel = wallType.Name;
                    }
                    else if (stripSym != null)
                    {
                        Line levelLine = Line.CreateBound(
                            new XYZ(colA.Location.X, colA.Location.Y, refLevel.Elevation),
                            new XYZ(colB.Location.X, colB.Location.Y, refLevel.Elevation));
                        FamilyInstance fi = doc.Create.NewFamilyInstance(levelLine, stripSym, refLevel, StructuralType.Footing);
                        SetFoundationVerticalOffset(fi, targetTopZFt - refLevel.Elevation);
                        AdjustInstanceTopElevationIfNeeded(doc, fi, targetTopZFt);
                        created = fi;
                        typeLabel = stripSym.Name;
                    }
                    else
                    {
                        continue;
                    }

                    result.FoundationsCreatedCount++;
                    result.CreatedFoundationIds.Add(created.Id);
                    IncrementTypeCounter(result, typeLabel);
                    existingStrips.Add((created, pA, pB, baseZFt, targetTopZFt));

                    joinBindings.Add(new CreatedFoundationBinding
                    {
                        Foundation = created,
                        Columns = [colA, colB]
                    });

                    if (leanFloorType != null)
                    {
                        double len = axisLine.Length + (2.0 * leanExtraFt);
                        double wid = stripWidthFt + (2.0 * leanExtraFt);
                        XYZ mid = (pA + pB) * 0.5;
                        double ang = Math.Atan2(pB.Y - pA.Y, pB.X - pA.X);
                        CurveLoop loop = CreateOrientedRectLoop(mid, ang, len, wid, baseZFt);
                        if (TryCreateLeanConcreteFloor(doc, loop, leanFloorType, refLevel, baseZFt))
                        {
                            result.LeanConcreteCreatedCount++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    result.CreationErrorsCount++;
                    AddIssue(result, "Ошибка создания ленточного фундамента", [colA, colB],
                        $"Колонны [{colA.ColumnId.Value} — {colB.ColumnId.Value}]: {ex.Message}");
                }
            }
        }

        private static WallType GetOrCreateStripWallType(Document doc, WallType baseWt, double targetWidthFt, double targetWidthMm)
        {
            if (Math.Abs(baseWt.Width - targetWidthFt) < MmToFeet(5.0))
            {
                return baseWt;
            }

            string targetName = $"ФЛ_{Math.Round(targetWidthMm):0}мм";
            WallType? existing = new FilteredElementCollector(doc)
                .OfClass(typeof(WallType))
                .Cast<WallType>()
                .FirstOrDefault(w => w.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase));

            if (existing != null) return existing;

            try
            {
                if (baseWt.Duplicate(targetName) is WallType dup)
                {
                    CompoundStructure? cs = dup.GetCompoundStructure();
                    if (cs != null && cs.LayerCount > 0)
                    {
                        double curW = cs.GetWidth();
                        if (curW > 1e-4)
                        {
                            double ratio = targetWidthFt / curW;
                            IList<CompoundStructureLayer> layers = cs.GetLayers();
                            for (int i = 0; i < layers.Count; i++)
                            {
                                if (layers[i].Width > 1e-5)
                                {
                                    cs.SetLayerWidth(i, layers[i].Width * ratio);
                                }
                            }
                            dup.SetCompoundStructure(cs);
                        }
                    }
                    return dup;
                }
            }
            catch { }

            return baseWt;
        }

        #endregion

        #region РЕЖИМ 3. ФУНДАМЕНТНАЯ ПЛИТА (Convex Hull + точный оффсет + Floor.Create)

        private static void ExecuteSlabMode(
            Document doc,
            List<FoundationColumnInfo> columns,
            Level refLevel,
            double targetTopZFt,
            FloorType slabType,
            ColumnFoundationsSettings settings,
            FloorType? leanFloorType,
            List<CreatedFoundationBinding> joinBindings,
            ColumnFoundationsResult result,
            Action<int, int, string>? reportProgress,
            Func<bool>? isCancellationRequested)
        {
            reportProgress?.Invoke(25, 100, "Построение контура фундаментной плиты (выпуклая оболочка)...");

            if (!TryBuildSlabContour(columns, MmToFeet(settings.SlabMarginMm), targetTopZFt, out CurveLoop? slabLoop, out string? err) || slabLoop == null)
            {
                throw new InvalidOperationException(err ?? "Не удалось построить замкнутый контур плиты.");
            }

            double slabThicknessFt = MmToFeet(400.0);
            try
            {
                CompoundStructure? cs = slabType.GetCompoundStructure();
                if (cs != null && cs.GetWidth() > 1e-4) slabThicknessFt = cs.GetWidth();
            }
            catch { }

            // Проверка дубликатов существующих фундаментных плит в зоне контура
            List<Floor> existingSlabs = new FilteredElementCollector(doc)
                .OfClass(typeof(Floor))
                .Cast<Floor>()
                .Where(f => f.GetTypeId() == slabType.Id ||
                            (doc.GetElement(f.GetTypeId()) is FloorType exFt && IsFoundationLikeFloorType(exFt)))
                .ToList();

            List<Floor> overlappingSlabs = [];
            double minX = columns.Min(c => c.Location.X);
            double maxX = columns.Max(c => c.Location.X);
            double minY = columns.Min(c => c.Location.Y);
            double maxY = columns.Max(c => c.Location.Y);

            foreach (Floor ex in existingSlabs)
            {
                BoundingBoxXYZ? bb = ex.get_BoundingBox(null);
                if (bb == null) continue;
                bool zHit = bb.Max.Z >= targetTopZFt - slabThicknessFt - MmToFeet(200.0) &&
                            bb.Min.Z <= targetTopZFt + MmToFeet(200.0);
                bool xyHit = bb.Max.X >= minX && bb.Min.X <= maxX && bb.Max.Y >= minY && bb.Min.Y <= maxY;
                if (zHit && xyHit) overlappingSlabs.Add(ex);
            }

            if (overlappingSlabs.Count > 0)
            {
                if (!settings.ReplaceExisting)
                {
                    result.DuplicatesSkippedCount += overlappingSlabs.Count;
                    result.Notes.Add("Фундаментная плита на данной отметке уже существует (пропущено; включите «Заменить существующие» для обновления).");
                    return;
                }
                foreach (Floor oldSlab in overlappingSlabs)
                {
                    try
                    {
                        doc.Delete(oldSlab.Id);
                        result.ReplacedExistingCount++;
                    }
                    catch { }
                }
            }

            if (isCancellationRequested?.Invoke() == true) return;
            reportProgress?.Invoke(50, 100, "Создание фундаментной плиты...");

            Floor slab = Floor.Create(doc, new List<CurveLoop> { slabLoop }, slabType.Id, refLevel.Id);

            // Если выбран системный тип перекрытия (напр. ТН-ФУНДАМЕНТ с IsFoundationSlab = false), включаем флаг «Несущая конструкция»
            if (!slabType.IsFoundationSlab)
            {
                Parameter? structParam = slab.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL);
                if (structParam is { IsReadOnly: false })
                {
                    structParam.Set(1);
                }
            }

            // Устанавливаем отметку верха плиты строго на targetTopZFt
            Parameter? hParam = slab.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
            if (hParam is { IsReadOnly: false })
            {
                hParam.Set(targetTopZFt - refLevel.Elevation);
            }

            result.FoundationsCreatedCount++;
            result.CreatedFoundationIds.Add(slab.Id);
            IncrementTypeCounter(result, slabType.Name);

            joinBindings.Add(new CreatedFoundationBinding
            {
                Foundation = slab,
                Columns = [.. columns]
            });

            // Бетонная подготовка под всей плитой (отступ +100 мм от края плиты)
            if (leanFloorType != null)
            {
                double totalLeanMarginFt = MmToFeet(settings.SlabMarginMm + settings.LeanConcreteExtraMarginMm);
                double leanTopZ = targetTopZFt - slabThicknessFt;
                if (TryBuildSlabContour(columns, totalLeanMarginFt, leanTopZ, out CurveLoop? leanLoop, out _) && leanLoop != null)
                {
                    if (TryCreateLeanConcreteFloor(doc, leanLoop, leanFloorType, refLevel, leanTopZ))
                    {
                        result.LeanConcreteCreatedCount++;
                    }
                }
            }
        }

        /// <summary>
        /// Вычисляет выпуклую оболочку (алгоритм Monotone Chain) центров колонн и строит
        /// замкнутый несамопересекающийся CurveLoop со смещением наружу на marginFt.
        /// </summary>
        private static bool TryBuildSlabContour(
            List<FoundationColumnInfo> columns,
            double marginFt,
            double elevationZFt,
            out CurveLoop? loop,
            out string? error)
        {
            loop = null;
            error = null;

            // Уникальные 2D-точки колонн
            List<XYZ> pts = [];
            double dupTol = MmToFeet(10.0);
            foreach (FoundationColumnInfo c in columns)
            {
                XYZ p = new XYZ(c.Location.X, c.Location.Y, 0.0);
                if (!pts.Any(e => e.DistanceTo(p) < dupTol)) pts.Add(p);
            }

            if (pts.Count < 3)
            {
                error = $"Для построения фундаментной плиты по выпуклой оболочке требуется минимум 3 неколлинеарные колонны (найдено: {pts.Count}).";
                return false;
            }

            List<XYZ> hull = ComputeConvexHullCCW(pts);
            if (hull.Count < 3)
            {
                error = "Все выбранные колонны лежат на одной прямой (контур вырожден) — невозможно построить фундаментную плиту.";
                return false;
            }

            double areaSqFt = ComputePolygonArea2D(hull);
            if (areaSqFt < 1.0) // < ~0.09 м²
            {
                error = "Площадь выпуклой оболочки колонн слишком мала (контур вырожден) — невозможно построить фундаментную плиту.";
                return false;
            }

            List<XYZ> finalPoly = marginFt > MmToFeet(1.0)
                ? OffsetConvexPolygonOutward(hull, marginFt)
                : hull;

            if (finalPoly.Count < 3)
            {
                error = "Не удалось построить смещённый контур плиты.";
                return false;
            }

            CurveLoop cl = new CurveLoop();
            double minEdge = MmToFeet(5.0);
            List<XYZ> cleanVerts = [];
            for (int i = 0; i < finalPoly.Count; i++)
            {
                XYZ v = new XYZ(finalPoly[i].X, finalPoly[i].Y, elevationZFt);
                if (cleanVerts.Count == 0 || cleanVerts[^1].DistanceTo(v) >= minEdge)
                {
                    cleanVerts.Add(v);
                }
            }
            if (cleanVerts.Count >= 2 && cleanVerts[0].DistanceTo(cleanVerts[^1]) < minEdge)
            {
                cleanVerts.RemoveAt(cleanVerts.Count - 1);
            }
            if (cleanVerts.Count < 3)
            {
                error = "После очистки контур плиты вырожден.";
                return false;
            }

            for (int i = 0; i < cleanVerts.Count; i++)
            {
                XYZ p0 = cleanVerts[i];
                XYZ p1 = cleanVerts[(i + 1) % cleanVerts.Count];
                cl.Append(Line.CreateBound(p0, p1));
            }

            loop = cl;
            return true;
        }

        private static List<XYZ> ComputeConvexHullCCW(List<XYZ> points)
        {
            List<XYZ> sorted = points
                .OrderBy(p => p.X)
                .ThenBy(p => p.Y)
                .ToList();

            static double Cross(XYZ o, XYZ a, XYZ b) =>
                ((a.X - o.X) * (b.Y - o.Y)) - ((a.Y - o.Y) * (b.X - o.X));

            List<XYZ> lower = [];
            foreach (XYZ p in sorted)
            {
                while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 1e-7)
                    lower.RemoveAt(lower.Count - 1);
                lower.Add(p);
            }

            List<XYZ> upper = [];
            for (int i = sorted.Count - 1; i >= 0; i--)
            {
                XYZ p = sorted[i];
                while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 1e-7)
                    upper.RemoveAt(upper.Count - 1);
                upper.Add(p);
            }

            lower.RemoveAt(lower.Count - 1);
            upper.RemoveAt(upper.Count - 1);
            lower.AddRange(upper);
            return lower;
        }

        private static List<XYZ> OffsetConvexPolygonOutward(List<XYZ> ccwHull, double offset)
        {
            int n = ccwHull.Count;
            var edges = new (XYZ P0, XYZ Dir, XYZ OutNormal)[n];

            for (int i = 0; i < n; i++)
            {
                XYZ a = ccwHull[i];
                XYZ b = ccwHull[(i + 1) % n];
                XYZ dir = (b - a).Normalize();
                // Для CCW-обхода внешняя нормаль направлена вправо от направления ребра: (dir.Y, -dir.X)
                XYZ outN = new XYZ(dir.Y, -dir.X, 0.0);
                edges[i] = (a + (outN * offset), dir, outN);
            }

            List<XYZ> result = [];
            for (int i = 0; i < n; i++)
            {
                var prev = edges[(i - 1 + n) % n];
                var curr = edges[i];

                double cross = (prev.Dir.X * curr.Dir.Y) - (prev.Dir.Y * curr.Dir.X);
                if (Math.Abs(cross) < 0.15)
                {
                    // Почти коллинеарные или слишком острые ребра — аккуратная фаска без «иголки»
                    XYZ vOrig = ccwHull[i];
                    result.Add(vOrig + (prev.OutNormal * offset));
                    result.Add(vOrig + (curr.OutNormal * offset));
                }
                else
                {
                    XYZ dp = curr.P0 - prev.P0;
                    double t = ((dp.X * curr.Dir.Y) - (dp.Y * curr.Dir.X)) / cross;
                    XYZ inter = prev.P0 + (prev.Dir * t);

                    // Защита от слишком длинного острого угла (> 3 * offset) — делаем срезку (bevel)
                    if (inter.DistanceTo(ccwHull[i]) > offset * 3.0)
                    {
                        XYZ vOrig = ccwHull[i];
                        result.Add(vOrig + (prev.OutNormal * offset));
                        result.Add(vOrig + (curr.OutNormal * offset));
                    }
                    else
                    {
                        result.Add(inter);
                    }
                }
            }

            return result;
        }

        private static double ComputePolygonArea2D(List<XYZ> poly)
        {
            double sum = 0.0;
            for (int i = 0; i < poly.Count; i++)
            {
                XYZ a = poly[i];
                XYZ b = poly[(i + 1) % poly.Count];
                sum += (a.X * b.Y) - (b.X * a.Y);
            }
            return Math.Abs(sum) * 0.5;
        }

        #endregion

        #region Отметки, удлинение колонн, бетонная подготовка и JoinGeometry

        private static void SetFoundationVerticalOffset(FamilyInstance inst, double offsetFromRefLevelFt)
        {
            BuiltInParameter[] offsetParams =
            [
                BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM,
                BuiltInParameter.INSTANCE_ELEVATION_PARAM,
                BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM
            ];

            foreach (BuiltInParameter bip in offsetParams)
            {
                Parameter? p = inst.get_Parameter(bip);
                if (p is { IsReadOnly: false, StorageType: StorageType.Double })
                {
                    try
                    {
                        p.Set(offsetFromRefLevelFt);
                        return;
                    }
                    catch { }
                }
            }
        }

        private static void AdjustInstanceTopElevationIfNeeded(Document doc, FamilyInstance inst, double targetTopZFt)
        {
            try
            {
                doc.Regenerate();
                BoundingBoxXYZ? bb = inst.get_BoundingBox(null);
                if (bb == null) return;

                double dz = targetTopZFt - bb.Max.Z;
                if (Math.Abs(dz) > MmToFeet(2.0) && Math.Abs(dz) < MmToFeet(5000.0))
                {
                    Parameter? elevP = inst.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)
                                       ?? inst.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                                       ?? inst.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM);
                    if (elevP is { IsReadOnly: false, StorageType: StorageType.Double })
                    {
                        elevP.Set(elevP.AsDouble() + dz);
                    }
                    else
                    {
                        ElementTransformUtils.MoveElement(doc, inst.Id, new XYZ(0, 0, dz));
                    }
                }
            }
            catch { }
        }

        private static void TryExtendColumnBaseToElevation(
            Document doc,
            FoundationColumnInfo col,
            double targetBaseZFt,
            Level fallbackBaseLevel,
            ColumnFoundationsResult result)
        {
            try
            {
                FamilyInstance fi = col.Element;
                Level? baseLvl = col.BaseLevelId != ElementId.InvalidElementId
                    ? doc.GetElement(col.BaseLevelId) as Level
                    : null;

                if (baseLvl == null)
                {
                    Parameter? baseLvlParam = fi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM);
                    if (baseLvlParam is { IsReadOnly: false })
                    {
                        baseLvlParam.Set(fallbackBaseLevel.Id);
                        baseLvl = fallbackBaseLevel;
                    }
                }

                if (baseLvl != null)
                {
                    Parameter? baseOffParam = fi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM);
                    if (baseOffParam is { IsReadOnly: false })
                    {
                        double newOffset = targetBaseZFt - baseLvl.Elevation;
                        if (Math.Abs(baseOffParam.AsDouble() - newOffset) > MmToFeet(1.0))
                        {
                            baseOffParam.Set(newOffset);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AddIssue(result, "Не удалось удлинить колонну до фундамента", [col],
                    $"Колонна ID {col.ColumnId.Value}: {ex.Message}");
            }
        }

        private static bool TryCreateLeanConcreteFloor(
            Document doc,
            CurveLoop loop,
            FloorType leanType,
            Level refLevel,
            double topZFt)
        {
            try
            {
                Floor lean = Floor.Create(doc, new List<CurveLoop> { loop }, leanType.Id, refLevel.Id);
                Parameter? hParam = lean.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                if (hParam is { IsReadOnly: false })
                {
                    hParam.Set(topZFt - refLevel.Elevation);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TryJoinColumnAndFoundation(
            Document doc,
            FoundationColumnInfo col,
            Element foundation,
            ColumnFoundationsResult result)
        {
            try
            {
                if (!JoinGeometryUtils.AreElementsJoined(doc, col.Element, foundation))
                {
                    JoinGeometryUtils.JoinGeometry(doc, col.Element, foundation);
                }

                if (JoinGeometryUtils.AreElementsJoined(doc, col.Element, foundation))
                {
                    // Приоритет у колонны (колонна вырезает фундамент!)
                    if (!JoinGeometryUtils.IsCuttingElementInJoin(doc, col.Element, foundation))
                    {
                        JoinGeometryUtils.SwitchJoinOrder(doc, col.Element, foundation);
                    }
                }
            }
            catch (Exception ex)
            {
                result.JoinErrorsCount++;
                AddIssue(result, "Ошибка соединения геометрии", [col],
                    $"Колонна ID {col.ColumnId.Value} и фундамент ID {foundation.Id.Value}: {ex.Message}");
            }
        }

        #endregion

        #region Поиск ортогональных пар для лент, проверка дублей и вспомогательные функции

        private static List<(FoundationColumnInfo A, FoundationColumnInfo B)> FindOrthogonalColumnPairs(
            List<FoundationColumnInfo> cols,
            GridDirectionMode mode,
            List<double> projectGridAngles,
            double alignTolFt,
            double minSpanFt,
            double maxSpanFt)
        {
            List<(FoundationColumnInfo A, FoundationColumnInfo B)> raw;
            if (mode == GridDirectionMode.ProjectAxesXY)
            {
                raw = FindNeighborPairsInBasis(cols, 0.0, alignTolFt, minSpanFt, maxSpanFt);
            }
            else if (mode == GridDirectionMode.ColumnRotation)
            {
                raw = FindNeighborPairsPerColumnRotation(cols, alignTolFt, minSpanFt, maxSpanFt);
            }
            else
            {
                List<double> angles = [0.0];
                double? domCol = FindDominantAngleModHalfPi(cols.Select(c => NormalizeAngleModHalfPi(c.RotationRad)));
                if (domCol.HasValue && Math.Abs(domCol.Value) > (1.0 * Math.PI / 180.0)) angles.Add(domCol.Value);
                double? domGrid = FindDominantAngleModHalfPi(projectGridAngles);
                if (domGrid.HasValue && Math.Abs(domGrid.Value) > (1.0 * Math.PI / 180.0)) angles.Add(domGrid.Value);

                List<(FoundationColumnInfo A, FoundationColumnInfo B)> best = [];
                foreach (double ang in angles)
                {
                    var test = FindNeighborPairsInBasis(cols, ang, alignTolFt, minSpanFt, maxSpanFt);
                    if (test.Count > best.Count) best = test;
                }
                raw = best;
            }

            // Дедупликация и защита от промежуточных колонн
            HashSet<(long, long)> seen = [];
            List<(FoundationColumnInfo A, FoundationColumnInfo B)> clean = [];
            foreach (var (a, b) in raw)
            {
                long id1 = Math.Min(a.ColumnId.Value, b.ColumnId.Value);
                long id2 = Math.Max(a.ColumnId.Value, b.ColumnId.Value);
                if (!seen.Add((id1, id2))) continue;
                if (HasIntermediateColumn(a, b, cols, alignTolFt)) continue;
                clean.Add((a, b));
            }
            return clean;
        }

        private static List<(FoundationColumnInfo A, FoundationColumnInfo B)> FindNeighborPairsInBasis(
            List<FoundationColumnInfo> cols,
            double basisAng,
            double alignTolFt,
            double minSpanFt,
            double maxSpanFt)
        {
            double c = Math.Cos(basisAng), s = Math.Sin(basisAng);
            int n = cols.Count;
            var proj = new (FoundationColumnInfo Col, double U, double V)[n];
            for (int i = 0; i < n; i++)
            {
                XYZ p = cols[i].Location;
                proj[i] = (cols[i], (p.X * c) + (p.Y * s), (-p.X * s) + (p.Y * c));
            }

            List<(FoundationColumnInfo A, FoundationColumnInfo B)> pairs = [];

            var byU = proj.OrderBy(x => x.U).ThenBy(x => x.V).ToArray();
            for (int i = 0; i < n; i++)
            {
                FoundationColumnInfo? best = null;
                double bestD = double.MaxValue;
                for (int j = i + 1; j < n; j++)
                {
                    double du = byU[j].U - byU[i].U;
                    if (du < minSpanFt) continue;
                    if (best != null && du > bestD + alignTolFt) break;
                    if (Math.Abs(byU[j].V - byU[i].V) <= alignTolFt)
                    {
                        double d = Distance2D(byU[i].Col.Location, byU[j].Col.Location);
                        if (d < bestD) { bestD = d; best = byU[j].Col; }
                    }
                }
                if (best != null && bestD <= maxSpanFt) pairs.Add((byU[i].Col, best));
            }

            var byV = proj.OrderBy(x => x.V).ThenBy(x => x.U).ToArray();
            for (int i = 0; i < n; i++)
            {
                FoundationColumnInfo? best = null;
                double bestD = double.MaxValue;
                for (int j = i + 1; j < n; j++)
                {
                    double dv = byV[j].V - byV[i].V;
                    if (dv < minSpanFt) continue;
                    if (best != null && dv > bestD + alignTolFt) break;
                    if (Math.Abs(byV[j].U - byV[i].U) <= alignTolFt)
                    {
                        double d = Distance2D(byV[i].Col.Location, byV[j].Col.Location);
                        if (d < bestD) { bestD = d; best = byV[j].Col; }
                    }
                }
                if (best != null && bestD <= maxSpanFt) pairs.Add((byV[i].Col, best));
            }

            return pairs;
        }

        private static List<(FoundationColumnInfo A, FoundationColumnInfo B)> FindNeighborPairsPerColumnRotation(
            List<FoundationColumnInfo> cols,
            double alignTolFt,
            double minSpanFt,
            double maxSpanFt)
        {
            List<(FoundationColumnInfo A, FoundationColumnInfo B)> pairs = [];
            for (int i = 0; i < cols.Count; i++)
            {
                FoundationColumnInfo a = cols[i];
                double ang = NormalizeAngleModHalfPi(a.RotationRad);
                double ux = Math.Cos(ang), uy = Math.Sin(ang);
                double vx = -uy, vy = ux;

                FoundationColumnInfo?[] bestCols = new FoundationColumnInfo?[4];
                double[] bestDists = [double.MaxValue, double.MaxValue, double.MaxValue, double.MaxValue];

                for (int j = 0; j < cols.Count; j++)
                {
                    if (i == j) continue;
                    double dx = cols[j].Location.X - a.Location.X;
                    double dy = cols[j].Location.Y - a.Location.Y;
                    double du = (dx * ux) + (dy * uy);
                    double dv = (dx * vx) + (dy * vy);
                    double d = Math.Sqrt((dx * dx) + (dy * dy));
                    if (d < minSpanFt) continue;

                    if (Math.Abs(dv) <= alignTolFt)
                    {
                        int slot = du > 0 ? 0 : 1;
                        if (d < bestDists[slot]) { bestDists[slot] = d; bestCols[slot] = cols[j]; }
                    }
                    else if (Math.Abs(du) <= alignTolFt)
                    {
                        int slot = dv > 0 ? 2 : 3;
                        if (d < bestDists[slot]) { bestDists[slot] = d; bestCols[slot] = cols[j]; }
                    }
                }

                for (int s = 0; s < 4; s++)
                {
                    if (bestCols[s] != null && bestDists[s] <= maxSpanFt)
                        pairs.Add((a, bestCols[s]!));
                }
            }
            return pairs;
        }

        private static bool HasIntermediateColumn(
            FoundationColumnInfo a,
            FoundationColumnInfo b,
            List<FoundationColumnInfo> all,
            double alignTolFt)
        {
            double ax = a.Location.X, ay = a.Location.Y;
            double vx = b.Location.X - ax, vy = b.Location.Y - ay;
            double len = Math.Sqrt((vx * vx) + (vy * vy));
            if (len < 1e-4) return false;
            double ux = vx / len, uy = vy / len;

            foreach (FoundationColumnInfo m in all)
            {
                if (ReferenceEquals(m, a) || ReferenceEquals(m, b)) continue;
                double mx = m.Location.X - ax, my = m.Location.Y - ay;
                double proj = (mx * ux) + (my * uy);
                if (proj <= len * 0.05 || proj >= len * 0.95) continue;
                double perp = Math.Abs((mx * uy) - (my * ux));
                double tol = Math.Max(alignTolFt, (Math.Max(m.SectionWidthFt, m.SectionDepthFt) * 0.5) + MmToFeet(50.0));
                if (perp <= tol) return true;
            }
            return false;
        }

        private static List<Element> CollectExistingFoundations(Document doc) =>
            new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFoundation)
                .WhereElementIsNotElementType()
                .ToList();

        private static List<Element> FindExistingFoundationsUnderPoint(
            List<Element> existing,
            XYZ colPt,
            double halfL,
            double halfW,
            double minZ,
            double maxZ)
        {
            List<Element> hits = [];
            double pad = MmToFeet(50.0);
            foreach (Element el in existing)
            {
                if (!el.IsValidObject) continue;
                BoundingBoxXYZ? bb = el.get_BoundingBox(null);
                if (bb == null) continue;

                bool xyHit = bb.Max.X >= colPt.X - halfL + pad && bb.Min.X <= colPt.X + halfL - pad &&
                             bb.Max.Y >= colPt.Y - halfW + pad && bb.Min.Y <= colPt.Y + halfW - pad;
                bool zHit = bb.Max.Z >= minZ && bb.Min.Z <= maxZ;
                if (xyHit && zHit) hits.Add(el);
            }
            return hits;
        }

        private static List<(Element Elem, XYZ P0, XYZ P1, double MinZ, double MaxZ)> CollectExistingStripElements(Document doc)
        {
            List<(Element, XYZ, XYZ, double, double)> list = [];

            foreach (Wall w in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Walls).WhereElementIsNotElementType().OfType<Wall>())
            {
                if (w.Location is LocationCurve { Curve: Line l })
                {
                    BoundingBoxXYZ? bb = w.get_BoundingBox(null);
                    if (bb != null) list.Add((w, l.GetEndPoint(0), l.GetEndPoint(1), bb.Min.Z, bb.Max.Z));
                }
            }

            foreach (Element el in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFoundation).WhereElementIsNotElementType())
            {
                if (el.Location is LocationCurve { Curve: Line l })
                {
                    BoundingBoxXYZ? bb = el.get_BoundingBox(null);
                    if (bb != null) list.Add((el, l.GetEndPoint(0), l.GetEndPoint(1), bb.Min.Z, bb.Max.Z));
                }
            }

            return list;
        }

        private static List<Element> FindDuplicateStripsOnAxis(
            List<(Element Elem, XYZ P0, XYZ P1, double MinZ, double MaxZ)> existing,
            XYZ colA,
            XYZ colB,
            double minZ,
            double maxZ,
            double perpTol)
        {
            List<Element> dups = [];
            XYZ pA = new XYZ(colA.X, colA.Y, 0.0);
            XYZ pB = new XYZ(colB.X, colB.Y, 0.0);
            XYZ ab = pB - pA;
            double len = ab.GetLength();
            if (len < 1e-4) return dups;
            XYZ abDir = ab / len;

            foreach (var item in existing)
            {
                if (!item.Elem.IsValidObject) continue;
                if (item.MaxZ < minZ - MmToFeet(100.0) || item.MinZ > maxZ + MmToFeet(100.0)) continue;

                XYZ q0 = new XYZ(item.P0.X, item.P0.Y, 0.0);
                XYZ q1 = new XYZ(item.P1.X, item.P1.Y, 0.0);
                XYZ qd = q1 - q0;
                double qLen = qd.GetLength();
                if (qLen < 1e-4) continue;
                XYZ qDir = qd / qLen;

                if (Math.Abs(abDir.DotProduct(qDir)) < CollinearCosTol) continue;

                XYZ v0 = q0 - pA, v1 = q1 - pA;
                double p0 = Math.Abs((v0.X * abDir.Y) - (v0.Y * abDir.X));
                double p1 = Math.Abs((v1.X * abDir.Y) - (v1.Y * abDir.X));
                if (Math.Max(p0, p1) > perpTol) continue;

                double t0 = v0.DotProduct(abDir), t1 = v1.DotProduct(abDir);
                double overlap = Math.Min(len, Math.Max(t0, t1)) - Math.Max(0.0, Math.Min(t0, t1));
                if (overlap >= len * 0.55)
                {
                    dups.Add(item.Elem);
                }
            }

            return dups;
        }

        private static CurveLoop CreateOrientedRectLoop(XYZ center, double rotRad, double lengthFt, double widthFt, double zFt)
        {
            double c = Math.Cos(rotRad), s = Math.Sin(rotRad);
            XYZ u = new XYZ(c, s, 0.0) * (lengthFt * 0.5);
            XYZ v = new XYZ(-s, c, 0.0) * (widthFt * 0.5);
            XYZ ctr = new XYZ(center.X, center.Y, zFt);

            XYZ p0 = ctr - u - v;
            XYZ p1 = ctr + u - v;
            XYZ p2 = ctr + u + v;
            XYZ p3 = ctr - u + v;

            CurveLoop loop = new CurveLoop();
            loop.Append(Line.CreateBound(p0, p1));
            loop.Append(Line.CreateBound(p1, p2));
            loop.Append(Line.CreateBound(p2, p3));
            loop.Append(Line.CreateBound(p3, p0));
            return loop;
        }

        private static void SetDimensionParameter(
            Element sym,
            string customName,
            double valueFt,
            BuiltInParameter[] bips,
            string[] fallbackNames)
        {
            if (!string.IsNullOrWhiteSpace(customName))
            {
                if (TrySetNamedDoubleParam(sym, customName.Trim(), valueFt)) return;
            }

            foreach (BuiltInParameter bip in bips)
            {
                Parameter? p = sym.get_Parameter(bip);
                if (p is { IsReadOnly: false, StorageType: StorageType.Double })
                {
                    try { p.Set(valueFt); return; } catch { }
                }
            }

            foreach (string name in fallbackNames)
            {
                if (TrySetNamedDoubleParam(sym, name, valueFt)) return;
            }
        }

        private static bool TrySetNamedDoubleParam(Element el, string name, double valFt)
        {
            foreach (Parameter p in el.Parameters)
            {
                if (p.IsReadOnly || p.StorageType != StorageType.Double) continue;
                if (p.Definition?.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true)
                {
                    try { p.Set(valFt); return true; } catch { }
                }
            }
            return false;
        }

        private static double? ReadFirstPositiveDouble(Element? inst, Element? sym, BuiltInParameter[] bips, string[] names)
        {
            foreach (BuiltInParameter bip in bips)
            {
                Parameter? pi = inst?.get_Parameter(bip);
                if (pi is { HasValue: true, StorageType: StorageType.Double } && pi.AsDouble() > 1e-5) return pi.AsDouble();
                Parameter? ps = sym?.get_Parameter(bip);
                if (ps is { HasValue: true, StorageType: StorageType.Double } && ps.AsDouble() > 1e-5) return ps.AsDouble();
            }

            foreach (string n in names)
            {
                double? vi = FindNamedDouble(inst, n) ?? FindNamedDouble(sym, n);
                if (vi.HasValue && vi.Value > 1e-5) return vi.Value;
            }
            return null;
        }

        private static double? FindNamedDouble(Element? el, string name)
        {
            if (el == null) return null;
            foreach (Parameter p in el.Parameters)
            {
                if (p.StorageType != StorageType.Double || !p.HasValue) continue;
                if (p.Definition?.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true && p.AsDouble() > 1e-5)
                    return p.AsDouble();
            }
            return null;
        }

        private static List<double> CollectProjectGridAngles(Document doc)
        {
            List<double> angles = [];
            foreach (Grid g in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>())
            {
                if (g.ViewSpecific || g.Curve is not Line l) continue;
                XYZ d = l.GetEndPoint(1) - l.GetEndPoint(0);
                if (Math.Sqrt((d.X * d.X) + (d.Y * d.Y)) < 1e-4) continue;
                angles.Add(NormalizeAngleModHalfPi(Math.Atan2(d.Y, d.X)));
            }
            return angles;
        }

        private static ElementId ReadLevelId(FamilyInstance fi, params BuiltInParameter[] bips)
        {
            foreach (BuiltInParameter bip in bips)
            {
                Parameter? p = fi.get_Parameter(bip);
                if (p is { HasValue: true, StorageType: StorageType.ElementId })
                {
                    ElementId id = p.AsElementId();
                    if (id != null && id != ElementId.InvalidElementId) return id;
                }
            }
            return ElementId.InvalidElementId;
        }

        private static Level FindNearestLevel(List<Level> levels, double zFt)
        {
            Level best = levels[0];
            double minD = Math.Abs(best.Elevation - zFt);
            for (int i = 1; i < levels.Count; i++)
            {
                double d = Math.Abs(levels[i].Elevation - zFt);
                if (d < minD) { minD = d; best = levels[i]; }
            }
            return best;
        }

        private static double NormalizeAngleZeroToPi(double rad)
        {
            double a = rad % Math.PI;
            if (a < 0) a += Math.PI;
            return a;
        }

        private static double NormalizeAngleModHalfPi(double rad)
        {
            const double halfPi = Math.PI * 0.5;
            double a = rad % halfPi;
            if (a < -Math.PI * 0.25) a += halfPi;
            if (a >= Math.PI * 0.25) a -= halfPi;
            return a;
        }

        private static double? FindDominantAngleModHalfPi(IEnumerable<double> angles)
        {
            List<double> list = angles.ToList();
            if (list.Count == 0) return null;
            double tol = 2.0 * Math.PI / 180.0;
            int bestCount = 0;
            double bestAvg = 0.0;
            for (int i = 0; i < list.Count; i++)
            {
                int cnt = 0;
                double sum = 0.0;
                for (int j = 0; j < list.Count; j++)
                {
                    double delta = NormalizeAngleModHalfPi(list[j] - list[i]);
                    if (Math.Abs(delta) <= tol) { cnt++; sum += delta; }
                }
                if (cnt > bestCount) { bestCount = cnt; bestAvg = NormalizeAngleModHalfPi(list[i] + (sum / cnt)); }
            }
            return bestCount > 0 ? bestAvg : null;
        }

        private static double Distance2D(XYZ a, XYZ b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            return Math.Sqrt((dx * dx) + (dy * dy));
        }

        private static void IncrementTypeCounter(ColumnFoundationsResult res, string typeName)
        {
            if (res.CreatedByTypeName.TryGetValue(typeName, out int cur))
                res.CreatedByTypeName[typeName] = cur + 1;
            else
                res.CreatedByTypeName[typeName] = 1;
        }

        private static void AddIssue(ColumnFoundationsResult res, string cat, IEnumerable<FoundationColumnInfo> cols, string desc)
        {
            List<ElementId> ids = [];
            foreach (FoundationColumnInfo c in cols)
            {
                if (c.ColumnId != ElementId.InvalidElementId)
                {
                    ids.Add(c.ColumnId);
                    res.ProblemColumnIds.Add(c.ColumnId);
                }
            }
            res.Issues.Add(new FoundationIssue { Category = cat, ColumnIds = ids, Description = desc });
        }

        #endregion
    }
}
