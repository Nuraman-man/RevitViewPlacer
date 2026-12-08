using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace RevitViewPlacer
{
    /// <summary>
    /// Комплексный движок оформления архитектурных разрезов по ГОСТ 21.501:
    /// А) Вид, шаблон «АР Разрез ЭП», толстые линии сечения + штриховка по материалам (с автозаполнением пустых),
    ///    подрезка CropBox с настраиваемыми отступами, скрытие лишних категорий.
    /// Б) Нативные пересекающие оси с пузырями ниже земли, ступенчатое разведение близких голов уровней (формат +3,600 / ±0,000),
    ///    нативные SpotElevation («Отметка ГОСТ») земли и верха фундамента.
    /// В) Нативные вертикальные размеры справа (от низа фундамента/земли до парапета + уровни) и горизонтальные оси снизу,
    ///    в мм с засечками 45° и шрифтом по ГОСТ, без дубликатов и нулевых длин.
    /// Г) Марки помещений (RoomTag / текстовый fallback), многослойные выноски кровли, пола и наружной стены из CompoundStructure,
    ///    единый шрифт «ГОСТ тип А» (3,5 мм и 2,5 мм) без Arial.
    /// Д–Е) Видимость и привязка линий разрезов на планах этажей, синхронизация номеров (1–1, 2–2) и центрирование на листе
    ///      без ручного изменения масштаба.
    /// Вся работа выполняется внутри одной TransactionGroup (Ctrl+Z откатывает всё целиком).
    /// </summary>
    public static class SectionGostEngine
    {
        private const string SectionGostTagPrefix = "GOST21501_SEC_";
        private static readonly Guid SectionStorageGuid = new Guid("8F21D501-A4B3-4C9E-9D12-7E31B60F9A44");
        private static Schema? _schema;

        public static double MmToFeet(double mm) =>
            UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);

        public static double FeetToMm(double feet) =>
            UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Millimeters);

        public static double FeetToMeters(double feet) =>
            UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Meters);

        #region Списки доступных типов для WPF-окна настроек

        public static List<string> GetAvailableSectionTemplates(Document doc) =>
            new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .Where(v => v.IsTemplate && v.ViewType == ViewType.Section)
                .Select(v => v.Name)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

        public static List<string> GetAvailableLinearDimTypes(Document doc) =>
            new FilteredElementCollector(doc)
                .OfClass(typeof(DimensionType))
                .Cast<DimensionType>()
                .Where(d => d.StyleType == DimensionStyleType.Linear)
                .Select(d => d.Name)
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

        public static List<string> GetAvailableSpotElevationTypes(Document doc) =>
            new FilteredElementCollector(doc)
                .OfClass(typeof(SpotDimensionType))
                .Cast<SpotDimensionType>()
                .Where(d => d.StyleType == DimensionStyleType.SpotElevation)
                .Select(d => d.Name)
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

        public static List<string> GetAvailableTextNoteTypes(Document doc) =>
            new FilteredElementCollector(doc)
                .OfClass(typeof(TextNoteType))
                .Cast<TextNoteType>()
                .Select(t => t.Name)
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

        public static List<string> GetAvailableDraftingPatterns(Document doc) =>
            new FilteredElementCollector(doc)
                .OfClass(typeof(FillPatternElement))
                .Cast<FillPatternElement>()
                .Where(fp =>
                {
                    try { return fp.GetFillPattern().Target == FillPatternTarget.Drafting; }
                    catch { return false; }
                })
                .Select(fp => fp.Name)
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

        public static List<string> GetAvailableRoomTagTypes(Document doc) =>
            new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_RoomTags)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .Select(s => $"{s.FamilyName} : {s.Name}")
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

        #endregion

        #region Главная точка входа (единая TransactionGroup)

        public static SectionGostBatchResult Execute(
            Document doc,
            List<ElementId> targetSectionIds,
            SectionGostSettings settings)
        {
            settings.Normalize();
            SectionGostBatchResult batch = new SectionGostBatchResult();

            BoundingBoxXYZ? buildingBox = SheetLayoutEngine.ComputeBuildingWorldBoundingBox(doc);
            if (buildingBox == null)
            {
                throw new InvalidOperationException("Не удалось определить габариты здания (в модели не найдено стен, перекрытий или крыш).");
            }

            using (TransactionGroup txGroup = new TransactionGroup(doc, "Оформление разрезов по ГОСТ 21.501"))
            {
                txGroup.Start();

                try
                {
                    // 1. Подготовка всех типов (шрифт ГОСТ тип А, размеры, отметки, штриховки материалов, автосоздание разрезов)
                    TextNoteType? titleTextType = null;
                    TextNoteType? bodyTextType = null;
                    TextNoteType? structMarkTextType = null;
                    DimensionType? gostDimType = null;
                    SpotDimensionType? spotElevType = null;
                    FamilySymbol? roomTagSymbol = null;
                    View? sectionTemplate = null;
                    List<ViewSection> sectionsToProcess = [];
                    Dictionary<long, StructuralMarkInfo> structMarks = [];

                    using (Transaction txPrep = new Transaction(doc, "Подготовка стилей, штриховок и разрезов ГОСТ 21.501"))
                    {
                        SheetLayoutEngine.ConfigureSilentTransaction(txPrep);
                        txPrep.Start();

                        // 1.1. Создаём/находим текстовые типы «ГОСТ тип А» (3,5 мм, 2,5 мм и полужирный 2,5 мм для марок К-1/Р-1) — без Arial!
                        titleTextType = GetOrCreateGostTextType(doc, settings.TitleTextTypeName, settings.GostFontName, 3.5, bold: true, batch.CreatedSystemTypes);
                        bodyTextType = GetOrCreateGostTextType(doc, settings.BodyTextTypeName, settings.GostFontName, 2.5, bold: false, batch.CreatedSystemTypes);
                        structMarkTextType = GetOrCreateGostTextType(doc, "ГОСТ тип А 2.5мм жирный", settings.GostFontName, 2.5, bold: true, batch.CreatedSystemTypes);

                        // 1.2. Создаём/находим тип линейного размера ГОСТ (мм, 45°, шрифт ГОСТ)
                        gostDimType = GetOrCreateGostLinearDimType(doc, settings.DimensionTypeName, settings.GostFontName, batch.CreatedSystemTypes);

                        // 1.3. Создаём/находим тип отметки «Отметка ГОСТ» (метры, 3 знака, ±0,000 / +3,600)
                        spotElevType = GetOrCreateGostSpotElevationType(doc, settings.SpotElevationTypeName, settings.GostFontName, batch.CreatedSystemTypes);

                        // 1.4. Настраиваем формат отметок на типах уровней и заменяем американские головки уровней/осей/разрезов на ГОСТ
                        ConfigureLevelTypesForGost(doc, settings.GostFontName);
                        GostAnnotationsManager.EnsureCoreSectionSymbolsRussianInTransaction(doc);

                        // 1.5. Штриховки материалов в разрезе (Cut Pattern по ГОСТ 2.306-68): бетон, кирпич, утеплитель, металл/сталь
                        FillPatternElement? patConcrete = GetOrCreateDraftingPattern(doc, settings.ConcretePatternName, 45.0, 2.5, isCrosshatch: false, batch.CreatedSystemTypes);
                        FillPatternElement? patBrick = GetOrCreateDraftingPattern(doc, settings.BrickPatternName, 45.0, 2.2, isCrosshatch: true, batch.CreatedSystemTypes);
                        FillPatternElement? patInsul = GetOrCreateDraftingPattern(doc, settings.InsulationPatternName, 45.0, 4.5, isCrosshatch: true, batch.CreatedSystemTypes);
                        FillPatternElement? patSteel = GetOrCreateDraftingPattern(doc, "ГОСТ_Металл_45", 45.0, 1.5, isCrosshatch: false, batch.CreatedSystemTypes);
                        batch.MaterialsPatchedCount = EnsureModelMaterialsHaveCutPatterns(doc, patConcrete, patBrick, patInsul, patSteel);

                        // 1.5.1. Формируем единую по всему проекту таблицу марок колонн (К-1, К-2...) и ригелей (Р-1, Р-2...) по ГОСТ 21.501-2018
                        if (settings.MarkColumnsAndBeams)
                        {
                            structMarks = BuildProjectStructuralMarkMap(doc, settings);
                        }

                        // 1.6. Подбираем семейство марки помещений (RoomTag)
                        roomTagSymbol = ResolveRoomTagSymbol(doc, settings.PreferredRoomTagTypeName);
                        if (roomTagSymbol != null && !roomTagSymbol.IsActive)
                        {
                            try { roomTagSymbol.Activate(); } catch { }
                        }

                        // 1.7. Автосоздание недостающих стандартных разрезов 1–1 / 2–2 (через лестницу и зал/террасу)
                        if (settings.AutoCreateMissingStandardSections &&
                            (settings.TargetScope == SectionTargetScope.AllProjectSections || targetSectionIds.Count == 0))
                        {
                            int beforeCount = new FilteredElementCollector(doc)
                                .OfClass(typeof(ViewSection))
                                .Cast<ViewSection>()
                                .Count(v => !v.IsTemplate && v.ViewType == ViewType.Section);

                            List<ViewSection> ensured = SectionSheetBuilder.EnsureStandardSectionsExist(
                                doc, buildingBox, createSec1: true, createSec2: true, autoApplyGostStyle: false);

                            int afterCount = ensured.Count;
                            batch.SectionsAutoCreated = Math.Max(0, afterCount - beforeCount);

                            foreach (ViewSection s in ensured)
                            {
                                if (!targetSectionIds.Contains(s.Id))
                                {
                                    targetSectionIds.Add(s.Id);
                                }
                            }
                        }

                        // Собираем целевые ViewSection
                        foreach (ElementId id in targetSectionIds.Distinct())
                        {
                            if (doc.GetElement(id) is ViewSection vs && !vs.IsTemplate && vs.ViewType == ViewType.Section)
                            {
                                sectionsToProcess.Add(vs);
                            }
                        }

                        // 1.8. Находим или создаём шаблон вида «АР Разрез ЭП»
                        if (settings.ApplyViewTemplate && sectionsToProcess.Count > 0)
                        {
                            sectionTemplate = GetOrCreateSectionViewTemplate(
                                doc, sectionsToProcess[0], settings, batch.CreatedSystemTypes);
                        }

                        // 1.9. Настраиваем видимость линий разрезов на планах этажей
                        if (settings.EnsureVisibleOnFloorPlans && sectionsToProcess.Count > 0)
                        {
                            batch.PlansLinkedCount = EnsureSectionsVisibleOnFloorPlans(doc, sectionsToProcess, settings);
                        }

                        txPrep.Commit();
                    }

                    // Извлекаем актуальные составы многослойных конструкций из модели (совпадают с Ведомостью!)
                    List<SectionSheetBuilder.ConstructionCallout> modelCallouts =
                        SectionSheetBuilder.ExtractModelConstructionCallouts(doc);

                    // 2. Обрабатываем каждый разрез через изолированные микро-транзакции внутри единой TransactionGroup:
                    //    если один шаг (например, размер или марка на сложном 15-этажном здании) даст внутреннюю ошибку Revit,
                    //    откатывается ТОЛЬКО этот шаг без всплывающих окон и без потери всего разреза!
                    foreach (ViewSection sec in sectionsToProcess)
                    {
                        SectionItemReport rep = new SectionItemReport
                        {
                            SectionId = sec.Id,
                            SectionName = sec.Name
                        };
                        batch.Reports.Add(rep);

                        try
                        {
                            bool ok = ProcessSingleSection(
                                doc,
                                sec,
                                buildingBox,
                                settings,
                                sectionTemplate,
                                titleTextType,
                                bodyTextType,
                                structMarkTextType,
                                gostDimType,
                                spotElevType,
                                roomTagSymbol,
                                modelCallouts,
                                structMarks,
                                rep,
                                useExistingTransaction: false);

                            rep.Succeeded = ok;
                            if (ok)
                            {
                                batch.SectionsProcessed++;
                            }
                            else
                            {
                                batch.ProblemSectionIds.Add(sec.Id);
                            }
                        }
                        catch (Exception ex)
                        {
                            rep.Succeeded = false;
                            rep.ErrorMessage = ex.Message;
                            batch.ProblemSectionIds.Add(sec.Id);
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

            return batch;
        }

        /// <summary>
        /// Выполняет полное ГОСТ 21.501 оформление одного разреза внутри уже открытой транзакции
        /// (используется при пакетном размещении видов на листы из PlaceViewsCommand / ViewGostStyler).
        /// </summary>
        public static SectionItemReport FormatSingleSectionInExistingTransaction(
            Document doc,
            ViewSection sec,
            BoundingBoxXYZ? buildingBox,
            SectionGostSettings? settings = null)
        {
            SectionGostSettings cfg = settings ?? SectionGostSettings.Load();
            cfg.Normalize();

            SectionItemReport rep = new SectionItemReport
            {
                SectionId = sec.Id,
                SectionName = sec.Name
            };

            BoundingBoxXYZ? bBox = buildingBox ?? SheetLayoutEngine.ComputeBuildingWorldBoundingBox(doc);
            if (bBox == null) return rep;

            List<string> createdTypes = [];
            TextNoteType? titleTextType = GetOrCreateGostTextType(doc, cfg.TitleTextTypeName, cfg.GostFontName, 3.5, bold: true, createdTypes);
            TextNoteType? bodyTextType = GetOrCreateGostTextType(doc, cfg.BodyTextTypeName, cfg.GostFontName, 2.5, bold: false, createdTypes);
            TextNoteType? structMarkTextType = GetOrCreateGostTextType(doc, "ГОСТ тип А 2.5мм жирный", cfg.GostFontName, 2.5, bold: true, createdTypes);
            DimensionType? gostDimType = GetOrCreateGostLinearDimType(doc, cfg.DimensionTypeName, cfg.GostFontName, createdTypes);
            SpotDimensionType? spotElevType = GetOrCreateGostSpotElevationType(doc, cfg.SpotElevationTypeName, cfg.GostFontName, createdTypes);
            FillPatternElement? patConcrete = GetOrCreateDraftingPattern(doc, cfg.ConcretePatternName, 45.0, 2.5, isCrosshatch: false, createdTypes);
            FillPatternElement? patBrick = GetOrCreateDraftingPattern(doc, cfg.BrickPatternName, 45.0, 2.2, isCrosshatch: true, createdTypes);
            FillPatternElement? patInsul = GetOrCreateDraftingPattern(doc, cfg.InsulationPatternName, 45.0, 4.5, isCrosshatch: true, createdTypes);
            FillPatternElement? patSteel = GetOrCreateDraftingPattern(doc, "ГОСТ_Металл_45", 45.0, 1.5, isCrosshatch: false, createdTypes);
            EnsureModelMaterialsHaveCutPatterns(doc, patConcrete, patBrick, patInsul, patSteel);
            GostAnnotationsManager.EnsureCoreSectionSymbolsRussianInTransaction(doc);

            Dictionary<long, StructuralMarkInfo> structMarks = cfg.MarkColumnsAndBeams
                ? BuildProjectStructuralMarkMap(doc, cfg)
                : [];

            FamilySymbol? roomTagSymbol = ResolveRoomTagSymbol(doc, cfg.PreferredRoomTagTypeName);
            if (roomTagSymbol != null && !roomTagSymbol.IsActive)
            {
                try { roomTagSymbol.Activate(); } catch { }
            }

            View? template = cfg.ApplyViewTemplate
                ? GetOrCreateSectionViewTemplate(doc, sec, cfg, createdTypes)
                : null;

            if (cfg.EnsureVisibleOnFloorPlans)
            {
                EnsureSectionsVisibleOnFloorPlans(doc, [sec], cfg);
            }

            List<SectionSheetBuilder.ConstructionCallout> modelCallouts =
                SectionSheetBuilder.ExtractModelConstructionCallouts(doc);

            // Сохраняем масштаб, если он уже подобран под лист (например, 1:200 / 1:250 для крупного здания)
            int effectiveScale = sec.Scale > 0 ? sec.Scale : cfg.Scale;

            // В режиме пакетной раскладки листов центрированием управляет PlaceViewsCommand,
            // поэтому отключаем повторный сдвиг листа внутри этого вызова
            SectionGostSettings localCfg = new SectionGostSettings
            {
                Scale = effectiveScale,
                DetailMode = cfg.DetailMode,
                ViewTemplateName = cfg.ViewTemplateName,
                ApplyViewTemplate = cfg.ApplyViewTemplate,
                CropSideMarginMm = cfg.CropSideMarginMm,
                CropVerticalMarginMm = cfg.CropVerticalMarginMm,
                ConcretePatternName = cfg.ConcretePatternName,
                BrickPatternName = cfg.BrickPatternName,
                InsulationPatternName = cfg.InsulationPatternName,
                CloseLevelThresholdMm = cfg.CloseLevelThresholdMm,
                CloseLevelStepHorizontalMm = cfg.CloseLevelStepHorizontalMm,
                SpotElevationTypeName = cfg.SpotElevationTypeName,
                AddGroundAndFoundationMarks = cfg.AddGroundAndFoundationMarks,
                DimensionTypeName = cfg.DimensionTypeName,
                AddVerticalDimensions = cfg.AddVerticalDimensions,
                AddHorizontalAxisDimensions = cfg.AddHorizontalAxisDimensions,
                GostFontName = cfg.GostFontName,
                TitleTextTypeName = cfg.TitleTextTypeName,
                BodyTextTypeName = cfg.BodyTextTypeName,
                TagRooms = cfg.TagRooms,
                PreferredRoomTagTypeName = cfg.PreferredRoomTagTypeName,
                AddMultilayerCallouts = cfg.AddMultilayerCallouts,
                MarkColumnsAndBeams = cfg.MarkColumnsAndBeams,
                ShowStructuralSectionSizes = cfg.ShowStructuralSectionSizes,
                WriteMarksToModelTypes = cfg.WriteMarksToModelTypes,
                EnsureVisibleOnFloorPlans = cfg.EnsureVisibleOnFloorPlans,
                HideSectionAtScaleCoarserThan = cfg.HideSectionAtScaleCoarserThan,
                CenterOnSheetWithoutChangingScale = false
            };

            bool ok = ProcessSingleSection(
                doc, sec, bBox, localCfg, template,
                titleTextType, bodyTextType, structMarkTextType, gostDimType, spotElevType,
                roomTagSymbol, modelCallouts, structMarks, rep,
                useExistingTransaction: true);

            rep.Succeeded = ok;
            return rep;
        }

        #endregion

        #region Обработка одного разреза (А–Е)

        private static bool RunIsolatedStep(
            Document doc,
            string txName,
            Action action,
            SectionItemReport rep,
            string stepLabel,
            bool useExistingTransaction)
        {
            if (useExistingTransaction)
            {
                using (SubTransaction st = new SubTransaction(doc))
                {
                    try
                    {
                        st.Start();
                        action();
                        st.Commit();
                        return true;
                    }
                    catch (Exception ex)
                    {
                        if (st.HasStarted() && !st.HasEnded())
                        {
                            try { st.RollBack(); } catch { }
                        }
                        rep.Notes.Add($"Шаг «{stepLabel}» пропущен: {ex.Message}");
                        return false;
                    }
                }
            }

            List<string> revitErrors = [];
            using (Transaction tx = new Transaction(doc, txName))
            {
                SheetLayoutEngine.ConfigureSilentTransaction(tx, rollbackOnUnresolvableError: true, capturedErrors: revitErrors);
                try
                {
                    tx.Start();
                    action();
                    TransactionStatus status = tx.Commit();
                    if (status == TransactionStatus.Committed)
                    {
                        return true;
                    }

                    string reason = revitErrors.Count > 0
                        ? string.Join("; ", revitErrors.Distinct().Take(2))
                        : $"статус транзакции: {status}";
                    rep.Notes.Add($"Шаг «{stepLabel}» откачен Revit без потери остальных элементов: {reason}");
                    return false;
                }
                catch (Exception ex)
                {
                    if (tx.HasStarted() && !tx.HasEnded())
                    {
                        try { tx.RollBack(); } catch { }
                    }
                    rep.Notes.Add($"Шаг «{stepLabel}» пропущен: {ex.Message}");
                    return false;
                }
            }
        }

        /// <summary>
        /// Вычисляет безопасные Z-границы CropBox разреза, НИКОГДА не сдвигая существующую валидную
        /// секущую плоскость пользователя (curCb.Max.Z) наружу в фасад!
        /// Исправляет maxZ -> 0.0 только если у разреза сломан старый баг +500 м (плоскость вне здания, а Origin внутри).
        /// </summary>
        private static (double MinZ, double MaxZ) ComputeSafeSectionCropZ(
            BoundingBoxXYZ curCb,
            ViewSection sec,
            BoundingBoxXYZ buildingBox,
            double fallbackFarOff)
        {
            double maxZ = curCb.Max.Z;

            // Проверяем, не сломан ли разрез старым багом (+500 м вылет наружу из-за фасадного CropBox)
            if (curCb.Max.Z > MmToFeet(50000.0))
            {
                try
                {
                    XYZ viewDir = sec.ViewDirection.Normalize();
                    XYZ[] corners =
                    [
                        new XYZ(buildingBox.Min.X, buildingBox.Min.Y, 0),
                        new XYZ(buildingBox.Max.X, buildingBox.Min.Y, 0),
                        new XYZ(buildingBox.Max.X, buildingBox.Max.Y, 0),
                        new XYZ(buildingBox.Min.X, buildingBox.Max.Y, 0)
                    ];

                    bool IntersectsBuilding(XYZ pt)
                    {
                        double minP = corners.Min(c => (c - pt).DotProduct(viewDir));
                        double maxP = corners.Max(c => (c - pt).DotProduct(viewDir));
                        return minP <= MmToFeet(1000.0) && maxP >= -MmToFeet(1000.0);
                    }

                    XYZ curCutPt = curCb.Transform.OfPoint(new XYZ(0.0, 0.0, curCb.Max.Z));
                    XYZ originPt = curCb.Transform.Origin;
                    if (!IntersectsBuilding(curCutPt) && IntersectsBuilding(originPt))
                    {
                        maxZ = 0.0;
                    }
                }
                catch { }
            }

            double minDepth = MmToFeet(1500.0);
            double minZ = (curCb.Min.Z < maxZ - MmToFeet(500.0))
                ? Math.Min(curCb.Min.Z, maxZ - minDepth)
                : (maxZ - Math.Max(minDepth, fallbackFarOff));

            return (minZ, maxZ);
        }

        private static bool ProcessSingleSection(
            Document doc,
            ViewSection sec,
            BoundingBoxXYZ buildingBox,
            SectionGostSettings settings,
            View? sectionTemplate,
            TextNoteType? titleTextType,
            TextNoteType? bodyTextType,
            TextNoteType? structMarkTextType,
            DimensionType? gostDimType,
            SpotDimensionType? spotElevType,
            FamilySymbol? roomTagSymbol,
            List<SectionSheetBuilder.ConstructionCallout> modelCallouts,
            Dictionary<long, StructuralMarkInfo> structMarks,
            SectionItemReport rep,
            bool useExistingTransaction)
        {
            XYZ origin = XYZ.Zero;
            XYZ rightDir = XYZ.BasisX;
            XYZ upDir = XYZ.BasisZ;
            XYZ viewDir = XYZ.BasisY;
            double uMin = 0.0, uMax = 0.0, zModelMin = 0.0, zModelMax = 0.0, groundZ = 0.0;
            double? foundationBottomZ = null, foundationTopZ = null;
            double scaleFt = MmToFeet(Math.Max(1, settings.Scale));
            GraphicsStyle? wideStyle = null;
            GraphicsStyle? thinStyle = null;
            List<(Grid Grid, double U)> visibleGrids = [];
            List<Level> visibleLevels = [];

            // ШАГ 1: Очистка прошлых аннотаций, графика/шаблон, безопасная подрезка CropBox (НЕ сдвигая секущую плоскость!)
            bool coreOk = RunIsolatedStep(doc, $"Графика и подрезка разреза «{sec.Name}»", () =>
            {
                ViewGostStyler.CleanPreviousGostAnnotations(doc, sec);
                CleanPreviousSectionGostGraphics(doc, sec);

                // А. Применяем шаблон вида или настраиваем параметры вида напрямую
                if (settings.ApplyViewTemplate && sectionTemplate != null)
                {
                    try
                    {
                        if (sec.ViewTemplateId != sectionTemplate.Id)
                            sec.ViewTemplateId = sectionTemplate.Id;
                    }
                    catch
                    {
                        ApplyDirectViewGraphics(doc, sec, settings);
                    }
                }
                else
                {
                    if (sec.ViewTemplateId != ElementId.InvalidElementId)
                    {
                        try { sec.ViewTemplateId = ElementId.InvalidElementId; } catch { }
                    }
                    ApplyDirectViewGraphics(doc, sec, settings);
                }

                // Выставляем масштаб (VIEW_SCALE не блокируется шаблоном, чтобы крупные здания могли использовать 1:200/1:250)
                if (settings.Scale > 0)
                {
                    try { sec.Scale = settings.Scale; } catch { }
                }

                // Глубина отсечения: никогда не уменьшаем глубину крупного здания, чиним только сплющенную < 1.5 м
                double buildingDiagFt = Math.Sqrt(
                    Math.Pow(buildingBox.Max.X - buildingBox.Min.X, 2) +
                    Math.Pow(buildingBox.Max.Y - buildingBox.Min.Y, 2));
                double defaultFarFt = Math.Max(MmToFeet(15000.0), Math.Min(buildingDiagFt + MmToFeet(3000.0), MmToFeet(180000.0)));

                try
                {
                    Parameter? farAct = sec.get_Parameter(BuiltInParameter.VIEWER_BOUND_ACTIVE_FAR);
                    if (farAct is { IsReadOnly: false } && farAct.AsInteger() == 0) farAct.Set(1);

                    Parameter? farOff = sec.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
                    if (farOff is { IsReadOnly: false } && farOff.AsDouble() < MmToFeet(1500.0))
                    {
                        farOff.Set(defaultFarFt);
                    }
                }
                catch { }

                // Устанавливаем порог скрытия разреза на планах, чтобы линия разреза всегда была видна на АР-05 и др.
                if (settings.EnsureVisibleOnFloorPlans)
                {
                    TrySetCoarserScaleThreshold(sec, settings.HideSectionAtScaleCoarserThan);
                }

                // Синхронизируем номер разреза (1–1 / 2–2) для совпадения с маркой на плане и заголовком листа
                SynchronizeSectionNumberMetadata(doc, sec);

                doc.Regenerate();

                // Снимаем блокирующую Область видимости (Scope Box) и/или непрямоугольную подрезку,
                // из-за которых на крупных зданиях падает sec.CropBox = ...
                try
                {
                    Parameter? scopeBoxParam = sec.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP);
                    if (scopeBoxParam is { IsReadOnly: false } && scopeBoxParam.AsElementId() != ElementId.InvalidElementId)
                    {
                        scopeBoxParam.Set(ElementId.InvalidElementId);
                        doc.Regenerate();
                    }
                }
                catch { }

                try
                {
                    ViewCropRegionShapeManager cropMgr = sec.GetCropRegionShapeManager();
                    if (cropMgr != null && (cropMgr.Split || cropMgr.ShapeSet))
                    {
                        cropMgr.RemoveCropRegionShape();
                        doc.Regenerate();
                    }
                }
                catch { }

                // Вычисляем проекцию габаритов модели (включая фундамент!) в локальных координатах разреза (u, v)
                BoundingBoxXYZ curCb = sec.CropBox ?? throw new InvalidOperationException("У разреза отсутствует CropBox.");
                Transform viewT = curCb.Transform;
                origin = viewT.Origin;
                rightDir = sec.RightDirection.Normalize();
                upDir = sec.UpDirection.Normalize();
                viewDir = sec.ViewDirection.Normalize();

                (uMin, uMax, zModelMin, zModelMax, foundationBottomZ, foundationTopZ, groundZ) =
                    ComputeSectionModelBounds(doc, buildingBox, origin, rightDir);

                int scale = Math.Max(1, sec.Scale);
                scaleFt = MmToFeet(scale); // 1 мм на листе в футах модели

                // Обрезка CropBox строго с отступами из настроек, НЕ сдвигая валидную секущую плоскость пользователя!
                double sidePadFt = Math.Max(MmToFeet(settings.CropSideMarginMm), 38.0 * scaleFt);
                double vertPadFt = Math.Max(MmToFeet(settings.CropVerticalMarginMm), 36.0 * scaleFt);
                double vMinModel = Math.Min(zModelMin, foundationBottomZ ?? groundZ) - origin.Z;
                double vMaxModel = zModelMax - origin.Z;

                double farOffCur = sec.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR)?.AsDouble() ?? defaultFarFt;
                if (farOffCur < MmToFeet(1500.0)) farOffCur = defaultFarFt;

                (double minZ, double maxZ) = ComputeSafeSectionCropZ(curCb, sec, buildingBox, farOffCur);

                // Учитываем правую вертикальную цепочку размеров (+28 мм), левую колонку отметок (до 4 ярусов) и флажки
                double rightTotalPad = Math.Max(sidePadFt, 48.0 * scaleFt);
                double leftTotalPad = Math.Max(sidePadFt, 74.0 * scaleFt);
                double topTotalPad = Math.Max(vertPadFt, 58.0 * scaleFt);
                double botTotalPad = Math.Max(vertPadFt, 45.0 * scaleFt);

                double newMinX = uMin - leftTotalPad;
                double newMaxX = uMax + rightTotalPad;
                double newMinY = vMinModel - botTotalPad;
                double newMaxY = vMaxModel + topTotalPad;

                if (newMaxX > newMinX + 0.5 && newMaxY > newMinY + 0.5 && maxZ > minZ + 0.5)
                {
                    try
                    {
                        sec.CropBox = new BoundingBoxXYZ
                        {
                            Transform = viewT,
                            Min = new XYZ(newMinX, newMinY, minZ),
                            Max = new XYZ(newMaxX, newMaxY, maxZ)
                        };
                        sec.CropBoxActive = true;
                        sec.CropBoxVisible = false;
                        Parameter? annoCrop = sec.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
                        if (annoCrop is { IsReadOnly: false }) annoCrop.Set(1);
                    }
                    catch (Exception cropEx)
                    {
                        rep.Notes.Add($"Не удалось изменить CropBox (вид оставлен с текущей рамкой): {cropEx.Message}");
                    }
                }

                doc.Regenerate();

                // Сбрасываем любые прошлые поэлементные переопределения, чтобы работали чистые заливки шаблона/вида
                ResetPreviousSectionElementOverrides(doc, sec);

                // Пол 1-го этажа (отм. ±0.000) красим в разрезе в сплошной ЧЁРНЫЙ цвет вместе с колоннами и ригелями,
                // тогда как перекрытия верхних этажей и кровля остаются серыми (RGB 155,155,155)
                ApplyBlackFirstFloorSlabOverrides(doc, sec, groundZ);

                // Рисуем нормативную линию земли со штриховкой 45° по ГОСТ 21.501
                wideStyle = ViewGostStyler.GetOrCreateGostLineStyle(doc, ViewGostStyler.GostGroundSubcategoryName, 0, 0, 0, 4);
                thinStyle = ViewGostStyler.GetOrCreateGostLineStyle(doc, ViewGostStyler.GostLineSubcategoryName, 0, 0, 0, 1);
                DrawGroundLineWithHatch(doc, sec, origin, rightDir, upDir, uMin, uMax, groundZ, scaleFt, wideStyle, thinStyle);

                // Б.2. Скрываем линии уровней/этажей (OST_Levels) и собираем релевантные уровни здания
                visibleLevels = HideLevelsAndCollectReferenceElevations(doc, sec, zModelMin, zModelMax);
                rep.LevelsAdjusted = visibleLevels.Count;
            }, rep, "Графика, подрезка и линия земли", useExistingTransaction);

            if (!coreOk)
            {
                rep.ErrorMessage = rep.Notes.LastOrDefault() ?? "Не удалось применить базовую графику разреза.";
                return false;
            }

            // ШАГ 2: Нативные оси (пузыри строго внизу ниже линии земли)
            RunIsolatedStep(doc, $"Оси разреза «{sec.Name}»", () =>
            {
                visibleGrids = ConfigureNativeGridsInSection(
                    doc, sec, origin, rightDir, upDir, viewDir, uMin, uMax, groundZ, zModelMax, scaleFt);
                rep.GridsAdjusted = visibleGrids.Count;
            }, rep, "Настройка осей", useExistingTransaction);

            // ШАГ 3: Столбик высотных отметок ГОСТ слева
            if (bodyTextType != null)
            {
                RunIsolatedStep(doc, $"Высотные отметки разреза «{sec.Name}»", () =>
                {
                    rep.SpotElevationsAdded = PlaceSectionSpotElevationColumn(
                        doc, sec, spotElevType, origin, rightDir, upDir, uMin, uMax,
                        groundZ, foundationBottomZ, foundationTopZ, zModelMax,
                        visibleLevels, scaleFt, bodyTextType, thinStyle, settings, out double leftmostMarkU);

                    // Если многоярусные отметки вышли левее текущего CropBox — расширяем левую границу, НЕ трогая Z!
                    ExpandSectionCropBoxSafely(sec, reqMinX: leftmostMarkU - (4.0 * scaleFt), reqMaxX: null, reqMinY: null, reqMaxY: null);
                }, rep, "Высотные отметки", useExistingTransaction);
            }

            // ШАГ 4: Вертикальные размеры СПРАВА (изолированы — дефектная грань на 15-этажке никогда не откатит разрез!)
            if (settings.AddVerticalDimensions && gostDimType != null)
            {
                RunIsolatedStep(doc, $"Вертикальные размеры разреза «{sec.Name}»", () =>
                {
                    (int addedV, int dupV) = PlaceVerticalSectionDimensions(
                        doc, sec, gostDimType, origin, rightDir, upDir, uMax,
                        visibleLevels, zModelMax, foundationBottomZ, groundZ, scaleFt);
                    rep.DimensionsAdded += addedV;
                    rep.DimensionsSkippedDuplicate += dupV;
                }, rep, "Вертикальные размеры", useExistingTransaction);
            }

            // ШАГ 5: Горизонтальные размеры СНИЗУ (строго по параллельным осям)
            if (settings.AddHorizontalAxisDimensions && gostDimType != null && visibleGrids.Count >= 2)
            {
                RunIsolatedStep(doc, $"Горизонтальные размеры разреза «{sec.Name}»", () =>
                {
                    (int addedH, int dupH) = PlaceHorizontalAxisDimensions(
                        doc, sec, gostDimType, origin, rightDir, upDir, viewDir, visibleGrids, groundZ, scaleFt);
                    rep.DimensionsAdded += addedH;
                    rep.DimensionsSkippedDuplicate += dupH;
                }, rep, "Горизонтальные размеры осей", useExistingTransaction);
            }

            // ШАГ 6: Подписи помещений (нативный RoomTag только для реально рассечённых помещений, либо текстовый fallback)
            if (settings.TagRooms)
            {
                RunIsolatedStep(doc, $"Подписи помещений разреза «{sec.Name}»", () =>
                {
                    (int tagsAdded, int notesAdded) = TagRoomsInSection(
                        doc, sec, roomTagSymbol, bodyTextType, origin, rightDir, upDir, viewDir, uMin, uMax, scaleFt);
                    rep.RoomTagsAdded = tagsAdded;
                    rep.RoomNotesFallbackAdded = notesAdded;
                }, rep, "Марки помещений", useExistingTransaction);
            }

            // ШАГ 7: Многослойные выноски конструкций (наружная стена, кровля, пол 1-го этажа)
            if (settings.AddMultilayerCallouts && bodyTextType != null)
            {
                RunIsolatedStep(doc, $"Выноски конструкций разреза «{sec.Name}»", () =>
                {
                    rep.MultilayerCalloutsAdded = PlaceMultilayerConstructionCallouts(
                        doc, sec, origin, rightDir, upDir, uMin, uMax, groundZ, zModelMax,
                        modelCallouts, scaleFt, titleTextType ?? bodyTextType, bodyTextType, thinStyle,
                        out double calloutMaxU, out double calloutMaxV, out double calloutMinV);

                    double marginFt = 6.0 * scaleFt;
                    ExpandSectionCropBoxSafely(
                        sec,
                        reqMinX: null,
                        reqMaxX: calloutMaxU + marginFt,
                        reqMinY: calloutMinV - marginFt,
                        reqMaxY: calloutMaxV + marginFt);
                }, rep, "Выноски составов конструкций", useExistingTransaction);
            }

            // ШАГ 8: Маркировка колонн (К-1) и ригелей (Р-1) по ГОСТ 21.501-2018
            if (settings.MarkColumnsAndBeams && bodyTextType != null)
            {
                RunIsolatedStep(doc, $"Маркировка колонн и ригелей разреза «{sec.Name}»", () =>
                {
                    doc.Regenerate();
                    (int colMarks, int beamMarks) = MarkColumnsAndBeamsInSection(
                        doc, sec, origin, rightDir, upDir, viewDir, uMin, uMax, groundZ, zModelMax,
                        scaleFt, structMarkTextType ?? titleTextType ?? bodyTextType, bodyTextType,
                        thinStyle, wideStyle, settings, structMarks);
                    rep.ColumnMarksAdded = colMarks;
                    rep.BeamMarksAdded = beamMarks;
                }, rep, "Марки колонн и ригелей", useExistingTransaction);
            }

            // ШАГ 9: Центрирование на листе БЕЗ изменения масштаба и БЕЗ пересечения штампа
            if (settings.CenterOnSheetWithoutChangingScale)
            {
                RunIsolatedStep(doc, $"Центрирование разреза «{sec.Name}» на листе", () =>
                {
                    rep.CenteredOnSheet = CenterSectionViewportOnSheet(doc, sec, modelCallouts);
                }, rep, "Центрирование на листе", useExistingTransaction);
            }

            return true;
        }

        private static void ExpandSectionCropBoxSafely(
            ViewSection sec,
            double? reqMinX,
            double? reqMaxX,
            double? reqMinY,
            double? reqMaxY)
        {
            try
            {
                BoundingBoxXYZ? cbNow = sec.CropBox;
                if (cbNow == null) return;

                double newMinX = reqMinX.HasValue ? Math.Min(cbNow.Min.X, reqMinX.Value) : cbNow.Min.X;
                double newMaxX = reqMaxX.HasValue ? Math.Max(cbNow.Max.X, reqMaxX.Value) : cbNow.Max.X;
                double newMinY = reqMinY.HasValue ? Math.Min(cbNow.Min.Y, reqMinY.Value) : cbNow.Min.Y;
                double newMaxY = reqMaxY.HasValue ? Math.Max(cbNow.Max.Y, reqMaxY.Value) : cbNow.Max.Y;

                if (newMinX < cbNow.Min.X - 1e-4 || newMaxX > cbNow.Max.X + 1e-4 ||
                    newMinY < cbNow.Min.Y - 1e-4 || newMaxY > cbNow.Max.Y + 1e-4)
                {
                    sec.CropBox = new BoundingBoxXYZ
                    {
                        Transform = cbNow.Transform,
                        Min = new XYZ(newMinX, newMinY, cbNow.Min.Z),
                        Max = new XYZ(newMaxX, newMaxY, cbNow.Max.Z)
                    };
                }
            }
            catch { }
        }

        #endregion

        #region А. Шаблон вида «АР Разрез ЭП», переопределения графики и штриховки материалов

        private static View? GetOrCreateSectionViewTemplate(
            Document doc,
            ViewSection sampleSection,
            SectionGostSettings settings,
            List<string> createdLog)
        {
            View? existing = new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .FirstOrDefault(v => v.IsTemplate &&
                                     v.ViewType == ViewType.Section &&
                                     v.Name.Equals(settings.ViewTemplateName, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                ConfigureSectionTemplateSettings(doc, existing, settings);
                return existing;
            }

            try
            {
                // Создаём шаблон вида через View.CreateViewTemplate() на базе разреза
                ElementId prevTpl = sampleSection.ViewTemplateId;
                if (prevTpl != ElementId.InvalidElementId)
                {
                    try { sampleSection.ViewTemplateId = ElementId.InvalidElementId; } catch { }
                }

                ApplyDirectViewGraphics(doc, sampleSection, settings);
                View created = sampleSection.CreateViewTemplate();
                try { created.Name = settings.ViewTemplateName; } catch { }

                // Возвращаем исходный шаблон (если был), чтобы не оставлять сырые переопределения при сбое отдельного шага
                if (prevTpl != ElementId.InvalidElementId)
                {
                    try { sampleSection.ViewTemplateId = prevTpl; } catch { }
                }

                ConfigureSectionTemplateSettings(doc, created, settings);
                createdLog.Add($"Создан шаблон вида «{created.Name}»");
                return created;
            }
            catch
            {
                return null;
            }
        }

        private static void ConfigureSectionTemplateSettings(
            Document doc,
            View template,
            SectionGostSettings settings)
        {
            ApplyDirectViewGraphics(doc, template, settings);

            // Исключаем Far Clip Offset, Масштаб и Scope Box из жёсткого контроля шаблона,
            // чтобы каждый разрез (в т.ч. высотное здание в М 1:200 / 1:250) сохранял свою глубину и масштаб!
            try
            {
                ICollection<ElementId> nonControlled = template.GetNonControlledTemplateParameterIds();
                HashSet<ElementId> updated = [.. nonControlled];
                BuiltInParameter[] freeParams =
                [
                    BuiltInParameter.VIEWER_BOUND_OFFSET_FAR,
                    BuiltInParameter.VIEWER_BOUND_ACTIVE_FAR,
                    BuiltInParameter.VIEW_SCALE_PULLDOWN_METRIC,
                    BuiltInParameter.VIEW_SCALE,
                    BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP
                ];
                foreach (BuiltInParameter bip in freeParams)
                {
                    Parameter? p = template.get_Parameter(bip);
                    if (p != null) updated.Add(p.Id);
                }
                template.SetNonControlledTemplateParameterIds(updated);
            }
            catch { }
        }

        private static void ApplyDirectViewGraphics(Document doc, View view, SectionGostSettings settings)
        {
            try { view.Scale = settings.Scale; } catch { }
            try
            {
                view.DetailLevel = settings.DetailMode == SectionDetailMode.Medium
                    ? ViewDetailLevel.Medium
                    : ViewDetailLevel.Fine;
            }
            catch { }
            try { view.DisplayStyle = DisplayStyle.HLR; } catch { }
            try { view.SetBackground(null); } catch { }
            try { view.SunAndShadowSettings.Visible = false; } catch { }

            // 1. Включаем нужные для ГОСТ-разреза категории
            BuiltInCategory[] requiredVisibleCats =
            [
                BuiltInCategory.OST_Grids,
                BuiltInCategory.OST_Dimensions,
                BuiltInCategory.OST_SpotElevations,
                BuiltInCategory.OST_RoomTags,
                BuiltInCategory.OST_StructuralFoundation,
                BuiltInCategory.OST_StructuralColumns,
                BuiltInCategory.OST_StructuralFraming
            ];

            foreach (BuiltInCategory cat in requiredVisibleCats)
            {
                try
                {
                    ElementId id = new ElementId(cat);
                    if (view.CanCategoryBeHidden(id) && view.GetCategoryHidden(id))
                        view.SetCategoryHidden(id, false);
                }
                catch { }
            }

            // 2. Скрываем лишние категории: линии уровней/этажей (вместо них ставятся высотные отметки ГОСТ!),
            //    мебель, границы помещений, маркеры других разрезов/фасадов, генплан
            BuiltInCategory[] hiddenCats =
            [
                BuiltInCategory.OST_Levels,
                BuiltInCategory.OST_Furniture,
                BuiltInCategory.OST_FurnitureSystems,
                BuiltInCategory.OST_RoomSeparationLines,
                BuiltInCategory.OST_Sections,
                BuiltInCategory.OST_Elev,
                BuiltInCategory.OST_ElevationMarks,
                BuiltInCategory.OST_Callouts,
                BuiltInCategory.OST_Cameras,
                BuiltInCategory.OST_CLines,
                BuiltInCategory.OST_VolumeOfInterest,
                BuiltInCategory.OST_SharedBasePoint,
                BuiltInCategory.OST_ProjectBasePoint,
                BuiltInCategory.OST_Site,
                BuiltInCategory.OST_Planting,
                BuiltInCategory.OST_Toposolid,
                BuiltInCategory.OST_Topography
            ];

            foreach (BuiltInCategory cat in hiddenCats)
            {
                try
                {
                    ElementId id = new ElementId(cat);
                    if (view.CanCategoryBeHidden(id))
                        view.SetCategoryHidden(id, true);
                }
                catch { }
            }

            // 3. Переопределения графики разреза (архитектурный стиль):
            //    А) ТОЛЬКО колонны и ригели — сплошная ЧЁРНАЯ заливка (Solid Fill, RGB 0,0,0), чтобы несущий каркас чётко читался.
            //    Б) Полы (перекрытия), кровля и потолок — сплошная СЕРАЯ заливка (Solid Fill, RGB 155,155,155) с полупрозрачностью,
            //       чтобы не сливаться с чёрными ригелями и колоннами.
            //    В) Стены и фундамент — без сплошной чёрной заливки (жирный чёрный контур сечения + штриховка материала по ГОСТ).
            //    Г) Ограждения, двери, окна, лестницы — тонкие серые линии второго плана.
            Color pureBlack = new Color(0, 0, 0);
            Color roofGrayFill = new Color(155, 155, 155);
            Color roofGrayLine = new Color(75, 75, 75);
            Color backgroundGrayLine = new Color(130, 130, 130);

            FillPatternElement? patSolid = new FilteredElementCollector(doc)
                .OfClass(typeof(FillPatternElement))
                .Cast<FillPatternElement>()
                .FirstOrDefault(fp =>
                {
                    try { return fp.GetFillPattern().IsSolidFill; }
                    catch { return false; }
                });

            // 3.1. Стены и фундамент — чистый жирный чёрный контур сечения без сплошной чёрной заливки
            //      (сохраняется нормативная штриховка материала по ГОСТ, не перебивая чёрные колонны и ригели!)
            OverrideGraphicSettings wallFoundCutOgs = new OverrideGraphicSettings();
            wallFoundCutOgs.SetCutLineWeight(4);
            wallFoundCutOgs.SetCutLineColor(pureBlack);
            wallFoundCutOgs.SetProjectionLineWeight(1);
            wallFoundCutOgs.SetProjectionLineColor(backgroundGrayLine);

            BuiltInCategory[] contourOnlyCutCats =
            [
                BuiltInCategory.OST_Walls,
                BuiltInCategory.OST_StructuralFoundation
            ];

            foreach (BuiltInCategory cat in contourOnlyCutCats)
            {
                try
                {
                    ElementId id = new ElementId(cat);
                    if (view.IsCategoryOverridable(id))
                        view.SetCategoryOverrides(id, wallFoundCutOgs);
                }
                catch { }
            }

            // 3.2. Колонны и ригели — ЕДИНСТВЕННЫЕ категории со сплошной ЧЁРНОЙ заливкой (Cut + Surface),
            //      чтобы весь несущий каркас колонн и ригелей в разрезе контрастно выделялся!
            OverrideGraphicSettings solidBlackFullOgs = new OverrideGraphicSettings();
            solidBlackFullOgs.SetCutLineWeight(4);
            solidBlackFullOgs.SetCutLineColor(pureBlack);
            solidBlackFullOgs.SetProjectionLineWeight(2);
            solidBlackFullOgs.SetProjectionLineColor(pureBlack);
            if (patSolid != null)
            {
                solidBlackFullOgs.SetCutForegroundPatternId(patSolid.Id);
                solidBlackFullOgs.SetCutForegroundPatternColor(pureBlack);
                solidBlackFullOgs.SetCutForegroundPatternVisible(true);
                solidBlackFullOgs.SetCutBackgroundPatternId(patSolid.Id);
                solidBlackFullOgs.SetCutBackgroundPatternColor(pureBlack);
                solidBlackFullOgs.SetCutBackgroundPatternVisible(true);

                solidBlackFullOgs.SetSurfaceForegroundPatternId(patSolid.Id);
                solidBlackFullOgs.SetSurfaceForegroundPatternColor(pureBlack);
                solidBlackFullOgs.SetSurfaceForegroundPatternVisible(true);
                solidBlackFullOgs.SetSurfaceBackgroundPatternId(patSolid.Id);
                solidBlackFullOgs.SetSurfaceBackgroundPatternColor(pureBlack);
                solidBlackFullOgs.SetSurfaceBackgroundPatternVisible(true);
            }

            BuiltInCategory[] blackFullCats =
            [
                BuiltInCategory.OST_StructuralFraming,
                BuiltInCategory.OST_StructuralColumns,
                BuiltInCategory.OST_Columns
            ];

            foreach (BuiltInCategory cat in blackFullCats)
            {
                try
                {
                    ElementId id = new ElementId(cat);
                    if (view.IsCategoryOverridable(id))
                        view.SetCategoryOverrides(id, solidBlackFullOgs);
                }
                catch { }
            }

            // 3.3. Полы (перекрытия), кровля и потолок — сплошная СЕРАЯ заливка (Solid Fill, RGB 155,155,155) с лёгкой прозрачностью,
            //      чтобы плиты и кровля аккуратно отделялись серым и не перекрывали чёрные ригели и колонны!
            OverrideGraphicSettings solidGraySlabRoofOgs = new OverrideGraphicSettings();
            solidGraySlabRoofOgs.SetCutLineWeight(2);
            solidGraySlabRoofOgs.SetCutLineColor(roofGrayLine);
            solidGraySlabRoofOgs.SetProjectionLineWeight(1);
            solidGraySlabRoofOgs.SetProjectionLineColor(backgroundGrayLine);
            if (patSolid != null)
            {
                solidGraySlabRoofOgs.SetCutForegroundPatternId(patSolid.Id);
                solidGraySlabRoofOgs.SetCutForegroundPatternColor(roofGrayFill);
                solidGraySlabRoofOgs.SetCutForegroundPatternVisible(true);
                solidGraySlabRoofOgs.SetCutBackgroundPatternId(patSolid.Id);
                solidGraySlabRoofOgs.SetCutBackgroundPatternColor(roofGrayFill);
                solidGraySlabRoofOgs.SetCutBackgroundPatternVisible(true);
            }
            solidGraySlabRoofOgs.SetSurfaceTransparency(35);

            foreach (BuiltInCategory cat in new[] { BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Ceilings })
            {
                try
                {
                    ElementId id = new ElementId(cat);
                    if (view.IsCategoryOverridable(id))
                        view.SetCategoryOverrides(id, solidGraySlabRoofOgs);
                }
                catch { }
            }

            // 3.4. Второстепенные элементы (ограждения на кровле, лестницы, двери, окна, софиты/карнизы) — тонкие серые линии
            OverrideGraphicSettings subtleGrayLineOgs = new OverrideGraphicSettings();
            subtleGrayLineOgs.SetCutLineWeight(1);
            subtleGrayLineOgs.SetCutLineColor(backgroundGrayLine);
            subtleGrayLineOgs.SetProjectionLineWeight(1);
            subtleGrayLineOgs.SetProjectionLineColor(backgroundGrayLine);
            subtleGrayLineOgs.SetHalftone(true);

            BuiltInCategory[] subtleGrayCats =
            [
                BuiltInCategory.OST_StairsRailing,
                BuiltInCategory.OST_RoofSoffit,
                BuiltInCategory.OST_Fascia,
                BuiltInCategory.OST_Gutter,
                BuiltInCategory.OST_Stairs,
                BuiltInCategory.OST_Doors,
                BuiltInCategory.OST_Windows
            ];

            foreach (BuiltInCategory cat in subtleGrayCats)
            {
                try
                {
                    ElementId id = new ElementId(cat);
                    if (view.IsCategoryOverridable(id))
                        view.SetCategoryOverrides(id, subtleGrayLineOgs);
                }
                catch { }
            }
        }

        /// <summary>
        /// Переопределяет графику плиты пола 1-го этажа в разрезе в сплошной ЧЁРНЫЙ цвет (RGB 0,0,0)
        /// наравне с колоннами и ригелями, оставляя все вышележащие перекрытия (2-й этаж и выше) серыми.
        /// </summary>
        internal static void ApplyBlackFirstFloorSlabOverrides(Document doc, View sec, double? knownGroundZ = null)
        {
            try
            {
                FillPatternElement? patSolid = new FilteredElementCollector(doc)
                    .OfClass(typeof(FillPatternElement))
                    .Cast<FillPatternElement>()
                    .FirstOrDefault(fp =>
                    {
                        try { return fp.GetFillPattern().IsSolidFill; }
                        catch { return false; }
                    });

                if (patSolid == null) return;

                double refFirstFloorZ;
                Level? firstLevel = new FilteredElementCollector(doc)
                    .OfClass(typeof(Level))
                    .Cast<Level>()
                    .Where(l =>
                    {
                        string n = l.Name ?? string.Empty;
                        return !n.StartsWith("ГП", StringComparison.OrdinalIgnoreCase) &&
                               !n.Contains("Генплан", StringComparison.OrdinalIgnoreCase) &&
                               !n.Contains("Site", StringComparison.OrdinalIgnoreCase) &&
                               !n.Contains("Топо", StringComparison.OrdinalIgnoreCase);
                    })
                    .OrderBy(l => Math.Abs(l.Elevation))
                    .ThenBy(l => l.Elevation)
                    .FirstOrDefault();

                if (knownGroundZ.HasValue)
                {
                    refFirstFloorZ = knownGroundZ.Value;
                }
                else if (firstLevel != null)
                {
                    refFirstFloorZ = firstLevel.Elevation;
                }
                else
                {
                    refFirstFloorZ = 0.0;
                }

                Color pureBlack = new Color(0, 0, 0);
                OverrideGraphicSettings blackFloor1Ogs = new OverrideGraphicSettings();
                blackFloor1Ogs.SetCutLineWeight(4);
                blackFloor1Ogs.SetCutLineColor(pureBlack);
                blackFloor1Ogs.SetProjectionLineWeight(1);
                blackFloor1Ogs.SetProjectionLineColor(pureBlack);
                blackFloor1Ogs.SetCutForegroundPatternId(patSolid.Id);
                blackFloor1Ogs.SetCutForegroundPatternColor(pureBlack);
                blackFloor1Ogs.SetCutForegroundPatternVisible(true);
                blackFloor1Ogs.SetCutBackgroundPatternId(patSolid.Id);
                blackFloor1Ogs.SetCutBackgroundPatternColor(pureBlack);
                blackFloor1Ogs.SetCutBackgroundPatternVisible(true);
                blackFloor1Ogs.SetSurfaceTransparency(0);

                double zTol = MmToFeet(800.0);

                foreach (Element f in new FilteredElementCollector(doc, sec.Id)
                    .OfCategory(BuiltInCategory.OST_Floors)
                    .WhereElementIsNotElementType())
                {
                    if (SheetLayoutEngine.IsSitePlanElement(doc, f)) continue;

                    bool isFirstFloor = false;
                    if (firstLevel != null && f.LevelId == firstLevel.Id)
                    {
                        double hOff = f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.AsDouble() ?? 0.0;
                        if (Math.Abs((firstLevel.Elevation + hOff) - refFirstFloorZ) <= zTol)
                        {
                            isFirstFloor = true;
                        }
                    }

                    if (!isFirstFloor)
                    {
                        BoundingBoxXYZ? bb = f.get_BoundingBox(null);
                        if (bb != null && Math.Abs(bb.Max.Z - refFirstFloorZ) <= zTol)
                        {
                            isFirstFloor = true;
                        }
                    }

                    if (isFirstFloor)
                    {
                        try { sec.SetElementOverrides(f.Id, blackFloor1Ogs); } catch { }
                    }
                }
            }
            catch { }
        }

        private static void ResetPreviousSectionElementOverrides(Document doc, ViewSection sec)
        {
            try
            {
                OverrideGraphicSettings resetOgs = new OverrideGraphicSettings();
                ElementFilter filter = new LogicalOrFilter(new List<ElementFilter>
                {
                    new ElementCategoryFilter(BuiltInCategory.OST_Floors),
                    new ElementCategoryFilter(BuiltInCategory.OST_Walls),
                    new ElementCategoryFilter(BuiltInCategory.OST_Roofs),
                    new ElementCategoryFilter(BuiltInCategory.OST_Ceilings),
                    new ElementCategoryFilter(BuiltInCategory.OST_StairsRailing),
                    new ElementCategoryFilter(BuiltInCategory.OST_CurtainWallPanels),
                    new ElementCategoryFilter(BuiltInCategory.OST_CurtainWallMullions),
                    new ElementCategoryFilter(BuiltInCategory.OST_StructuralFraming),
                    new ElementCategoryFilter(BuiltInCategory.OST_StructuralColumns),
                    new ElementCategoryFilter(BuiltInCategory.OST_Columns),
                    new ElementCategoryFilter(BuiltInCategory.OST_GenericModel)
                });

                foreach (Element el in new FilteredElementCollector(doc, sec.Id)
                    .WhereElementIsNotElementType()
                    .WherePasses(filter))
                {
                    try { sec.SetElementOverrides(el.Id, resetOgs); } catch { }
                }
            }
            catch { }
        }

        private static FillPatternElement? GetOrCreateDraftingPattern(
            Document doc,
            string patternName,
            double angleDeg,
            double spacingMm,
            bool isCrosshatch,
            List<string> createdLog)
        {
            FillPatternElement? existing = new FilteredElementCollector(doc)
                .OfClass(typeof(FillPatternElement))
                .Cast<FillPatternElement>()
                .FirstOrDefault(fp => fp.Name.Equals(patternName, StringComparison.OrdinalIgnoreCase));

            if (existing != null) return existing;

            try
            {
                double rad = angleDeg * Math.PI / 180.0;
                double spacingFt = MmToFeet(spacingMm);

                FillPattern fp = new FillPattern(
                    patternName,
                    FillPatternTarget.Drafting,
                    FillPatternHostOrientation.ToView,
                    rad,
                    spacingFt,
                    isCrosshatch ? spacingFt : 0.0);

                FillPatternElement created = FillPatternElement.Create(doc, fp);
                createdLog.Add($"Создана штриховка «{patternName}»");
                return created;
            }
            catch
            {
                return new FilteredElementCollector(doc)
                    .OfClass(typeof(FillPatternElement))
                    .Cast<FillPatternElement>()
                    .FirstOrDefault(fp =>
                    {
                        try { return fp.GetFillPattern().Target == FillPatternTarget.Drafting && !fp.GetFillPattern().IsSolidFill; }
                        catch { return false; }
                    });
            }
        }

        /// <summary>
        /// Назначает штриховку разреза (CutForegroundPatternId) материалам конструкций модели,
        /// у которых штриховка в разрезе не задана (бетон -> диагональ, кирпич -> крест, утеплитель -> утеплитель).
        /// </summary>
        private static int EnsureModelMaterialsHaveCutPatterns(
            Document doc,
            FillPatternElement? patConcrete,
            FillPatternElement? patBrick,
            FillPatternElement? patInsul,
            FillPatternElement? patSteel = null)
        {
            if (patConcrete == null && patBrick == null && patInsul == null && patSteel == null) return 0;

            HashSet<ElementId> usedMatIds = [];

            // Собираем материалы из слоёв типов стен, перекрытий и крыш
            foreach (HostObjAttributes hostType in new FilteredElementCollector(doc)
                .OfClass(typeof(HostObjAttributes))
                .Cast<HostObjAttributes>())
            {
                try
                {
                    CompoundStructure? cs = hostType.GetCompoundStructure();
                    if (cs == null) continue;
                    foreach (CompoundStructureLayer layer in cs.GetLayers())
                    {
                        if (layer.MaterialId != null && layer.MaterialId != ElementId.InvalidElementId)
                            usedMatIds.Add(layer.MaterialId);
                    }
                }
                catch { }
            }

            // Собираем материалы с размещённых колонн, балок, фундаментов и стен
            ElementFilter structCats = new LogicalOrFilter(new List<ElementFilter>
            {
                new ElementCategoryFilter(BuiltInCategory.OST_Walls),
                new ElementCategoryFilter(BuiltInCategory.OST_Floors),
                new ElementCategoryFilter(BuiltInCategory.OST_Roofs),
                new ElementCategoryFilter(BuiltInCategory.OST_StructuralColumns),
                new ElementCategoryFilter(BuiltInCategory.OST_Columns),
                new ElementCategoryFilter(BuiltInCategory.OST_StructuralFraming),
                new ElementCategoryFilter(BuiltInCategory.OST_StructuralFoundation)
            });

            foreach (Element el in new FilteredElementCollector(doc)
                .WhereElementIsNotElementType()
                .WherePasses(structCats))
            {
                try
                {
                    foreach (ElementId mId in el.GetMaterialIds(false))
                    {
                        if (mId != ElementId.InvalidElementId) usedMatIds.Add(mId);
                    }
                }
                catch { }
            }

            int patched = 0;
            foreach (ElementId mId in usedMatIds)
            {
                if (doc.GetElement(mId) is not Material mat) continue;

                string name = (mat.Name ?? string.Empty).ToLowerInvariant();
                if (name.Contains("стекл") || name.Contains("glass") || name.Contains("воздух") || name.Contains("air"))
                    continue;

                if (mat.CutForegroundPatternId != ElementId.InvalidElementId)
                {
                    // Если штриховка уже задана, но была серой/цветной — принудительно делаем её чёрной
                    try { mat.CutForegroundPatternColor = new Color(0, 0, 0); } catch { }
                    continue;
                }

                FillPatternElement? chosen;
                if (name.Contains("утепл") || name.Contains("минват") || name.Contains("вата") ||
                    name.Contains("xps") || name.Contains("пенопол") || name.Contains("insul") || name.Contains("теплоиз"))
                {
                    chosen = patInsul ?? patConcrete;
                }
                else if (name.Contains("сталь") || name.Contains("steel") || name.Contains("метал") ||
                         name.Contains("metal") || name.Contains("алюмин") || name.Contains("alumin") ||
                         name.Contains("прокат") || name.Contains("двутавр"))
                {
                    chosen = patSteel ?? patConcrete;
                }
                else if (name.Contains("кирпич") || name.Contains("brick") || name.Contains("кладк") ||
                         name.Contains("газоблок") || name.Contains("газобетон") || name.Contains("блок") || name.Contains("masonry"))
                {
                    chosen = patBrick ?? patConcrete;
                }
                else
                {
                    chosen = patConcrete ?? patBrick ?? patInsul;
                }

                if (chosen != null)
                {
                    try
                    {
                        mat.CutForegroundPatternId = chosen.Id;
                        mat.CutForegroundPatternColor = new Color(0, 0, 0);
                        patched++;
                    }
                    catch { }
                }
            }

            return patched;
        }

        #endregion

        #region Б. Оси, ступенчатое разведение уровней и SpotElevation («Отметка ГОСТ»)

        private static List<(Grid Grid, double U)> ConfigureNativeGridsInSection(
            Document doc,
            ViewSection sec,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            XYZ viewDir,
            double uMin,
            double uMax,
            double groundZ,
            double roofZ,
            double scaleFt)
        {
            List<Grid> allGrids = new FilteredElementCollector(doc)
                .OfClass(typeof(Grid))
                .Cast<Grid>()
                .Where(g => !g.ViewSpecific)
                .ToList();

            double uPad = MmToFeet(6000.0);
            List<(Grid Grid, double U)> matching = [];
            HashSet<ElementId> keepIds = [];

            foreach (Grid g in allGrids)
            {
                if (GostGridManager.IsExtraUnusedGridName(g.Name)) continue;
                if (g.Curve is not Line gLine) continue;

                XYZ p0 = gLine.GetEndPoint(0);
                XYZ p1 = gLine.GetEndPoint(1);
                XYZ gDir = new XYZ(p1.X - p0.X, p1.Y - p0.Y, 0.0);
                if (gDir.GetLength() < 1e-4) continue;
                gDir = gDir.Normalize();

                // Ось пересекает разрез, если она (почти) перпендикулярна плоскости разреза (параллельна viewDir)
                double dotView = Math.Abs(gDir.DotProduct(viewDir));
                if (dotView < 0.70) continue;

                // Вычисляем точку пересечения прямой оси с плоскостью разреза (через origin, нормаль viewDir)
                double denom = (p1 - p0).DotProduct(viewDir);
                if (Math.Abs(denom) < 1e-5) continue;
                double t = (origin - p0).DotProduct(viewDir) / denom;
                XYZ inter = p0 + (t * (p1 - p0));
                double u = (inter - origin).DotProduct(rightDir);

                if (u >= uMin - uPad && u <= uMax + uPad)
                {
                    matching.Add((g, u));
                }
            }

            matching.Sort((a, b) => a.U.CompareTo(b.U));

            // Оставляем ВСЕ пересекающие оси (исключаем только буквально совпавшие дубликаты < 50 мм)
            List<(Grid Grid, double U)> selected = [];
            double dupTol = MmToFeet(50.0);
            for (int i = 0; i < matching.Count; i++)
            {
                if (selected.Count == 0 || Math.Abs(matching[i].U - selected[^1].U) >= dupTol)
                {
                    selected.Add(matching[i]);
                }
            }

            foreach (var item in selected) keepIds.Add(item.Grid.Id);

            // Показываем нужные оси, скрываем не пересекающие разрез
            List<ElementId> toHide = [];
            List<ElementId> toUnhide = [];
            foreach (Grid g in allGrids)
            {
                if (keepIds.Contains(g.Id))
                {
                    if (g.IsHidden(sec)) toUnhide.Add(g.Id);
                }
                else
                {
                    if (!g.IsHidden(sec) && g.CanBeHidden(sec)) toHide.Add(g.Id);
                }
            }
            if (toUnhide.Count > 0) { try { sec.UnhideElements(toUnhide); } catch { } }
            if (toHide.Count > 0) { try { sec.HideElements(toHide); } catch { } }

            // Выставляем 2D-границы осей: пузырь СТРОГО ВНИЗУ, ниже линии земли и двух цепочек размеров (-25 мм)
            double zBot = groundZ - (25.0 * scaleFt);
            double zTop = Math.Max(roofZ + (6.0 * scaleFt), zBot + MmToFeet(3000.0));
            double minBubbleDist = 9.5 * scaleFt;
            double maxLeaderOffset = 16.0 * scaleFt;
            double lastBubbleU = double.MinValue;
            int staggerRow = 0;

            foreach (var (g, u) in selected)
            {
                try
                {
                    try { g.SetDatumExtentType(DatumEnds.End0, sec, DatumExtentType.ViewSpecific); } catch { }
                    try { g.SetDatumExtentType(DatumEnds.End1, sec, DatumExtentType.ViewSpecific); } catch { }

                    IList<Curve>? curCurves = g.GetCurvesInView(DatumExtentType.ViewSpecific, sec);
                    Line? refLine = curCurves?.FirstOrDefault() as Line;
                    if (refLine != null)
                    {
                        XYZ lp0 = refLine.GetEndPoint(0);
                        XYZ lp1 = refLine.GetEndPoint(1);
                        bool end0IsBottom = lp0.Z <= lp1.Z;
                        XYZ baseXY = new XYZ(lp0.X, lp0.Y, 0.0);

                        XYZ pBot = new XYZ(baseXY.X, baseXY.Y, zBot);
                        XYZ pTop = new XYZ(baseXY.X, baseXY.Y, zTop);
                        if (pBot.DistanceTo(pTop) > 0.5)
                        {
                            Line newLine = end0IsBottom ? Line.CreateBound(pBot, pTop) : Line.CreateBound(pTop, pBot);
                            if (g.IsCurveValidInView(DatumExtentType.ViewSpecific, sec, newLine))
                            {
                                g.SetCurveInView(DatumExtentType.ViewSpecific, sec, newLine);
                            }
                        }

                        DatumEnds botEnd = end0IsBottom ? DatumEnds.End0 : DatumEnds.End1;
                        DatumEnds topEnd = end0IsBottom ? DatumEnds.End1 : DatumEnds.End0;
                        try { g.ShowBubbleInView(botEnd, sec); } catch { }
                        try { g.HideBubbleInView(topEnd, sec); } catch { }

                        // Автоотвод кружка оси, если соседние оси ближе 9.5 мм на листе (с ограничением вылета на крупных зданиях!)
                        if (u - lastBubbleU < minBubbleDist)
                        {
                            double shiftedU = lastBubbleU + minBubbleDist;
                            double du = shiftedU - u;
                            if (du > maxLeaderOffset)
                            {
                                // При плотной сетке 15+ осей сбрасываем каскад на второй нижний ряд, чтобы кружки не улетали вправо
                                staggerRow = (staggerRow + 1) % 2;
                                du = Math.Min(du, maxLeaderOffset);
                            }
                            double extraDrop = staggerRow * (8.5 * scaleFt);
                            try
                            {
                                Leader? leader = g.GetLeader(botEnd, sec) ?? g.AddLeader(botEnd, sec);
                                if (leader != null)
                                {
                                    XYZ anc = leader.Anchor;
                                    leader.Elbow = anc + (du * rightDir) - (((3.0 * scaleFt) + extraDrop) * upDir);
                                    leader.End = anc + (du * rightDir) - (((6.5 * scaleFt) + extraDrop) * upDir);
                                    g.SetLeader(botEnd, sec, leader);
                                    lastBubbleU = u + du;
                                }
                            }
                            catch { lastBubbleU = u; }
                        }
                        else
                        {
                            staggerRow = 0;
                            lastBubbleU = u;
                        }
                    }
                }
                catch { }
            }

            return selected;
        }

        /// <summary>
        /// Скрывает линии и головы уровней/этажей (OST_Levels) на разрезе и возвращает релевантные уровни здания
        /// как ориентиры высот для постановки чистых высотных отметок ГОСТ.
        /// </summary>
        private static List<Level> HideLevelsAndCollectReferenceElevations(
            Document doc,
            ViewSection sec,
            double zModelMin,
            double zModelMax)
        {
            List<Level> allLevels = new FilteredElementCollector(doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .OrderBy(l => l.Elevation)
                .ToList();

            // Гарантированно скрываем категорию OST_Levels на разрезе (чтобы не было линий уровней и подписей этажей)
            try
            {
                ElementId lvlCatId = new ElementId(BuiltInCategory.OST_Levels);
                if (sec.CanCategoryBeHidden(lvlCatId) && !sec.GetCategoryHidden(lvlCatId))
                {
                    sec.SetCategoryHidden(lvlCatId, true);
                }
            }
            catch { }

            List<Level> refLevels = [];
            List<ElementId> toHide = [];

            double minAllowedZ = zModelMin - MmToFeet(4000.0);
            double maxAllowedZ = zModelMax + MmToFeet(2000.0);

            foreach (Level lvl in allLevels)
            {
                try
                {
                    lvl.HideBubbleInView(DatumEnds.End0, sec);
                    lvl.HideBubbleInView(DatumEnds.End1, sec);
                }
                catch { }

                if (!lvl.IsHidden(sec) && lvl.CanBeHidden(sec))
                {
                    toHide.Add(lvl.Id);
                }

                string n = lvl.Name ?? string.Empty;
                bool isSiteLevel = n.StartsWith("ГП", StringComparison.OrdinalIgnoreCase) ||
                                   n.Contains("Генплан", StringComparison.OrdinalIgnoreCase) ||
                                   n.Contains("Site", StringComparison.OrdinalIgnoreCase) ||
                                   n.Contains("Топо", StringComparison.OrdinalIgnoreCase);

                if (!isSiteLevel && lvl.Elevation >= minAllowedZ && lvl.Elevation <= maxAllowedZ)
                {
                    refLevels.Add(lvl);
                }
            }

            if (toHide.Count > 0) { try { sec.HideElements(toHide); } catch { } }
            return refLevels;
        }

        /// <summary>
        /// Ставит на разрезе чистые высотные отметки по ГОСТ 21.501 (стрелка-треугольник + полка с числовой отметкой
        /// в метрах «−0,550», «±0,000», «+4,500», «+8,300» БЕЗ линий уровней и названий этажей)
        /// со ступенчатым разведением близких отметок по горизонтали, чтобы ни одна отметка не накладывалась!
        /// </summary>
        private static int PlaceSectionSpotElevationColumn(
            Document doc,
            ViewSection sec,
            SpotDimensionType? spotType,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double uMax,
            double groundZ,
            double? foundationBottomZ,
            double? foundationTopZ,
            double zModelMax,
            List<Level> refLevels,
            double scaleFt,
            TextNoteType bodyTextType,
            GraphicsStyle? thinStyle,
            SectionGostSettings settings,
            out double leftmostUUsed)
        {
            leftmostUUsed = uMin - (24.0 * scaleFt);
            List<double> rawZs = [];
            bool isTallBuilding = refLevels.Count >= 6 || (zModelMax - groundZ) > MmToFeet(18000.0);

            // 1. Низ и верх фундамента, отметка земли
            if (foundationBottomZ.HasValue) rawZs.Add(foundationBottomZ.Value);
            if (foundationTopZ.HasValue) rawZs.Add(foundationTopZ.Value);
            rawZs.Add(groundZ);

            // 2. Уровни чистых полов / перекрытий и верхние уровни здания
            foreach (Level lvl in refLevels)
            {
                rawZs.Add(lvl.Elevation);
            }

            // 3. Для невысоких зданий — дополнительно берём верх перекрытий/кровель/ограждений;
            //    для многоэтажек (6+ этажей) берём только кровли (иначе 60+ промежуточных плит и перил перегружают чертёж!)
            BuiltInCategory[] extraCats = isTallBuilding
                ? [BuiltInCategory.OST_Roofs]
                : [BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_StairsRailing];

            foreach (BuiltInCategory cat in extraCats)
            {
                foreach (Element el in new FilteredElementCollector(doc, sec.Id)
                    .OfCategory(cat)
                    .WhereElementIsNotElementType())
                {
                    if (SheetLayoutEngine.IsSitePlanElement(doc, el)) continue;
                    BoundingBoxXYZ? bb = el.get_BoundingBox(null);
                    if (bb == null) continue;
                    if (cat == BuiltInCategory.OST_StairsRailing && bb.Max.Z < groundZ + MmToFeet(2400.0)) continue;
                    rawZs.Add(bb.Max.Z);
                }
            }

            rawZs.Add(zModelMax);

            // Сортируем и объединяем совпадающие высоты (на высотных зданиях — шаг склейки 250 мм для читаемости!)
            rawZs.Sort();
            List<double> uniqueZs = [];
            double mergeTolFt = isTallBuilding ? MmToFeet(250.0) : MmToFeet(45.0);
            foreach (double z in rawZs)
            {
                if (uniqueZs.Count == 0 || (z - uniqueZs[^1]) >= mergeTolFt)
                {
                    uniqueZs.Add(z);
                }
            }

            // Существующие нативные SpotDimension на разрезе, чтобы не дублировать
            List<SpotDimension> existingSpots = new FilteredElementCollector(doc, sec.Id)
                .OfClass(typeof(SpotDimension))
                .Cast<SpotDimension>()
                .ToList();

            double baseUMark = uMin - (11.0 * scaleFt);
            double closeTolFt = Math.Max(MmToFeet(settings.CloseLevelThresholdMm), 6.2 * scaleFt);
            double stepHorizFt = Math.Max(settings.CloseLevelStepHorizontalMm, 15.0) * scaleFt;

            const int maxTiers = 4;
            double[] tierLastZ = Enumerable.Repeat(double.MinValue, maxTiers).ToArray();
            int added = 0;

            foreach (double z in uniqueZs)
            {
                if (existingSpots.Any(s => { try { return Math.Abs(s.Origin.Z - z) < MmToFeet(45.0); } catch { return false; } }))
                {
                    continue;
                }

                int chosenTier = 0;
                for (int t = 0; t < maxTiers; t++)
                {
                    if (tierLastZ[t] <= double.MinValue || (z - tierLastZ[t]) >= closeTolFt)
                    {
                        chosenTier = t;
                        break;
                    }
                    chosenTier = t;
                }

                double uTip = baseUMark - (chosenTier * stepHorizFt);
                double vTip = z - origin.Z;
                leftmostUUsed = Math.Min(leftmostUUsed, uTip - (13.0 * scaleFt));

                // Короткая тонкая выносная от края здания до знака высотной отметки (НЕ перечёркивает сам разрез!)
                try
                {
                    XYZ pEdge = origin + ((uMin - (1.5 * scaleFt)) * rightDir) + (vTip * upDir);
                    XYZ pMark = origin + (uTip * rightDir) + (vTip * upDir);
                    if (pEdge.DistanceTo(pMark) > doc.Application.ShortCurveTolerance * 2.0)
                    {
                        DetailCurve lead = doc.Create.NewDetailCurve(sec, Line.CreateBound(pEdge, pMark));
                        TagSectionElement(lead, SectionGostTagPrefix + "MARK");
                        if (thinStyle != null) try { lead.LineStyle = thinStyle; } catch { }
                    }
                }
                catch { }

                // Чистая высотная отметка ГОСТ (стрелка + полка + «+4,500» / «±0,000» / «−0,550», без названий этажей!)
                DrawGostSymbolElevationMark(
                    doc, sec, origin, rightDir, upDir,
                    uTip, vTip,
                    FormatGostMeters(FeetToMeters(z)),
                    scaleFt, bodyTextType.Id, thinStyle, shelfToLeft: true);

                tierLastZ[chosenTier] = z;
                added++;
            }

            _ = spotType;
            _ = uMax;
            return added;
        }

        #endregion

        #region В. Нативные вертикальные и горизонтальные размеры (без дубликатов и нулевых длин)

        private static (int Added, int SkippedDup) PlaceVerticalSectionDimensions(
            Document doc,
            ViewSection sec,
            DimensionType dimType,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMax,
            List<Level> visibleLevels,
            double roofZ,
            double? foundationBottomZ,
            double groundZ,
            double scaleFt)
        {
            int added = 0;
            int skippedDup = 0;
            bool isTallBuilding = visibleLevels.Count >= 6 || (roofZ - groundZ) > MmToFeet(18000.0);

            // Собираем упорядоченные по высоте пары (Z, Reference) напрямую по СТРОГО горизонтальным граням 3D-геометрии
            // (наклонные грани и symbol-ссылки отфильтрованы, чтобы на крупных зданиях никогда не падал NewDimension!)
            List<(double Z, Reference Ref)> refPoints = [];

            if (foundationBottomZ.HasValue)
            {
                (Reference? fBotRef, XYZ? fBotPt) = FindHorizontalFaceReferenceInSection(
                    doc, sec, BuiltInCategory.OST_StructuralFoundation, findTopFace: false);
                if (fBotRef != null && fBotPt != null)
                {
                    refPoints.Add((fBotPt.Z, fBotRef));
                }

                (Reference? fTopRef, XYZ? fTopPt) = FindHorizontalFaceReferenceInSection(
                    doc, sec, BuiltInCategory.OST_StructuralFoundation, findTopFace: true);
                if (fTopRef != null && fTopPt != null)
                {
                    refPoints.Add((fTopPt.Z, fTopRef));
                }
            }

            // Все уникальные верхние строго горизонтальные грани перекрытий, кровель и верха парапетов/стен
            // (OST_StairsRailing НЕ используем: ссылки на внутренний TopRail ломаются на Regenerate с FaultyAtomsCheck и откатывают транзакцию!)
            double mergeTol = isTallBuilding ? MmToFeet(250.0) : MmToFeet(45.0);
            CollectUniqueTopFaceReferencesInSection(doc, sec, BuiltInCategory.OST_Floors, refPoints, mergeTolFt: mergeTol);
            CollectUniqueTopFaceReferencesInSection(doc, sec, BuiltInCategory.OST_Roofs, refPoints, mergeTolFt: mergeTol);

            (Reference? wallTopRef, XYZ? wallTopPt) = FindHorizontalFaceReferenceInSection(
                doc, sec, BuiltInCategory.OST_Walls, findTopFace: true);
            if (wallTopRef != null && wallTopPt != null)
            {
                double maxExistingZ = refPoints.Count > 0 ? refPoints.Max(p => p.Z) : double.MinValue;
                if (refPoints.Count < 2 || wallTopPt.Z > maxExistingZ + mergeTol)
                {
                    refPoints.Add((wallTopPt.Z, wallTopRef));
                }
            }

            // Фильтруем совпадающие по Z, чтобы никогда не создавать размеры нулевой длины!
            refPoints.Sort((a, b) => a.Z.CompareTo(b.Z));
            List<(double Z, Reference Ref)> cleanRefs = [];
            double zeroLenTol = mergeTol;

            foreach (var rp in refPoints)
            {
                if (cleanRefs.Count == 0 || (rp.Z - cleanRefs[^1].Z) >= zeroLenTol)
                {
                    cleanRefs.Add(rp);
                }
            }

            // Для небоскрёбов ограничиваем число сегментов цепочки до 26 (обязательно сохраняя низ, верх и этажные уровни)
            if (cleanRefs.Count > 26)
            {
                List<(double Z, Reference Ref)> thinned = [cleanRefs[0]];
                double minGap = (cleanRefs[^1].Z - cleanRefs[0].Z) / 24.0;
                for (int i = 1; i < cleanRefs.Count - 1; i++)
                {
                    bool nearLevel = visibleLevels.Any(l => Math.Abs(l.Elevation - cleanRefs[i].Z) < MmToFeet(350.0));
                    if (nearLevel || (cleanRefs[i].Z - thinned[^1].Z) >= minGap)
                    {
                        thinned.Add(cleanRefs[i]);
                    }
                }
                if ((cleanRefs[^1].Z - thinned[^1].Z) < MmToFeet(100.0) && thinned.Count > 1)
                {
                    thinned[^1] = cleanRefs[^1];
                }
                else
                {
                    thinned.Add(cleanRefs[^1]);
                }
                cleanRefs = thinned;
            }

            if (cleanRefs.Count < 2) return (0, 0);

            List<Dimension> existingDims = new FilteredElementCollector(doc, sec.Id)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>()
                .Where(d => d is not SpotDimension)
                .ToList();

            double uStep = uMax + (11.0 * scaleFt);
            double uTotal = uMax + (20.0 * scaleFt);
            double vStart = cleanRefs.First().Z - origin.Z;
            double vEnd = cleanRefs.Last().Z - origin.Z;
            if (Math.Abs(vEnd - vStart) < MmToFeet(100.0)) return (0, 0);

            // 1. Вертикальная цепочка промежуточных высот
            Line stepLine = Line.CreateBound(
                origin + (uStep * rightDir) + (vStart * upDir),
                origin + (uStep * rightDir) + (vEnd * upDir));

            if (HasSimilarDimension(existingDims, stepLine, upDir, cleanRefs.Count - 1, scaleFt))
            {
                skippedDup++;
            }
            else
            {
                try
                {
                    ReferenceArray ra = new ReferenceArray();
                    foreach (var rp in cleanRefs) ra.Append(rp.Ref);
                    Dimension d = doc.Create.NewDimension(sec, stepLine, ra, dimType);
                    existingDims.Add(d);
                    added++;
                }
                catch { }
            }

            // 2. Общий вертикальный габарит (если точек >= 3)
            if (cleanRefs.Count >= 3)
            {
                Line totLine = Line.CreateBound(
                    origin + (uTotal * rightDir) + (vStart * upDir),
                    origin + (uTotal * rightDir) + (vEnd * upDir));

                if (HasSimilarDimension(existingDims, totLine, upDir, 1, scaleFt))
                {
                    skippedDup++;
                }
                else
                {
                    try
                    {
                        ReferenceArray raTot = new ReferenceArray();
                        raTot.Append(cleanRefs.First().Ref);
                        raTot.Append(cleanRefs.Last().Ref);
                        Dimension dTot = doc.Create.NewDimension(sec, totLine, raTot, dimType);
                        existingDims.Add(dTot);
                        added++;
                    }
                    catch { }
                }
            }

            return (added, skippedDup);
        }

        private static (int Added, int SkippedDup) PlaceHorizontalAxisDimensions(
            Document doc,
            ViewSection sec,
            DimensionType dimType,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            XYZ viewDir,
            List<(Grid Grid, double U)> visibleGrids,
            double groundZ,
            double scaleFt)
        {
            int added = 0;
            int skippedDup = 0;

            // Включаем в горизонтальный размер ТОЛЬКО строго параллельные и видимые оси (исключаем косые/повернутые оси стилобата!)
            List<(Grid Grid, double U)> clean = [];
            double zeroTol = MmToFeet(15.0);
            XYZ? refGridDir = null;

            foreach (var g in visibleGrids.OrderBy(x => x.U))
            {
                try
                {
                    if (g.Grid.IsHidden(sec)) continue;
                    if (g.Grid.Curve is not Line gLine) continue;
                    XYZ gDir = new XYZ(gLine.Direction.X, gLine.Direction.Y, 0.0);
                    if (gDir.GetLength() < 1e-4) continue;
                    gDir = gDir.Normalize();

                    // Строго перпендикулярно плоскости разреза (параллельно viewDir)
                    if (Math.Abs(gDir.DotProduct(viewDir)) < 0.999) continue;

                    if (refGridDir == null)
                    {
                        refGridDir = gDir;
                    }
                    else if (Math.Abs(gDir.DotProduct(refGridDir)) < 0.9995)
                    {
                        continue;
                    }

                    if (clean.Count == 0 || (g.U - clean[^1].U) >= zeroTol)
                    {
                        clean.Add(g);
                    }
                }
                catch { }
            }

            if (clean.Count < 2) return (0, 0);

            List<Dimension> existingDims = new FilteredElementCollector(doc, sec.Id)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>()
                .Where(d => d is not SpotDimension)
                .ToList();

            double uStart = clean.First().U;
            double uEnd = clean.Last().U;
            if (Math.Abs(uEnd - uStart) < MmToFeet(100.0)) return (0, 0);
            double vStep = (groundZ - origin.Z) - (9.0 * scaleFt);
            double vTotal = (groundZ - origin.Z) - (16.5 * scaleFt);

            // 1. Цепочка межосевых шагов
            Line stepLine = Line.CreateBound(
                origin + (uStart * rightDir) + (vStep * upDir),
                origin + (uEnd * rightDir) + (vStep * upDir));

            if (HasSimilarDimension(existingDims, stepLine, rightDir, clean.Count - 1, scaleFt))
            {
                skippedDup++;
            }
            else
            {
                try
                {
                    ReferenceArray ra = new ReferenceArray();
                    foreach (var g in clean) ra.Append(new Reference(g.Grid));
                    Dimension d = doc.Create.NewDimension(sec, stepLine, ra, dimType);
                    existingDims.Add(d);
                    added++;
                }
                catch { }
            }

            // 2. Общий размер между крайними осями (если >= 3 осей)
            if (clean.Count >= 3)
            {
                Line totLine = Line.CreateBound(
                    origin + (uStart * rightDir) + (vTotal * upDir),
                    origin + (uEnd * rightDir) + (vTotal * upDir));

                if (HasSimilarDimension(existingDims, totLine, rightDir, 1, scaleFt))
                {
                    skippedDup++;
                }
                else
                {
                    try
                    {
                        ReferenceArray raTot = new ReferenceArray();
                        raTot.Append(new Reference(clean.First().Grid));
                        raTot.Append(new Reference(clean.Last().Grid));
                        Dimension dTot = doc.Create.NewDimension(sec, totLine, raTot, dimType);
                        existingDims.Add(dTot);
                        added++;
                    }
                    catch { }
                }
            }

            return (added, skippedDup);
        }

        private static bool HasSimilarDimension(
            List<Dimension> existingDims,
            Line targetLine,
            XYZ axisDir,
            int expectedSegments,
            double scaleFt)
        {
            XYZ targetMid = (targetLine.GetEndPoint(0) + targetLine.GetEndPoint(1)) * 0.5;
            double perpTol = 6.0 * scaleFt;

            foreach (Dimension d in existingDims)
            {
                try
                {
                    if (d.Curve is not Line dLine) continue;
                    if (Math.Abs(dLine.Direction.DotProduct(axisDir)) < 0.98) continue;

                    int segs = d.NumberOfSegments > 0 ? d.NumberOfSegments : 1;
                    if (segs != expectedSegments) continue;

                    XYZ dOrigin = dLine.Origin;
                    XYZ diff = targetMid - dOrigin;
                    double along = diff.DotProduct(axisDir);
                    XYZ perpVec = diff - (along * axisDir);
                    if (perpVec.GetLength() <= perpTol)
                    {
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        #endregion

        #region Г. Подписи помещений (RoomTag / fallback) и многослойные выноски конструкций

        private static (int TagsAdded, int FallbackNotesAdded) TagRoomsInSection(
            Document doc,
            ViewSection sec,
            FamilySymbol? roomTagSymbol,
            TextNoteType? bodyTextType,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            XYZ viewDir,
            double uMin,
            double uMax,
            double scaleFt)
        {
            int tagsAdded = 0;
            int notesAdded = 0;

            // Уже промаркированные на этом разрезе помещения (исключаем дубликаты!)
            HashSet<long> taggedRoomIds = [];
            foreach (IndependentTag tag in new FilteredElementCollector(doc, sec.Id)
                .OfClass(typeof(IndependentTag))
                .Cast<IndependentTag>())
            {
                try
                {
                    foreach (ElementId lid in tag.GetTaggedLocalElementIds())
                    {
                        taggedRoomIds.Add(lid.Value);
                    }
                }
                catch { }
            }

            foreach (RoomTag rt in new FilteredElementCollector(doc, sec.Id)
                .OfCategory(BuiltInCategory.OST_RoomTags)
                .WhereElementIsNotElementType()
                .OfType<RoomTag>())
            {
                if (rt.Room != null) taggedRoomIds.Add(rt.Room.Id.Value);
            }

            // Помещения, реально видимые на этом разрезе и пересекающие секущую плоскость (НЕ сканируем весь 20-этажный проект вслепую!)
            List<(Room Room, double U, double V, XYZ WorldPt, double Area)> cutRooms = [];
            BoundingBoxXYZ? secCb = sec.CropBox;
            XYZ cutPlaneOrigin = secCb != null
                ? secCb.Transform.OfPoint(new XYZ(0.0, 0.0, secCb.Max.Z))
                : origin;
            double depthBehindCut = MmToFeet(2000.0);
            double depthInFront = MmToFeet(300.0);

            foreach (Room room in new FilteredElementCollector(doc, sec.Id)
                .OfCategory(BuiltInCategory.OST_Rooms)
                .WhereElementIsNotElementType()
                .OfType<Room>())
            {
                if (room.Area <= 1e-4) continue;
                if (taggedRoomIds.Contains(room.Id.Value)) continue;

                BoundingBoxXYZ? bb = room.get_BoundingBox(null);
                if (bb == null) continue;

                XYZ[] corners =
                [
                    new XYZ(bb.Min.X, bb.Min.Y, bb.Min.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Min.Z),
                    new XYZ(bb.Max.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Min.X, bb.Max.Y, bb.Min.Z),
                    new XYZ(bb.Min.X, bb.Min.Y, bb.Max.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Max.Z),
                    new XYZ(bb.Max.X, bb.Max.Y, bb.Max.Z), new XYZ(bb.Min.X, bb.Max.Y, bb.Max.Z)
                ];

                double zDepthMin = double.MaxValue, zDepthMax = double.MinValue;
                double rUMin = double.MaxValue, rUMax = double.MinValue;
                foreach (XYZ c in corners)
                {
                    double dz = (c - cutPlaneOrigin).DotProduct(viewDir); // 0 = секущая плоскость, <0 = вглубь разреза
                    double du = (c - origin).DotProduct(rightDir);
                    zDepthMin = Math.Min(zDepthMin, dz);
                    zDepthMax = Math.Max(zDepthMax, dz);
                    rUMin = Math.Min(rUMin, du);
                    rUMax = Math.Max(rUMax, du);
                }

                // Помещение пересекает плоскость разреза (0 в пределах [zDepthMin..zDepthMax] или сразу за резом)
                bool intersectsCut = zDepthMin <= depthInFront && zDepthMax >= -depthBehindCut;
                if (!intersectsCut) continue;

                // Берём реальную точку внутри помещения (приоритетно LocationPoint, иначе центр bbox)
                double zMid = (bb.Min.Z + bb.Max.Z) * 0.5;
                XYZ basePt = (room.Location is LocationPoint lp)
                    ? new XYZ(lp.Point.X, lp.Point.Y, zMid)
                    : new XYZ((bb.Min.X + bb.Max.X) * 0.5, (bb.Min.Y + bb.Max.Y) * 0.5, zMid);

                double uMid = Math.Max(uMin + MmToFeet(300.0), Math.Min(uMax - MmToFeet(300.0), (basePt - origin).DotProduct(rightDir)));
                double vMid = zMid - origin.Z;
                XYZ worldMid = cutPlaneOrigin + ((uMid - ((cutPlaneOrigin - origin).DotProduct(rightDir))) * rightDir) + ((zMid - cutPlaneOrigin.Z) * upDir);

                // Проверяем, что точка марки реально лежит внутри контура помещения (устраняет поток ошибок «Room Tag is outside of its Room»!)
                bool insideRoom = false;
                try { insideRoom = room.IsPointInRoom(worldMid) || room.IsPointInRoom(basePt); } catch { }
                if (!insideRoom) continue;

                XYZ tagPt = worldMid;
                try
                {
                    if (!room.IsPointInRoom(worldMid) && room.IsPointInRoom(basePt))
                    {
                        tagPt = basePt;
                    }
                }
                catch { }

                cutRooms.Add((room, uMid, vMid, tagPt, room.Area));
            }

            // Устраняем наложение подписей соседних помещений на разрезе (и ограничиваем до 36 марок для небоскрёбов!)
            List<(double U, double V)> placedCenters = [];
            double minSepU = 14.0 * scaleFt;
            double minSepV = 6.5 * scaleFt;
            const int maxRoomLabelsPerSection = 36;

            IEnumerable<(Room Room, double U, double V, XYZ WorldPt, double Area)> orderedRooms = cutRooms.Count > maxRoomLabelsPerSection
                ? cutRooms.OrderByDescending(r => r.Area)
                : cutRooms.OrderBy(r => r.V).ThenBy(r => r.U);

            foreach (var item in orderedRooms)
            {
                if (tagsAdded + notesAdded >= maxRoomLabelsPerSection) break;
                if (placedCenters.Any(p => Math.Abs(p.U - item.U) < minSepU && Math.Abs(p.V - item.V) < minSepV))
                    continue;

                bool tagged = false;

                // 1. Пробуем нативный RoomTag (через IndependentTag.Create — работает на ViewSection в Revit 2026!)
                if (roomTagSymbol != null)
                {
                    try
                    {
                        IndependentTag tag = IndependentTag.Create(
                            doc,
                            roomTagSymbol.Id,
                            sec.Id,
                            new Reference(item.Room),
                            addLeader: false,
                            TagOrientation.Horizontal,
                            item.WorldPt);

                        if (tag != null)
                        {
                            tagsAdded++;
                            tagged = true;
                            placedCenters.Add((item.U, item.V));
                        }
                    }
                    catch { }
                }

                // 2. Резервная текстовая подпись «ГОСТ тип А» по параметрам помещения (Номер + Имя)
                if (!tagged && bodyTextType != null)
                {
                    try
                    {
                        string num = item.Room.Number?.Trim() ?? string.Empty;
                        string name = item.Room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()?.Trim() ?? string.Empty;
                        string label = !string.IsNullOrEmpty(num) && !string.IsNullOrEmpty(name)
                            ? $"{num}\n{name}"
                            : (!string.IsNullOrEmpty(name) ? name : num);

                        if (!string.IsNullOrWhiteSpace(label))
                        {
                            TextNoteOptions opts = new TextNoteOptions
                            {
                                TypeId = bodyTextType.Id,
                                HorizontalAlignment = HorizontalTextAlignment.Center
                            };
                            TextNote tn = TextNote.Create(doc, sec.Id, item.WorldPt, label, opts);
                            TagSectionElement(tn, SectionGostTagPrefix + "ROOM_" + item.Room.Id.Value);
                            notesAdded++;
                            placedCenters.Add((item.U, item.V));
                        }
                    }
                    catch { }
                }
            }

            return (tagsAdded, notesAdded);
        }

        private static int PlaceMultilayerConstructionCallouts(
            Document doc,
            ViewSection sec,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double uMax,
            double groundZ,
            double roofZ,
            List<SectionSheetBuilder.ConstructionCallout> callouts,
            double scaleFt,
            TextNoteType headerTextType,
            TextNoteType bodyTextType,
            GraphicsStyle? thinStyle,
            out double maxUUsed,
            out double maxVUsed,
            out double minVUsed)
        {
            int count = 0;
            maxUUsed = uMax;
            maxVUsed = roofZ - origin.Z;
            minVUsed = groundZ - origin.Z;

            SectionSheetBuilder.ConstructionCallout? roof = callouts.FirstOrDefault(c => c.Code.StartsWith("Кр", StringComparison.OrdinalIgnoreCase));
            SectionSheetBuilder.ConstructionCallout? floor = callouts.FirstOrDefault(c => c.Code.Equals("П-1", StringComparison.OrdinalIgnoreCase))
                                                            ?? callouts.FirstOrDefault(c => c.Code.StartsWith("Пр", StringComparison.OrdinalIgnoreCase));
            SectionSheetBuilder.ConstructionCallout? wall = callouts.FirstOrDefault(c => c.Code.StartsWith("Стен", StringComparison.OrdinalIgnoreCase));

            double wallWidthFt = wall != null ? ComputeFlagWidthFt(wall, scaleFt) : 0.0;
            double roofWidthFt = roof != null ? ComputeFlagWidthFt(roof, scaleFt) : 0.0;

            // 1. Выноска состава НАРУЖНОЙ СТЕНЫ (слева сверху над кровлей, без пересечения с уровнями)
            double uWall = uMin + (2.0 * scaleFt);
            if (wall != null && wall.Layers.Count > 0)
            {
                double vWall = (roofZ - origin.Z) + (6.0 * scaleFt);
                XYZ leaderPt = origin + (uMin * rightDir) + (((groundZ + roofZ) * 0.45 - origin.Z) * upDir);
                if (DrawGostMultilayerFlag(doc, sec, origin, rightDir, upDir, uWall, vWall, leaderPt, wall, scaleFt, headerTextType.Id, bodyTextType.Id, thinStyle, pointDown: true, out double wMaxU, out double wMaxV, out double wMinV))
                {
                    maxUUsed = Math.Max(maxUUsed, wMaxU);
                    maxVUsed = Math.Max(maxVUsed, wMaxV);
                    minVUsed = Math.Min(minVUsed, wMinV);
                    count++;
                }
            }

            // 2. Выноска состава КРОВЛИ (сверху по центру/справа от выноски стены — гарантированно без наложения!)
            if (roof != null && roof.Layers.Count > 0)
            {
                double uRoof = wall != null && wall.Layers.Count > 0
                    ? Math.Max(uWall + wallWidthFt + (10.0 * scaleFt), uMin + ((uMax - uMin) * 0.42))
                    : (uMin + ((uMax - uMin) * 0.45));
                double vRoof = (roofZ - origin.Z) + (6.0 * scaleFt);
                double uLeaderRoof = Math.Min(uMax - (4.0 * scaleFt), Math.Max(uMin + (4.0 * scaleFt), uRoof));
                XYZ leaderPt = origin + (uLeaderRoof * rightDir) + ((roofZ - origin.Z) * upDir);
                if (DrawGostMultilayerFlag(doc, sec, origin, rightDir, upDir, uRoof, vRoof, leaderPt, roof, scaleFt, headerTextType.Id, bodyTextType.Id, thinStyle, pointDown: true, out double rMaxU, out double rMaxV, out double rMinV))
                {
                    maxUUsed = Math.Max(maxUUsed, rMaxU);
                    maxVUsed = Math.Max(maxVUsed, rMaxV);
                    minVUsed = Math.Min(minVUsed, rMinV);
                    count++;
                }
            }

            // 3. Выноска состава ПОЛА 1-ГО ЭТАЖА (справа от вертикальной цепочки размеров и отметок уровней,
            //    с короткой выноской к плите пола 1-го этажа — CropBox автоматически расширяется под неё!)
            if (floor != null && floor.Layers.Count > 0)
            {
                double uFloor = uMax + (52.0 * scaleFt);
                double vFloor = (groundZ - origin.Z) + (2.0 * scaleFt);
                XYZ leaderPt = origin + ((uMax - Math.Min(MmToFeet(2000.0), (uMax - uMin) * 0.12)) * rightDir) + ((groundZ - origin.Z) * upDir);
                if (DrawGostMultilayerFlag(doc, sec, origin, rightDir, upDir, uFloor, vFloor, leaderPt, floor, scaleFt, headerTextType.Id, bodyTextType.Id, thinStyle, pointDown: true, out double fMaxU, out double fMaxV, out double fMinV))
                {
                    maxUUsed = Math.Max(maxUUsed, fMaxU);
                    maxVUsed = Math.Max(maxVUsed, fMaxV);
                    minVUsed = Math.Min(minVUsed, fMinV);
                    count++;
                }
            }

            return count;
        }

        private static double ComputeFlagWidthFt(SectionSheetBuilder.ConstructionCallout callout, double scaleFt)
        {
            int maxChars = $"{callout.Code}: {callout.Title}".Length;
            foreach (SectionSheetBuilder.LayerItem layer in callout.Layers)
            {
                string text = $"{layer.Number}. {layer.Name} — {layer.ThicknessMm:0} мм";
                if (text.Length > maxChars) maxChars = text.Length;
            }
            double mm = Math.Max(54.0, Math.Min(88.0, (maxChars * 1.65) + 5.0));
            return mm * scaleFt;
        }

        private static bool DrawGostMultilayerFlag(
            Document doc,
            ViewSection sec,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uLeft,
            double vBottom,
            XYZ leaderTarget,
            SectionSheetBuilder.ConstructionCallout callout,
            double scaleFt,
            ElementId headerTextTypeId,
            ElementId bodyTextTypeId,
            GraphicsStyle? thinStyle,
            bool pointDown,
            out double maxU,
            out double maxV,
            out double minV)
        {
            maxU = uLeft;
            maxV = vBottom;
            minV = vBottom;
            try
            {
                int rows = callout.Layers.Count;
                if (rows == 0) return false;

                double widthFt = ComputeFlagWidthFt(callout, scaleFt);
                double rowH = 4.2 * scaleFt;
                double totalH = rows * rowH;
                double vTop = vBottom + totalH;

                maxU = uLeft + widthFt;
                maxV = vTop + (6.0 * scaleFt);
                minV = vBottom;

                XYZ flagBase = origin + (uLeft * rightDir) + (vBottom * upDir);
                XYZ flagTop = origin + (uLeft * rightDir) + (vTop * upDir);

                // Линия-выноска от конструкции к стойке этажерки
                XYZ anchorPt = pointDown ? flagBase : flagTop;
                if (leaderTarget.DistanceTo(anchorPt) > 0.01)
                {
                    DetailCurve leader = doc.Create.NewDetailCurve(sec, Line.CreateBound(leaderTarget, anchorPt));
                    TagSectionElement(leader, SectionGostTagPrefix + "CALLOUT");
                    if (thinStyle != null) try { leader.LineStyle = thinStyle; } catch { }
                }

                // Вертикальная стойка этажерки
                DetailCurve stem = doc.Create.NewDetailCurve(sec, Line.CreateBound(flagBase, flagTop));
                TagSectionElement(stem, SectionGostTagPrefix + "CALLOUT");
                if (thinStyle != null) try { stem.LineStyle = thinStyle; } catch { }

                // Заголовок конструкции (код + название)
                TextNoteOptions hdrOpts = new TextNoteOptions
                {
                    TypeId = headerTextTypeId,
                    HorizontalAlignment = HorizontalTextAlignment.Left
                };
                TextNote hdr = TextNote.Create(
                    doc, sec.Id,
                    origin + ((uLeft + (1.2 * scaleFt)) * rightDir) + ((vTop + (4.2 * scaleFt)) * upDir),
                    $"{callout.Code}: {callout.Title}",
                    hdrOpts);
                TagSectionElement(hdr, SectionGostTagPrefix + "CALLOUT");

                DetailCurve topShelf = doc.Create.NewDetailCurve(sec, Line.CreateBound(flagTop, flagTop + (widthFt * rightDir)));
                TagSectionElement(topShelf, SectionGostTagPrefix + "CALLOUT");
                if (thinStyle != null) try { topShelf.LineStyle = thinStyle; } catch { }

                TextNoteOptions rowOpts = new TextNoteOptions
                {
                    TypeId = bodyTextTypeId,
                    HorizontalAlignment = HorizontalTextAlignment.Left
                };

                double curV = vTop;
                foreach (SectionSheetBuilder.LayerItem layer in callout.Layers)
                {
                    double nextV = curV - rowH;
                    XYZ pL = origin + (uLeft * rightDir) + (nextV * upDir);
                    XYZ pR = pL + (widthFt * rightDir);
                    DetailCurve shelf = doc.Create.NewDetailCurve(sec, Line.CreateBound(pL, pR));
                    TagSectionElement(shelf, SectionGostTagPrefix + "CALLOUT");
                    if (thinStyle != null) try { shelf.LineStyle = thinStyle; } catch { }

                    string text = $"{layer.Number}. {layer.Name} — {layer.ThicknessMm:0} мм";
                    TextNote tn = TextNote.Create(
                        doc, sec.Id,
                        origin + ((uLeft + (1.2 * scaleFt)) * rightDir) + ((nextV + (3.3 * scaleFt)) * upDir),
                        text, rowOpts);
                    TagSectionElement(tn, SectionGostTagPrefix + "CALLOUT");

                    curV = nextV;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        #endregion

        #region Г.3. Маркировка колонн (К-1) и ригелей (Р-1) по ГОСТ 21.501-2018 и ГОСТ Р 21.101-2020 (п. 5.5)

        private sealed record StructuralMarkInfo(string Mark, string SectionSubtitle, double SortAreaFt2);

        private sealed class ProjectedStructuralItem
        {
            public FamilyInstance Element { get; init; } = null!;
            public string Mark { get; init; } = string.Empty;
            public string Subtitle { get; init; } = string.Empty;
            public double UMin { get; init; }
            public double UMax { get; init; }
            public double VMin { get; init; }
            public double VMax { get; init; }
            public double DepthMax { get; init; } // ближе к секущей плоскости = большее значение
            public double UMid => (UMin + UMax) * 0.5;
            public double VMid => (VMin + VMax) * 0.5;
            public double USpan => UMax - UMin;
            public double VSpan => VMax - VMin;
        }

        /// <summary>
        /// Строит единую по проекту карту марок колонн (К-1, К-2...) и ригелей (Р-1, Р-2...) по ГОСТ 21.501-2018 (Табл. 1):
        /// - Нумеруются только фактически размещённые в модели типоразмеры (от большего сечения к меньшему).
        /// - Если у типоразмера уже заполнена «Маркировка типоразмера» (ALL_MODEL_TYPE_MARK), она сохраняется.
        /// - При включённой опции WriteMarksToModelTypes присвоенные марки записываются в ALL_MODEL_TYPE_MARK типоразмера.
        /// </summary>
        private static Dictionary<long, StructuralMarkInfo> BuildProjectStructuralMarkMap(
            Document doc,
            SectionGostSettings settings)
        {
            Dictionary<long, StructuralMarkInfo> map = [];

            AssignCategoryTypeMarks(
                doc,
                [BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns],
                prefix: "К",
                settings.WriteMarksToModelTypes,
                isBeam: false,
                map);

            AssignCategoryTypeMarks(
                doc,
                [BuiltInCategory.OST_StructuralFraming],
                prefix: "Р",
                settings.WriteMarksToModelTypes,
                isBeam: true,
                map);

            return map;
        }

        private static void AssignCategoryTypeMarks(
            Document doc,
            BuiltInCategory[] categories,
            string prefix,
            bool writeToTypeMark,
            bool isBeam,
            Dictionary<long, StructuralMarkInfo> map)
        {
            ElementFilter catFilter = categories.Length == 1
                ? new ElementCategoryFilter(categories[0])
                : new LogicalOrFilter(categories.Select(c => (ElementFilter)new ElementCategoryFilter(c)).ToList());

            // Собираем только реально используемые в проекте типоразмеры
            Dictionary<long, FamilySymbol> usedSymbols = [];
            foreach (FamilyInstance fi in new FilteredElementCollector(doc)
                .OfClass(typeof(FamilyInstance))
                .WherePasses(catFilter)
                .Cast<FamilyInstance>())
            {
                FamilySymbol? sym = fi.Symbol;
                if (sym == null) continue;
                usedSymbols.TryAdd(sym.Id.Value, sym);
            }

            if (usedSymbols.Count == 0) return;

            var entries = usedSymbols.Values
                .Select(sym =>
                {
                    (string subtitle, double areaFt2) = ExtractStructuralSectionInfo(sym, isBeam);
                    string existingMark = (sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString() ?? string.Empty).Trim();
                    return (Sym: sym, ExistingMark: existingMark, Subtitle: subtitle, AreaFt2: areaFt2);
                })
                .OrderByDescending(e => e.AreaFt2)
                .ThenBy(e => e.Sym.FamilyName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => e.Sym.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            HashSet<string> reservedMarks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries)
            {
                if (!string.IsNullOrWhiteSpace(e.ExistingMark) && e.ExistingMark.Length <= 12)
                {
                    reservedMarks.Add(e.ExistingMark);
                }
            }

            int nextIdx = 1;
            foreach (var e in entries)
            {
                string mark;
                bool hasCustom = !string.IsNullOrWhiteSpace(e.ExistingMark) && e.ExistingMark.Length <= 12;
                if (hasCustom)
                {
                    mark = e.ExistingMark;
                }
                else
                {
                    do
                    {
                        mark = $"{prefix}-{nextIdx++}";
                    }
                    while (!reservedMarks.Add(mark));

                    if (writeToTypeMark)
                    {
                        try
                        {
                            Parameter? tm = e.Sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                            if (tm is { IsReadOnly: false }) tm.Set(mark);
                        }
                        catch { }
                    }
                }

                map[e.Sym.Id.Value] = new StructuralMarkInfo(mark, e.Subtitle, e.AreaFt2);
            }
        }

        private static (string Subtitle, double AreaFt2) ExtractStructuralSectionInfo(FamilySymbol sym, bool isBeam)
        {
            double? bFt = ReadFirstDoubleParam(sym,
                [BuiltInParameter.STRUCTURAL_SECTION_COMMON_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM],
                ["b", "bf", "width", "ширина", "adsk_размер_ширина"]);
            double? hFt = ReadFirstDoubleParam(sym,
                [BuiltInParameter.STRUCTURAL_SECTION_COMMON_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM],
                ["h", "d", "depth", "height", "высота", "глубина", "adsk_размер_высота", "adsk_размер_длина"]);
            double? diamFt = ReadFirstDoubleParam(sym,
                [BuiltInParameter.STRUCTURAL_SECTION_COMMON_DIAMETER],
                ["диаметр", "diameter", "d_col"]);

            double areaFt2 = (bFt.HasValue && hFt.HasValue)
                ? bFt.Value * hFt.Value
                : (diamFt.HasValue ? Math.PI * 0.25 * diamFt.Value * diamFt.Value : 0.0);

            string typeName = (sym.Name ?? string.Empty).Trim();

            // Для металлических профилей (двутавры 30Б1, 25Ш1, 30К1, IPE300, HEB200, W310x38.7) сохраняем краткое обозначение профиля
            if (isBeam && !string.IsNullOrEmpty(typeName))
            {
                Match mRu = Regex.Match(typeName, @"\b\d{1,2}[БШКМУбшкму]\d?\b");
                if (mRu.Success)
                {
                    return (mRu.Value.ToUpperInvariant(), areaFt2);
                }

                Match mSteel = Regex.Match(typeName, @"\b(?:W|UB|UC|IPE|HEA|HEB|I)\s*\d+(?:[x×]\d+(?:\.\d+)?)?\b", RegexOptions.IgnoreCase);
                if (mSteel.Success)
                {
                    return (mSteel.Value.Replace(" ", ""), areaFt2);
                }
            }

            if (diamFt.HasValue && (!bFt.HasValue || !hFt.HasValue))
            {
                double dMm = UnitUtils.ConvertFromInternalUnits(diamFt.Value, UnitTypeId.Millimeters);
                if (dMm >= 50.0) return ($"Ø{Math.Round(dMm):0}", areaFt2);
            }

            if (bFt.HasValue && hFt.HasValue)
            {
                double bMm = UnitUtils.ConvertFromInternalUnits(bFt.Value, UnitTypeId.Millimeters);
                double hMm = UnitUtils.ConvertFromInternalUnits(hFt.Value, UnitTypeId.Millimeters);
                if (bMm >= 30.0 && hMm >= 30.0)
                {
                    return ($"{Math.Round(bMm):0}×{Math.Round(hMm):0}", areaFt2);
                }
            }

            // Фоллбэк: ищем габариты вида 400x400 / 300x500 в имени типа
            Match mDim = Regex.Match(typeName, @"(\d{2,4})\s*[x×хXХ]\s*(\d{2,4})");
            if (mDim.Success)
            {
                return ($"{mDim.Groups[1].Value}×{mDim.Groups[2].Value}", areaFt2);
            }

            return (string.Empty, areaFt2);
        }

        private static double? ReadFirstDoubleParam(Element elem, BuiltInParameter[] bips, string[] names)
        {
            foreach (BuiltInParameter bip in bips)
            {
                Parameter? p = elem.get_Parameter(bip);
                if (p is { HasValue: true, StorageType: StorageType.Double })
                {
                    double v = p.AsDouble();
                    if (!double.IsNaN(v) && v > 1e-5) return v;
                }
            }

            foreach (string name in names)
            {
                foreach (Parameter p in elem.Parameters)
                {
                    if (p.StorageType != StorageType.Double || !p.HasValue) continue;
                    if (p.Definition?.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        double v = p.AsDouble();
                        if (!double.IsNaN(v) && v > 1e-5) return v;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Расставляет на разрезе марки колонн (К-1, К-2...) и ригелей (Р-1, Р-2...) строго по
        /// ГОСТ 21.501-2018 (Табл. 1, п. 5.3.4) и ГОСТ Р 21.101-2020 (п. 5.5):
        /// жирная точка Ø1,2 мм на теле конструкции + тонкая наклонная выноска + горизонтальная полка,
        /// над полкой — марка (К-1 / Р-1), под полкой — сечение/профиль, с обходом помещений, лестниц и соседних полок.
        /// </summary>
        private static (int ColumnMarksAdded, int BeamMarksAdded) MarkColumnsAndBeamsInSection(
            Document doc,
            ViewSection sec,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            XYZ viewDir,
            double uMin,
            double uMax,
            double groundZ,
            double roofZ,
            double scaleFt,
            TextNoteType markTextType,
            TextNoteType subTextType,
            GraphicsStyle? thinStyle,
            GraphicsStyle? wideStyle,
            SectionGostSettings settings,
            Dictionary<long, StructuralMarkInfo> structMarks)
        {
            int colMarksAdded = 0;
            int beamMarksAdded = 0;

            double vGround = groundZ - origin.Z;
            double vRoof = roofZ - origin.Z;

            // 1. Собираем занятые зоны на разрезе (помещения, подписи, лестницы, размеры), чтобы полки ни на что не налезали
            List<(double u0, double u1, double v0, double v1)> occupied = CollectOccupiedAnnotationBoxes(
                doc, sec, origin, rightDir, upDir, scaleFt);

            // 2. Собираем и проецируем видимые в разрезе КОЛОННЫ (с дедупликацией по глубине!)
            List<ProjectedStructuralItem> visibleCols = CollectVisibleStructuralItems(
                doc, sec,
                [BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns],
                origin, rightDir, upDir, viewDir,
                uMin - MmToFeet(1000.0), uMax + MmToFeet(1000.0),
                minVSpanFt: MmToFeet(800.0),
                minUSpanFt: 0.0,
                depthSliceFt: MmToFeet(4500.0),
                uBucketFt: MmToFeet(500.0),
                vBucketFt: MmToFeet(1000.0),
                defaultPrefix: "К",
                structMarks);

            // 3. Собираем и проецируем видимые в разрезе РИГЕЛИ / БАЛКИ
            List<ProjectedStructuralItem> allVisibleBeams = CollectVisibleStructuralItems(
                doc, sec,
                [BuiltInCategory.OST_StructuralFraming],
                origin, rightDir, upDir, viewDir,
                uMin - MmToFeet(1000.0), uMax + MmToFeet(1000.0),
                minVSpanFt: MmToFeet(60.0),
                minUSpanFt: 0.0,
                depthSliceFt: MmToFeet(4500.0),
                uBucketFt: MmToFeet(650.0),
                vBucketFt: MmToFeet(320.0),
                defaultPrefix: "Р",
                structMarks);

            List<ProjectedStructuralItem> longBeams = allVisibleBeams
                .Where(b => b.USpan >= MmToFeet(900.0))
                .OrderByDescending(b => b.VMid)
                .ThenBy(b => b.UMid)
                .ToList();

            List<ProjectedStructuralItem> crossBeams = allVisibleBeams
                .Where(b => b.USpan < MmToFeet(900.0))
                .OrderByDescending(b => b.VMid)
                .ThenBy(b => b.UMid)
                .ToList();

            // 4. Сначала маркируем РИГЕЛИ вдоль разреза (в чистой зоне под полкой ригеля по центру/третям пролёта)
            HashSet<string> markedBeamTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<(double U, double V, string Mark)> placedBeamMarks = [];
            double minBeamSepU = 24.0 * scaleFt;
            double minBeamSepV = 12.0 * scaleFt;
            const int maxBeamMarksPerSection = 18;
            const int maxColMarksPerSection = 18;

            foreach (ProjectedStructuralItem b in longBeams)
            {
                if (beamMarksAdded >= maxBeamMarksPerSection && markedBeamTypes.Contains(b.Mark)) continue;
                bool alreadySameNear = placedBeamMarks.Any(p =>
                    p.Mark.Equals(b.Mark, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(p.U - b.UMid) < minBeamSepU &&
                    Math.Abs(p.V - b.VMid) < minBeamSepV);
                if (alreadySameNear) continue;

                // Ограничиваем повторы одинаковых марок в одном ряду (но каждую уникальную марку и каждый ярус отмечаем обязательно!)
                int sameOnTier = placedBeamMarks.Count(p =>
                    p.Mark.Equals(b.Mark, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(p.V - b.VMid) < MmToFeet(400.0));
                if (sameOnTier >= 2) continue;

                string sub = settings.ShowStructuralSectionSizes ? b.Subtitle : string.Empty;
                double[] uFracs = [0.50, 0.35, 0.65, 0.25, 0.75];
                bool placed = false;

                foreach (double frac in uFracs)
                {
                    double uDot = b.UMin + (b.USpan * frac);
                    double vDot = b.VMid;

                    // Приоритетно выводим полку ВНИЗ-ВПРАВО или ВНИЗ-ВЛЕВО от ригеля, затем ВВЕРХ
                    (double du, double dv, bool shelfRight)[] candidates =
                    [
                        ( 4.2 * scaleFt, -5.8 * scaleFt, true),
                        (-4.2 * scaleFt, -5.8 * scaleFt, false),
                        ( 4.2 * scaleFt, -9.5 * scaleFt, true),
                        (-4.2 * scaleFt, -9.5 * scaleFt, false),
                        ( 4.2 * scaleFt,  5.5 * scaleFt, true),
                        (-4.2 * scaleFt,  5.5 * scaleFt, false)
                    ];

                    if (TryPlaceGostStructuralLeader(
                        doc, sec, origin, rightDir, upDir,
                        uDot, vDot, b.Mark, sub, scaleFt,
                        uMin - (12.0 * scaleFt), uMax + (12.0 * scaleFt),
                        vGround + (2.5 * scaleFt), vRoof + (14.0 * scaleFt),
                        candidates, occupied, markTextType.Id, subTextType.Id, thinStyle, wideStyle))
                    {
                        beamMarksAdded++;
                        markedBeamTypes.Add(b.Mark);
                        placedBeamMarks.Add((uDot, vDot, b.Mark));
                        placed = true;
                        break;
                    }
                }

                if (!placed && !markedBeamTypes.Contains(b.Mark))
                {
                    // Если это уникальная марка ригеля — ставим принудительно на лучшей позиции без пропуска
                    double uDot = b.UMid;
                    double vDot = b.VMid;
                    if (DrawGostStructuralLeaderCallout(
                        doc, sec, origin, rightDir, upDir,
                        uDot, vDot, uDot + (4.2 * scaleFt), vDot - (5.8 * scaleFt),
                        shelfRight: true, b.Mark, sub, scaleFt,
                        markTextType.Id, subTextType.Id, thinStyle, wideStyle, out var forcedBox))
                    {
                        occupied.Add(forcedBox);
                        beamMarksAdded++;
                        markedBeamTypes.Add(b.Mark);
                        placedBeamMarks.Add((uDot, vDot, b.Mark));
                    }
                }
            }

            // 4.1. Поперечные ригели (в сечении у колонн): отмечаем уникальные типы и отдельные ярусы
            foreach (ProjectedStructuralItem b in crossBeams)
            {
                if (beamMarksAdded >= maxBeamMarksPerSection && markedBeamTypes.Contains(b.Mark)) continue;
                bool alreadySameOnTier = placedBeamMarks.Any(p =>
                    p.Mark.Equals(b.Mark, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(p.V - b.VMid) < MmToFeet(400.0));
                if (alreadySameOnTier && markedBeamTypes.Contains(b.Mark)) continue;

                string sub = settings.ShowStructuralSectionSizes ? b.Subtitle : string.Empty;
                double uDot = b.UMid;
                double vDot = b.VMid;
                (double du, double dv, bool shelfRight)[] candidates =
                [
                    ( 5.0 * scaleFt, -5.2 * scaleFt, true),
                    (-5.0 * scaleFt, -5.2 * scaleFt, false),
                    ( 5.0 * scaleFt,  5.2 * scaleFt, true),
                    (-5.0 * scaleFt,  5.2 * scaleFt, false)
                ];

                if (TryPlaceGostStructuralLeader(
                    doc, sec, origin, rightDir, upDir,
                    uDot, vDot, b.Mark, sub, scaleFt,
                    uMin - (12.0 * scaleFt), uMax + (12.0 * scaleFt),
                    vGround + (2.5 * scaleFt), vRoof + (14.0 * scaleFt),
                    candidates, occupied, markTextType.Id, subTextType.Id, thinStyle, wideStyle))
                {
                    beamMarksAdded++;
                    markedBeamTypes.Add(b.Mark);
                    placedBeamMarks.Add((uDot, vDot, b.Mark));
                }
            }

            // 5. Маркируем КОЛОННЫ (К-1, К-2...): точка на теле колонны, тонкая наклонная выноска + полка
            HashSet<string> markedColTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<(double U, double V, string Mark)> placedColMarks = [];
            double minColSepU = 22.0 * scaleFt;

            foreach (ProjectedStructuralItem col in visibleCols.OrderBy(c => c.UMid).ThenBy(c => c.VMid))
            {
                if (colMarksAdded >= maxColMarksPerSection && markedColTypes.Contains(col.Mark)) continue;
                bool alreadySameNear = placedColMarks.Any(p =>
                    p.Mark.Equals(col.Mark, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(p.U - col.UMid) < minColSepU &&
                    Math.Abs(p.V - col.VMid) < MmToFeet(1200.0));
                if (alreadySameNear) continue;

                // Не перегружаем один этаж >3 одинаковыми марками колонн (ГОСТ 21.501 п. 5.3.3 — достаточна маркировка характерных и всех уникальных)
                int sameCountOnTier = placedColMarks.Count(p =>
                    p.Mark.Equals(col.Mark, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(p.V - col.VMid) < MmToFeet(1200.0));
                if (sameCountOnTier >= 3) continue;

                string sub = settings.ShowStructuralSectionSizes ? col.Subtitle : string.Empty;
                double[] vFracs = [0.66, 0.50, 0.35, 0.78];
                bool placed = false;

                foreach (double vFrac in vFracs)
                {
                    double uDot = col.UMid;
                    double vDot = col.VMin + (col.VSpan * vFrac);

                    (double du, double dv, bool shelfRight)[] candidates =
                    [
                        ( 4.5 * scaleFt,  4.8 * scaleFt, true),
                        (-4.5 * scaleFt,  4.8 * scaleFt, false),
                        ( 4.5 * scaleFt, -4.8 * scaleFt, true),
                        (-4.5 * scaleFt, -4.8 * scaleFt, false)
                    ];

                    if (TryPlaceGostStructuralLeader(
                        doc, sec, origin, rightDir, upDir,
                        uDot, vDot, col.Mark, sub, scaleFt,
                        uMin - (12.0 * scaleFt), uMax + (12.0 * scaleFt),
                        vGround + (2.5 * scaleFt), vRoof + (12.0 * scaleFt),
                        candidates, occupied, markTextType.Id, subTextType.Id, thinStyle, wideStyle))
                    {
                        colMarksAdded++;
                        markedColTypes.Add(col.Mark);
                        placedColMarks.Add((uDot, vDot, col.Mark));
                        placed = true;
                        break;
                    }
                }

                if (!placed && !markedColTypes.Contains(col.Mark))
                {
                    double uDot = col.UMid;
                    double vDot = col.VMin + (col.VSpan * 0.65);
                    bool goRight = (uDot < (uMin + uMax) * 0.5);
                    if (DrawGostStructuralLeaderCallout(
                        doc, sec, origin, rightDir, upDir,
                        uDot, vDot, uDot + ((goRight ? 4.5 : -4.5) * scaleFt), vDot + (4.8 * scaleFt),
                        shelfRight: goRight, col.Mark, sub, scaleFt,
                        markTextType.Id, subTextType.Id, thinStyle, wideStyle, out var forcedBox))
                    {
                        occupied.Add(forcedBox);
                        colMarksAdded++;
                        markedColTypes.Add(col.Mark);
                        placedColMarks.Add((uDot, vDot, col.Mark));
                    }
                }
            }

            return (colMarksAdded, beamMarksAdded);
        }

        private static List<(double u0, double u1, double v0, double v1)> CollectOccupiedAnnotationBoxes(
            Document doc,
            ViewSection sec,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double scaleFt)
        {
            List<(double u0, double u1, double v0, double v1)> boxes = [];
            double pad = 1.6 * scaleFt;

            void AddElementBox(Element el, double extraPad)
            {
                try
                {
                    BoundingBoxXYZ? bb = el.get_BoundingBox(sec) ?? el.get_BoundingBox(null);
                    if (bb == null) return;
                    ProjectBoxToUV(bb, origin, rightDir, upDir, out double u0, out double u1, out double v0, out double v1);
                    boxes.Add((u0 - extraPad, u1 + extraPad, v0 - extraPad, v1 + extraPad));
                }
                catch { }
            }

            // Помещения (RoomTag), текстовые примечания, размеры и отметки на разрезе
            foreach (Element el in new FilteredElementCollector(doc, sec.Id)
                .WherePasses(new ElementMulticlassFilter(new List<Type>
                {
                    typeof(IndependentTag),
                    typeof(TextNote),
                    typeof(Dimension),
                    typeof(SpotDimension)
                })))
            {
                AddElementBox(el, pad);
            }

            // Лестничные марши — не ставим выноски поверх ступеней
            foreach (Element stair in new FilteredElementCollector(doc, sec.Id)
                .OfCategory(BuiltInCategory.OST_Stairs)
                .WhereElementIsNotElementType())
            {
                AddElementBox(stair, 1.0 * scaleFt);
            }

            return boxes;
        }

        private static List<ProjectedStructuralItem> CollectVisibleStructuralItems(
            Document doc,
            ViewSection sec,
            BuiltInCategory[] categories,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            XYZ viewDir,
            double uBoundMin,
            double uBoundMax,
            double minVSpanFt,
            double minUSpanFt,
            double depthSliceFt,
            double uBucketFt,
            double vBucketFt,
            string defaultPrefix,
            Dictionary<long, StructuralMarkInfo> structMarks)
        {
            ElementFilter catFilter = categories.Length == 1
                ? new ElementCategoryFilter(categories[0])
                : new LogicalOrFilter(categories.Select(c => (ElementFilter)new ElementCategoryFilter(c)).ToList());

            List<ProjectedStructuralItem> raw = [];
            foreach (FamilyInstance fi in new FilteredElementCollector(doc, sec.Id)
                .OfClass(typeof(FamilyInstance))
                .WherePasses(catFilter)
                .Cast<FamilyInstance>())
            {
                BoundingBoxXYZ? bb = fi.get_BoundingBox(sec) ?? fi.get_BoundingBox(null);
                if (bb == null) continue;

                ProjectBoxToUVDepth(bb, origin, rightDir, upDir, viewDir,
                    out double u0, out double u1, out double v0, out double v1, out double dMin, out double dMax);

                double uSpan = u1 - u0;
                double vSpan = v1 - v0;
                if (vSpan < minVSpanFt || uSpan < minUSpanFt) continue;

                double uMid = (u0 + u1) * 0.5;
                if (uMid < uBoundMin || uMid > uBoundMax) continue;

                // Марка элемента: приоритет экземпляра (ALL_MODEL_MARK) -> типоразмера (structMarks) -> авто
                string instMark = (fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? string.Empty).Trim();
                string mark = $"{defaultPrefix}-1";
                string subtitle = string.Empty;

                if (fi.Symbol != null && structMarks.TryGetValue(fi.Symbol.Id.Value, out StructuralMarkInfo? info))
                {
                    mark = info.Mark;
                    subtitle = info.SectionSubtitle;
                }

                if (!string.IsNullOrWhiteSpace(instMark) && instMark.Length <= 10 &&
                    (instMark.StartsWith("К", StringComparison.OrdinalIgnoreCase) ||
                     instMark.StartsWith("Р", StringComparison.OrdinalIgnoreCase) ||
                     instMark.StartsWith("Б", StringComparison.OrdinalIgnoreCase)))
                {
                    mark = instMark;
                }

                raw.Add(new ProjectedStructuralItem
                {
                    Element = fi,
                    Mark = mark,
                    Subtitle = subtitle,
                    UMin = u0,
                    UMax = u1,
                    VMin = v0,
                    VMax = v1,
                    DepthMax = dMax
                });
            }

            if (raw.Count == 0) return [];

            // Оставляем только передний конструктивный план (ближайший к секущей плоскости разреза)
            double frontDepth = raw.Max(r => r.DepthMax);
            double minDepthAllowed = frontDepth - depthSliceFt;

            // Дедуплицируем элементы, проецирующиеся в одну и ту же точку (U, V) на разрезе (берём самый передний!)
            Dictionary<(int UB, int VB), ProjectedStructuralItem> bestByBucket = [];
            foreach (ProjectedStructuralItem item in raw
                .Where(r => r.DepthMax >= minDepthAllowed)
                .OrderByDescending(r => r.DepthMax))
            {
                int ub = (int)Math.Round(item.UMid / uBucketFt);
                int vb = (int)Math.Round(item.VMid / vBucketFt);
                bestByBucket.TryAdd((ub, vb), item);
            }

            return bestByBucket.Values.ToList();
        }

        private static bool TryPlaceGostStructuralLeader(
            Document doc,
            ViewSection sec,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uDot,
            double vDot,
            string markText,
            string subText,
            double scaleFt,
            double uLimitMin,
            double uLimitMax,
            double vLimitMin,
            double vLimitMax,
            (double du, double dv, bool shelfRight)[] candidates,
            List<(double u0, double u1, double v0, double v1)> occupied,
            ElementId markTextTypeId,
            ElementId subTextTypeId,
            GraphicsStyle? thinStyle,
            GraphicsStyle? wideStyle)
        {
            double shelfLenFt = ComputeGostShelfLengthFt(markText, subText, scaleFt);
            double boxAbove = 4.2 * scaleFt;
            double boxBelow = string.IsNullOrWhiteSpace(subText) ? (1.0 * scaleFt) : (4.0 * scaleFt);

            foreach (var (du, dv, shelfRight) in candidates)
            {
                double uElbow = uDot + du;
                double vElbow = vDot + dv;
                double uShelf0 = shelfRight ? uElbow : (uElbow - shelfLenFt);
                double uShelf1 = shelfRight ? (uElbow + shelfLenFt) : uElbow;
                double vBox0 = vElbow - boxBelow;
                double vBox1 = vElbow + boxAbove;

                if (uShelf0 < uLimitMin || uShelf1 > uLimitMax || vBox0 < vLimitMin || vBox1 > vLimitMax)
                    continue;

                bool collides = occupied.Any(b =>
                    uShelf1 >= b.u0 && uShelf0 <= b.u1 &&
                    vBox1 >= b.v0 && vBox0 <= b.v1);

                if (collides) continue;

                if (DrawGostStructuralLeaderCallout(
                    doc, sec, origin, rightDir, upDir,
                    uDot, vDot, uElbow, vElbow, shelfRight,
                    markText, subText, scaleFt,
                    markTextTypeId, subTextTypeId, thinStyle, wideStyle, out var drawnBox))
                {
                    occupied.Add(drawnBox);
                    return true;
                }
            }

            return false;
        }

        private static double ComputeGostShelfLengthFt(string markText, string subText, double scaleFt)
        {
            int chars = Math.Max(markText?.Length ?? 0, subText?.Length ?? 0);
            double mm = Math.Max(9.5, Math.Min(26.0, (chars * 1.9) + 3.2));
            return mm * scaleFt;
        }

        /// <summary>
        /// Вычерчивает эталонную выносную надпись по ГОСТ Р 21.101-2020 (п. 5.5) и ГОСТ 21.501-2018 (п. 5.3.4):
        /// - Жирная точка Ø1,2 мм внутри контура элемента (wideStyle);
        /// - Сплошная тонкая наклонная линия-выноска (thinStyle);
        /// - Сплошная тонкая горизонтальная полка (thinStyle);
        /// - Марка элемента (К-1 / Р-1) над полкой и сечение/профиль под полкой шрифтом ГОСТ тип А.
        /// </summary>
        private static bool DrawGostStructuralLeaderCallout(
            Document doc,
            ViewSection sec,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uDot,
            double vDot,
            double uElbow,
            double vElbow,
            bool shelfRight,
            string markText,
            string subText,
            double scaleFt,
            ElementId markTextTypeId,
            ElementId subTextTypeId,
            GraphicsStyle? thinStyle,
            GraphicsStyle? wideStyle,
            out (double u0, double u1, double v0, double v1) occupiedBox)
        {
            occupiedBox = default;
            try
            {
                double shortTol = doc.Application.ShortCurveTolerance;
                double shelfLenFt = ComputeGostShelfLengthFt(markText, subText, scaleFt);
                XYZ dotPt = origin + (uDot * rightDir) + (vDot * upDir);
                XYZ elbowPt = origin + (uElbow * rightDir) + (vElbow * upDir);
                XYZ shelfEndPt = elbowPt + ((shelfRight ? shelfLenFt : -shelfLenFt) * rightDir);

                // 1. Точка на теле элемента (Ø1,2 мм на листе — 2 полуокружности + внутренняя точка, ГОСТ Р 21.101 п. 5.5.2)
                double rOuter = 0.60 * scaleFt;
                if (rOuter > shortTol * 2.5)
                {
                    foreach (double r in new[] { rOuter, rOuter * 0.45 })
                    {
                        if (r <= shortTol * 2.2) continue;
                        try
                        {
                            Arc a1 = Arc.Create(dotPt, r, 0.0, Math.PI, rightDir, upDir);
                            Arc a2 = Arc.Create(dotPt, r, Math.PI, 2.0 * Math.PI, rightDir, upDir);
                            DetailCurve c1 = doc.Create.NewDetailCurve(sec, a1);
                            DetailCurve c2 = doc.Create.NewDetailCurve(sec, a2);
                            TagSectionElement(c1, SectionGostTagPrefix + "STRUCT_MARK");
                            TagSectionElement(c2, SectionGostTagPrefix + "STRUCT_MARK");
                            if (wideStyle != null)
                            {
                                try { c1.LineStyle = wideStyle; } catch { }
                                try { c2.LineStyle = wideStyle; } catch { }
                            }
                        }
                        catch { }
                    }
                }

                // 2. Наклонная линия-выноска (сплошная тонкая)
                if (dotPt.DistanceTo(elbowPt) > shortTol * 2.0)
                {
                    DetailCurve leader = doc.Create.NewDetailCurve(sec, Line.CreateBound(dotPt, elbowPt));
                    TagSectionElement(leader, SectionGostTagPrefix + "STRUCT_MARK");
                    if (thinStyle != null) try { leader.LineStyle = thinStyle; } catch { }
                }

                // 3. Горизонтальная полка (сплошная тонкая)
                if (elbowPt.DistanceTo(shelfEndPt) > shortTol * 2.0)
                {
                    DetailCurve shelf = doc.Create.NewDetailCurve(sec, Line.CreateBound(elbowPt, shelfEndPt));
                    TagSectionElement(shelf, SectionGostTagPrefix + "STRUCT_MARK");
                    if (thinStyle != null) try { shelf.LineStyle = thinStyle; } catch { }
                }

                // 4. Надпись над полкой — марка (К-1 / Р-1)
                double uShelfLeft = shelfRight ? uElbow : (uElbow - shelfLenFt);
                double uTextLeft = uShelfLeft + (1.0 * scaleFt);
                XYZ markPt = origin + (uTextLeft * rightDir) + ((vElbow + (3.4 * scaleFt)) * upDir);

                TextNote markNote = TextNote.Create(doc, sec.Id, markPt, markText, new TextNoteOptions
                {
                    TypeId = markTextTypeId,
                    HorizontalAlignment = HorizontalTextAlignment.Left
                });
                TagSectionElement(markNote, SectionGostTagPrefix + "STRUCT_MARK");

                // 5. Надпись под полкой — сечение / профиль (например 400×400 или 30Б1)
                if (!string.IsNullOrWhiteSpace(subText))
                {
                    XYZ subPt = origin + (uTextLeft * rightDir) + ((vElbow - (0.6 * scaleFt)) * upDir);
                    TextNote subNote = TextNote.Create(doc, sec.Id, subPt, subText, new TextNoteOptions
                    {
                        TypeId = subTextTypeId,
                        HorizontalAlignment = HorizontalTextAlignment.Left
                    });
                    TagSectionElement(subNote, SectionGostTagPrefix + "STRUCT_MARK");
                }

                double pad = 1.2 * scaleFt;
                double boxBelow = string.IsNullOrWhiteSpace(subText) ? (1.0 * scaleFt) : (3.8 * scaleFt);
                occupiedBox = (
                    Math.Min(uShelfLeft, uDot) - pad,
                    Math.Max(uShelfLeft + shelfLenFt, uDot) + pad,
                    Math.Min(vElbow - boxBelow, vDot) - pad,
                    Math.Max(vElbow + (4.2 * scaleFt), vDot) + pad);

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void ProjectBoxToUV(
            BoundingBoxXYZ bb,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            out double uMin,
            out double uMax,
            out double vMin,
            out double vMax)
        {
            uMin = double.MaxValue; uMax = double.MinValue;
            vMin = double.MaxValue; vMax = double.MinValue;

            double[] xs = [bb.Min.X, bb.Max.X];
            double[] ys = [bb.Min.Y, bb.Max.Y];
            double[] zs = [bb.Min.Z, bb.Max.Z];
            foreach (double x in xs)
            foreach (double y in ys)
            foreach (double z in zs)
            {
                XYZ d = new XYZ(x, y, z) - origin;
                double u = d.DotProduct(rightDir);
                double v = d.DotProduct(upDir);
                if (u < uMin) uMin = u;
                if (u > uMax) uMax = u;
                if (v < vMin) vMin = v;
                if (v > vMax) vMax = v;
            }
        }

        private static void ProjectBoxToUVDepth(
            BoundingBoxXYZ bb,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            XYZ viewDir,
            out double uMin,
            out double uMax,
            out double vMin,
            out double vMax,
            out double dMin,
            out double dMax)
        {
            uMin = double.MaxValue; uMax = double.MinValue;
            vMin = double.MaxValue; vMax = double.MinValue;
            dMin = double.MaxValue; dMax = double.MinValue;

            double[] xs = [bb.Min.X, bb.Max.X];
            double[] ys = [bb.Min.Y, bb.Max.Y];
            double[] zs = [bb.Min.Z, bb.Max.Z];
            foreach (double x in xs)
            foreach (double y in ys)
            foreach (double z in zs)
            {
                XYZ d = new XYZ(x, y, z) - origin;
                double u = d.DotProduct(rightDir);
                double v = d.DotProduct(upDir);
                double dep = d.DotProduct(viewDir);
                if (u < uMin) uMin = u;
                if (u > uMax) uMax = u;
                if (v < vMin) vMin = v;
                if (v > vMax) vMax = v;
                if (dep < dMin) dMin = dep;
                if (dep > dMax) dMax = dep;
            }
        }

        #endregion

        #region Д–Е. Привязка к планам этажей и центрирование на листе без смены масштаба

        private static int EnsureSectionsVisibleOnFloorPlans(
            Document doc,
            List<ViewSection> sections,
            SectionGostSettings settings)
        {
            List<ViewPlan> plans = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .Where(vp => !vp.IsTemplate &&
                             vp.ViewType == ViewType.FloorPlan &&
                             !vp.Name.StartsWith("ГП_", StringComparison.OrdinalIgnoreCase) &&
                             !vp.Name.Contains("Генплан", StringComparison.OrdinalIgnoreCase))
                .ToList();

            ElementId secCatId = new ElementId(BuiltInCategory.OST_Sections);
            int updatedPlans = 0;

            foreach (ViewPlan plan in plans)
            {
                try
                {
                    if (plan.CanCategoryBeHidden(secCatId) && plan.GetCategoryHidden(secCatId))
                    {
                        plan.SetCategoryHidden(secCatId, false);
                    }
                    updatedPlans++;
                }
                catch { }
            }

            foreach (ViewSection sec in sections)
            {
                TrySetCoarserScaleThreshold(sec, settings.HideSectionAtScaleCoarserThan);
                SynchronizeSectionNumberMetadata(doc, sec);
            }

            return updatedPlans;
        }

        private static void TrySetCoarserScaleThreshold(ViewSection sec, int scaleThreshold)
        {
            try
            {
                Parameter? p = sec.get_Parameter(BuiltInParameter.SECTION_COARSER_SCALE_PULLDOWN_METRIC);
                if (p is { IsReadOnly: false })
                {
                    p.Set(scaleThreshold);
                }
            }
            catch { }
        }

        private static void SynchronizeSectionNumberMetadata(Document doc, ViewSection sec)
        {
            try
            {
                string name = sec.Name ?? string.Empty;
                Match m = Regex.Match(name, @"(\d+)\s*[-–—]\s*\1");
                string detNum = m.Success
                    ? m.Groups[1].Value
                    : (Regex.IsMatch(name, @"2|поперечн", RegexOptions.IgnoreCase) ? "2" : "1");

                string gostTitle = SheetLayoutEngine.FormatGostViewTitle(doc, sec, scale: 0);

                // Меняем номер детали на разрезе только если на том же листе нет другого видового экрана с таким же номером
                // (иначе Revit выдаёт отложенную ошибку «Detail Number is already in use» на Commit!)
                bool detailNumberConflict = false;
                try
                {
                    Viewport? myVp = new FilteredElementCollector(doc)
                        .OfClass(typeof(Viewport))
                        .Cast<Viewport>()
                        .FirstOrDefault(v => v.ViewId == sec.Id);
                    if (myVp != null && doc.GetElement(myVp.SheetId) is ViewSheet sh)
                    {
                        foreach (ElementId otherVpId in sh.GetAllViewports())
                        {
                            if (otherVpId == myVp.Id) continue;
                            if (doc.GetElement(otherVpId) is Viewport otherVp)
                            {
                                string otherNum = otherVp.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER)?.AsString() ?? string.Empty;
                                if (otherNum.Equals(detNum, StringComparison.OrdinalIgnoreCase))
                                {
                                    detailNumberConflict = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                catch { }

                if (!detailNumberConflict)
                {
                    Parameter? detParam = sec.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER);
                    if (detParam is { IsReadOnly: false })
                    {
                        detParam.Set(detNum);
                    }
                }

                Parameter? titleParam = sec.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION);
                if (titleParam is { IsReadOnly: false })
                {
                    titleParam.Set(gostTitle);
                }
            }
            catch { }
        }

        /// <summary>
        /// Центрирует видовой экран разреза в рабочей области листа БЕЗ изменения масштаба и БЕЗ пересечения штампа.
        /// </summary>
        private static bool CenterSectionViewportOnSheet(
            Document doc,
            ViewSection sec,
            List<SectionSheetBuilder.ConstructionCallout> modelCallouts)
        {
            try
            {
                Viewport? vp = new FilteredElementCollector(doc)
                    .OfClass(typeof(Viewport))
                    .Cast<Viewport>()
                    .FirstOrDefault(v => v.ViewId == sec.Id);

                if (vp == null) return false;
                if (doc.GetElement(vp.SheetId) is not ViewSheet sheet) return false;

                // Определяем габариты рамки листа (по TitleBlock)
                BoundingBoxXYZ? tbBox = new FilteredElementCollector(doc, sheet.Id)
                    .OfCategory(BuiltInCategory.OST_TitleBlocks)
                    .WhereElementIsNotElementType()
                    .Select(e => e.get_BoundingBox(sheet))
                    .FirstOrDefault(b => b != null);

                if (tbBox == null) return false;

                double leftMargin = MmToFeet(22.0);   // Поле подшивки 20 мм + зазор
                double topMargin = MmToFeet(14.0);    // Верхнее поле + заголовок
                double rightMargin = MmToFeet(145.0); // Место под ведомость конструкций справа
                double bottomMargin = MmToFeet(12.0); // Нижнее поле (штамп справа внизу, в правой колонке 185 мм)

                double workMinX = tbBox.Min.X + leftMargin;
                double workMaxX = tbBox.Max.X - rightMargin;
                double workMinY = tbBox.Min.Y + bottomMargin;
                double workMaxY = tbBox.Max.Y - topMargin;

                // Если лист узкий, расширяем рабочую зону до левой границы штампа (190 мм) с поднятием над штампом (60 мм)
                if (workMaxX - workMinX < MmToFeet(120.0))
                {
                    workMaxX = tbBox.Max.X - MmToFeet(10.0);
                    workMinY = tbBox.Min.Y + MmToFeet(62.0);
                }

                Outline vpOut = vp.GetBoxOutline();
                double vpW = vpOut.MaximumPoint.X - vpOut.MinimumPoint.X;
                double vpH = vpOut.MaximumPoint.Y - vpOut.MinimumPoint.Y;

                // Если вид не пересекает правый штамп при центрировании — центрируем в рабочей зоне
                double targetCx = (workMinX + workMaxX) * 0.5;
                double targetCy = (workMinY + workMaxY) * 0.5;

                // Не допускаем выхода за левую рамку листа
                if (targetCx - (vpW * 0.5) < tbBox.Min.X + MmToFeet(20.0))
                {
                    targetCx = tbBox.Min.X + MmToFeet(20.0) + (vpW * 0.5);
                }

                // Не допускаем пересечения со штампом (правые 190 мм × нижние 60 мм)
                double stampLeftX = tbBox.Max.X - MmToFeet(190.0);
                double stampTopY = tbBox.Min.Y + MmToFeet(62.0);
                if ((targetCx + (vpW * 0.5)) > stampLeftX && (targetCy - (vpH * 0.5)) < stampTopY)
                {
                    targetCy = stampTopY + (vpH * 0.5) + MmToFeet(3.0);
                }

                XYZ curOutlineCenter = new XYZ(
                    (vpOut.MinimumPoint.X + vpOut.MaximumPoint.X) * 0.5,
                    (vpOut.MinimumPoint.Y + vpOut.MaximumPoint.Y) * 0.5,
                    0.0);

                XYZ delta = new XYZ(targetCx, targetCy, 0.0) - curOutlineCenter;
                if (delta.GetLength() > MmToFeet(0.5))
                {
                    vp.SetBoxCenter(vp.GetBoxCenter() + delta);
                }

                // Синхронизируем номер разреза на видовом экране (1 для 1–1, 2 для 2–2),
                // чтобы марка разреза на плане этажа совпадала с названием на листе
                try
                {
                    Match mDet = Regex.Match(sec.Name ?? string.Empty, @"(\d+)\s*[-–—]\s*\1");
                    if (mDet.Success)
                    {
                        Parameter? vpDet = vp.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER);
                        if (vpDet is { IsReadOnly: false })
                        {
                            vpDet.Set(mDet.Groups[1].Value);
                        }
                    }
                }
                catch { }

                // Обновляем надпись заголовка НАД разрезом на листе с точными осями («Разрез 1–1 в осях 1–7 (М 1:75)»)
                SheetLayoutEngine.CreateOrUpdateGostViewTitleNote(doc, sheet, vp, sec, sec.Scale);

                // Обновляем таблицу ведомости конструкций на листе с теми же составами (из CompoundStructure!)
                if (modelCallouts.Count > 0)
                {
                    double rightColLeftX = tbBox.Max.X - MmToFeet(145.0);
                    double startTopY = tbBox.Max.Y - MmToFeet(10.0);
                    SectionSheetBuilder.DrawConstructionCalloutsOnSheet(doc, sheet, rightColLeftX, startTopY, 140.0, modelCallouts);
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        #endregion
        #region Создание / поиск системных типов ГОСТ (Текст, Размеры, Отметки, Уровни)

        private static TextNoteType? GetOrCreateGostTextType(
            Document doc,
            string typeName,
            string fontName,
            double heightMm,
            bool bold,
            List<string> createdLog)
        {
            List<TextNoteType> all = new FilteredElementCollector(doc)
                .OfClass(typeof(TextNoteType))
                .Cast<TextNoteType>()
                .ToList();

            TextNoteType? existing = all.FirstOrDefault(t => t.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                ConfigureTextType(existing, fontName, heightMm, bold);
                return existing;
            }

            TextNoteType? baseType = all.FirstOrDefault();
            if (baseType == null) return null;

            try
            {
                if (baseType.Duplicate(typeName) is TextNoteType created)
                {
                    ConfigureTextType(created, fontName, heightMm, bold);
                    createdLog.Add($"Создан тип текста «{typeName}» ({fontName}, {heightMm:0.#} мм)");
                    return created;
                }
            }
            catch { }

            return baseType;
        }

        private static void ConfigureTextType(TextNoteType t, string fontName, double heightMm, bool bold)
        {
            try { t.get_Parameter(BuiltInParameter.TEXT_FONT)?.Set(fontName); } catch { }
            try { t.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(MmToFeet(heightMm)); } catch { }
            try { t.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE)?.Set(0.85); } catch { }
            try { t.get_Parameter(BuiltInParameter.TEXT_STYLE_BOLD)?.Set(bold ? 1 : 0); } catch { }
            try { t.get_Parameter(BuiltInParameter.TEXT_BACKGROUND)?.Set(1); } catch { } // Прозрачный фон
        }

        private static DimensionType? GetOrCreateGostLinearDimType(
            Document doc,
            string typeName,
            string fontName,
            List<string> createdLog)
        {
            List<DimensionType> all = new FilteredElementCollector(doc)
                .OfClass(typeof(DimensionType))
                .Cast<DimensionType>()
                .Where(d => d.StyleType == DimensionStyleType.Linear)
                .ToList();

            DimensionType? existing = all.FirstOrDefault(d => d.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                ConfigureGostLinearDimType(doc, existing, fontName);
                return existing;
            }

            DimensionType? baseType = all.FirstOrDefault();
            if (baseType == null) return null;

            try
            {
                if (baseType.Duplicate(typeName) is DimensionType created)
                {
                    ConfigureGostLinearDimType(doc, created, fontName);
                    createdLog.Add($"Создан тип размера «{typeName}» (мм, засечка 45°, {fontName})");
                    return created;
                }
            }
            catch { }

            return baseType;
        }

        private static void ConfigureGostLinearDimType(Document doc, DimensionType dt, string fontName)
        {
            try { dt.get_Parameter(BuiltInParameter.TEXT_FONT)?.Set(fontName); } catch { }
            try { dt.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(MmToFeet(2.5)); } catch { }
            try { dt.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE)?.Set(0.85); } catch { }
            try { dt.get_Parameter(BuiltInParameter.DIM_TEXT_BACKGROUND)?.Set(1); } catch { }
            try { dt.get_Parameter(BuiltInParameter.TEXT_DIST_TO_LINE)?.Set(MmToFeet(0.85)); } catch { }
            try { dt.get_Parameter(BuiltInParameter.WITNS_LINE_EXTENSION)?.Set(MmToFeet(2.0)); } catch { }
            try { dt.get_Parameter(BuiltInParameter.WITNS_LINE_GAP_TO_ELT)?.Set(MmToFeet(1.5)); } catch { }
            try { dt.get_Parameter(BuiltInParameter.DIM_LINE_EXTENSION)?.Set(MmToFeet(2.0)); } catch { }
            try { dt.get_Parameter(BuiltInParameter.DIM_STYLE_DIM_LINE_SNAP_DIST)?.Set(MmToFeet(8.0)); } catch { }
            try { dt.get_Parameter(BuiltInParameter.LINE_PEN)?.Set(1); } catch { }
            try { dt.get_Parameter(BuiltInParameter.TICK_MARK_PEN)?.Set(4); } catch { }

            // Засечка 45°
            try
            {
                ElementType? diagTick = new FilteredElementCollector(doc)
                    .OfClass(typeof(ElementType))
                    .Cast<ElementType>()
                    .FirstOrDefault(t =>
                        (t.FamilyName.Equals("Arrowhead", StringComparison.OrdinalIgnoreCase) ||
                         t.FamilyName.Equals("Стрелка", StringComparison.OrdinalIgnoreCase)) &&
                        (t.Name.Contains("Diagonal", StringComparison.OrdinalIgnoreCase) ||
                         t.Name.Contains("Засечк", StringComparison.OrdinalIgnoreCase) ||
                         t.Name.Contains("Диагонал", StringComparison.OrdinalIgnoreCase)));

                if (diagTick != null)
                {
                    dt.get_Parameter(BuiltInParameter.DIM_LEADER_ARROWHEAD)?.Set(diagTick.Id);
                    dt.get_Parameter(BuiltInParameter.DIM_STYLE_INTERIOR_TICK_MARK)?.Set(diagTick.Id);
                }
            }
            catch { }

            // Строго миллиметры независимо от единиц проекта (футы/метры)!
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

        private static SpotDimensionType? GetOrCreateGostSpotElevationType(
            Document doc,
            string typeName,
            string fontName,
            List<string> createdLog)
        {
            List<SpotDimensionType> all = new FilteredElementCollector(doc)
                .OfClass(typeof(SpotDimensionType))
                .Cast<SpotDimensionType>()
                .Where(d => d.StyleType == DimensionStyleType.SpotElevation)
                .ToList();

            SpotDimensionType? existing = all.FirstOrDefault(d => d.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                ConfigureSpotElevationType(existing, fontName);
                return existing;
            }

            SpotDimensionType? baseType = all.FirstOrDefault();
            if (baseType == null) return null;

            try
            {
                if (baseType.Duplicate(typeName) is SpotDimensionType created)
                {
                    ConfigureSpotElevationType(created, fontName);
                    createdLog.Add($"Создан тип высотной отметки «{typeName}» (метры, 3 знака, {fontName})");
                    return created;
                }
            }
            catch { }

            return baseType;
        }

        private static void ConfigureSpotElevationType(SpotDimensionType st, string fontName)
        {
            try { st.get_Parameter(BuiltInParameter.TEXT_FONT)?.Set(fontName); } catch { }
            try { st.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(MmToFeet(2.5)); } catch { }
            try { st.get_Parameter(BuiltInParameter.DIM_TEXT_BACKGROUND)?.Set(1); } catch { }

            // Строго метры с 3 знаками и знаком «+» (+3,600 / ±0,000) независимо от единиц проекта!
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
        }

        private static void ConfigureLevelTypesForGost(Document doc, string fontName)
        {
            // Приводим проектный формат отметок к метрам с 3 знаками (только если проект в мм/футах без метров, аккуратно)
            try
            {
                Units units = doc.GetUnits();
                FormatOptions foElev = units.GetFormatOptions(SpecTypeId.Length);
                // Не ломаем единицы длины проекта! Уровни читают формат проектной длины или формат метки семейства,
                // поэтому настраиваем сам символ уровня (если доступен шрифт) и формат отметок на SpotElevation.
            }
            catch { }
        }

        private static FamilySymbol? ResolveRoomTagSymbol(Document doc, string preferredFullName)
        {
            List<FamilySymbol> all = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_RoomTags)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .ToList();

            if (!string.IsNullOrWhiteSpace(preferredFullName))
            {
                FamilySymbol? exact = all.FirstOrDefault(s =>
                    $"{s.FamilyName} : {s.Name}".Equals(preferredFullName, StringComparison.OrdinalIgnoreCase) ||
                    s.Name.Equals(preferredFullName, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
            }

            return all.FirstOrDefault(s => s.Name.Contains("Номер", StringComparison.OrdinalIgnoreCase))
                   ?? all.FirstOrDefault();
        }

        #endregion

        #region Геометрические вспомогательные функции и очистка

        private static (double uMin, double uMax, double zModelMin, double zModelMax, double? foundBotZ, double? foundTopZ, double groundZ)
            ComputeSectionModelBounds(
                Document doc,
                BoundingBoxXYZ buildingBox,
                XYZ origin,
                XYZ rightDir)
        {
            XYZ[] corners =
            [
                new XYZ(buildingBox.Min.X, buildingBox.Min.Y, buildingBox.Min.Z),
                new XYZ(buildingBox.Max.X, buildingBox.Min.Y, buildingBox.Min.Z),
                new XYZ(buildingBox.Max.X, buildingBox.Max.Y, buildingBox.Min.Z),
                new XYZ(buildingBox.Min.X, buildingBox.Max.Y, buildingBox.Min.Z),
                new XYZ(buildingBox.Min.X, buildingBox.Min.Y, buildingBox.Max.Z),
                new XYZ(buildingBox.Max.X, buildingBox.Min.Y, buildingBox.Max.Z),
                new XYZ(buildingBox.Max.X, buildingBox.Max.Y, buildingBox.Max.Z),
                new XYZ(buildingBox.Min.X, buildingBox.Max.Y, buildingBox.Max.Z)
            ];

            double uMin = corners.Min(c => (c - origin).DotProduct(rightDir));
            double uMax = corners.Max(c => (c - origin).DotProduct(rightDir));
            double zMin = buildingBox.Min.Z;
            double zMax = buildingBox.Max.Z;

            // Ищем фундамент (OST_StructuralFoundation)
            double? foundBotZ = null;
            double? foundTopZ = null;
            try
            {
                foreach (Element f in new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_StructuralFoundation)
                    .WhereElementIsNotElementType())
                {
                    BoundingBoxXYZ? bb = f.get_BoundingBox(null);
                    if (bb == null) continue;
                    foundBotZ = foundBotZ.HasValue ? Math.Min(foundBotZ.Value, bb.Min.Z) : bb.Min.Z;
                    foundTopZ = foundTopZ.HasValue ? Math.Max(foundTopZ.Value, bb.Max.Z) : bb.Max.Z;
                    zMin = Math.Min(zMin, bb.Min.Z);
                }
            }
            catch { }

            // Определяем планировочный уровень земли (-150 мм от 0.000 или низ наружных стен в зоне [-600..-50 мм])
            double groundZ = MmToFeet(-150.0);
            try
            {
                double minWallZ = double.MaxValue;
                foreach (Element w in new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_Walls)
                    .WhereElementIsNotElementType()
                    .Where(e => !SheetLayoutEngine.IsSitePlanElement(doc, e)))
                {
                    BoundingBoxXYZ? bb = w.get_BoundingBox(null);
                    if (bb != null && bb.Min.Z >= MmToFeet(-600.0) && bb.Min.Z <= MmToFeet(-50.0))
                    {
                        minWallZ = Math.Min(minWallZ, bb.Min.Z);
                    }
                }
                if (minWallZ < double.MaxValue) groundZ = minWallZ;
            }
            catch { }

            return (uMin, uMax, zMin, zMax, foundBotZ, foundTopZ, groundZ);
        }

        private static (Reference? Ref, XYZ? Point) FindHorizontalFaceReferenceInSection(
            Document doc,
            ViewSection sec,
            BuiltInCategory category,
            bool findTopFace)
        {
            Options opt = new Options
            {
                View = sec,
                ComputeReferences = true,
                IncludeNonVisibleObjects = false
            };

            Reference? bestRef = null;
            XYZ? bestPt = null;
            double bestZ = findTopFace ? double.MinValue : double.MaxValue;

            foreach (Element el in new FilteredElementCollector(doc, sec.Id)
                .OfCategory(category)
                .WhereElementIsNotElementType())
            {
                if (SheetLayoutEngine.IsSitePlanElement(doc, el)) continue;
                try
                {
                    GeometryElement? geom = el.get_Geometry(opt);
                    if (geom == null) continue;

                    ScanGeometryForHorizontalFace(geom, Transform.Identity, findTopFace, el.Id, ref bestZ, ref bestRef, ref bestPt);
                }
                catch { }
            }

            return (bestRef, bestPt);
        }

        private static void CollectUniqueTopFaceReferencesInSection(
            Document doc,
            ViewSection sec,
            BuiltInCategory category,
            List<(double Z, Reference Ref)> targetList,
            double? minZFilter = null,
            double? mergeTolFt = null)
        {
            Options opt = new Options
            {
                View = sec,
                ComputeReferences = true,
                IncludeNonVisibleObjects = false
            };

            double mergeTol = mergeTolFt ?? MmToFeet(45.0);

            foreach (Element el in new FilteredElementCollector(doc, sec.Id)
                .OfCategory(category)
                .WhereElementIsNotElementType())
            {
                if (SheetLayoutEngine.IsSitePlanElement(doc, el)) continue;
                try
                {
                    GeometryElement? geom = el.get_Geometry(opt);
                    if (geom == null) continue;

                    double bestZ = double.MinValue;
                    Reference? bestRef = null;
                    XYZ? bestPt = null;
                    ScanGeometryForHorizontalFace(geom, Transform.Identity, findTopFace: true, el.Id, ref bestZ, ref bestRef, ref bestPt);

                    if (bestRef != null && bestPt != null)
                    {
                        if (minZFilter.HasValue && bestPt.Z < minZFilter.Value) continue;
                        if (!targetList.Any(x => Math.Abs(x.Z - bestPt.Z) < mergeTol))
                        {
                            targetList.Add((bestPt.Z, bestRef));
                        }
                    }
                }
                catch { }
            }
        }

        private static void ScanGeometryForHorizontalFace(
            GeometryElement geom,
            Transform transform,
            bool findTopFace,
            ElementId expectedElementId,
            ref double bestZ,
            ref Reference? bestRef,
            ref XYZ? bestPt)
        {
            foreach (GeometryObject obj in geom)
            {
                if (obj is Solid solid && solid.Faces.Size > 0)
                {
                    foreach (Face face in solid.Faces)
                    {
                        if (face is not PlanarFace pf) continue;
                        if (pf.Reference == null || pf.Area < 0.25) continue;
                        // Отсекаем ссылки на внутренние/вложенные подэлементы (<Unknown Category>, например TopRail),
                        // которые становятся невалидными при регенерации и вызывают FaultyAtomsCheck!
                        if (pf.Reference.ElementId != expectedElementId) continue;

                        XYZ normal = transform.OfVector(pf.FaceNormal).Normalize();
                        // СТРОГО горизонтальная грань (> 0.9995, допуск < 1.8°), чтобы исключить наклонные пандусы/кровли,
                        // которые ломают вертикальный NewDimension с ошибкой непараллельных ссылок!
                        bool dirMatch = findTopFace ? (normal.Z > 0.9995) : (normal.Z < -0.9995);
                        if (!dirMatch) continue;

                        BoundingBoxUV uvBox = pf.GetBoundingBox();
                        UV midUv = (uvBox.Min + uvBox.Max) * 0.5;
                        XYZ pt = transform.OfPoint(pf.Evaluate(midUv));

                        if ((findTopFace && pt.Z > bestZ) || (!findTopFace && pt.Z < bestZ))
                        {
                            bestZ = pt.Z;
                            bestRef = pf.Reference;
                            bestPt = pt;
                        }
                    }
                }
                else if (obj is GeometryInstance gi)
                {
                    // Используем GetInstanceGeometry() (мировые ссылки экземпляра), НИКОГДА не GetSymbolGeometry()
                    // (символьные ссылки вызывают отложенную ошибку «An internal error has occurred» в NewDimension!)
                    GeometryElement? instGeom = gi.GetInstanceGeometry();
                    if (instGeom != null)
                    {
                        ScanGeometryForHorizontalFace(instGeom, Transform.Identity, findTopFace, expectedElementId, ref bestZ, ref bestRef, ref bestPt);
                    }
                }
            }
        }

        private static void DrawGroundLineWithHatch(
            Document doc,
            ViewSection sec,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double uMax,
            double groundZ,
            double scaleFt,
            GraphicsStyle? wideStyle,
            GraphicsStyle? thinStyle)
        {
            try
            {
                double vGround = groundZ - origin.Z;
                double extFt = 22.0 * scaleFt;
                double uStart = uMin - extFt;
                double uEnd = uMax + extFt;

                XYZ p0 = origin + (uStart * rightDir) + (vGround * upDir);
                XYZ p1 = origin + (uEnd * rightDir) + (vGround * upDir);
                if (p0.DistanceTo(p1) < 0.01) return;

                DetailCurve mainLine = doc.Create.NewDetailCurve(sec, Line.CreateBound(p0, p1));
                TagSectionElement(mainLine, SectionGostTagPrefix + "GROUND");
                if (wideStyle != null) try { mainLine.LineStyle = wideStyle; } catch { }

                // Ограничиваем число штрихов грунта (<= 160), чтобы на очень широких зданиях не плодить тысячи DetailCurve
                double totalSpan = Math.Max(0.1, uEnd - uStart);
                double step = Math.Max(3.5 * scaleFt, totalSpan / 160.0);
                double d = 3.2 * scaleFt * 0.7071;
                if (d < doc.Application.ShortCurveTolerance * 2.0) return;

                for (double u = uStart; u <= uEnd; u += step)
                {
                    XYZ h0 = origin + (u * rightDir) + (vGround * upDir);
                    XYZ h1 = origin + ((u - d) * rightDir) + ((vGround - d) * upDir);
                    DetailCurve hatch = doc.Create.NewDetailCurve(sec, Line.CreateBound(h0, h1));
                    TagSectionElement(hatch, SectionGostTagPrefix + "GROUND");
                    if (thinStyle != null) try { hatch.LineStyle = thinStyle; } catch { }
                }
            }
            catch { }
        }

        private static void DrawGostSymbolElevationMark(
            Document doc,
            ViewSection sec,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uTip,
            double vTip,
            string text,
            double scaleFt,
            ElementId textTypeId,
            GraphicsStyle? thinStyle,
            bool shelfToLeft)
        {
            try
            {
                double d = 2.0 * scaleFt;
                double shelfLen = 12.0 * scaleFt;
                XYZ tip = origin + (uTip * rightDir) + (vTip * upDir);
                XYZ wL = tip - (d * rightDir) + (d * upDir);
                XYZ wR = tip + (d * rightDir) + (d * upDir);
                XYZ shelfEnd = shelfToLeft
                    ? tip - (shelfLen * rightDir) + (d * upDir)
                    : tip + (shelfLen * rightDir) + (d * upDir);

                foreach (Line l in new[]
                {
                    Line.CreateBound(tip, wL),
                    Line.CreateBound(tip, wR),
                    Line.CreateBound(shelfToLeft ? wR : wL, shelfEnd)
                })
                {
                    DetailCurve dc = doc.Create.NewDetailCurve(sec, l);
                    TagSectionElement(dc, SectionGostTagPrefix + "MARK");
                    if (thinStyle != null) try { dc.LineStyle = thinStyle; } catch { }
                }

                XYZ textPt = shelfToLeft
                    ? origin + ((uTip - shelfLen + (0.6 * scaleFt)) * rightDir) + ((vTip + d + (3.2 * scaleFt)) * upDir)
                    : origin + ((uTip + d + (0.6 * scaleFt)) * rightDir) + ((vTip + d + (3.2 * scaleFt)) * upDir);

                TextNote tn = TextNote.Create(doc, sec.Id, textPt, text, new TextNoteOptions
                {
                    TypeId = textTypeId,
                    HorizontalAlignment = HorizontalTextAlignment.Left
                });
                TagSectionElement(tn, SectionGostTagPrefix + "MARK");
            }
            catch { }
        }

        public static string FormatGostMeters(double meters)
        {
            if (Math.Abs(meters) < 0.0005) return "±0,000";
            string s = meters > 0
                ? string.Format(CultureInfo.InvariantCulture, "+{0:F3}", meters)
                : string.Format(CultureInfo.InvariantCulture, "{0:F3}", meters);
            return s.Replace('.', ',');
        }

        private static Schema GetOrCreateSchema()
        {
            if (_schema != null) return _schema;
            _schema = Schema.Lookup(SectionStorageGuid);
            if (_schema == null)
            {
                SchemaBuilder sb = new SchemaBuilder(SectionStorageGuid);
                sb.SetReadAccessLevel(AccessLevel.Public);
                sb.SetWriteAccessLevel(AccessLevel.Public);
                sb.SetSchemaName("SectionGost21501Marker");
                sb.AddSimpleField("Tag", typeof(string));
                _schema = sb.Finish();
            }
            return _schema;
        }

        private static void TagSectionElement(Element el, string tag)
        {
            try
            {
                Entity ent = new Entity(GetOrCreateSchema());
                ent.Set("Tag", tag);
                el.SetEntity(ent);
            }
            catch { }
        }

        public static void CleanPreviousSectionGostGraphics(Document doc, View view)
        {
            try
            {
                Schema? schema = null;
                try { schema = Schema.Lookup(SectionStorageGuid); } catch { }

                List<ElementId> toDelete = [];

                // 1. Текстовые примечания (выноски пирогов, отметки, резервные подписи помещений)
                foreach (TextNote tn in new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(TextNote))
                    .Cast<TextNote>())
                {
                    bool match = false;
                    if (schema != null)
                    {
                        try
                        {
                            Entity ent = tn.GetEntity(schema);
                            if (ent.IsValid()) match = true;
                        }
                        catch { }
                    }

                    if (!match)
                    {
                        TextNoteType? tType = doc.GetElement(tn.GetTypeId()) as TextNoteType;
                        string typeName = tType?.Name ?? string.Empty;
                        string text = (tn.Text ?? string.Empty).Trim();

                        if (typeName.StartsWith("ГОСТ_", StringComparison.OrdinalIgnoreCase) ||
                            typeName.StartsWith("АР_ГОСТ_", StringComparison.OrdinalIgnoreCase) ||
                            typeName.Contains("ГОСТ 21.501", StringComparison.OrdinalIgnoreCase) ||
                            text.StartsWith("Стен-", StringComparison.OrdinalIgnoreCase) ||
                            text.StartsWith("Кр-", StringComparison.OrdinalIgnoreCase) ||
                            text.StartsWith("П-", StringComparison.OrdinalIgnoreCase) ||
                            text.StartsWith("Пр-", StringComparison.OrdinalIgnoreCase) ||
                            Regex.IsMatch(text, @"^[КРБ][мM]?-?\d+$", RegexOptions.IgnoreCase) ||
                            Regex.IsMatch(text, @"^\d+\.\s+.+\s+[—–-]\s*\d+\s*мм$", RegexOptions.IgnoreCase) ||
                            Regex.IsMatch(text, @"^[±+-]\d+[.,]\d{3}$"))
                        {
                            match = true;
                        }
                    }

                    if (match) toDelete.Add(tn.Id);
                }

                // 2. Линии детализации (используем CurveElement — DetailCurve недопустим в OfClass/ElementMulticlassFilter!)
                foreach (CurveElement ce in new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(CurveElement))
                    .Cast<CurveElement>())
                {
                    if (ce is not DetailCurve) continue;

                    bool match = false;
                    if (schema != null)
                    {
                        try
                        {
                            Entity ent = ce.GetEntity(schema);
                            if (ent.IsValid()) match = true;
                        }
                        catch { }
                    }

                    if (!match)
                    {
                        string styleName = ce.LineStyle?.Name ?? string.Empty;
                        if (styleName.StartsWith("АР_ГОСТ_", StringComparison.OrdinalIgnoreCase))
                        {
                            match = true;
                        }
                    }

                    if (match) toDelete.Add(ce.Id);
                }

                if (toDelete.Count > 0)
                {
                    try
                    {
                        doc.Delete(toDelete);
                    }
                    catch
                    {
                        foreach (ElementId id in toDelete)
                        {
                            try { doc.Delete(id); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        #endregion
    }
}
