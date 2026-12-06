using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    /// <summary>
    /// Область поиска колонн, если в модели нет активного выделения.
    /// </summary>
    public enum ColumnSearchScope
    {
        ActiveView,
        EntireModel
    }

    /// <summary>
    /// Режим определения ортогональных направлений сетки для соединения колонн.
    /// </summary>
    public enum GridDirectionMode
    {
        /// <summary>
        /// Автовыбор: сравнивает выравнивание вдоль осей проекта (X/Y), доминирующего поворота колонн
        /// и осей сетки модели (Grid), выбирая направление с наибольшим числом корректных пролётов.
        /// </summary>
        Auto,

        /// <summary>
        /// Строго вдоль глобальных осей проекта X и Y.
        /// </summary>
        ProjectAxesXY,

        /// <summary>
        /// Вдоль локальных осей поворота каждой колонны.
        /// </summary>
        ColumnRotation
    }

    /// <summary>
    /// Режим привязки верха создаваемого ригеля по высоте.
    /// </summary>
    public enum BeamTopElevationMode
    {
        /// <summary>
        /// Верх ригеля совмещён с верхом колонны (смещение 0 мм).
        /// </summary>
        AtColumnTop,

        /// <summary>
        /// Верх ригеля смещён на заданную величину (в мм) от верха колонны.
        /// </summary>
        OffsetFromColumnTop
    }

    /// <summary>
    /// Сохраняемые настройки команды «Ригели по колоннам».
    /// Все линейные размеры хранятся в миллиметрах.
    /// </summary>
    public sealed class ColumnBeamsSettings
    {
        public int ConfigVersion { get; set; } = 1;
        public string? SelectedBeamFamilyName { get; set; }
        public string? SelectedBeamTypeName { get; set; }
        public ColumnSearchScope SearchScope { get; set; } = ColumnSearchScope.ActiveView;
        public bool IncludeArchitecturalColumns { get; set; } = false;
        public bool IncludeLinkedColumns { get; set; } = false;
        public GridDirectionMode DirectionMode { get; set; } = GridDirectionMode.Auto;
        public double AlignmentToleranceMm { get; set; } = 100.0;
        public double MaxSpanMm { get; set; } = 12000.0;
        public BeamTopElevationMode ElevationMode { get; set; } = BeamTopElevationMode.AtColumnTop;
        public double TopOffsetMm { get; set; } = 0.0;
        public bool ReplacePreviousAutoBeams { get; set; } = true;
        public bool JoinGeometryWithColumns { get; set; } = true;
        public string BeamComment { get; set; } = "Ригель (авто)";

        private static readonly string ConfigFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RevitViewPlacer",
            "ColumnBeamsConfig.json");

        public static ColumnBeamsSettings Load()
        {
            try
            {
                if (File.Exists(ConfigFilePath))
                {
                    string json = File.ReadAllText(ConfigFilePath);
                    ColumnBeamsSettings? loaded = JsonSerializer.Deserialize<ColumnBeamsSettings>(json);
                    if (loaded != null)
                    {
                        loaded.ClampToValidRanges();
                        return loaded;
                    }
                }
            }
            catch
            {
                // При повреждении файла возвращаем значения по умолчанию
            }

            return new ColumnBeamsSettings();
        }

        public void Save()
        {
            try
            {
                ClampToValidRanges();
                string? dir = Path.GetDirectoryName(ConfigFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(ConfigFilePath, json);
            }
            catch
            {
                // Ошибка записи конфига не должна прерывать команду
            }
        }

        public void ClampToValidRanges()
        {
            if (double.IsNaN(AlignmentToleranceMm) || double.IsInfinity(AlignmentToleranceMm) || AlignmentToleranceMm < 1.0)
                AlignmentToleranceMm = 100.0;
            if (AlignmentToleranceMm > 2000.0)
                AlignmentToleranceMm = 2000.0;

            if (double.IsNaN(MaxSpanMm) || double.IsInfinity(MaxSpanMm) || MaxSpanMm < 500.0)
                MaxSpanMm = 12000.0;
            if (MaxSpanMm > 100000.0)
                MaxSpanMm = 100000.0;

            if (double.IsNaN(TopOffsetMm) || double.IsInfinity(TopOffsetMm))
                TopOffsetMm = 0.0;
            if (TopOffsetMm < -5000.0) TopOffsetMm = -5000.0;
            if (TopOffsetMm > 5000.0) TopOffsetMm = 5000.0;

            BeamComment ??= "Ригель (авто)";
        }
    }

    /// <summary>
    /// Описание типоразмера балки (OST_StructuralFraming) для выбора в окне WPF.
    /// </summary>
    public sealed class BeamTypeOption
    {
        public ElementId SymbolId { get; init; } = ElementId.InvalidElementId;
        public string FamilyName { get; init; } = string.Empty;
        public string TypeName { get; init; } = string.Empty;
        public double? WidthMm { get; init; }
        public double? HeightMm { get; init; }

        public string DisplayName => $"{FamilyName} : {TypeName}";

        public string DimensionsText
        {
            get
            {
                if (WidthMm.HasValue && HeightMm.HasValue)
                    return $"b = {Math.Round(WidthMm.Value):0} мм × h = {Math.Round(HeightMm.Value):0} мм";
                if (WidthMm.HasValue)
                    return $"b = {Math.Round(WidthMm.Value):0} мм";
                if (HeightMm.HasValue)
                    return $"h = {Math.Round(HeightMm.Value):0} мм";
                return "параметры b / h не заданы в типе";
            }
        }

        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// Извлечённые геометрические и уровневые характеристики вертикальной колонны.
    /// Все линейные значения хранятся во внутренних единицах Revit (футах).
    /// </summary>
    public sealed class ColumnInfo
    {
        public ElementId ColumnId { get; init; } = ElementId.InvalidElementId;
        public ElementId? LinkInstanceId { get; init; }
        public bool IsFromLink => LinkInstanceId != null && LinkInstanceId != ElementId.InvalidElementId;
        public FamilyInstance? HostElement { get; init; }
        public XYZ Location { get; init; } = XYZ.Zero;
        public double RotationRad { get; init; }
        public ElementId BaseLevelId { get; init; } = ElementId.InvalidElementId;
        public double BaseElevationFt { get; init; }
        public ElementId TopLevelId { get; init; } = ElementId.InvalidElementId;
        public string TopLevelName { get; init; } = string.Empty;
        public double TopLevelElevationFt { get; init; }
        public double TopElevationFt { get; init; }
        public double SectionWidthFt { get; init; }
        public double SectionDepthFt { get; init; }
        public double ProjectedWidthXFt { get; init; }
        public double ProjectedDepthYFt { get; init; }
        public double MaxHalfSectionFt => Math.Max(SectionWidthFt, SectionDepthFt) * 0.5;
    }

    /// <summary>
    /// Запись о проблемной колонне или паре колонн для итогового отчёта.
    /// </summary>
    public sealed class ColumnBeamIssue
    {
        public string Category { get; init; } = string.Empty;
        public List<ElementId> HostColumnIds { get; init; } = [];
        public string Description { get; init; } = string.Empty;
    }

    /// <summary>
    /// Итоговый результат выполнения команды «Ригели по колоннам».
    /// </summary>
    public sealed class ColumnBeamsResult
    {
        public bool WasCancelled { get; set; }
        public bool UsedSelection { get; set; }
        public int ColumnsFoundTotal { get; set; }
        public int VerticalColumnsUsed { get; set; }
        public int SlantedSkippedCount { get; set; }
        public int OldBeamsDeletedCount { get; set; }
        public int BeamsCreatedCount { get; set; }
        public int DuplicatesSkippedCount { get; set; }
        public int SpanExceededSkippedCount { get; set; }
        public int DifferentElevationPairsCount { get; set; }
        public int JoinErrorsCount { get; set; }
        public int CreationErrorsCount { get; set; }
        public double ElapsedSeconds { get; set; }

        public List<ElementId> CreatedBeamIds { get; } = [];
        public List<ColumnBeamIssue> Issues { get; } = [];
        public HashSet<ElementId> ProblemHostColumnIds { get; } = [];
        public List<string> DirectionSummaryLines { get; } = [];
    }
}
