using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Autodesk.Revit.DB;
using WpfColor = System.Windows.Media.Color;
using WpfGrid = System.Windows.Controls.Grid;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace RevitViewPlacer
{
    /// <summary>
    /// WPF-окно команды «Фасады» (ГОСТ 21.501):
    /// 1) Показывает сводку ТЭП (высота здания, число этажей, габариты, угол поворота, имена 4 фасадов по осям)
    ///    и требует явного подтверждения перед созданием видов.
    /// 2) Все параметры (графика, масштаб, отступы, толщины линий, шрифт, типы размеров/марок, ведомость RAL, листы)
    ///    настраиваются в UI и сохраняются между запусками в %AppData%\RevitViewPlacer\FacadesConfig.json.
    /// </summary>
    public sealed class FacadesWindow : Window
    {
        private readonly FacadesSettings _settings;

        // ТЭП-подтверждение
        private readonly CheckBox _confirmTepCheck;
        private readonly Button _runBtn;

        // Вкладка 1: Виды, графика, типы, листы
        private readonly RadioButton _modeColoredRadio;
        private readonly RadioButton _modeDrawingRadio;
        private readonly ComboBox _orientCombo;
        private readonly ComboBox _scaleCombo;
        private readonly CheckBox _autoScaleCheck;
        private readonly TextBox _cropSideBox;
        private readonly TextBox _cropVertBox;
        private readonly TextBox _lwContourBox;
        private readonly TextBox _lwOpeningsBox;
        private readonly TextBox _lwAnnoBox;
        private readonly TextBox _fontBox;
        private readonly ComboBox _dimTypeCombo;
        private readonly ComboBox _spotTypeCombo;
        private readonly ComboBox _viewTitleCombo;
        private readonly CheckBox _placeOnSheetsCheck;
        private readonly TextBox _sheetPrefixBox;
        private readonly TextBox _firstSheetNumBox;
        private readonly ComboBox _titleBlockCombo;
        private readonly CheckBox _visRefCheck;
        private readonly TextBox _visSheetNumBox;

        // Вкладка 2: Проёмы, отметки, материалы (RAL) и ведомость
        private readonly CheckBox _axisDimsCheck;
        private readonly CheckBox _elevColCheck;
        private readonly TextBox _closeElevBox;
        private readonly CheckBox _tagOpeningsCheck;
        private readonly CheckBox _writeMarksCheck;
        private readonly CheckBox _dimOpeningsCheck;
        private readonly CheckBox _openElevsCheck;
        private readonly CheckBox _matCalloutsCheck;
        private readonly CheckBox _facadeElemsCheck;
        private readonly CheckBox _hideIntWallsCheck;
        private readonly CheckBox _finishSchedCheck;
        private readonly TextBox _finishSchedNameBox;
        private readonly ComboBox _winTagCombo;
        private readonly ComboBox _doorTagCombo;
        private readonly ComboBox _matTagCombo;
        private readonly List<(TextBox Elem, TextBox Mat, TextBox Ral, FacadeFinishPosition Source)> _finishRows = [];

        public bool IsConfirmed { get; private set; }
        public FacadesSettings ResultSettings => _settings;

        public FacadesWindow(Document doc, FacadesSettings settings, FacadeModelAnalysis analysis)
        {
            _settings = settings;

            List<string> dimTypes = new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>()
                .Where(d => d.StyleType == DimensionStyleType.Linear).Select(d => d.Name).Distinct().OrderBy(n => n).ToList();
            List<string> spotTypes = new FilteredElementCollector(doc).OfClass(typeof(SpotDimensionType)).Cast<SpotDimensionType>()
                .Where(d => d.StyleType == DimensionStyleType.SpotElevation).Select(d => d.Name).Distinct().OrderBy(n => n).ToList();
            List<string> titleBlocks = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsElementType()
                .OfType<FamilySymbol>().Select(s => $"{s.FamilyName} : {s.Name}").Distinct().OrderBy(n => n).ToList();
            List<string> winTags = CollectTagNames(doc, BuiltInCategory.OST_WindowTags);
            List<string> doorTags = CollectTagNames(doc, BuiltInCategory.OST_DoorTags);
            List<string> matTags = CollectTagNames(doc, BuiltInCategory.OST_MaterialTags);
            List<string> viewTitles = new FilteredElementCollector(doc).OfClass(typeof(ElementType)).Cast<ElementType>()
                .Where(et => et.get_Parameter(BuiltInParameter.VIEWPORT_ATTR_LABEL_TAG) != null)
                .Select(et => et.Name).Distinct().OrderBy(n => n).ToList();

            Title = "Фасады по ГОСТ 21.501 — создание, оформление и листы А3";
            Width = 720;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new WpfSolidColorBrush(WpfColor.FromRgb(245, 247, 250));
            FontFamily = new FontFamily("Segoe UI");

            WpfGrid root = new WpfGrid { Margin = new Thickness(15) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: Заголовок + ТЭП
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: Вкладки настроек
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: Подтверждение ТЭП + кнопки

            // 0. Заголовок + карточка проверки ТЭП
            Border tepCard = new Border
            {
                Background = new WpfSolidColorBrush(WpfColor.FromRgb(239, 246, 255)),
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(147, 197, 253)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(11),
                Margin = new Thickness(0, 0, 0, 10)
            };
            StackPanel tepStack = new StackPanel();
            tepStack.Children.Add(new TextBlock
            {
                Text = "Проверка модели и ТЭП перед созданием 4 фасадов (ГОСТ 21.501)",
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 58, 138))
            });

            double wM = UnitUtils.ConvertFromInternalUnits(analysis.ObbWidthUFt, UnitTypeId.Meters);
            double dM = UnitUtils.ConvertFromInternalUnits(analysis.ObbDepthVFt, UnitTypeId.Meters);
            double groundM = UnitUtils.ConvertFromInternalUnits(analysis.GroundZFt, UnitTypeId.Meters);
            string rotText = Math.Abs(analysis.OrientationAngleDeg) > 0.2
                ? $", поворот здания: {analysis.OrientationAngleDeg:0.#}°"
                : ", вдоль осей X/Y";
            string groundNote = analysis.HasExplicitGroundLevel ? $"{groundM:+0.000;-0.000;±0.000} м" : $"{groundM:+0.000;-0.000;±0.000} м (авто)";

            tepStack.Children.Add(new TextBlock
            {
                Text = $"• Высота здания: {analysis.BuildingHeightMeters:0.00} м  |  Число этажей: {analysis.FloorCount}  |  Габариты в плане: {wM:0.1} × {dM:0.1} м{rotText}\n" +
                       $"• Уровней: {analysis.LevelsCount} (земля: {groundNote})  |  Осей: {analysis.GridsCount}  |  Наружных стен: {analysis.ExteriorWallsCount}  |  Окон/дверей: {analysis.OpeningsCount}\n" +
                       $"• Планируемые фасады: {string.Join("  |  ", analysis.PlannedFacadeNames)}",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
                Margin = new Thickness(0, 4, 0, 0)
            });

            if (analysis.PreWarnings.Count > 0)
            {
                tepStack.Children.Add(new TextBlock
                {
                    Text = "Предупреждения модели: " + string.Join("; ", analysis.PreWarnings),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(180, 83, 9)),
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }

            tepCard.Child = tepStack;
            WpfGrid.SetRow(tepCard, 0);
            root.Children.Add(tepCard);

            // 1. Вкладки настроек
            TabControl tabs = new TabControl { Margin = new Thickness(0, 0, 0, 10) };

            // === ВКЛАДКА 1: Виды, графика и листы ===
            StackPanel tab1Panel = new StackPanel { Margin = new Thickness(8) };

            Border gCard = CreateCard();
            gCard.Margin = new Thickness(0, 0, 0, 8);
            StackPanel gStack = new StackPanel();
            gStack.Children.Add(CreateSectionTitle("Графика, ориентация, масштаб и подрезка"));

            StackPanel modeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 6) };
            _modeColoredRadio = new RadioButton
            {
                Content = "Цветной (Consistent Colors с RAL из ведомости отделки — по умолч. для ЭП)",
                GroupName = "FacadeGfx",
                IsChecked = _settings.GraphicsMode == FacadeGraphicsMode.Colored,
                FontSize = 12,
                Margin = new Thickness(0, 0, 14, 0)
            };
            _modeDrawingRadio = new RadioButton
            {
                Content = "Чертёж (Hidden Line)",
                GroupName = "FacadeGfx",
                IsChecked = _settings.GraphicsMode == FacadeGraphicsMode.Drawing,
                FontSize = 12
            };
            modeRow.Children.Add(_modeColoredRadio);
            modeRow.Children.Add(_modeDrawingRadio);
            gStack.Children.Add(modeRow);

            WpfGrid r1 = CreateThreeColGrid();
            _orientCombo = new ComboBox { FontSize = 11.8, Padding = new Thickness(5, 3, 5, 3) };
            _orientCombo.Items.Add("Авто (по осям / длинным стенам)");
            _orientCombo.Items.Add("Строго по осям проекта X / Y");
            _orientCombo.SelectedIndex = _settings.OrientationMode == FacadeOrientationMode.ProjectAxesXY ? 1 : 0;

            _scaleCombo = new ComboBox { IsEditable = true, FontSize = 11.8, Padding = new Thickness(5, 3, 5, 3) };
            foreach (int sc in new[] { 50, 75, 100, 150, 200 }) _scaleCombo.Items.Add(sc.ToString());
            _scaleCombo.Text = _settings.PreferredScale.ToString(CultureInfo.InvariantCulture);

            _autoScaleCheck = CreateCheck("Автомасштаб А3 (1:100→150→200)", _settings.AutoAdjustScaleForA3);
            _autoScaleCheck.Margin = new Thickness(0, 18, 0, 0);

            AddField(r1, 0, CreateLabel("Ориентация фасадов:"), _orientCombo);
            AddField(r1, 2, CreateLabel("Базовый масштаб (1:N):"), _scaleCombo);
            WpfGrid.SetColumn(_autoScaleCheck, 4);
            r1.Children.Add(_autoScaleCheck);
            gStack.Children.Add(r1);

            WpfGrid r2 = CreateThreeColGrid();
            r2.Margin = new Thickness(0, 6, 0, 0);
            _cropSideBox = CreateTextBox(_settings.CropSideMarginMm.ToString("0", CultureInfo.InvariantCulture));
            _cropVertBox = CreateTextBox(_settings.CropVerticalMarginMm.ToString("0", CultureInfo.InvariantCulture));
            _fontBox = CreateTextBox(_settings.GostFontName);
            AddField(r2, 0, CreateLabel("Отступ подрезки по бокам (мм):"), _cropSideBox);
            AddField(r2, 2, CreateLabel("Отступ сверху / снизу (мм):"), _cropVertBox);
            AddField(r2, 4, CreateLabel("Шрифт ГОСТ (без Arial):"), _fontBox);
            gStack.Children.Add(r2);

            WpfGrid r3 = CreateThreeColGrid();
            r3.Margin = new Thickness(0, 6, 0, 0);
            _lwContourBox = CreateTextBox(_settings.ContourLineWeightMm.ToString("0.##", CultureInfo.InvariantCulture));
            _lwOpeningsBox = CreateTextBox(_settings.OpeningsLineWeightMm.ToString("0.##", CultureInfo.InvariantCulture));
            _lwAnnoBox = CreateTextBox(_settings.AnnotationsLineWeightMm.ToString("0.##", CultureInfo.InvariantCulture));
            AddField(r3, 0, CreateLabel("Толщина контура здания (мм):"), _lwContourBox);
            AddField(r3, 2, CreateLabel("Толщина проёмов/деталей (мм):"), _lwOpeningsBox);
            AddField(r3, 4, CreateLabel("Толщина осей и размеров (мм):"), _lwAnnoBox);
            gStack.Children.Add(r3);

            WpfGrid r4 = CreateThreeColGrid();
            r4.Margin = new Thickness(0, 6, 0, 0);
            _dimTypeCombo = CreateEditableCombo(dimTypes, _settings.DimensionTypeName);
            _spotTypeCombo = CreateEditableCombo(spotTypes, _settings.SpotElevationTypeName);
            _viewTitleCombo = CreateEditableCombo(viewTitles, _settings.ViewTitleTypeName);
            AddField(r4, 0, CreateLabel("Тип размера ГОСТ:"), _dimTypeCombo);
            AddField(r4, 2, CreateLabel("Тип высотной отметки:"), _spotTypeCombo);
            AddField(r4, 4, CreateLabel("Заголовок вида на листе:"), _viewTitleCombo);
            gStack.Children.Add(r4);

            gCard.Child = gStack;
            tab1Panel.Children.Add(gCard);

            // Карточка листов А3
            Border shCard = CreateCard();
            StackPanel shStack = new StackPanel();
            shStack.Children.Add(CreateSectionTitle("Размещение на листах А3 и ссылка на визуализацию"));

            _placeOnSheetsCheck = CreateCheck("Создать / обновить листы А3 с рамкой и штампом и разместить 4 фасада", _settings.PlaceOnSheets);
            shStack.Children.Add(_placeOnSheetsCheck);

            WpfGrid shRow1 = CreateThreeColGrid();
            shRow1.Margin = new Thickness(0, 4, 0, 0);
            _sheetPrefixBox = CreateTextBox(_settings.SheetNumberPrefix);
            _firstSheetNumBox = CreateTextBox(_settings.FirstSheetNumber.ToString(CultureInfo.InvariantCulture));
            _titleBlockCombo = CreateEditableCombo(titleBlocks, _settings.TitleBlockTypeName);
            AddField(shRow1, 0, CreateLabel("Префикс листа (напр. АР-):"), _sheetPrefixBox);
            AddField(shRow1, 2, CreateLabel("Начальный номер (9 → АР-09):"), _firstSheetNumBox);
            AddField(shRow1, 4, CreateLabel("Рамка А3 (пусто = авто Форма 3):"), _titleBlockCombo);
            shStack.Children.Add(shRow1);

            WpfGrid shRow2 = CreateTwoColGrid();
            shRow2.Margin = new Thickness(0, 6, 0, 0);
            _visRefCheck = CreateCheck("Ссылка на лист визуализации («см. лист ...»)", _settings.AddVisualizationSheetRef);
            _visRefCheck.VerticalAlignment = VerticalAlignment.Center;
            string visNumDefault = !string.IsNullOrWhiteSpace(_settings.VisualizationSheetNumber)
                ? _settings.VisualizationSheetNumber
                : analysis.DetectedVisualizationSheetNumber;
            _visSheetNumBox = CreateTextBox(visNumDefault);
            WpfGrid.SetColumn(_visRefCheck, 0);
            shRow2.Children.Add(_visRefCheck);
            AddField(shRow2, 2, CreateLabel("Номер листа визуализации (пусто = автопоиск):"), _visSheetNumBox);
            shStack.Children.Add(shRow2);

            shCard.Child = shStack;
            tab1Panel.Children.Add(shCard);

            tabs.Items.Add(new TabItem { Header = "1. Виды, графика и листы А3", Content = tab1Panel });

            // === ВКЛАДКА 2: Проёмы, выноски и ведомость отделки RAL ===
            StackPanel tab2Panel = new StackPanel { Margin = new Thickness(8) };

            Border optCard = CreateCard();
            optCard.Margin = new Thickness(0, 0, 0, 8);
            StackPanel optStack = new StackPanel();
            optStack.Children.Add(CreateSectionTitle("Оси, отметки, марки проёмов и элементы фасада"));

            WpfGrid chkCols = CreateTwoColGrid();
            StackPanel cL = new StackPanel();
            _axisDimsCheck = CreateCheck("Оси внизу + размерные цепочки осей", _settings.AddAxisDimensions);
            _elevColCheck = CreateCheck("Столбик высотных отметок слева (с разведением)", _settings.AddElevationColumn);
            _tagOpeningsCheck = CreateCheck("Марки окон (ОК-1) и дверей (Д-1)", _settings.TagOpenings);
            _writeMarksCheck = CreateCheck("Записывать сгенерированные марки в модель", _settings.WriteOpeningMarksToModel);
            _dimOpeningsCheck = CreateCheck("Размеры проёмов по группам типов", _settings.DimensionOpenings);
            cL.Children.Add(_axisDimsCheck);
            cL.Children.Add(_elevColCheck);
            cL.Children.Add(_tagOpeningsCheck);
            cL.Children.Add(_writeMarksCheck);
            cL.Children.Add(_dimOpeningsCheck);

            StackPanel cR = new StackPanel();
            _openElevsCheck = CreateCheck("Отметки низа и верха проёмов", _settings.AddOpeningElevations);
            _matCalloutsCheck = CreateCheck("Выноски материалов отделки (1..5 с RAL)", _settings.AddMaterialCallouts);
            _facadeElemsCheck = CreateCheck("Подписи ограждений, водостоков, козырьков", _settings.AnnotateFacadeElements);
            _hideIntWallsCheck = CreateCheck("Скрывать внутренние стены за витражами", _settings.HideInteriorWallsThroughGlass);
            _finishSchedCheck = CreateCheck("Создать ведомость отделки (ViewSchedule)", _settings.CreateFinishSchedule);
            cR.Children.Add(_openElevsCheck);
            cR.Children.Add(_matCalloutsCheck);
            cR.Children.Add(_facadeElemsCheck);
            cR.Children.Add(_hideIntWallsCheck);
            cR.Children.Add(_finishSchedCheck);

            WpfGrid.SetColumn(cL, 0);
            WpfGrid.SetColumn(cR, 2);
            chkCols.Children.Add(cL);
            chkCols.Children.Add(cR);
            optStack.Children.Add(chkCols);

            WpfGrid tagRow = CreateThreeColGrid();
            tagRow.Margin = new Thickness(0, 6, 0, 0);
            _winTagCombo = CreateEditableCombo(winTags, _settings.WindowTagTypeName);
            _doorTagCombo = CreateEditableCombo(doorTags, _settings.DoorTagTypeName);
            _matTagCombo = CreateEditableCombo(matTags, _settings.MaterialTagTypeName);
            AddField(tagRow, 0, CreateLabel("Марка окна (пусто = авто):"), _winTagCombo);
            AddField(tagRow, 2, CreateLabel("Марка двери (пусто = авто):"), _doorTagCombo);
            AddField(tagRow, 4, CreateLabel("Марка материала (пусто = выноска):"), _matTagCombo);
            optStack.Children.Add(tagRow);

            WpfGrid miscRow = CreateTwoColGrid();
            miscRow.Margin = new Thickness(0, 6, 0, 0);
            _closeElevBox = CreateTextBox(_settings.CloseElevationThresholdMm.ToString("0", CultureInfo.InvariantCulture));
            _finishSchedNameBox = CreateTextBox(_settings.FinishScheduleName);
            AddField(miscRow, 0, CreateLabel("Порог сближения отметок (мм):"), _closeElevBox);
            AddField(miscRow, 2, CreateLabel("Имя спецификации отделки:"), _finishSchedNameBox);
            optStack.Children.Add(miscRow);

            optCard.Child = optStack;
            tab2Panel.Children.Add(optCard);

            // Карточка ведомости отделки RAL
            Border ralCard = CreateCard();
            StackPanel ralStack = new StackPanel();
            ralStack.Children.Add(CreateSectionTitle("Позиции ведомости отделки фасадов и цвета RAL"));

            WpfGrid ralHdr = new WpfGrid { Margin = new Thickness(0, 4, 0, 2) };
            ralHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            ralHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ralHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            ralHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
            ralHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            ralHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            AddHeaderCell(ralHdr, 0, "Поз.");
            AddHeaderCell(ralHdr, 1, "Элемент");
            AddHeaderCell(ralHdr, 3, "Материал на выноске");
            AddHeaderCell(ralHdr, 5, "Цвет RAL");
            ralStack.Children.Add(ralHdr);

            foreach (FacadeFinishPosition pos in _settings.FinishPositions)
            {
                WpfGrid row = new WpfGrid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });

                TextBlock numLbl = new TextBlock
                {
                    Text = pos.PositionNumber.ToString(),
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    FontSize = 12
                };
                TextBox elemBox = CreateTextBox(pos.ElementLabel);
                TextBox matBox = CreateTextBox(pos.MaterialLabel);
                TextBox ralBox = CreateTextBox(pos.RalCode);

                WpfGrid.SetColumn(numLbl, 0);
                WpfGrid.SetColumn(elemBox, 1);
                WpfGrid.SetColumn(matBox, 3);
                WpfGrid.SetColumn(ralBox, 5);
                row.Children.Add(numLbl);
                row.Children.Add(elemBox);
                row.Children.Add(matBox);
                row.Children.Add(ralBox);

                ralStack.Children.Add(row);
                _finishRows.Add((elemBox, matBox, ralBox, pos));
            }

            ralCard.Child = ralStack;
            tab2Panel.Children.Add(ralCard);

            tabs.Items.Add(new TabItem { Header = "2. Отметки, проёмы и ведомость RAL", Content = tab2Panel });

            WpfGrid.SetRow(tabs, 1);
            root.Children.Add(tabs);

            // 2. Нижняя строка: явное подтверждение ТЭП + кнопки
            WpfGrid footer = new WpfGrid();
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _confirmTepCheck = new CheckBox
            {
                Content = $"Подтверждаю ТЭП модели ({analysis.BuildingHeightMeters:0.00} м, {analysis.FloorCount} эт.) — создать фасады",
                IsChecked = true,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 58, 138))
            };
            WpfGrid.SetColumn(_confirmTepCheck, 0);
            footer.Children.Add(_confirmTepCheck);

            StackPanel btns = new StackPanel { Orientation = Orientation.Horizontal };
            Button cancelBtn = CreateButton("Отмена", false);
            cancelBtn.IsCancel = true;
            cancelBtn.Margin = new Thickness(0, 0, 8, 0);
            cancelBtn.Click += (_, _) => { IsConfirmed = false; Close(); };

            _runBtn = CreateButton("Создать и оформить фасады", true);
            _runBtn.IsDefault = true;
            _runBtn.Padding = new Thickness(18, 6, 18, 6);
            _runBtn.Click += OnConfirmClick;

            _confirmTepCheck.Checked += (_, _) => _runBtn.IsEnabled = true;
            _confirmTepCheck.Unchecked += (_, _) => _runBtn.IsEnabled = false;

            btns.Children.Add(cancelBtn);
            btns.Children.Add(_runBtn);
            WpfGrid.SetColumn(btns, 1);
            footer.Children.Add(btns);

            WpfGrid.SetRow(footer, 2);
            root.Children.Add(footer);

            Content = root;
        }

        private void OnConfirmClick(object sender, RoutedEventArgs e)
        {
            if (_confirmTepCheck.IsChecked != true)
            {
                MessageBox.Show(this, "Подтвердите соответствие высоты здания и числа этажей ТЭП перед созданием видов.",
                    "Требуется подтверждение ТЭП", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!int.TryParse((_scaleCombo.Text ?? "").Trim(), out int scale) || scale < 20 || scale > 1000)
            {
                MessageBox.Show(this, "Укажите корректный масштаб (например 100).", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!TryParseDbl(_cropSideBox.Text, out double sideMm) || sideMm < 500 || sideMm > 20000 ||
                !TryParseDbl(_cropVertBox.Text, out double vertMm) || vertMm < 500 || vertMm > 15000)
            {
                MessageBox.Show(this, "Проверьте отступы подрезки (мм).", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!TryParseDbl(_lwContourBox.Text, out double lwC) ||
                !TryParseDbl(_lwOpeningsBox.Text, out double lwO) ||
                !TryParseDbl(_lwAnnoBox.Text, out double lwA))
            {
                MessageBox.Show(this, "Проверьте толщины линий (мм).", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!int.TryParse((_firstSheetNumBox.Text ?? "").Trim(), out int firstSh) || firstSh < 1 || firstSh > 999)
            {
                MessageBox.Show(this, "Укажите корректный начальный номер листа (1–999).", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!TryParseDbl(_closeElevBox.Text, out double closeMm) || closeMm < 100 || closeMm > 2000)
            {
                MessageBox.Show(this, "Порог сближения отметок должен быть 100–2000 мм.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _settings.GraphicsMode = _modeDrawingRadio.IsChecked == true ? FacadeGraphicsMode.Drawing : FacadeGraphicsMode.Colored;
            _settings.OrientationMode = _orientCombo.SelectedIndex == 1 ? FacadeOrientationMode.ProjectAxesXY : FacadeOrientationMode.AutoByGridsOrWalls;
            _settings.PreferredScale = scale;
            _settings.AutoAdjustScaleForA3 = _autoScaleCheck.IsChecked == true;
            _settings.CropSideMarginMm = sideMm;
            _settings.CropVerticalMarginMm = vertMm;
            _settings.ContourLineWeightMm = lwC;
            _settings.OpeningsLineWeightMm = lwO;
            _settings.AnnotationsLineWeightMm = lwA;
            _settings.GostFontName = (_fontBox.Text ?? "GOST type A").Trim();
            _settings.DimensionTypeName = (_dimTypeCombo.Text ?? "ГОСТ_Фасад_Линейный").Trim();
            _settings.SpotElevationTypeName = (_spotTypeCombo.Text ?? "Отметка ГОСТ").Trim();
            _settings.ViewTitleTypeName = (_viewTitleCombo.Text ?? "Заголовок вида ГОСТ").Trim();

            _settings.PlaceOnSheets = _placeOnSheetsCheck.IsChecked == true;
            _settings.SheetNumberPrefix = (_sheetPrefixBox.Text ?? "АР-").Trim();
            _settings.FirstSheetNumber = firstSh;
            _settings.TitleBlockTypeName = (_titleBlockCombo.Text ?? string.Empty).Trim();
            _settings.AddVisualizationSheetRef = _visRefCheck.IsChecked == true;
            _settings.VisualizationSheetNumber = (_visSheetNumBox.Text ?? string.Empty).Trim();

            _settings.AddAxisDimensions = _axisDimsCheck.IsChecked == true;
            _settings.AddElevationColumn = _elevColCheck.IsChecked == true;
            _settings.CloseElevationThresholdMm = closeMm;
            _settings.TagOpenings = _tagOpeningsCheck.IsChecked == true;
            _settings.WriteOpeningMarksToModel = _writeMarksCheck.IsChecked == true;
            _settings.DimensionOpenings = _dimOpeningsCheck.IsChecked == true;
            _settings.AddOpeningElevations = _openElevsCheck.IsChecked == true;
            _settings.AddMaterialCallouts = _matCalloutsCheck.IsChecked == true;
            _settings.AnnotateFacadeElements = _facadeElemsCheck.IsChecked == true;
            _settings.HideInteriorWallsThroughGlass = _hideIntWallsCheck.IsChecked == true;
            _settings.CreateFinishSchedule = _finishSchedCheck.IsChecked == true;
            _settings.FinishScheduleName = (_finishSchedNameBox.Text ?? "Ведомость отделки фасадов").Trim();
            _settings.WindowTagTypeName = (_winTagCombo.Text ?? string.Empty).Trim();
            _settings.DoorTagTypeName = (_doorTagCombo.Text ?? string.Empty).Trim();
            _settings.MaterialTagTypeName = (_matTagCombo.Text ?? string.Empty).Trim();

            foreach (var (elemBox, matBox, ralBox, src) in _finishRows)
            {
                src.ElementLabel = (elemBox.Text ?? src.ElementLabel).Trim();
                src.MaterialLabel = (matBox.Text ?? src.MaterialLabel).Trim();
                src.RalCode = (ralBox.Text ?? src.RalCode).Trim();
            }

            _settings.Save();
            IsConfirmed = true;
            Close();
        }

        private static List<string> CollectTagNames(Document doc, BuiltInCategory cat)
        {
            return new FilteredElementCollector(doc)
                .OfCategory(cat)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .Select(s => $"{s.FamilyName} : {s.Name}")
                .Distinct()
                .OrderBy(n => n)
                .ToList();
        }

        private static bool TryParseDbl(string? s, out double val) =>
            double.TryParse((s ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out val);

        private static Border CreateCard() => new Border
        {
            Background = Brushes.White,
            BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10)
        };

        private static TextBlock CreateSectionTitle(string text) => new TextBlock
        {
            Text = text,
            FontSize = 12.2,
            FontWeight = FontWeights.SemiBold,
            Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
            Margin = new Thickness(0, 0, 0, 4)
        };

        private static TextBlock CreateLabel(string text) => new TextBlock
        {
            Text = text,
            FontSize = 11.2,
            Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(51, 65, 85)),
            Margin = new Thickness(0, 0, 0, 2)
        };

        private static TextBox CreateTextBox(string text) => new TextBox
        {
            Text = text,
            FontSize = 11.8,
            Padding = new Thickness(5, 3, 5, 3),
            BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225))
        };

        private static CheckBox CreateCheck(string text, bool isChecked) => new CheckBox
        {
            Content = text,
            IsChecked = isChecked,
            FontSize = 11.5,
            Margin = new Thickness(0, 2, 0, 2)
        };

        private static ComboBox CreateEditableCombo(List<string> items, string current)
        {
            ComboBox cb = new ComboBox
            {
                IsEditable = true,
                FontSize = 11.5,
                Padding = new Thickness(5, 3, 5, 3)
            };
            foreach (string it in items) cb.Items.Add(it);
            cb.Text = current ?? string.Empty;
            return cb;
        }

        private static WpfGrid CreateTwoColGrid()
        {
            WpfGrid g = new WpfGrid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            return g;
        }

        private static WpfGrid CreateThreeColGrid()
        {
            WpfGrid g = new WpfGrid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            return g;
        }

        private static void AddField(WpfGrid g, int col, UIElement label, UIElement ctrl)
        {
            StackPanel sp = new StackPanel();
            sp.Children.Add(label);
            sp.Children.Add(ctrl);
            WpfGrid.SetColumn(sp, col);
            g.Children.Add(sp);
        }

        private static void AddHeaderCell(WpfGrid g, int col, string text)
        {
            TextBlock tb = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(71, 85, 105))
            };
            WpfGrid.SetColumn(tb, col);
            g.Children.Add(tb);
        }

        private static Button CreateButton(string text, bool primary) => new Button
        {
            Content = text,
            Padding = new Thickness(14, 6, 14, 6),
            FontSize = 12.5,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Background = primary
                ? new WpfSolidColorBrush(WpfColor.FromRgb(37, 99, 235))
                : new WpfSolidColorBrush(WpfColor.FromRgb(241, 245, 249)),
            Foreground = primary
                ? Brushes.White
                : new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
            BorderBrush = primary
                ? new WpfSolidColorBrush(WpfColor.FromRgb(29, 78, 216))
                : new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225)),
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand
        };
    }
}
