using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.DB.Structure;

namespace RevitViewPlacer
{
    /// <summary>
    /// Ядро команды «Ригели по колоннам»:
    /// - опциональное удаление ранее созданных плагином ригелей перед новым построением;
    /// - сбор вертикальных колонн с определением их реальной физической верхней/нижней отметки (включая Attach Top);
    /// - кластеризация по фактической отметке верха (±150 мм) + поддержка сквозных колонн для строго горизонтальных ярусов;
    /// - поиск ближайших ортогональных соседей без диагоналей, перепрыгивания и дубликатов;
    /// - создание ригелей с точной привязкой верха + контролем фактического BoundingBox.Max.Z и соединением геометрии.
    /// </summary>
    public static class ColumnBeamsEngine
    {
        private const double MinSpanMm = 150.0;
        private const double CollinearCosTol = 0.996194698; // cos(5°)
        private const double ElevationDiffWarnMm = 2.0;
        private const double ElevationClusterTolMm = 150.0;
        private const string DefaultAutoBeamComment = "Ригель (авто)";

        private static readonly Guid BeamStorageGuid = new Guid("9D3E6B42-8C1F-4A27-9E5B-2A7F8D14C301");
        private static Schema? _beamSchema;

        private sealed class ExistingBeamRecord
        {
            public ElementId BeamId { get; init; } = ElementId.InvalidElementId;
            public ElementId ReferenceLevelId { get; init; } = ElementId.InvalidElementId;
            public XYZ? Start2D { get; init; }
            public XYZ? End2D { get; init; }
            public XYZ? Dir2D { get; init; }
            public double Length2D { get; init; }
            public double MinZ { get; init; }
            public double MaxZ { get; init; }
            public BoundingBoxXYZ? BBox { get; init; }
        }

        private sealed class BeamPairCandidate
        {
            public ColumnInfo ColA { get; init; } = null!;
            public ColumnInfo ColB { get; init; } = null!;
            public Level ReferenceLevel { get; init; } = null!;
            public double TargetTopElevationFt { get; init; }
            public double SpanFt { get; init; }
            public bool HasDifferentElevations { get; init; }
        }

        private sealed class CreatedBeamBinding
        {
            public FamilyInstance Beam { get; init; } = null!;
            public ColumnInfo ColA { get; init; } = null!;
            public ColumnInfo ColB { get; init; } = null!;
            public double TargetTopZFt { get; init; }
        }

        private sealed class ElevationTier
        {
            public double ElevationFt { get; init; }
            public List<ColumnInfo> PrimaryColumns { get; init; } = [];
            public List<ColumnInfo> PassThroughColumns { get; init; } = [];
        }

        public static double MmToFeet(double mm) =>
            UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);

        public static double FeetToMm(double feet) =>
            UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Millimeters);

        #region Загрузка доступных типов балок (OST_StructuralFraming)

        public static List<BeamTypeOption> CollectBeamTypes(Document doc)
        {
            List<FamilySymbol> symbols = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFraming)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .ToList();

            List<BeamTypeOption> options = [];
            foreach (FamilySymbol sym in symbols)
            {
                (double? widthFt, double? heightFt) = TryReadSectionDimensionsFt(sym, null);
                options.Add(new BeamTypeOption
                {
                    SymbolId = sym.Id,
                    FamilyName = sym.FamilyName ?? string.Empty,
                    TypeName = sym.Name ?? string.Empty,
                    WidthMm = widthFt.HasValue ? FeetToMm(widthFt.Value) : null,
                    HeightMm = heightFt.HasValue ? FeetToMm(heightFt.Value) : null
                });
            }

            return options
                .OrderBy(o => o.FamilyName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(o => o.TypeName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Автоматически находит в библиотеке Revit стандартное семейство железобетонной балки/ригеля
        /// («Бетон-Балка прямоугольного сечения.rfa»), загружает его в проект и создаёт типоразмеры ГОСТ
        /// (Р-1 400×600, Р-2 300×500, Р-3 300×400), если в проекте ещё нет ни одного типа ригелей.
        /// </summary>
        public static bool TryAutoLoadDefaultBeamFamily(Document doc, out string loadedInfo)
        {
            loadedInfo = string.Empty;

            string[] candidatePaths =
            [
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\Russian\Russia\Каркас несущий\Бетон\Бетон-Балка прямоугольного сечения.rfa",
                @"C:\ProgramData\Autodesk\RVT 2025\Libraries\Russian\Russia\Каркас несущий\Бетон\Бетон-Балка прямоугольного сечения.rfa",
                @"C:\ProgramData\Autodesk\RVT 2026\Libraries\English\Structural Framing\Concrete\M_Concrete-Rectangular Beam.rfa",
                @"C:\ProgramData\Autodesk\RVT 2025\Libraries\English\Structural Framing\Concrete\M_Concrete-Rectangular Beam.rfa"
            ];

            string? rfaPath = candidatePaths.FirstOrDefault(File.Exists);
            if (rfaPath == null)
            {
                foreach (string root in new[]
                {
                    @"C:\ProgramData\Autodesk\RVT 2026\Libraries",
                    @"C:\ProgramData\Autodesk\RVT 2025\Libraries"
                })
                {
                    if (!Directory.Exists(root)) continue;
                    try
                    {
                        rfaPath = Directory.EnumerateFiles(root, "*.rfa", SearchOption.AllDirectories)
                            .FirstOrDefault(p =>
                                (p.Contains("Каркас несущий", StringComparison.OrdinalIgnoreCase) ||
                                 p.Contains("Structural Framing", StringComparison.OrdinalIgnoreCase)) &&
                                (p.Contains("Бетон-Балка", StringComparison.OrdinalIgnoreCase) ||
                                 p.Contains("Concrete-Rectangular", StringComparison.OrdinalIgnoreCase)));
                        if (rfaPath != null) break;
                    }
                    catch { }
                }
            }

            if (string.IsNullOrEmpty(rfaPath)) return false;

            using (Transaction tx = new Transaction(doc, "Автозагрузка семейства железобетонных ригелей ГОСТ"))
            {
                SheetLayoutEngine.ConfigureSilentTransaction(tx);
                tx.Start();

                try
                {
                    Family? fam = null;
                    doc.LoadFamily(rfaPath, out fam);
                    fam ??= new FilteredElementCollector(doc)
                        .OfClass(typeof(Family))
                        .Cast<Family>()
                        .FirstOrDefault(f =>
                            f.FamilyCategory?.Id == new ElementId(BuiltInCategory.OST_StructuralFraming) &&
                            (f.Name.Contains("Бетон-Балка", StringComparison.OrdinalIgnoreCase) ||
                             f.Name.Contains("Concrete-Rectangular", StringComparison.OrdinalIgnoreCase)));

                    if (fam == null)
                    {
                        tx.RollBack();
                        return false;
                    }

                    ElementId? firstSymId = fam.GetFamilySymbolIds().FirstOrDefault();
                    FamilySymbol? baseSym = firstSymId != null ? doc.GetElement(firstSymId) as FamilySymbol : null;
                    if (baseSym != null)
                    {
                        if (!baseSym.IsActive) baseSym.Activate();

                        (string TypeName, string Mark, double WidthMm, double HeightMm)[] gostPresets =
                        [
                            ("Р-1 (400×600)", "Р-1", 400.0, 600.0),
                            ("Р-2 (300×500)", "Р-2", 300.0, 500.0),
                            ("Р-3 (300×400)", "Р-3", 300.0, 400.0)
                        ];

                        List<FamilySymbol> existingSyms = fam.GetFamilySymbolIds()
                            .Select(id => doc.GetElement(id) as FamilySymbol)
                            .Where(s => s != null)
                            .Cast<FamilySymbol>()
                            .ToList();

                        foreach (var preset in gostPresets)
                        {
                            FamilySymbol? sym = existingSyms.FirstOrDefault(s =>
                                s.Name.Equals(preset.TypeName, StringComparison.OrdinalIgnoreCase));
                            if (sym == null)
                            {
                                try { sym = baseSym.Duplicate(preset.TypeName) as FamilySymbol; }
                                catch { sym = null; }
                            }

                            if (sym != null)
                            {
                                if (!sym.IsActive) sym.Activate();
                                TrySetBeamDimParam(sym, ["b", "width", "ширина", "bf"], MmToFeet(preset.WidthMm));
                                TrySetBeamDimParam(sym, ["h", "height", "depth", "высота", "d"], MmToFeet(preset.HeightMm));
                                try
                                {
                                    Parameter? tm = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                                    if (tm is { IsReadOnly: false }) tm.Set(preset.Mark);
                                }
                                catch { }
                            }
                        }
                    }

                    doc.Regenerate();
                    tx.Commit();
                    loadedInfo = Path.GetFileNameWithoutExtension(rfaPath);
                    return true;
                }
                catch
                {
                    if (tx.HasStarted() && !tx.HasEnded())
                    {
                        try { tx.RollBack(); } catch { }
                    }
                    return false;
                }
            }
        }

        private static void TrySetBeamDimParam(FamilySymbol sym, string[] names, double valueFt)
        {
            foreach (Parameter p in sym.Parameters)
            {
                if (p.IsReadOnly || p.StorageType != StorageType.Double) continue;
                string pn = (p.Definition?.Name ?? string.Empty).Trim();
                if (names.Any(n => pn.Equals(n, StringComparison.OrdinalIgnoreCase)))
                {
                    try { p.Set(valueFt); return; } catch { }
                }
            }
        }

        /// <summary>
        /// Читает ширину и высоту сечения типа/экземпляра (в футах) из стандартных параметров Revit
        /// без привязки к жёстким именам семейств.
        /// </summary>
        private static (double? WidthFt, double? HeightFt) TryReadSectionDimensionsFt(FamilySymbol? sym, FamilyInstance? inst)
        {
            double? width = ReadFirstPositiveDoubleParam(
                inst, sym,
                [
                    BuiltInParameter.STRUCTURAL_SECTION_COMMON_WIDTH,
                    BuiltInParameter.FAMILY_WIDTH_PARAM,
                    BuiltInParameter.STRUCTURAL_SECTION_COMMON_DIAMETER
                ],
                ["b", "bf", "width", "ширина", "adsk_размер_ширина", "ширина балки", "ширина колонны", "диаметр", "diameter", "d_col"]);

            double? height = ReadFirstPositiveDoubleParam(
                inst, sym,
                [
                    BuiltInParameter.STRUCTURAL_SECTION_COMMON_HEIGHT,
                    BuiltInParameter.FAMILY_HEIGHT_PARAM,
                    BuiltInParameter.STRUCTURAL_SECTION_COMMON_DIAMETER
                ],
                ["h", "d", "depth", "height", "высота", "глубина", "adsk_размер_высота", "adsk_размер_длина", "высота балки", "высота сечения", "диаметр", "diameter"]);

            return (width, height);
        }

        private static double? ReadFirstPositiveDoubleParam(
            Element? inst,
            Element? sym,
            BuiltInParameter[] builtIns,
            string[] candidateNames)
        {
            foreach (BuiltInParameter bip in builtIns)
            {
                double? v = ReadDoubleParam(inst?.get_Parameter(bip)) ?? ReadDoubleParam(sym?.get_Parameter(bip));
                if (v.HasValue && v.Value > 1e-5) return v.Value;
            }

            // Поиск среди пользовательских / общих параметров по точным и типовым именам
            foreach (string name in candidateNames)
            {
                double? v = FindNamedDoubleParam(inst, name) ?? FindNamedDoubleParam(sym, name);
                if (v.HasValue && v.Value > 1e-5) return v.Value;
            }

            return null;
        }

        private static double? ReadDoubleParam(Parameter? p)
        {
            if (p == null || !p.HasValue || p.StorageType != StorageType.Double)
                return null;
            double v = p.AsDouble();
            return (!double.IsNaN(v) && !double.IsInfinity(v) && v > 1e-5) ? v : null;
        }

        private static double? FindNamedDoubleParam(Element? elem, string targetName)
        {
            if (elem == null) return null;
            foreach (Parameter p in elem.Parameters)
            {
                if (p.StorageType != StorageType.Double || !p.HasValue) continue;
                string? pName = p.Definition?.Name;
                if (string.IsNullOrEmpty(pName)) continue;

                if (pName.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                {
                    double v = p.AsDouble();
                    if (!double.IsNaN(v) && !double.IsInfinity(v) && v > 1e-5)
                        return v;
                }
            }
            return null;
        }

        #endregion

        #region Главный метод выполнения команды

        public static ColumnBeamsResult Execute(
            Document doc,
            ICollection<ElementId> selectedIds,
            View? activeView,
            ElementId beamSymbolId,
            ColumnBeamsSettings settings,
            Action<int, int, string>? reportProgress = null,
            Func<bool>? isCancellationRequested = null)
        {
            Stopwatch sw = Stopwatch.StartNew();
            ColumnBeamsResult result = new ColumnBeamsResult();

            if (doc.GetElement(beamSymbolId) is not FamilySymbol beamSymbol)
            {
                throw new InvalidOperationException("Выбранный типоразмер балки не найден в документе.");
            }

            List<Level> allLevels = new FilteredElementCollector(doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .OrderBy(l => l.Elevation)
                .ToList();

            if (allLevels.Count == 0)
            {
                throw new InvalidOperationException("В проекте не найдено ни одного уровня (Level).");
            }

            Dictionary<ElementId, Level> levelById = allLevels.ToDictionary(l => l.Id);

            // Вся операция (удаление старых ригелей + создание новых + JoinGeometry) выполняется в ОДНОЙ TransactionGroup (Ctrl+Z откатывает всё целиком!)
            using (TransactionGroup txGroup = new TransactionGroup(doc, "Ригели по колоннам"))
            {
                txGroup.Start();

                try
                {
                    // 0. Удаляем старые ригели, ранее созданные плагином (ДО чтения BoundingBox колонн, чтобы не было ложной подрезки!)
                    if (settings.ReplacePreviousAutoBeams)
                    {
                        reportProgress?.Invoke(3, 100, "Удаление ранее созданных плагином ригелей...");
                        using (Transaction txDel = new Transaction(doc, "Удаление старых ригелей"))
                        {
                            SheetLayoutEngine.ConfigureSilentTransaction(txDel);
                            txDel.Start();
                            result.OldBeamsDeletedCount = DeletePreviousAutoBeams(doc, selectedIds, settings);
                            if (result.OldBeamsDeletedCount > 0)
                            {
                                doc.Regenerate();
                            }
                            txDel.Commit();
                        }
                    }

                    // 1. Сбор колонн (по выделению, если есть; иначе по активному виду или всей модели)
                    reportProgress?.Invoke(8, 100, "Поиск колонн и определение реальных отметок верха...");
                    List<ColumnInfo> columns = CollectColumns(
                        doc, selectedIds, activeView, settings, allLevels, levelById, result);

                    if (isCancellationRequested?.Invoke() == true)
                    {
                        txGroup.RollBack();
                        result.WasCancelled = true;
                        result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                        return result;
                    }

                    if (columns.Count < 2)
                    {
                        if (result.OldBeamsDeletedCount > 0) txGroup.Assimilate();
                        else txGroup.RollBack();
                        result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                        return result;
                    }

                    // 2. Читаем параметры выбранной балки и кэшируем оставшиеся (ручные) балки проекта
                    reportProgress?.Invoke(14, 100, "Анализ существующих балок и сетки осей...");
                    (double? beamWOpt, double? beamHOpt) = TryReadSectionDimensionsFt(beamSymbol, null);
                    double beamWidthFt = beamWOpt ?? MmToFeet(300.0);
                    double beamHeightFt = beamHOpt ?? MmToFeet(500.0);

                    List<ExistingBeamRecord> existingBeams = CollectExistingBeams(doc);
                    List<double> projectGridAngles = CollectProjectGridAngles(doc);

                    double alignTolFt = MmToFeet(settings.AlignmentToleranceMm);
                    double maxSpanFt = MmToFeet(settings.MaxSpanMm);
                    double minSpanFt = MmToFeet(MinSpanMm);
                    double customOffsetFt = settings.ElevationMode == BeamTopElevationMode.OffsetFromColumnTop
                        ? MmToFeet(settings.TopOffsetMm)
                        : 0.0;

                    // 3. Кластеризуем колонны по ФАКТИЧЕСКОЙ отметке верха (±150 мм), а не вслепую по TopLevelId,
                    //    чтобы колонны с разными смещениями / Attach Top никогда не соединялись «наобум» по высоте!
                    reportProgress?.Invoke(20, 100, "Группировка по фактическим отметкам и поиск ортогональных пролётов...");
                    List<BeamPairCandidate> pairsToCreate = [];
                    List<ElevationTier> tiers = BuildElevationTiers(columns);

                    foreach (ElevationTier tier in tiers)
                    {
                        if (isCancellationRequested?.Invoke() == true)
                        {
                            txGroup.RollBack();
                            result.WasCancelled = true;
                            result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                            return result;
                        }

                        if (tier.PrimaryColumns.Count == 0 || (tier.PrimaryColumns.Count + tier.PassThroughColumns.Count) < 2)
                            continue;

                        Level refLevel = FindNearestLevel(allLevels, tier.ElevationFt);

                        FindPairsForElevationTier(
                            tier,
                            refLevel,
                            settings.DirectionMode,
                            projectGridAngles,
                            alignTolFt,
                            minSpanFt,
                            maxSpanFt,
                            beamWidthFt,
                            beamHeightFt,
                            customOffsetFt,
                            existingBeams,
                            pairsToCreate,
                            result);
                    }

                    if (pairsToCreate.Count == 0)
                    {
                        if (result.OldBeamsDeletedCount > 0) txGroup.Assimilate();
                        else txGroup.RollBack();
                        result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                        return result;
                    }

                    List<CreatedBeamBinding> createdBindings = [];

                    // Транзакция 1: активация типа балки, создание всех ригелей и проверка реального BoundingBox.Max.Z
                    using (Transaction txCreate = new Transaction(doc, "Создание ригелей"))
                    {
                        SheetLayoutEngine.ConfigureSilentTransaction(txCreate);
                        txCreate.Start();

                        if (!beamSymbol.IsActive)
                        {
                            beamSymbol.Activate();
                            doc.Regenerate();
                        }

                        int totalPairs = pairsToCreate.Count;
                        for (int i = 0; i < totalPairs; i++)
                        {
                            if (isCancellationRequested?.Invoke() == true)
                            {
                                txCreate.RollBack();
                                txGroup.RollBack();
                                result.WasCancelled = true;
                                result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                                return result;
                            }

                            BeamPairCandidate pair = pairsToCreate[i];
                            reportProgress?.Invoke(
                                25 + (int)(45.0 * (i + 1) / totalPairs),
                                100,
                                $"Создание ригелей: {i + 1} из {totalPairs}...");

                            try
                            {
                                double targetTopZFt = pair.TargetTopElevationFt + customOffsetFt;
                                FamilyInstance? beam = CreateSingleBeam(
                                    doc, beamSymbol, pair, targetTopZFt, settings.BeamComment);

                                if (beam != null)
                                {
                                    result.BeamsCreatedCount++;
                                    result.CreatedBeamIds.Add(beam.Id);
                                    createdBindings.Add(new CreatedBeamBinding
                                    {
                                        Beam = beam,
                                        ColA = pair.ColA,
                                        ColB = pair.ColB,
                                        TargetTopZFt = targetTopZFt
                                    });

                                    if (pair.HasDifferentElevations)
                                    {
                                        result.DifferentElevationPairsCount++;
                                        double zA = FeetToMm(pair.ColA.TopElevationFt);
                                        double zB = FeetToMm(pair.ColB.TopElevationFt);
                                        double zT = FeetToMm(pair.TargetTopElevationFt);
                                        AddIssue(
                                            result,
                                            "Выравнивание по нижней отметке пары",
                                            [pair.ColA, pair.ColB],
                                            $"Ригель ID {beam.Id.Value}: верх колонн {FormatColIds(pair.ColA, pair.ColB)} ({zA:0} и {zB:0} мм) выровнен горизонтально по отметке {zT:0} мм.");
                                    }
                                }
                                else
                                {
                                    result.CreationErrorsCount++;
                                    AddIssue(
                                        result,
                                        "Ошибка создания ригеля",
                                        [pair.ColA, pair.ColB],
                                        $"Не удалось создать ригель между колоннами {FormatColIds(pair.ColA, pair.ColB)}.");
                                }
                            }
                            catch (Exception ex)
                            {
                                result.CreationErrorsCount++;
                                AddIssue(
                                    result,
                                    "Ошибка создания ригеля",
                                    [pair.ColA, pair.ColB],
                                    $"Колонны {FormatColIds(pair.ColA, pair.ColB)}: {ex.Message}");
                            }
                        }

                        // Проверяем реальную физическую верхнюю грань каждого ригеля после регенерации
                        // (исправляет семейства двутавров/балок с центром сечения в локальном Z = 0!)
                        if (createdBindings.Count > 0)
                        {
                            reportProgress?.Invoke(72, 100, "Точная проверка отметок верха ригелей...");
                            doc.Regenerate();
                            foreach (CreatedBeamBinding binding in createdBindings)
                            {
                                AlignBeamPhysicalTopToTargetZ(binding.Beam, binding.TargetTopZFt);
                            }
                        }

                        txCreate.Commit();
                    }

                    // Транзакция 2: соединение геометрии (колонна вырезает балку) — после Commit геометрия уже регенерирована!
                    if (settings.JoinGeometryWithColumns && createdBindings.Count > 0)
                    {
                        using (Transaction txJoin = new Transaction(doc, "Соединение ригелей с колоннами"))
                        {
                            SheetLayoutEngine.ConfigureSilentTransaction(txJoin);
                            txJoin.Start();

                            int totalJoins = createdBindings.Count;
                            for (int i = 0; i < totalJoins; i++)
                            {
                                if (isCancellationRequested?.Invoke() == true)
                                {
                                    txJoin.RollBack();
                                    txGroup.RollBack();
                                    result.WasCancelled = true;
                                    result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                                    return result;
                                }

                                CreatedBeamBinding binding = createdBindings[i];
                                reportProgress?.Invoke(
                                    75 + (int)(25.0 * (i + 1) / totalJoins),
                                    100,
                                    $"Соединение геометрии: {i + 1} из {totalJoins}...");

                                TryJoinBeamWithColumn(doc, binding.Beam, binding.ColA, result);
                                TryJoinBeamWithColumn(doc, binding.Beam, binding.ColB, result);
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

        #region Сбор колонн и извлечение их параметров

        private static List<ColumnInfo> CollectColumns(
            Document doc,
            ICollection<ElementId> selectedIds,
            View? activeView,
            ColumnBeamsSettings settings,
            List<Level> allLevels,
            Dictionary<ElementId, Level> levelById,
            ColumnBeamsResult result)
        {
            List<ColumnInfo> collected = [];
            HashSet<long> seenHostIds = [];

            bool IsAllowedCategory(Element el)
            {
                if (el.Category == null) return false;
                long catVal = el.Category.Id.Value;
                if (catVal == (long)BuiltInCategory.OST_StructuralColumns) return true;
                if (settings.IncludeArchitecturalColumns && catVal == (long)BuiltInCategory.OST_Columns) return true;
                return false;
            }

            List<FamilyInstance> hostCandidates = [];

            // 1. Проверяем выделение: если среди выделенных есть подходящие колонны — работаем строго по выделению!
            if (selectedIds != null && selectedIds.Count > 0)
            {
                foreach (ElementId id in selectedIds)
                {
                    if (doc.GetElement(id) is FamilyInstance fi && IsAllowedCategory(fi))
                    {
                        if (seenHostIds.Add(fi.Id.Value))
                            hostCandidates.Add(fi);
                    }
                }

                if (hostCandidates.Count > 0)
                {
                    result.UsedSelection = true;
                }
            }

            // 2. Если выделения колонн нет — собираем по активному виду или по всей модели
            if (!result.UsedSelection)
            {
                ElementFilter catFilter = settings.IncludeArchitecturalColumns
                    ? new LogicalOrFilter(
                        new ElementCategoryFilter(BuiltInCategory.OST_StructuralColumns),
                        new ElementCategoryFilter(BuiltInCategory.OST_Columns))
                    : new ElementCategoryFilter(BuiltInCategory.OST_StructuralColumns);

                FilteredElementCollector collector =
                    (settings.SearchScope == ColumnSearchScope.ActiveView && activeView != null && !activeView.IsTemplate)
                        ? new FilteredElementCollector(doc, activeView.Id)
                        : new FilteredElementCollector(doc);

                foreach (FamilyInstance fi in collector
                    .OfClass(typeof(FamilyInstance))
                    .WherePasses(catFilter)
                    .Cast<FamilyInstance>())
                {
                    if (seenHostIds.Add(fi.Id.Value))
                        hostCandidates.Add(fi);
                }
            }

            foreach (FamilyInstance fi in hostCandidates)
            {
                result.ColumnsFoundTotal++;
                if (TryBuildColumnInfo(fi, Transform.Identity, null, allLevels, levelById, out ColumnInfo? info, out string? skipReason))
                {
                    if (info != null)
                        collected.Add(info);
                }
                else if (!string.IsNullOrEmpty(skipReason))
                {
                    result.SlantedSkippedCount++;
                    AddIssue(
                        result,
                        "Наклонная / некорректная колонна",
                        [new ColumnInfo { ColumnId = fi.Id, HostElement = fi }],
                        $"Колонна ID {fi.Id.Value}: {skipReason}");
                }
            }

            // 3. Опционально: колонны из связанных файлов (если включено в настройках и не работаем строго по выделению хоста)
            if (settings.IncludeLinkedColumns && !result.UsedSelection)
            {
                BoundingBoxXYZ? viewCropWorld = TryGetActiveViewWorldBounds(activeView, settings.SearchScope);

                List<RevitLinkInstance> links = new FilteredElementCollector(doc)
                    .OfClass(typeof(RevitLinkInstance))
                    .Cast<RevitLinkInstance>()
                    .ToList();

                ElementFilter catFilter = settings.IncludeArchitecturalColumns
                    ? new LogicalOrFilter(
                        new ElementCategoryFilter(BuiltInCategory.OST_StructuralColumns),
                        new ElementCategoryFilter(BuiltInCategory.OST_Columns))
                    : new ElementCategoryFilter(BuiltInCategory.OST_StructuralColumns);

                foreach (RevitLinkInstance link in links)
                {
                    Document? linkDoc = link.GetLinkDocument();
                    if (linkDoc == null) continue;

                    Transform linkTransform = link.GetTotalTransform();
                    foreach (FamilyInstance fi in new FilteredElementCollector(linkDoc)
                        .OfClass(typeof(FamilyInstance))
                        .WherePasses(catFilter)
                        .Cast<FamilyInstance>())
                    {
                        if (viewCropWorld != null && fi.Location is LocationPoint lpCheck)
                        {
                            XYZ wp = linkTransform.OfPoint(lpCheck.Point);
                            if (wp.X < viewCropWorld.Min.X || wp.X > viewCropWorld.Max.X ||
                                wp.Y < viewCropWorld.Min.Y || wp.Y > viewCropWorld.Max.Y)
                            {
                                continue;
                            }
                        }

                        result.ColumnsFoundTotal++;
                        if (TryBuildColumnInfo(fi, linkTransform, link.Id, allLevels, levelById, out ColumnInfo? info, out string? skipReason))
                        {
                            if (info != null)
                                collected.Add(info);
                        }
                        else if (!string.IsNullOrEmpty(skipReason))
                        {
                            result.SlantedSkippedCount++;
                            AddIssue(
                                result,
                                "Наклонная колонна (связь)",
                                [],
                                $"Связь «{link.Name}», колонна ID {fi.Id.Value}: {skipReason}");
                        }
                    }
                }
            }

            result.VerticalColumnsUsed = collected.Count;
            return collected;
        }

        private static bool TryBuildColumnInfo(
            FamilyInstance fi,
            Transform toHostTransform,
            ElementId? linkInstanceId,
            List<Level> hostLevels,
            Dictionary<ElementId, Level> hostLevelById,
            out ColumnInfo? info,
            out string? skipReason)
        {
            info = null;
            skipReason = null;

            // 1. Проверка на наклонную колонну
            if (fi.Location is LocationCurve)
            {
                skipReason = "наклонная колонна (LocationCurve) — пропущена.";
                return false;
            }

            if (fi.Location is not LocationPoint locPt)
            {
                skipReason = "не удалось получить LocationPoint — пропущена.";
                return false;
            }

            Parameter? slantedParam = fi.get_Parameter(BuiltInParameter.SLANTED_COLUMN_TYPE_PARAM);
            if (slantedParam != null && slantedParam.HasValue && slantedParam.AsInteger() != 0)
            {
                skipReason = "наклонная колонна (SlantedColumnType != Vertical) — пропущена.";
                return false;
            }

            Transform instTransform = fi.GetTransform();
            XYZ worldBasisZ = toHostTransform.OfVector(instTransform.BasisZ).Normalize();
            if (Math.Abs(worldBasisZ.Z) < Math.Cos(1.0 * Math.PI / 180.0))
            {
                skipReason = "ось колонны отклонена от вертикали более чем на 1° — пропущена.";
                return false;
            }

            // 2. Точка установки и угол поворота в координатах хост-модели
            XYZ worldPt = toHostTransform.OfPoint(locPt.Point);
            XYZ worldBasisX = toHostTransform.OfVector(instTransform.BasisX);
            double rotationRad = NormalizeAngleZeroToPi(Math.Atan2(worldBasisX.Y, worldBasisX.X));

            // 3. Базовый и верхний уровни + ФАКТИЧЕСКАЯ верхняя и нижняя отметки колонны
            //    (приоритетно читаем реальный 3D BoundingBox колонны, т.к. при Attach Top к кровле/плите
            //    параметр TopLevel + TopOffset остаётся на старой неприсоединённой высоте!)
            Document sourceDoc = fi.Document;
            bool isLink = linkInstanceId != null && linkInstanceId != ElementId.InvalidElementId;

            ElementId baseLvlId = ReadLevelId(fi, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, BuiltInParameter.SCHEDULE_BASE_LEVEL_PARAM);
            if (baseLvlId == ElementId.InvalidElementId) baseLvlId = fi.LevelId;
            double baseOff = fi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM)?.AsDouble() ?? 0.0;
            double paramBaseZ = ((sourceDoc.GetElement(baseLvlId) as Level)?.Elevation ?? locPt.Point.Z) + baseOff;

            ElementId topLvlId = ReadLevelId(fi, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, BuiltInParameter.SCHEDULE_TOP_LEVEL_PARAM);
            double topOffset = fi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM)?.AsDouble() ?? 0.0;
            Level? sourceTopLevel = topLvlId != ElementId.InvalidElementId ? sourceDoc.GetElement(topLvlId) as Level : null;
            double paramTopZ = sourceTopLevel != null
                ? sourceTopLevel.Elevation + topOffset
                : paramBaseZ + (fi.get_Parameter(BuiltInParameter.INSTANCE_LENGTH_PARAM)?.AsDouble() ?? MmToFeet(3000.0));

            double localBaseZ = paramBaseZ;
            double localTopZ = paramTopZ;
            BoundingBoxXYZ? colBb = fi.get_BoundingBox(null);
            if (colBb != null && (colBb.Max.Z - colBb.Min.Z) > MmToFeet(200.0))
            {
                localBaseZ = colBb.Min.Z;
                localTopZ = colBb.Max.Z;
            }

            double worldBaseZ = toHostTransform.OfPoint(new XYZ(locPt.Point.X, locPt.Point.Y, localBaseZ)).Z;
            double worldTopZ = toHostTransform.OfPoint(new XYZ(locPt.Point.X, locPt.Point.Y, localTopZ)).Z;

            Level resolvedHostTopLevel = FindNearestLevel(hostLevels, worldTopZ);

            // 4. Размеры сечения (ширина и глубина с учётом поворота)
            (double secW, double secD) = ComputeColumnSectionDimensionsFt(fi, worldBasisX, toHostTransform);
            double cosA = Math.Abs(Math.Cos(rotationRad));
            double sinA = Math.Abs(Math.Sin(rotationRad));
            double projX = (secW * cosA) + (secD * sinA);
            double projY = (secW * sinA) + (secD * cosA);

            info = new ColumnInfo
            {
                ColumnId = fi.Id,
                LinkInstanceId = linkInstanceId,
                HostElement = isLink ? null : fi,
                Location = new XYZ(worldPt.X, worldPt.Y, worldTopZ),
                RotationRad = rotationRad,
                BaseLevelId = isLink ? ElementId.InvalidElementId : baseLvlId,
                BaseElevationFt = worldBaseZ,
                TopLevelId = resolvedHostTopLevel.Id,
                TopLevelName = resolvedHostTopLevel.Name,
                TopLevelElevationFt = resolvedHostTopLevel.Elevation,
                TopElevationFt = worldTopZ,
                SectionWidthFt = secW,
                SectionDepthFt = secD,
                ProjectedWidthXFt = projX,
                ProjectedDepthYFt = projY
            };

            return true;
        }

        private static (double WidthFt, double DepthFt) ComputeColumnSectionDimensionsFt(
            FamilyInstance fi,
            XYZ worldBasisX,
            Transform toHostTransform)
        {
            (double? wParam, double? dParam) = TryReadSectionDimensionsFt(fi.Symbol, fi);
            if (wParam.HasValue && dParam.HasValue)
            {
                return (wParam.Value, dParam.Value);
            }

            // Резервный расчёт по BoundingBox (если параметры сечения нестандартно названы)
            BoundingBoxXYZ? bb = fi.get_BoundingBox(null);
            if (bb != null)
            {
                double dx = Math.Abs(bb.Max.X - bb.Min.X);
                double dy = Math.Abs(bb.Max.Y - bb.Min.Y);
                if (dx > 1e-4 && dy > 1e-4)
                {
                    return (wParam ?? dx, dParam ?? dy);
                }
            }

            double fallback = wParam ?? dParam ?? MmToFeet(400.0);
            return (fallback, fallback);
        }

        private static ElementId ReadLevelId(FamilyInstance fi, params BuiltInParameter[] bips)
        {
            foreach (BuiltInParameter bip in bips)
            {
                Parameter? p = fi.get_Parameter(bip);
                if (p != null && p.HasValue && p.StorageType == StorageType.ElementId)
                {
                    ElementId id = p.AsElementId();
                    if (id != null && id != ElementId.InvalidElementId)
                        return id;
                }
            }
            return ElementId.InvalidElementId;
        }

        private static Level FindNearestLevel(List<Level> sortedLevels, double zFt)
        {
            Level best = sortedLevels[0];
            double bestDist = Math.Abs(best.Elevation - zFt);
            for (int i = 1; i < sortedLevels.Count; i++)
            {
                double d = Math.Abs(sortedLevels[i].Elevation - zFt);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = sortedLevels[i];
                }
            }
            return best;
        }

        private static BoundingBoxXYZ? TryGetActiveViewWorldBounds(View? activeView, ColumnSearchScope scope)
        {
            if (scope != ColumnSearchScope.ActiveView || activeView == null || !activeView.CropBoxActive)
                return null;

            BoundingBoxXYZ? crop = activeView.CropBox;
            if (crop == null) return null;

            Transform t = crop.Transform;
            XYZ p1 = t.OfPoint(crop.Min);
            XYZ p2 = t.OfPoint(crop.Max);
            XYZ p3 = t.OfPoint(new XYZ(crop.Min.X, crop.Max.Y, crop.Min.Z));
            XYZ p4 = t.OfPoint(new XYZ(crop.Max.X, crop.Min.Y, crop.Max.Z));

            double minX = Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X));
            double maxX = Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X));
            double minY = Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y));
            double maxY = Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y));

            return new BoundingBoxXYZ
            {
                Min = new XYZ(minX, minY, double.MinValue),
                Max = new XYZ(maxX, maxY, double.MaxValue)
            };
        }

        #endregion

        #region Поиск ортогональных пар и детектор дубликатов

        private static List<ExistingBeamRecord> CollectExistingBeams(Document doc)
        {
            List<ExistingBeamRecord> records = [];

            foreach (FamilyInstance beam in new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFraming)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>())
            {
                BoundingBoxXYZ? bb = beam.get_BoundingBox(null);
                ElementId refLvlId = ReadLevelId(beam, BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM);

                XYZ? s2d = null;
                XYZ? e2d = null;
                XYZ? dir2d = null;
                double len2d = 0.0;
                double minZ = bb?.Min.Z ?? double.MinValue;
                double maxZ = bb?.Max.Z ?? double.MaxValue;

                if (beam.Location is LocationCurve { Curve: Curve c })
                {
                    XYZ p0 = c.GetEndPoint(0);
                    XYZ p1 = c.GetEndPoint(1);
                    s2d = new XYZ(p0.X, p0.Y, 0.0);
                    e2d = new XYZ(p1.X, p1.Y, 0.0);
                    XYZ diff = e2d - s2d;
                    len2d = diff.GetLength();
                    if (len2d > 1e-5) dir2d = diff / len2d;

                    if (bb == null)
                    {
                        minZ = Math.Min(p0.Z, p1.Z) - MmToFeet(600.0);
                        maxZ = Math.Max(p0.Z, p1.Z) + MmToFeet(200.0);
                    }
                }

                records.Add(new ExistingBeamRecord
                {
                    BeamId = beam.Id,
                    ReferenceLevelId = refLvlId,
                    Start2D = s2d,
                    End2D = e2d,
                    Dir2D = dir2d,
                    Length2D = len2d,
                    MinZ = minZ,
                    MaxZ = maxZ,
                    BBox = bb
                });
            }

            return records;
        }

        private static List<double> CollectProjectGridAngles(Document doc)
        {
            List<double> angles = [];
            foreach (Grid g in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>())
            {
                if (g.ViewSpecific || g.Curve is not Line l) continue;
                XYZ d = l.GetEndPoint(1) - l.GetEndPoint(0);
                double len = Math.Sqrt((d.X * d.X) + (d.Y * d.Y));
                if (len < 1e-4) continue;
                angles.Add(NormalizeAngleModHalfPi(Math.Atan2(d.Y, d.X)));
            }
            return angles;
        }

        /// <summary>
        /// Кластеризует колонны в строго горизонтальные высотные ярусы по их фактической верхней отметке (±150 мм),
        /// а для каждого яруса добавляет сквозные (более высокие) колонны, проходящие через этот ярус, как крайние опоры.
        /// </summary>
        private static List<ElevationTier> BuildElevationTiers(List<ColumnInfo> columns)
        {
            double clusterTolFt = MmToFeet(ElevationClusterTolMm);
            double passClearanceFt = MmToFeet(300.0);

            List<ColumnInfo> sorted = columns.OrderBy(c => c.TopElevationFt).ToList();
            List<List<ColumnInfo>> rawClusters = [];

            foreach (ColumnInfo col in sorted)
            {
                if (rawClusters.Count == 0)
                {
                    rawClusters.Add([col]);
                    continue;
                }

                List<ColumnInfo> last = rawClusters[^1];
                // Сравниваем с базой кластера, чтобы кластер не расползался цепочкой
                if ((col.TopElevationFt - last[0].TopElevationFt) <= clusterTolFt)
                {
                    last.Add(col);
                }
                else
                {
                    rawClusters.Add([col]);
                }
            }

            List<ElevationTier> tiers = [];
            foreach (List<ColumnInfo> cluster in rawClusters)
            {
                // Медианная отметка кластера — стабильна к единичным отклонениям
                List<double> zs = cluster.Select(c => c.TopElevationFt).OrderBy(z => z).ToList();
                double tierZ = zs[zs.Count / 2];

                HashSet<ColumnInfo> primarySet = new HashSet<ColumnInfo>(cluster);
                List<ColumnInfo> passThrough = columns
                    .Where(c => !primarySet.Contains(c) &&
                                c.BaseElevationFt <= (tierZ - passClearanceFt) &&
                                c.TopElevationFt >= (tierZ + passClearanceFt))
                    .ToList();

                tiers.Add(new ElevationTier
                {
                    ElevationFt = tierZ,
                    PrimaryColumns = cluster,
                    PassThroughColumns = passThrough
                });
            }

            return tiers;
        }

        private static void FindPairsForElevationTier(
            ElevationTier tier,
            Level refLevel,
            GridDirectionMode dirMode,
            List<double> projectGridAngles,
            double alignTolFt,
            double minSpanFt,
            double maxSpanFt,
            double beamWidthFt,
            double beamHeightFt,
            double customOffsetFt,
            List<ExistingBeamRecord> existingBeams,
            List<BeamPairCandidate> pairsOut,
            ColumnBeamsResult result)
        {
            List<ColumnInfo> tierCols = [.. tier.PrimaryColumns, .. tier.PassThroughColumns];
            HashSet<ColumnInfo> primarySet = new HashSet<ColumnInfo>(tier.PrimaryColumns);

            HashSet<(long, long)> seenPairKeys = [];
            HashSet<(long, long)> seenSpanExceedKeys = [];
            double elevWarnTolFt = MmToFeet(ElevationDiffWarnMm);

            List<(ColumnInfo A, ColumnInfo B, double SpanFt, bool ExceedsSpan)> rawPairs;
            string basisDescription;

            if (dirMode == GridDirectionMode.ColumnRotation)
            {
                rawPairs = FindNeighborPairsPerColumnRotation(tierCols, alignTolFt, minSpanFt, maxSpanFt);
                basisDescription = "по локальному повороту каждой колонны";
            }
            else if (dirMode == GridDirectionMode.ProjectAxesXY)
            {
                rawPairs = FindNeighborPairsInBasis(tierCols, 0.0, alignTolFt, minSpanFt, maxSpanFt);
                basisDescription = "по осям проекта X/Y (0°)";
            }
            else
            {
                // Auto: сравниваем 0°, доминирующий угол поворота колонн и доминирующий угол осей Grid
                List<double> candidateAngles = [0.0];
                double? domColAngle = FindDominantAngleModHalfPi(tier.PrimaryColumns.Select(c => NormalizeAngleModHalfPi(c.RotationRad)));
                if (domColAngle.HasValue && Math.Abs(domColAngle.Value) > (1.0 * Math.PI / 180.0))
                {
                    candidateAngles.Add(domColAngle.Value);
                }
                double? domGridAngle = FindDominantAngleModHalfPi(projectGridAngles);
                if (domGridAngle.HasValue && Math.Abs(domGridAngle.Value) > (1.0 * Math.PI / 180.0) &&
                    (!domColAngle.HasValue || AngleModHalfPiDistance(domGridAngle.Value, domColAngle.Value) > (1.5 * Math.PI / 180.0)))
                {
                    candidateAngles.Add(domGridAngle.Value);
                }

                double bestAngle = 0.0;
                int bestValidCount = -1;
                List<(ColumnInfo A, ColumnInfo B, double SpanFt, bool ExceedsSpan)> bestPairs = [];

                foreach (double ang in candidateAngles)
                {
                    var testPairs = FindNeighborPairsInBasis(tierCols, ang, alignTolFt, minSpanFt, maxSpanFt);
                    int validCount = testPairs.Count(p => !p.ExceedsSpan && (primarySet.Contains(p.A) || primarySet.Contains(p.B)));
                    if (validCount > bestValidCount)
                    {
                        bestValidCount = validCount;
                        bestAngle = ang;
                        bestPairs = testPairs;
                    }
                }

                rawPairs = bestPairs;
                double deg = bestAngle * 180.0 / Math.PI;
                basisDescription = Math.Abs(deg) < 0.1
                    ? "авто → оси проекта X/Y (0°)"
                    : $"авто → повёрнутая сетка ({deg:0.#}°)";
            }

            double tierMeters = UnitUtils.ConvertFromInternalUnits(tier.ElevationFt, UnitTypeId.Meters);
            string passNote = tier.PassThroughColumns.Count > 0 ? $" + {tier.PassThroughColumns.Count} сквозн." : "";
            result.DirectionSummaryLines.Add($"Отметка {tierMeters:+0.000;-0.000;0.000} м ({refLevel.Name}): {tier.PrimaryColumns.Count} кол.{passNote}, {basisDescription}");

            foreach (var (colA, colB, spanFt, exceedsSpan) in rawPairs)
            {
                bool aPrimary = primarySet.Contains(colA);
                bool bPrimary = primarySet.Contains(colB);

                // Две сквозные (более высокие) колонны не соединяем между собой на нижнем ярусе!
                if (!aPrimary && !bPrimary)
                    continue;

                (long k1, long k2) = MakePairKey(colA, colB);

                if (exceedsSpan)
                {
                    if (seenSpanExceedKeys.Add((k1, k2)))
                    {
                        result.SpanExceededSkippedCount++;
                    }
                    continue;
                }

                if (!seenPairKeys.Add((k1, k2)))
                    continue;

                // Дополнительная защита от перепрыгивания через промежуточную колонну (даже слегка смещённую!)
                if (HasIntermediateColumnOnSegment(colA, colB, tierCols, alignTolFt))
                    continue;

                // Целевая горизонтальная отметка верха ригеля:
                // - Primary <-> Primary: минимум верха пары (строго горизонтально, не вылезает выше плиты)
                // - Primary <-> PassThrough: ровно по верху основной (нижней) колонны, примыкая вбок к сквозной колонне
                double targetTopElevFt;
                bool diffElev;
                if (aPrimary && bPrimary)
                {
                    targetTopElevFt = Math.Min(colA.TopElevationFt, colB.TopElevationFt);
                    diffElev = Math.Abs(colA.TopElevationFt - colB.TopElevationFt) > elevWarnTolFt;
                }
                else
                {
                    targetTopElevFt = aPrimary ? colA.TopElevationFt : colB.TopElevationFt;
                    diffElev = false;
                }

                // Проверка на дубликат среди оставшихся (ручных) балок и уже запланированных ригелей
                if (HasDuplicateBeam(colA, colB, targetTopElevFt, refLevel.Id, alignTolFt, beamWidthFt, beamHeightFt, customOffsetFt, existingBeams))
                {
                    result.DuplicatesSkippedCount++;
                    continue;
                }

                pairsOut.Add(new BeamPairCandidate
                {
                    ColA = colA,
                    ColB = colB,
                    ReferenceLevel = refLevel,
                    TargetTopElevationFt = targetTopElevFt,
                    SpanFt = spanFt,
                    HasDifferentElevations = diffElev
                });

                // Добавляем запланированную балку в кэш, чтобы не создать дубликат в этом же запуске
                existingBeams.Add(CreateVirtualBeamRecord(colA, colB, targetTopElevFt, refLevel.Id, beamWidthFt, beamHeightFt, customOffsetFt));
            }
        }

        /// <summary>
        /// Быстрый поиск ближайших соседей вдоль ортогональных осей (u, v) под заданным углом basisAngleRad.
        /// Сложность O(N log N) — мгновенно даже для 500–2000+ колонн!
        /// </summary>
        private static List<(ColumnInfo A, ColumnInfo B, double SpanFt, bool ExceedsSpan)> FindNeighborPairsInBasis(
            List<ColumnInfo> cols,
            double basisAngleRad,
            double alignTolFt,
            double minSpanFt,
            double maxSpanFt)
        {
            double c = Math.Cos(basisAngleRad);
            double s = Math.Sin(basisAngleRad);
            XYZ uAxis = new XYZ(c, s, 0.0);
            XYZ vAxis = new XYZ(-s, c, 0.0);

            int n = cols.Count;
            var projected = new (ColumnInfo Col, double U, double V)[n];
            for (int i = 0; i < n; i++)
            {
                XYZ p = cols[i].Location;
                projected[i] = (cols[i], (p.X * uAxis.X) + (p.Y * uAxis.Y), (p.X * vAxis.X) + (p.Y * vAxis.Y));
            }

            List<(ColumnInfo A, ColumnInfo B, double SpanFt, bool ExceedsSpan)> pairs = [];

            // Проход 1: ближайший сосед в направлении +U (при |dV| <= alignTolFt)
            var byU = projected.OrderBy(x => x.U).ThenBy(x => x.V).ToArray();
            for (int i = 0; i < n; i++)
            {
                var cur = byU[i];
                ColumnInfo? bestNeighbor = null;
                double bestSpan = double.MaxValue;

                for (int j = i + 1; j < n; j++)
                {
                    double du = byU[j].U - cur.U;
                    if (du < minSpanFt) continue;

                    // Как только du превысил уже найденного ближайшего соседа — останавливаемся!
                    if (bestNeighbor != null && du > bestSpan + alignTolFt)
                        break;

                    double dv = Math.Abs(byU[j].V - cur.V);
                    if (dv <= alignTolFt)
                    {
                        double dist = Distance2D(cur.Col.Location, byU[j].Col.Location);
                        if (dist < bestSpan)
                        {
                            bestSpan = dist;
                            bestNeighbor = byU[j].Col;
                        }
                    }
                }

                if (bestNeighbor != null)
                {
                    pairs.Add((cur.Col, bestNeighbor, bestSpan, bestSpan > maxSpanFt));
                }
            }

            // Проход 2: ближайший сосед в направлении +V (при |dU| <= alignTolFt)
            var byV = projected.OrderBy(x => x.V).ThenBy(x => x.U).ToArray();
            for (int i = 0; i < n; i++)
            {
                var cur = byV[i];
                ColumnInfo? bestNeighbor = null;
                double bestSpan = double.MaxValue;

                for (int j = i + 1; j < n; j++)
                {
                    double dv = byV[j].V - cur.V;
                    if (dv < minSpanFt) continue;

                    if (bestNeighbor != null && dv > bestSpan + alignTolFt)
                        break;

                    double du = Math.Abs(byV[j].U - cur.U);
                    if (du <= alignTolFt)
                    {
                        double dist = Distance2D(cur.Col.Location, byV[j].Col.Location);
                        if (dist < bestSpan)
                        {
                            bestSpan = dist;
                            bestNeighbor = byV[j].Col;
                        }
                    }
                }

                if (bestNeighbor != null)
                {
                    pairs.Add((cur.Col, bestNeighbor, bestSpan, bestSpan > maxSpanFt));
                }
            }

            return pairs;
        }

        /// <summary>
        /// Поиск ближайших ортогональных соседей вдоль собственных осей поворота каждой колонны (для смешанных/поворотных крыльев).
        /// </summary>
        private static List<(ColumnInfo A, ColumnInfo B, double SpanFt, bool ExceedsSpan)> FindNeighborPairsPerColumnRotation(
            List<ColumnInfo> cols,
            double alignTolFt,
            double minSpanFt,
            double maxSpanFt)
        {
            List<(ColumnInfo A, ColumnInfo B, double SpanFt, bool ExceedsSpan)> pairs = [];
            int n = cols.Count;

            for (int i = 0; i < n; i++)
            {
                ColumnInfo colA = cols[i];
                double ang = NormalizeAngleModHalfPi(colA.RotationRad);
                XYZ uAxis = new XYZ(Math.Cos(ang), Math.Sin(ang), 0.0);
                XYZ vAxis = new XYZ(-Math.Sin(ang), Math.Cos(ang), 0.0);

                // 4 луча: 0=+u, 1=-u, 2=+v, 3=-v
                ColumnInfo?[] bestCols = new ColumnInfo?[4];
                double[] bestDists = [double.MaxValue, double.MaxValue, double.MaxValue, double.MaxValue];

                for (int j = 0; j < n; j++)
                {
                    if (i == j) continue;
                    ColumnInfo colB = cols[j];
                    double dx = colB.Location.X - colA.Location.X;
                    double dy = colB.Location.Y - colA.Location.Y;
                    double du = (dx * uAxis.X) + (dy * uAxis.Y);
                    double dv = (dx * vAxis.X) + (dy * vAxis.Y);
                    double dist = Math.Sqrt((dx * dx) + (dy * dy));
                    if (dist < minSpanFt) continue;

                    if (Math.Abs(dv) <= alignTolFt)
                    {
                        int slot = du > 0 ? 0 : 1;
                        if (Math.Abs(du) >= minSpanFt && dist < bestDists[slot])
                        {
                            bestDists[slot] = dist;
                            bestCols[slot] = colB;
                        }
                    }
                    else if (Math.Abs(du) <= alignTolFt)
                    {
                        int slot = dv > 0 ? 2 : 3;
                        if (Math.Abs(dv) >= minSpanFt && dist < bestDists[slot])
                        {
                            bestDists[slot] = dist;
                            bestCols[slot] = colB;
                        }
                    }
                }

                for (int slot = 0; slot < 4; slot++)
                {
                    if (bestCols[slot] != null)
                    {
                        pairs.Add((colA, bestCols[slot]!, bestDists[slot], bestDists[slot] > maxSpanFt));
                    }
                }
            }

            return pairs;
        }

        /// <summary>
        /// Проверяет, не стоит ли какая-либо промежуточная колонна M на отрезке между A и B.
        /// </summary>
        private static bool HasIntermediateColumnOnSegment(
            ColumnInfo colA,
            ColumnInfo colB,
            List<ColumnInfo> levelCols,
            double alignTolFt)
        {
            double ax = colA.Location.X, ay = colA.Location.Y;
            double vx = colB.Location.X - ax, vy = colB.Location.Y - ay;
            double lenSq = (vx * vx) + (vy * vy);
            if (lenSq < 1e-6) return false;
            double len = Math.Sqrt(lenSq);
            double ux = vx / len, uy = vy / len;

            double extraPad = MmToFeet(50.0);

            for (int i = 0; i < levelCols.Count; i++)
            {
                ColumnInfo m = levelCols[i];
                if (ReferenceEquals(m, colA) || ReferenceEquals(m, colB)) continue;

                double mx = m.Location.X - ax;
                double my = m.Location.Y - ay;
                double proj = (mx * ux) + (my * uy);
                if (proj <= len * 0.05 || proj >= len * 0.95) continue;

                double perp = Math.Abs((mx * uy) - (my * ux));
                double hitTol = Math.Max(alignTolFt, m.MaxHalfSectionFt + extraPad);
                if (perp <= hitTol)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Проверяет наличие дубликата балки между колоннами A и B на том же уровне:
        /// совпадение осей (направление + перекрытие пролёта) и пересечение 3D BoundingBox.
        /// </summary>
        private static bool HasDuplicateBeam(
            ColumnInfo colA,
            ColumnInfo colB,
            double targetTopElevFt,
            ElementId refLevelId,
            double alignTolFt,
            double beamWidthFt,
            double beamHeightFt,
            double customOffsetFt,
            List<ExistingBeamRecord> existingBeams)
        {
            XYZ pA = new XYZ(colA.Location.X, colA.Location.Y, 0.0);
            XYZ pB = new XYZ(colB.Location.X, colB.Location.Y, 0.0);
            XYZ ab = pB - pA;
            double spanLen = ab.GetLength();
            if (spanLen < 1e-4) return true;
            XYZ abDir = ab / spanLen;
            XYZ mid2D = (pA + pB) * 0.5;

            double topZ = targetTopElevFt + customOffsetFt;
            double candMinZ = topZ - Math.Max(beamHeightFt, MmToFeet(400.0)) - MmToFeet(150.0);
            double candMaxZ = topZ + MmToFeet(200.0);

            double axisPerpTol = Math.Max(alignTolFt, Math.Max(beamWidthFt * 0.6, MmToFeet(150.0)));
            double boxExpandXY = Math.Max(alignTolFt, beamWidthFt * 0.5 + MmToFeet(50.0));

            double candMinX = Math.Min(pA.X, pB.X) - boxExpandXY;
            double candMaxX = Math.Max(pA.X, pB.X) + boxExpandXY;
            double candMinY = Math.Min(pA.Y, pB.Y) - boxExpandXY;
            double candMaxY = Math.Max(pA.Y, pB.Y) + boxExpandXY;

            foreach (ExistingBeamRecord ex in existingBeams)
            {
                // 1. Быстрая отсечка по Z / уровню
                bool zOverlaps = (ex.MaxZ >= candMinZ) && (ex.MinZ <= candMaxZ);
                if (!zOverlaps)
                {
                    if (ex.ReferenceLevelId != refLevelId) continue;
                    // Даже при совпадении ReferenceLevel проверяем, что балка не на другом этаже по смещению
                    double midZ = (candMinZ + candMaxZ) * 0.5;
                    if (Math.Abs(((ex.MinZ + ex.MaxZ) * 0.5) - midZ) > MmToFeet(1200.0)) continue;
                }

                // 2. Быстрая отсечка по 3D BoundingBox
                if (ex.BBox != null)
                {
                    if (ex.BBox.Max.X + boxExpandXY < candMinX || ex.BBox.Min.X - boxExpandXY > candMaxX ||
                        ex.BBox.Max.Y + boxExpandXY < candMinY || ex.BBox.Min.Y - boxExpandXY > candMaxY)
                    {
                        continue;
                    }
                }

                // 3. Проверка совпадения осей (основная проверка)
                if (ex.Start2D != null && ex.End2D != null && ex.Dir2D != null && ex.Length2D > 1e-4)
                {
                    double cosAng = Math.Abs(abDir.DotProduct(ex.Dir2D));
                    if (cosAng < CollinearCosTol) continue;

                    XYZ v0 = ex.Start2D - pA;
                    XYZ v1 = ex.End2D - pA;
                    double perp0 = Math.Abs((v0.X * abDir.Y) - (v0.Y * abDir.X));
                    double perp1 = Math.Abs((v1.X * abDir.Y) - (v1.Y * abDir.X));
                    if (Math.Max(perp0, perp1) > axisPerpTol) continue;

                    double t0 = v0.DotProduct(abDir);
                    double t1 = v1.DotProduct(abDir);
                    double segMin = Math.Min(t0, t1);
                    double segMax = Math.Max(t0, t1);

                    double overlapStart = Math.Max(0.0, segMin);
                    double overlapEnd = Math.Min(spanLen, segMax);
                    double overlap = overlapEnd - overlapStart;

                    // Если существующая балка перекрывает >= 55% пролёта (с учётом обрезки до граней колонн!) — это дубликат!
                    double clearSpan = Math.Max(MmToFeet(200.0), spanLen - colA.MaxHalfSectionFt - colB.MaxHalfSectionFt);
                    if (overlap >= clearSpan * 0.55 || overlap >= spanLen * 0.50)
                    {
                        return true;
                    }
                }
                else if (ex.BBox != null)
                {
                    // Резервная проверка по BoundingBox для нестандартной балки без LocationCurve
                    if (mid2D.X >= ex.BBox.Min.X - axisPerpTol && mid2D.X <= ex.BBox.Max.X + axisPerpTol &&
                        mid2D.Y >= ex.BBox.Min.Y - axisPerpTol && mid2D.Y <= ex.BBox.Max.Y + axisPerpTol)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static ExistingBeamRecord CreateVirtualBeamRecord(
            ColumnInfo colA,
            ColumnInfo colB,
            double targetTopElevFt,
            ElementId refLevelId,
            double beamWidthFt,
            double beamHeightFt,
            double customOffsetFt)
        {
            XYZ s2d = new XYZ(colA.Location.X, colA.Location.Y, 0.0);
            XYZ e2d = new XYZ(colB.Location.X, colB.Location.Y, 0.0);
            XYZ diff = e2d - s2d;
            double len = diff.GetLength();
            XYZ dir = len > 1e-5 ? diff / len : XYZ.BasisX;

            double halfW = beamWidthFt * 0.5;
            double topZ = targetTopElevFt + customOffsetFt;
            double minZ = topZ - beamHeightFt;
            double maxZ = topZ;

            return new ExistingBeamRecord
            {
                BeamId = ElementId.InvalidElementId,
                ReferenceLevelId = refLevelId,
                Start2D = s2d,
                End2D = e2d,
                Dir2D = dir,
                Length2D = len,
                MinZ = minZ,
                MaxZ = maxZ,
                BBox = new BoundingBoxXYZ
                {
                    Min = new XYZ(Math.Min(s2d.X, e2d.X) - halfW, Math.Min(s2d.Y, e2d.Y) - halfW, minZ),
                    Max = new XYZ(Math.Max(s2d.X, e2d.X) + halfW, Math.Max(s2d.Y, e2d.Y) + halfW, maxZ)
                }
            };
        }

        #endregion

        #region Создание ригеля и соединение геометрии с колоннами

        private static FamilyInstance? CreateSingleBeam(
            Document doc,
            FamilySymbol beamSymbol,
            BeamPairCandidate pair,
            double targetTopZFt,
            string beamComment)
        {
            Level refLevel = pair.ReferenceLevel;
            double levelZ = refLevel.Elevation;

            // Создаём ось балки строго горизонтально на целевой абсолютной отметке targetTopZFt!
            XYZ startPt = new XYZ(pair.ColA.Location.X, pair.ColA.Location.Y, targetTopZFt);
            XYZ endPt = new XYZ(pair.ColB.Location.X, pair.ColB.Location.Y, targetTopZFt);
            if (startPt.DistanceTo(endPt) < MmToFeet(50.0))
            {
                return null;
            }

            Line beamLine = Line.CreateBound(startPt, endPt);
            FamilyInstance? beam = doc.Create.NewFamilyInstance(beamLine, beamSymbol, refLevel, StructuralType.Beam);
            if (beam == null) return null;

            // 1. Равномерное выравнивание по Z: Верх (0 = Top), геометрическое смещение Z = 0
            Parameter? yzJustParam = beam.get_Parameter(BuiltInParameter.YZ_JUSTIFICATION);
            if (yzJustParam is { IsReadOnly: false })
            {
                try { yzJustParam.Set(0); } catch { } // Uniform
            }

            Parameter? zJustParam = beam.get_Parameter(BuiltInParameter.Z_JUSTIFICATION);
            if (zJustParam is { IsReadOnly: false })
            {
                try { zJustParam.Set(0); } catch { } // Top
            }

            Parameter? zOffUniform = beam.get_Parameter(BuiltInParameter.Z_OFFSET_VALUE);
            if (zOffUniform is { IsReadOnly: false })
            {
                try { zOffUniform.Set(0.0); } catch { }
            }

            // 2. Явно фиксируем смещение начального и конечного уровня (Start/End Level Offset)
            double endLevelOffFt = targetTopZFt - levelZ;
            Parameter? end0 = beam.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION);
            Parameter? end1 = beam.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION);
            if (end0 is { IsReadOnly: false }) try { end0.Set(endLevelOffFt); } catch { }
            if (end1 is { IsReadOnly: false }) try { end1.Set(endLevelOffFt); } catch { }

            // 3. Структурное использование: Ригель (Girder)
            Parameter? usageParam = beam.get_Parameter(BuiltInParameter.INSTANCE_STRUCT_USAGE_PARAM);
            if (usageParam is { IsReadOnly: false })
            {
                try { usageParam.Set((int)StructuralInstanceUsage.Girder); } catch { }
            }

            // 4. Пометка в комментарии + ExtensibleStorage-маркер для надёжного удаления при повторном запуске
            string finalComment = string.IsNullOrWhiteSpace(beamComment) ? DefaultAutoBeamComment : beamComment.Trim();
            Parameter? commentParam = beam.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
            if (commentParam is { IsReadOnly: false })
            {
                try { commentParam.Set(finalComment); } catch { }
            }
            TagAutoBeamElement(beam);

            return beam;
        }

        /// <summary>
        /// Проверяет реальную физическую верхнюю грань созданного ригеля (BoundingBox.Max.Z)
        /// и при расхождении > 2 мм (например, у двутавров с локальным нулём в центре сечения)
        /// точно корректирует Z-смещение так, чтобы верх ригеля совпадал с targetTopZFt.
        /// </summary>
        private static void AlignBeamPhysicalTopToTargetZ(FamilyInstance beam, double targetTopZFt)
        {
            try
            {
                BoundingBoxXYZ? bb = beam.get_BoundingBox(null);
                if (bb == null) return;

                double deltaZ = targetTopZFt - bb.Max.Z;
                if (Math.Abs(deltaZ) <= MmToFeet(2.0) || Math.Abs(deltaZ) > MmToFeet(3000.0))
                {
                    return;
                }

                Parameter? zOff = beam.get_Parameter(BuiltInParameter.Z_OFFSET_VALUE);
                if (zOff is { IsReadOnly: false })
                {
                    zOff.Set(zOff.AsDouble() + deltaZ);
                    return;
                }

                Parameter? end0 = beam.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION);
                Parameter? end1 = beam.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION);
                if (end0 is { IsReadOnly: false } && end1 is { IsReadOnly: false })
                {
                    end0.Set(end0.AsDouble() + deltaZ);
                    end1.Set(end1.AsDouble() + deltaZ);
                }
            }
            catch { }
        }

        private static bool IsPluginBeamInstance(FamilyInstance beam, Schema? schema, string customComment)
        {
            if (schema != null)
            {
                try
                {
                    Entity ent = beam.GetEntity(schema);
                    if (ent.IsValid()) return true;
                }
                catch { }
            }

            string comment = (beam.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? string.Empty).Trim();
            return comment.Equals(DefaultAutoBeamComment, StringComparison.OrdinalIgnoreCase) ||
                   (!string.IsNullOrEmpty(customComment) && comment.Equals(customComment, StringComparison.OrdinalIgnoreCase));
        }

        public static (int TotalCount, int PluginCount, int OtherCount) CountDeletableBeams(
            Document doc,
            string? customComment = null)
        {
            Schema? schema = null;
            try { schema = Schema.Lookup(BeamStorageGuid); } catch { }
            string trimmedCustom = (customComment ?? string.Empty).Trim();

            int pluginCount = 0;
            int otherCount = 0;

            foreach (FamilyInstance beam in new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFraming)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .Where(b => b.SuperComponent == null))
            {
                if (SheetLayoutEngine.IsSitePlanElement(doc, beam)) continue;

                if (IsPluginBeamInstance(beam, schema, trimmedCustom))
                    pluginCount++;
                else
                    otherCount++;
            }

            return (pluginCount + otherCount, pluginCount, otherCount);
        }

        public static int DeleteAllBeams(
            Document doc,
            bool onlyPluginBeams,
            string? customComment = null)
        {
            Schema? schema = null;
            try { schema = Schema.Lookup(BeamStorageGuid); } catch { }
            string trimmedCustom = (customComment ?? string.Empty).Trim();

            List<ElementId> toDelete = [];
            foreach (FamilyInstance beam in new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFraming)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .Where(b => b.SuperComponent == null))
            {
                if (SheetLayoutEngine.IsSitePlanElement(doc, beam)) continue;
                if (onlyPluginBeams && !IsPluginBeamInstance(beam, schema, trimmedCustom)) continue;

                if (beam.Pinned)
                {
                    try { beam.Pinned = false; } catch { }
                }
                toDelete.Add(beam.Id);
            }

            if (toDelete.Count == 0) return 0;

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

        /// <summary>
        /// Удаляет старые ригели, созданные предыдущими запусками плагина (по ExtensibleStorage-маркеру
        /// или по комментарию «Ригель (авто)» / пользовательскому комментарию).
        /// Если выделены конкретные колонны — удаляет только старые авто-ригели, примыкающие к этим колоннам.
        /// </summary>
        private static int DeletePreviousAutoBeams(
            Document doc,
            ICollection<ElementId> selectedIds,
            ColumnBeamsSettings settings)
        {
            Schema? schema = null;
            try { schema = Schema.Lookup(BeamStorageGuid); } catch { }

            string customComment = (settings.BeamComment ?? string.Empty).Trim();

            // Проверяем, выделил ли пользователь конкретные колонны
            List<XYZ> selectedColPts = [];
            if (selectedIds != null && selectedIds.Count > 0)
            {
                foreach (ElementId id in selectedIds)
                {
                    if (doc.GetElement(id) is FamilyInstance fi && fi.Category != null && fi.Location is LocationPoint lp)
                    {
                        long catVal = fi.Category.Id.Value;
                        if (catVal == (long)BuiltInCategory.OST_StructuralColumns ||
                            (settings.IncludeArchitecturalColumns && catVal == (long)BuiltInCategory.OST_Columns))
                        {
                            selectedColPts.Add(lp.Point);
                        }
                    }
                }
            }

            bool filterBySelectedCols = selectedColPts.Count > 0;
            double touchTolFt = MmToFeet(450.0);

            List<ElementId> toDelete = [];
            foreach (FamilyInstance beam in new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFraming)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>())
            {
                bool isPluginBeam = false;
                if (schema != null)
                {
                    try
                    {
                        Entity ent = beam.GetEntity(schema);
                        if (ent.IsValid()) isPluginBeam = true;
                    }
                    catch { }
                }

                if (!isPluginBeam)
                {
                    string comment = (beam.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? string.Empty).Trim();
                    if (comment.Equals(DefaultAutoBeamComment, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrEmpty(customComment) && comment.Equals(customComment, StringComparison.OrdinalIgnoreCase)))
                    {
                        isPluginBeam = true;
                    }
                }

                if (!isPluginBeam) continue;

                if (filterBySelectedCols)
                {
                    bool touchesSelection = false;
                    if (beam.Location is LocationCurve { Curve: Curve c })
                    {
                        XYZ p0 = c.GetEndPoint(0);
                        XYZ p1 = c.GetEndPoint(1);
                        touchesSelection = selectedColPts.Any(cp =>
                            Distance2D(cp, p0) <= touchTolFt || Distance2D(cp, p1) <= touchTolFt);
                    }
                    if (!touchesSelection) continue;
                }

                toDelete.Add(beam.Id);
            }

            if (toDelete.Count == 0) return 0;

            int deleted = 0;
            try
            {
                ICollection<ElementId> res = doc.Delete(toDelete);
                deleted = toDelete.Count;
            }
            catch
            {
                foreach (ElementId id in toDelete)
                {
                    try
                    {
                        doc.Delete(id);
                        deleted++;
                    }
                    catch { }
                }
            }

            return deleted;
        }

        private static Schema GetOrCreateBeamSchema()
        {
            if (_beamSchema != null) return _beamSchema;
            _beamSchema = Schema.Lookup(BeamStorageGuid);
            if (_beamSchema == null)
            {
                SchemaBuilder sb = new SchemaBuilder(BeamStorageGuid);
                sb.SetReadAccessLevel(AccessLevel.Public);
                sb.SetWriteAccessLevel(AccessLevel.Public);
                sb.SetSchemaName("ColumnBeamsAutoMarker");
                sb.AddSimpleField("Tag", typeof(string));
                _beamSchema = sb.Finish();
            }
            return _beamSchema;
        }

        private static void TagAutoBeamElement(Element el)
        {
            try
            {
                Entity ent = new Entity(GetOrCreateBeamSchema());
                ent.Set("Tag", "AUTO_BEAM");
                el.SetEntity(ent);
            }
            catch { }
        }

        private static void TryJoinBeamWithColumn(
            Document doc,
            FamilyInstance beam,
            ColumnInfo col,
            ColumnBeamsResult result)
        {
            // Колонны из связанных файлов нельзя соединить через JoinGeometryUtils в текущем документе
            if (col.IsFromLink || col.HostElement == null)
            {
                return;
            }

            FamilyInstance colElem = col.HostElement;

            try
            {
                if (!JoinGeometryUtils.AreElementsJoined(doc, beam, colElem))
                {
                    JoinGeometryUtils.JoinGeometry(doc, beam, colElem);
                }

                if (JoinGeometryUtils.AreElementsJoined(doc, beam, colElem))
                {
                    // Порядок вырезания: колонна должна вырезать балку (colElem = cutting, beam = cut)
                    if (!JoinGeometryUtils.IsCuttingElementInJoin(doc, colElem, beam))
                    {
                        JoinGeometryUtils.SwitchJoinOrder(doc, colElem, beam);
                    }
                }
            }
            catch (Exception ex)
            {
                result.JoinErrorsCount++;
                AddIssue(
                    result,
                    "Ошибка соединения геометрии",
                    [col],
                    $"Ригель ID {beam.Id.Value} и колонна ID {col.ColumnId.Value}: {ex.Message}");
            }
        }

        #endregion

        #region Геометрические и вспомогательные функции

        private static double NormalizeAngleZeroToPi(double rad)
        {
            double a = rad % Math.PI;
            if (a < 0) a += Math.PI;
            return a;
        }

        /// <summary>
        /// Приводит угол к диапазону [-π/4, +π/4), поскольку ортогональная сетка инвариантна к повороту на 90°.
        /// </summary>
        private static double NormalizeAngleModHalfPi(double rad)
        {
            const double halfPi = Math.PI * 0.5;
            double a = rad % halfPi;
            if (a < -Math.PI * 0.25) a += halfPi;
            if (a >= Math.PI * 0.25) a -= halfPi;
            return a;
        }

        private static double AngleModHalfPiDistance(double a, double b)
        {
            double diff = Math.Abs(NormalizeAngleModHalfPi(a - b));
            return diff;
        }

        private static double? FindDominantAngleModHalfPi(IEnumerable<double> angles)
        {
            List<double> list = angles.ToList();
            if (list.Count == 0) return null;

            double clusterTol = 2.0 * Math.PI / 180.0;
            int bestCount = 0;
            double bestAvg = 0.0;

            for (int i = 0; i < list.Count; i++)
            {
                double anchor = list[i];
                int count = 0;
                double sumDelta = 0.0;

                for (int j = 0; j < list.Count; j++)
                {
                    double delta = NormalizeAngleModHalfPi(list[j] - anchor);
                    if (Math.Abs(delta) <= clusterTol)
                    {
                        count++;
                        sumDelta += delta;
                    }
                }

                if (count > bestCount)
                {
                    bestCount = count;
                    bestAvg = NormalizeAngleModHalfPi(anchor + (sumDelta / count));
                }
            }

            return bestCount > 0 ? bestAvg : null;
        }

        private static double Distance2D(XYZ a, XYZ b)
        {
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            return Math.Sqrt((dx * dx) + (dy * dy));
        }

        private static (long, long) MakePairKey(ColumnInfo a, ColumnInfo b)
        {
            long idA = (a.IsFromLink ? (a.LinkInstanceId!.Value * 1000000000L) : 0L) + a.ColumnId.Value;
            long idB = (b.IsFromLink ? (b.LinkInstanceId!.Value * 1000000000L) : 0L) + b.ColumnId.Value;
            return idA <= idB ? (idA, idB) : (idB, idA);
        }

        private static string FormatColIds(ColumnInfo a, ColumnInfo b)
        {
            string sA = a.IsFromLink ? $"связь:{a.ColumnId.Value}" : a.ColumnId.Value.ToString();
            string sB = b.IsFromLink ? $"связь:{b.ColumnId.Value}" : b.ColumnId.Value.ToString();
            return $"[{sA} — {sB}]";
        }

        private static void AddIssue(
            ColumnBeamsResult result,
            string category,
            IEnumerable<ColumnInfo> involvedCols,
            string description)
        {
            List<ElementId> hostIds = [];
            foreach (ColumnInfo c in involvedCols)
            {
                if (!c.IsFromLink && c.ColumnId != ElementId.InvalidElementId)
                {
                    hostIds.Add(c.ColumnId);
                    result.ProblemHostColumnIds.Add(c.ColumnId);
                }
            }

            result.Issues.Add(new ColumnBeamIssue
            {
                Category = category,
                HostColumnIds = hostIds,
                Description = description
            });
        }

        #endregion
    }
}
