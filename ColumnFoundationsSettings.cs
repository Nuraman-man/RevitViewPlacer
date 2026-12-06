using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    /// <summary>
    /// Режим построения фундаментов под колоннами.
    /// </summary>
    public enum FoundationMode
    {
        Isolated, // Столбчатые (отдельный фундамент под каждую колонну)
        Strip,    // Ленточные (лента между соседними колоннами вдоль осей)
        Slab      // Плита (общая фундаментная плита по выпуклой оболочке колонн)
    }

    /// <summary>
    /// Способ выбора действия при обнаружении пересечений столбчатых фундаментов соседних колонн.
    /// </summary>
    public enum OverlapResolutionAction
    {
        KeepAndWarn,
        MergeToSlab,
        ReduceMargin,
        Cancel
    }

    /// <summary>
    /// Способ построения ленточного фундамента в режиме 2.
    /// </summary>
    public enum StripElementKind
    {
        StructuralWall,
        LineBasedFoundationFamily
    }

    /// <summary>
    /// Сохраняемые настройки команды «Фундаменты по колоннам».
    /// Все линейные значения хранятся в миллиметрах (конвертация в футы через UnitUtils / UnitTypeId).
    /// </summary>
    public sealed class ColumnFoundationsSettings
    {
        public int ConfigVersion { get; set; } = 1;

        public FoundationMode Mode { get; set; } = FoundationMode.Isolated;
        public ColumnSearchScope SearchScope { get; set; } = ColumnSearchScope.ActiveView;
        public bool LowestColumnPerStackOnly { get; set; } = true;

        // Режим 1: Столбчатые
        public string? IsolatedFamilyName { get; set; }
        public string? IsolatedTypeName { get; set; }
        public double IsolatedMarginMm { get; set; } = 300.0;
        public double IsolatedRoundingModuleMm { get; set; } = 100.0;
        public double IsolatedThicknessMm { get; set; } = 400.0;
        public string ParamLengthName { get; set; } = string.Empty;
        public string ParamWidthName { get; set; } = string.Empty;
        public string ParamThicknessName { get; set; } = string.Empty;

        // Режим 2: Ленточные
        public StripElementKind StripKind { get; set; } = StripElementKind.StructuralWall;
        public string? StripWallTypeName { get; set; }
        public string? StripFamilyName { get; set; }
        public string? StripFamilyTypeName { get; set; }
        public double StripWidthMm { get; set; } = 400.0;
        public double StripHeightMm { get; set; } = 600.0;
        public GridDirectionMode StripDirectionMode { get; set; } = GridDirectionMode.Auto;
        public double StripAlignmentToleranceMm { get; set; } = 100.0;
        public double StripMaxSpanMm { get; set; } = 12000.0;

        // Режим 3: Плита
        public string? SlabFloorTypeName { get; set; }
        public double SlabMarginMm { get; set; } = 500.0;

        // Отметки, связи, бетонная подготовка и дубли
        public double TopElevationMm { get; set; } = -550.0;
        public bool ExtendColumnsToFoundation { get; set; } = true;
        public bool CreateLeanConcrete { get; set; } = false;
        public double LeanConcreteThicknessMm { get; set; } = 100.0;
        public double LeanConcreteExtraMarginMm { get; set; } = 100.0;
        public string? LeanConcreteFloorTypeName { get; set; }
        public bool JoinGeometryWithColumns { get; set; } = true;
        public bool ReplaceExisting { get; set; } = false;

        private static readonly string ConfigFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RevitViewPlacer",
            "ColumnFoundationsConfig.json");

        public static ColumnFoundationsSettings Load()
        {
            try
            {
                if (File.Exists(ConfigFilePath))
                {
                    string json = File.ReadAllText(ConfigFilePath);
                    ColumnFoundationsSettings? loaded = JsonSerializer.Deserialize<ColumnFoundationsSettings>(json);
                    if (loaded != null)
                    {
                        loaded.Normalize();
                        return loaded;
                    }
                }
            }
            catch
            {
                // Возврат настроек по умолчанию
            }

            return new ColumnFoundationsSettings();
        }

        public void Save()
        {
            try
            {
                Normalize();
                string? dir = Path.GetDirectoryName(ConfigFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(ConfigFilePath, json);
            }
            catch { }
        }

        public void Normalize()
        {
            if (double.IsNaN(IsolatedMarginMm) || IsolatedMarginMm < 0.0 || IsolatedMarginMm > 5000.0)
                IsolatedMarginMm = 300.0;
            if (double.IsNaN(IsolatedRoundingModuleMm) || IsolatedRoundingModuleMm < 10.0 || IsolatedRoundingModuleMm > 1000.0)
                IsolatedRoundingModuleMm = 100.0;
            if (double.IsNaN(IsolatedThicknessMm) || IsolatedThicknessMm < 100.0 || IsolatedThicknessMm > 5000.0)
                IsolatedThicknessMm = 400.0;
            if (double.IsNaN(StripWidthMm) || StripWidthMm < 150.0 || StripWidthMm > 5000.0)
                StripWidthMm = 400.0;
            if (double.IsNaN(StripHeightMm) || StripHeightMm < 150.0 || StripHeightMm > 5000.0)
                StripHeightMm = 600.0;
            if (double.IsNaN(StripAlignmentToleranceMm) || StripAlignmentToleranceMm < 1.0 || StripAlignmentToleranceMm > 2000.0)
                StripAlignmentToleranceMm = 100.0;
            if (double.IsNaN(StripMaxSpanMm) || StripMaxSpanMm < 500.0 || StripMaxSpanMm > 100000.0)
                StripMaxSpanMm = 12000.0;
            if (double.IsNaN(SlabMarginMm) || SlabMarginMm < 0.0 || SlabMarginMm > 5000.0)
                SlabMarginMm = 500.0;
            if (double.IsNaN(TopElevationMm) || TopElevationMm < -20000.0 || TopElevationMm > 20000.0)
                TopElevationMm = -550.0;
            if (double.IsNaN(LeanConcreteThicknessMm) || LeanConcreteThicknessMm < 30.0 || LeanConcreteThicknessMm > 500.0)
                LeanConcreteThicknessMm = 100.0;
            if (double.IsNaN(LeanConcreteExtraMarginMm) || LeanConcreteExtraMarginMm < 0.0 || LeanConcreteExtraMarginMm > 1000.0)
                LeanConcreteExtraMarginMm = 100.0;

            ParamLengthName ??= string.Empty;
            ParamWidthName ??= string.Empty;
            ParamThicknessName ??= string.Empty;
        }
    }

    public sealed class FoundationFamilyOption
    {
        public ElementId SymbolId { get; init; } = ElementId.InvalidElementId;
        public string FamilyName { get; init; } = string.Empty;
        public string TypeName { get; init; } = string.Empty;
        public string DisplayName => $"{FamilyName} : {TypeName}";
        public override string ToString() => DisplayName;
    }

    public sealed class FoundationSlabTypeOption
    {
        public ElementId FloorTypeId { get; init; } = ElementId.InvalidElementId;
        public string Name { get; init; } = string.Empty;
        public double ThicknessMm { get; init; }
        public bool IsFoundationSlab { get; init; }
        public string DisplayName => ThicknessMm > 0.5 ? $"{Name} ({ThicknessMm:0} мм)" : Name;
        public override string ToString() => DisplayName;
    }

    public sealed class FoundationWallTypeOption
    {
        public ElementId WallTypeId { get; init; } = ElementId.InvalidElementId;
        public string Name { get; init; } = string.Empty;
        public double WidthMm { get; init; }
        public string DisplayName => WidthMm > 0.5 ? $"{Name} ({WidthMm:0} мм)" : Name;
        public override string ToString() => DisplayName;
    }

    public sealed class FoundationColumnInfo
    {
        public ElementId ColumnId { get; init; } = ElementId.InvalidElementId;
        public FamilyInstance Element { get; init; } = null!;
        public XYZ Location { get; init; } = XYZ.Zero;
        public double RotationRad { get; init; }
        public double SectionWidthFt { get; init; }
        public double SectionDepthFt { get; init; }
        public ElementId BaseLevelId { get; init; } = ElementId.InvalidElementId;
        public double BaseOffsetFt { get; init; }
        public double BaseElevationFt { get; init; }
    }

    public sealed class IsolatedOverlapConflict
    {
        public FoundationColumnInfo ColA { get; init; } = null!;
        public FoundationColumnInfo ColB { get; init; } = null!;
        public double CenterDistMm { get; init; }
        public double OverlapDepthMm { get; init; }
    }

    public sealed class FoundationIssue
    {
        public string Category { get; init; } = string.Empty;
        public List<ElementId> ColumnIds { get; init; } = [];
        public string Description { get; init; } = string.Empty;
    }

    public sealed class ColumnFoundationsResult
    {
        public bool WasCancelled { get; set; }
        public bool UsedSelection { get; set; }
        public FoundationMode EffectiveMode { get; set; }
        public int ColumnsFoundTotal { get; set; }
        public int ColumnsProcessed { get; set; }
        public int StackedUpperColumnsSkipped { get; set; }
        public int SlantedSkippedCount { get; set; }
        public int FoundationsCreatedCount { get; set; }
        public int LeanConcreteCreatedCount { get; set; }
        public int ReplacedExistingCount { get; set; }
        public int DuplicatesSkippedCount { get; set; }
        public int OverlapConflictsCount { get; set; }
        public int JoinErrorsCount { get; set; }
        public int CreationErrorsCount { get; set; }
        public double ElapsedSeconds { get; set; }

        public Dictionary<string, int> CreatedByTypeName { get; } = new(StringComparer.CurrentCultureIgnoreCase);
        public List<ElementId> CreatedFoundationIds { get; } = [];
        public List<FoundationIssue> Issues { get; } = [];
        public HashSet<ElementId> ProblemColumnIds { get; } = [];
        public List<string> Notes { get; } = [];
    }
}
