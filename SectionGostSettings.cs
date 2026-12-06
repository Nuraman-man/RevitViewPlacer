using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    /// <summary>
    /// Уровень детализации вида разреза в настройках ГОСТ 21.501.
    /// </summary>
    public enum SectionDetailMode
    {
        Medium,
        Fine
    }

    /// <summary>
    /// Режим выбора разрезов для обработки.
    /// </summary>
    public enum SectionTargetScope
    {
        ActiveSectionOnly,
        AllProjectSections
    }

    /// <summary>
    /// Сохраняемые настройки команды ГОСТ-оформления разрезов (ГОСТ 21.501).
    /// Все линейные размеры хранятся в миллиметрах и конвертируются через UnitUtils / UnitTypeId.
    /// </summary>
    public sealed class SectionGostSettings
    {
        public int ConfigVersion { get; set; } = 1;

        // Область обработки и автосоздание разрезов
        public SectionTargetScope TargetScope { get; set; } = SectionTargetScope.AllProjectSections;
        public bool AutoCreateMissingStandardSections { get; set; } = true;

        // А. Вид, шаблон и графика
        public int Scale { get; set; } = 100;
        public SectionDetailMode DetailMode { get; set; } = SectionDetailMode.Fine;
        public string ViewTemplateName { get; set; } = "АР Разрез ЭП";
        public bool ApplyViewTemplate { get; set; } = true;
        public double CropSideMarginMm { get; set; } = 3000.0;
        public double CropVerticalMarginMm { get; set; } = 2000.0;
        public string ConcretePatternName { get; set; } = "ГОСТ_Бетон_45";
        public string BrickPatternName { get; set; } = "ГОСТ_Кирпич_Крест";
        public string InsulationPatternName { get; set; } = "ГОСТ_Утеплитель";

        // Б. Оси, уровни и высотные отметки
        public double CloseLevelThresholdMm { get; set; } = 400.0;
        public double CloseLevelStepHorizontalMm { get; set; } = 18.0; // на листе (мм)
        public string SpotElevationTypeName { get; set; } = "Отметка ГОСТ";
        public bool AddGroundAndFoundationMarks { get; set; } = true;

        // В. Размеры
        public string DimensionTypeName { get; set; } = "ГОСТ_Разрез_Линейный";
        public bool AddVerticalDimensions { get; set; } = true;
        public bool AddHorizontalAxisDimensions { get; set; } = true;

        // Г. Подписи и шрифт ГОСТ
        public string GostFontName { get; set; } = "GOST type A";
        public string TitleTextTypeName { get; set; } = "ГОСТ тип А 3.5мм";
        public string BodyTextTypeName { get; set; } = "ГОСТ тип А 2.5мм";
        public bool TagRooms { get; set; } = true;
        public string PreferredRoomTagTypeName { get; set; } = string.Empty;
        public bool AddMultilayerCallouts { get; set; } = true;
        public bool MarkColumnsAndBeams { get; set; } = true;
        public bool ShowStructuralSectionSizes { get; set; } = true;
        public bool WriteMarksToModelTypes { get; set; } = true;

        // Д–Е. Привязка к планам и листу
        public bool EnsureVisibleOnFloorPlans { get; set; } = true;
        public int HideSectionAtScaleCoarserThan { get; set; } = 500;
        public bool CenterOnSheetWithoutChangingScale { get; set; } = true;

        private static readonly string ConfigFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RevitViewPlacer",
            "SectionGostConfig.json");

        public static SectionGostSettings Load()
        {
            try
            {
                if (File.Exists(ConfigFilePath))
                {
                    string json = File.ReadAllText(ConfigFilePath);
                    SectionGostSettings? cfg = JsonSerializer.Deserialize<SectionGostSettings>(json);
                    if (cfg != null)
                    {
                        cfg.Normalize();
                        return cfg;
                    }
                }
            }
            catch
            {
                // Возвращаем настройки по умолчанию при ошибке чтения
            }

            return new SectionGostSettings();
        }

        public void Save()
        {
            try
            {
                Normalize();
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
                // Не прерываем работу команды при ошибке записи конфига
            }
        }

        public void Normalize()
        {
            if (Scale < 10 || Scale > 1000) Scale = 100;
            if (double.IsNaN(CropSideMarginMm) || CropSideMarginMm < 500.0 || CropSideMarginMm > 20000.0)
                CropSideMarginMm = 3000.0;
            if (double.IsNaN(CropVerticalMarginMm) || CropVerticalMarginMm < 500.0 || CropVerticalMarginMm > 15000.0)
                CropVerticalMarginMm = 2000.0;
            if (double.IsNaN(CloseLevelThresholdMm) || CloseLevelThresholdMm < 100.0 || CloseLevelThresholdMm > 2000.0)
                CloseLevelThresholdMm = 400.0;
            if (double.IsNaN(CloseLevelStepHorizontalMm) || CloseLevelStepHorizontalMm < 8.0 || CloseLevelStepHorizontalMm > 60.0)
                CloseLevelStepHorizontalMm = 18.0;
            if (HideSectionAtScaleCoarserThan < 100 || HideSectionAtScaleCoarserThan > 5000)
                HideSectionAtScaleCoarserThan = 500;

            if (string.IsNullOrWhiteSpace(ViewTemplateName)) ViewTemplateName = "АР Разрез ЭП";
            if (string.IsNullOrWhiteSpace(SpotElevationTypeName)) SpotElevationTypeName = "Отметка ГОСТ";
            if (string.IsNullOrWhiteSpace(DimensionTypeName)) DimensionTypeName = "ГОСТ_Разрез_Линейный";
            if (string.IsNullOrWhiteSpace(GostFontName)) GostFontName = "GOST type A";
            if (string.IsNullOrWhiteSpace(TitleTextTypeName)) TitleTextTypeName = "ГОСТ тип А 3.5мм";
            if (string.IsNullOrWhiteSpace(BodyTextTypeName)) BodyTextTypeName = "ГОСТ тип А 2.5мм";
            if (string.IsNullOrWhiteSpace(ConcretePatternName)) ConcretePatternName = "ГОСТ_Бетон_45";
            if (string.IsNullOrWhiteSpace(BrickPatternName)) BrickPatternName = "ГОСТ_Кирпич_Крест";
            if (string.IsNullOrWhiteSpace(InsulationPatternName)) InsulationPatternName = "ГОСТ_Утеплитель";
            PreferredRoomTagTypeName ??= string.Empty;
        }
    }

    /// <summary>
    /// Отчёт по обработке одного разреза.
    /// </summary>
    public sealed class SectionItemReport
    {
        public ElementId SectionId { get; init; } = ElementId.InvalidElementId;
        public string SectionName { get; set; } = string.Empty;
        public bool Succeeded { get; set; }
        public int DimensionsAdded { get; set; }
        public int DimensionsSkippedDuplicate { get; set; }
        public int SpotElevationsAdded { get; set; }
        public int RoomTagsAdded { get; set; }
        public int RoomNotesFallbackAdded { get; set; }
        public int MultilayerCalloutsAdded { get; set; }
        public int ColumnMarksAdded { get; set; }
        public int BeamMarksAdded { get; set; }
        public int LevelsAdjusted { get; set; }
        public int GridsAdjusted { get; set; }
        public bool CenteredOnSheet { get; set; }
        public string? ErrorMessage { get; set; }
        public List<string> Notes { get; } = [];
    }

    /// <summary>
    /// Сводный отчёт пакетной обработки разрезов по ГОСТ 21.501.
    /// </summary>
    public sealed class SectionGostBatchResult
    {
        public int SectionsProcessed { get; set; }
        public int SectionsAutoCreated { get; set; }
        public int MaterialsPatchedCount { get; set; }
        public int PlansLinkedCount { get; set; }
        public List<string> CreatedSystemTypes { get; } = [];
        public List<SectionItemReport> Reports { get; } = [];
        public List<ElementId> ProblemSectionIds { get; } = [];
    }
}
