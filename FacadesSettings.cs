using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    public enum FacadeGraphicsMode
    {
        Colored, // Consistent Colors (FlatColors) с цветами материалов по RAL (по умолчанию для ЭП)
        Drawing  // Чёрно-белый чертёж (Hidden Line)
    }

    public enum FacadeOrientationMode
    {
        AutoByGridsOrWalls, // Автоопределение по сетке осей или самым длинным наружным стенам (поддержка поворота 30° и др.)
        ProjectAxesXY       // Строго по глобальным осям проекта X / Y
    }

    /// <summary>
    /// Позиция ведомости отделки фасада (позиция, элемент, материал, код RAL и ключевые слова сопоставления).
    /// </summary>
    public sealed class FacadeFinishPosition
    {
        public int PositionNumber { get; set; }
        public string ElementLabel { get; set; } = string.Empty;
        public string MaterialLabel { get; set; } = string.Empty;
        public string RalCode { get; set; } = string.Empty;
        public string MatchKeywords { get; set; } = string.Empty;
        public byte FallbackR { get; set; } = 215;
        public byte FallbackG { get; set; } = 215;
        public byte FallbackB { get; set; } = 210;

        public string FormatCalloutText()
        {
            string ral = string.IsNullOrWhiteSpace(RalCode) ? "" : $", {RalCode.Trim()}";
            return $"{PositionNumber} {MaterialLabel.Trim()}{ral}";
        }
    }

    /// <summary>
    /// Сохраняемые настройки команды «Фасады» (ГОСТ 21.501).
    /// Все линейные значения хранятся в миллиметрах (внутри API конвертация через UnitUtils / UnitTypeId).
    /// </summary>
    public sealed class FacadesSettings
    {
        public int ConfigVersion { get; set; } = 1;

        // Графика и виды
        public FacadeGraphicsMode GraphicsMode { get; set; } = FacadeGraphicsMode.Colored;
        public FacadeOrientationMode OrientationMode { get; set; } = FacadeOrientationMode.AutoByGridsOrWalls;
        public int PreferredScale { get; set; } = 100;
        public bool AutoAdjustScaleForA3 { get; set; } = true;
        public double CropSideMarginMm { get; set; } = 3000.0;
        public double CropVerticalMarginMm { get; set; } = 1500.0;

        // Толщины линий (мм -> перья Revit 1..16)
        public double ContourLineWeightMm { get; set; } = 0.35;
        public double OpeningsLineWeightMm { get; set; } = 0.18;
        public double AnnotationsLineWeightMm { get; set; } = 0.13;

        // Шрифты, типы размеров, отметок и марок (никаких жёстко зашитых имён — всё редактируется в WPF)
        public string GostFontName { get; set; } = "GOST type A";
        public string TitleTextTypeName { get; set; } = "ГОСТ тип А 3.5мм";
        public string BodyTextTypeName { get; set; } = "ГОСТ тип А 2.5мм";
        public string DimensionTypeName { get; set; } = "ГОСТ_Фасад_Линейный";
        public string SpotElevationTypeName { get; set; } = "Отметка ГОСТ";
        public string ViewTitleTypeName { get; set; } = "Заголовок вида ГОСТ";
        public string WindowTagTypeName { get; set; } = string.Empty;
        public string DoorTagTypeName { get; set; } = string.Empty;
        public string MaterialTagTypeName { get; set; } = string.Empty;

        // Уровни, отметки, проёмы, материалы
        public double CloseElevationThresholdMm { get; set; } = 400.0;
        public double CloseElevationStepHorizontalMm { get; set; } = 18.0;
        public bool AddAxisDimensions { get; set; } = true;
        public bool AddElevationColumn { get; set; } = true;
        public bool TagOpenings { get; set; } = true;
        public bool WriteOpeningMarksToModel { get; set; } = true;
        public bool DimensionOpenings { get; set; } = true;
        public bool AddOpeningElevations { get; set; } = true;
        public bool AddMaterialCallouts { get; set; } = true;
        public bool AnnotateFacadeElements { get; set; } = true;
        public bool HideInteriorWallsThroughGlass { get; set; } = true;

        // Листы А3, ведомость отделки и ссылка на визуализацию
        public bool PlaceOnSheets { get; set; } = true;
        public string SheetNumberPrefix { get; set; } = "АР-";
        public int FirstSheetNumber { get; set; } = 9; // АР-09 .. АР-12
        public string TitleBlockTypeName { get; set; } = string.Empty;
        public bool CreateFinishSchedule { get; set; } = true;
        public string FinishScheduleName { get; set; } = "Ведомость отделки фасадов";
        public bool AddVisualizationSheetRef { get; set; } = true;
        public string VisualizationSheetNumber { get; set; } = string.Empty;

        // Ведомость отделки с RAL-цветами
        public List<FacadeFinishPosition> FinishPositions { get; set; } = CreateDefaultFinishPositions();

        private static readonly string ConfigFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RevitViewPlacer",
            "FacadesConfig.json");

        public static List<FacadeFinishPosition> CreateDefaultFinishPositions() =>
        [
            new FacadeFinishPosition
            {
                PositionNumber = 1,
                ElementLabel = "Наружные стены / облицовка",
                MaterialLabel = "Панели НГ",
                RalCode = "RAL 9002",
                MatchKeywords = "панел, фасад, штукатур, облиц, композит, клинкер, кирпич, наруж, стена, panel, exterior, facade, stucco, cladding",
                FallbackR = 215, FallbackG = 215, FallbackB = 210
            },
            new FacadeFinishPosition
            {
                PositionNumber = 2,
                ElementLabel = "Цоколь",
                MaterialLabel = "Отделка цоколя",
                RalCode = "RAL 7024",
                MatchKeywords = "цокол, гранит, камень, керамогранит, фундамент, plinth, stone, base, concrete",
                FallbackR = 71, FallbackG = 74, FallbackB = 81
            },
            new FacadeFinishPosition
            {
                PositionNumber = 3,
                ElementLabel = "Окна и витражи",
                MaterialLabel = "Переплёты окон/витражей",
                RalCode = "RAL 7016",
                MatchKeywords = "окн, витраж, импост, алюмин, пвх, переплет, window, mullion, frame, aluminum",
                FallbackR = 56, FallbackG = 62, FallbackB = 66
            },
            new FacadeFinishPosition
            {
                PositionNumber = 4,
                ElementLabel = "Двери наружные",
                MaterialLabel = "Дверные блоки наружные",
                RalCode = "RAL 7016",
                MatchKeywords = "двер, вход, door, entry",
                FallbackR = 56, FallbackG = 62, FallbackB = 66
            },
            new FacadeFinishPosition
            {
                PositionNumber = 5,
                ElementLabel = "Парапет и отливы",
                MaterialLabel = "Парапетная крышка",
                RalCode = "RAL 7024",
                MatchKeywords = "парапет, кровл, карниз, отлив, металл, сталь, parapet, roof, coping, metal",
                FallbackR = 71, FallbackG = 74, FallbackB = 81
            }
        ];

        public static FacadesSettings Load()
        {
            try
            {
                if (File.Exists(ConfigFilePath))
                {
                    string json = File.ReadAllText(ConfigFilePath);
                    FacadesSettings? loaded = JsonSerializer.Deserialize<FacadesSettings>(json);
                    if (loaded != null)
                    {
                        loaded.Normalize();
                        return loaded;
                    }
                }
            }
            catch { }

            return new FacadesSettings();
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
            if (PreferredScale < 20 || PreferredScale > 1000) PreferredScale = 100;
            if (double.IsNaN(CropSideMarginMm) || CropSideMarginMm < 500 || CropSideMarginMm > 20000) CropSideMarginMm = 3000.0;
            if (double.IsNaN(CropVerticalMarginMm) || CropVerticalMarginMm < 500 || CropVerticalMarginMm > 15000) CropVerticalMarginMm = 1500.0;
            if (double.IsNaN(ContourLineWeightMm) || ContourLineWeightMm < 0.1 || ContourLineWeightMm > 1.4) ContourLineWeightMm = 0.35;
            if (double.IsNaN(OpeningsLineWeightMm) || OpeningsLineWeightMm < 0.08 || OpeningsLineWeightMm > 1.0) OpeningsLineWeightMm = 0.18;
            if (double.IsNaN(AnnotationsLineWeightMm) || AnnotationsLineWeightMm < 0.05 || AnnotationsLineWeightMm > 0.7) AnnotationsLineWeightMm = 0.13;
            if (double.IsNaN(CloseElevationThresholdMm) || CloseElevationThresholdMm < 100 || CloseElevationThresholdMm > 2000) CloseElevationThresholdMm = 400.0;
            if (double.IsNaN(CloseElevationStepHorizontalMm) || CloseElevationStepHorizontalMm < 8 || CloseElevationStepHorizontalMm > 60) CloseElevationStepHorizontalMm = 18.0;
            if (FirstSheetNumber < 1 || FirstSheetNumber > 999) FirstSheetNumber = 9;

            if (string.IsNullOrWhiteSpace(GostFontName)) GostFontName = "GOST type A";
            if (string.IsNullOrWhiteSpace(TitleTextTypeName)) TitleTextTypeName = "ГОСТ тип А 3.5мм";
            if (string.IsNullOrWhiteSpace(BodyTextTypeName)) BodyTextTypeName = "ГОСТ тип А 2.5мм";
            if (string.IsNullOrWhiteSpace(DimensionTypeName)) DimensionTypeName = "ГОСТ_Фасад_Линейный";
            if (string.IsNullOrWhiteSpace(SpotElevationTypeName)) SpotElevationTypeName = "Отметка ГОСТ";
            if (string.IsNullOrWhiteSpace(ViewTitleTypeName)) ViewTitleTypeName = "Заголовок вида ГОСТ";
            if (string.IsNullOrWhiteSpace(SheetNumberPrefix)) SheetNumberPrefix = "АР-";
            if (string.IsNullOrWhiteSpace(FinishScheduleName)) FinishScheduleName = "Ведомость отделки фасадов";

            WindowTagTypeName ??= string.Empty;
            DoorTagTypeName ??= string.Empty;
            MaterialTagTypeName ??= string.Empty;
            TitleBlockTypeName ??= string.Empty;
            VisualizationSheetNumber ??= string.Empty;

            if (FinishPositions == null || FinishPositions.Count == 0)
            {
                FinishPositions = CreateDefaultFinishPositions();
            }
        }

        /// <summary>
        /// Преобразует код RAL (например «RAL 9002», «7016», «#D7D7D2») в цвет Revit Color.
        /// </summary>
        public static Color ResolveRalColor(string? ralCode, byte fbR, byte fbG, byte fbB)
        {
            if (string.IsNullOrWhiteSpace(ralCode))
                return new Color(fbR, fbG, fbB);

            string clean = ralCode.Trim().ToUpperInvariant().Replace("RAL", "").Trim();

            // Поддержка #RRGGBB
            if (clean.StartsWith('#') && clean.Length == 7 &&
                byte.TryParse(clean.Substring(1, 2), System.Globalization.NumberStyles.HexNumber, null, out byte hr) &&
                byte.TryParse(clean.Substring(3, 2), System.Globalization.NumberStyles.HexNumber, null, out byte hg) &&
                byte.TryParse(clean.Substring(5, 2), System.Globalization.NumberStyles.HexNumber, null, out byte hb))
            {
                return new Color(hr, hg, hb);
            }

            // Основные архитектурные цвета RAL Classic
            return clean switch
            {
                "9001" => new Color(233, 224, 210),
                "9002" => new Color(215, 215, 210),
                "9003" => new Color(236, 236, 231),
                "9004" => new Color(43, 43, 44),
                "9005" => new Color(20, 20, 20),
                "9006" => new Color(161, 161, 160),
                "9007" => new Color(135, 133, 129),
                "9010" => new Color(241, 236, 225),
                "9016" => new Color(241, 240, 234),
                "7001" => new Color(141, 148, 154),
                "7004" => new Color(155, 155, 155),
                "7011" => new Color(82, 89, 93),
                "7012" => new Color(87, 93, 94),
                "7015" => new Color(79, 83, 88),
                "7016" => new Color(56, 62, 66),
                "7021" => new Color(47, 50, 52),
                "7022" => new Color(76, 74, 68),
                "7024" => new Color(71, 74, 81),
                "7030" => new Color(147, 147, 136),
                "7035" => new Color(197, 199, 196),
                "7037" => new Color(122, 123, 122),
                "7040" => new Color(152, 158, 161),
                "7042" => new Color(142, 146, 145),
                "7047" => new Color(200, 200, 199),
                "1001" => new Color(208, 176, 132),
                "1013" => new Color(227, 217, 198),
                "1014" => new Color(221, 196, 154),
                "1015" => new Color(230, 210, 181),
                "1019" => new Color(164, 143, 122),
                "3005" => new Color(89, 25, 31),
                "3009" => new Color(109, 52, 45),
                "3011" => new Color(121, 36, 35),
                "5005" => new Color(21, 72, 137),
                "6005" => new Color(17, 66, 50),
                "8004" => new Color(141, 73, 49),
                "8011" => new Color(90, 56, 38),
                "8014" => new Color(74, 53, 38),
                "8017" => new Color(68, 47, 41),
                "8019" => new Color(61, 54, 53),
                "8025" => new Color(117, 88, 71),
                _ => new Color(fbR, fbG, fbB)
            };
        }

        /// <summary>
        /// Преобразует толщину линии в миллиметрах в стандартное перо Revit (1–8).
        /// </summary>
        public static int MmLineWeightToRevitPen(double widthMm)
        {
            if (widthMm <= 0.14) return 1;
            if (widthMm <= 0.22) return 2;
            if (widthMm <= 0.30) return 3;
            if (widthMm <= 0.42) return 4;
            if (widthMm <= 0.55) return 5;
            if (widthMm <= 0.75) return 6;
            return 7;
        }
    }

    /// <summary>
    /// Результат предварительного анализа модели (проверки до запуска + ТЭП для подтверждения пользователем).
    /// </summary>
    public sealed class FacadeModelAnalysis
    {
        public bool IsValid { get; set; }
        public List<string> BlockingErrors { get; } = [];
        public List<string> PreWarnings { get; } = [];

        public BoundingBoxXYZ? WorldBoundingBox { get; set; }
        public double OrientationAngleRad { get; set; }
        public double OrientationAngleDeg => OrientationAngleRad * 180.0 / Math.PI;
        public XYZ AxisU { get; set; } = XYZ.BasisX;
        public XYZ AxisV { get; set; } = XYZ.BasisY;
        public double ObbWidthUFt { get; set; }
        public double ObbDepthVFt { get; set; }
        public XYZ ObbCenterWorld { get; set; } = XYZ.Zero;
        public double BuildingMinZFt { get; set; }
        public double BuildingMaxZFt { get; set; }
        public double GroundZFt { get; set; }
        public bool HasExplicitGroundLevel { get; set; }
        public double BuildingHeightMeters { get; set; }
        public int FloorCount { get; set; }
        public int LevelsCount { get; set; }
        public int GridsCount { get; set; }
        public int ExteriorWallsCount { get; set; }
        public int OpeningsCount { get; set; }
        public bool HasTerraceInModel { get; set; }
        public bool HasDownspoutsInModel { get; set; }
        public string DetectedVisualizationSheetNumber { get; set; } = string.Empty;

        public string AxisUStartName { get; set; } = string.Empty;
        public string AxisUEndName { get; set; } = string.Empty;
        public string AxisVStartName { get; set; } = string.Empty;
        public string AxisVEndName { get; set; } = string.Empty;
        public List<string> PlannedFacadeNames { get; } = [];
    }

    public sealed class FacadeIssue
    {
        public string Category { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public List<ElementId> ElementIds { get; init; } = [];
    }

    public sealed class FacadeItemReport
    {
        public ElementId ViewId { get; set; } = ElementId.InvalidElementId;
        public string ViewName { get; set; } = string.Empty;
        public bool WasCreatedNew { get; set; }
        public bool Succeeded { get; set; }
        public int ChosenScale { get; set; }
        public string ScaleNote { get; set; } = string.Empty;
        public int AxesShown { get; set; }
        public int AxisDimensionsAdded { get; set; }
        public int ElevationMarksAdded { get; set; }
        public int OpeningsTagged { get; set; }
        public int OpeningMarksGenerated { get; set; }
        public int OpeningDimensionsAdded { get; set; }
        public int MaterialCalloutsAdded { get; set; }
        public int FacadeElementLabelsAdded { get; set; }
        public string SheetNumber { get; set; } = string.Empty;
        public string? ErrorMessage { get; set; }
    }

    public sealed class FacadesBatchResult
    {
        public bool WasCancelled { get; set; }
        public int CreatedViewsCount { get; set; }
        public int UpdatedViewsCount { get; set; }
        public int SheetsCreatedOrUpdated { get; set; }
        public bool FinishScheduleCreatedOrUpdated { get; set; }
        public string LogFilePath { get; set; } = string.Empty;
        public double ElapsedSeconds { get; set; }
        public List<string> CreatedSystemTypes { get; } = [];
        public List<FacadeItemReport> Facades { get; } = [];
        public List<FacadeIssue> Warnings { get; } = [];
        public HashSet<ElementId> ProblemElementIds { get; } = [];
    }
}
