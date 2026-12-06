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
    /// Окно WPF настроек оформления разрезов по ГОСТ 21.501.
    /// Все настройки сохраняются между запусками в %AppData%\RevitViewPlacer\SectionGostConfig.json.
    /// </summary>
    public sealed class SectionGostWindow : Window
    {
        private readonly SectionGostSettings _settings;

        private readonly RadioButton _scopeActiveRadio;
        private readonly RadioButton _scopeAllRadio;
        private readonly CheckBox _autoCreateSectionsCheck;

        private readonly ComboBox _scaleCombo;
        private readonly ComboBox _detailCombo;
        private readonly CheckBox _applyTemplateCheck;
        private readonly ComboBox _templateNameCombo;
        private readonly TextBox _cropSideBox;
        private readonly TextBox _cropVertBox;

        private readonly ComboBox _patConcreteCombo;
        private readonly ComboBox _patBrickCombo;
        private readonly ComboBox _patInsulCombo;

        private readonly ComboBox _spotElevCombo;
        private readonly ComboBox _dimTypeCombo;
        private readonly TextBox _fontNameBox;
        private readonly ComboBox _titleTextCombo;
        private readonly ComboBox _bodyTextCombo;
        private readonly ComboBox _roomTagCombo;
        private readonly TextBox _closeLevelTolBox;

        private readonly CheckBox _addGroundMarksCheck;
        private readonly CheckBox _addVertDimsCheck;
        private readonly CheckBox _addHorizDimsCheck;
        private readonly CheckBox _tagRoomsCheck;
        private readonly CheckBox _addCalloutsCheck;
        private readonly CheckBox _markColumnsBeamsCheck;
        private readonly CheckBox _linkToPlansCheck;
        private readonly CheckBox _centerOnSheetCheck;

        public bool IsConfirmed { get; private set; }
        public SectionGostSettings ResultSettings => _settings;

        public SectionGostWindow(
            Document doc,
            SectionGostSettings settings,
            bool hasActiveSection,
            string? activeSectionName,
            int totalSectionsCount)
        {
            _settings = settings;

            Title = "Оформление разрезов по ГОСТ 21.501";
            Width = 650;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new WpfSolidColorBrush(WpfColor.FromRgb(245, 247, 250));
            FontFamily = new FontFamily("Segoe UI");

            List<string> templates = SectionGostEngine.GetAvailableSectionTemplates(doc);
            List<string> dimTypes = SectionGostEngine.GetAvailableLinearDimTypes(doc);
            List<string> spotTypes = SectionGostEngine.GetAvailableSpotElevationTypes(doc);
            List<string> textTypes = SectionGostEngine.GetAvailableTextNoteTypes(doc);
            List<string> patterns = SectionGostEngine.GetAvailableDraftingPatterns(doc);
            List<string> roomTags = SectionGostEngine.GetAvailableRoomTagTypes(doc);

            WpfGrid root = new WpfGrid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Заголовок
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Область и вид/шаблон
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Типы аннотаций и штриховки
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Состав оформления
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Кнопки

            // 1. Заголовок
            StackPanel header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = "Оформление разрезов по ГОСТ 21.501",
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
            });
            header.Children.Add(new TextBlock
            {
                Text = "Настраивает шаблон, штриховки сечений материалов, оси, разведение близких уровней, нативные размеры и отметки ГОСТ, марки помещений, многослойные составы конструкций и привязку к планам.",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(100, 116, 139)),
                Margin = new Thickness(0, 3, 0, 0)
            });
            WpfGrid.SetRow(header, 0);
            root.Children.Add(header);

            // 2. Карточка: Область, шаблон, масштаб, обрезка
            Border viewCard = CreateCard();
            viewCard.Margin = new Thickness(0, 0, 0, 8);
            StackPanel viewStack = new StackPanel();
            viewStack.Children.Add(CreateSectionTitle("А. Область, шаблон вида и подрезка"));

            StackPanel scopeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 4) };
            _scopeActiveRadio = new RadioButton
            {
                Content = hasActiveSection ? $"Только активный разрез ({activeSectionName})" : "Только активный разрез (не открыт)",
                GroupName = "SecScope",
                IsEnabled = hasActiveSection,
                IsChecked = hasActiveSection && _settings.TargetScope == SectionTargetScope.ActiveSectionOnly,
                Margin = new Thickness(0, 0, 16, 0),
                FontSize = 12
            };
            _scopeAllRadio = new RadioButton
            {
                Content = $"Все разрезы проекта ({totalSectionsCount} шт.)",
                GroupName = "SecScope",
                IsChecked = !hasActiveSection || _settings.TargetScope == SectionTargetScope.AllProjectSections,
                FontSize = 12
            };
            scopeRow.Children.Add(_scopeActiveRadio);
            scopeRow.Children.Add(_scopeAllRadio);
            viewStack.Children.Add(scopeRow);

            _autoCreateSectionsCheck = new CheckBox
            {
                Content = "Автоматически создать недостающие разрезы 1–1 / 2–2 (через лестницу и зал/террасу)",
                IsChecked = _settings.AutoCreateMissingStandardSections,
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 8)
            };
            viewStack.Children.Add(_autoCreateSectionsCheck);

            WpfGrid row1 = CreateThreeColGrid();
            _scaleCombo = CreateEditableCombo(["50", "75", "100", "125", "150", "200"], _settings.Scale.ToString(CultureInfo.InvariantCulture));
            _detailCombo = new ComboBox { FontSize = 12, Padding = new Thickness(5, 3, 5, 3) };
            _detailCombo.Items.Add("Средний (Medium)");
            _detailCombo.Items.Add("Высокий (Fine)");
            _detailCombo.SelectedIndex = _settings.DetailMode == SectionDetailMode.Medium ? 0 : 1;

            _templateNameCombo = CreateEditableCombo(templates, _settings.ViewTemplateName);
            _applyTemplateCheck = new CheckBox
            {
                Content = "Шаблон вида (создать при отс.):",
                IsChecked = _settings.ApplyViewTemplate,
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 0, 2)
            };
            _applyTemplateCheck.Checked += (_, _) => _templateNameCombo.IsEnabled = true;
            _applyTemplateCheck.Unchecked += (_, _) => _templateNameCombo.IsEnabled = false;
            _templateNameCombo.IsEnabled = _settings.ApplyViewTemplate;

            AddFieldToGrid(row1, 0, CreateLabel("Масштаб (1 : N):"), _scaleCombo);
            AddFieldToGrid(row1, 2, CreateLabel("Уровень детализации:"), _detailCombo);
            AddFieldToGrid(row1, 4, _applyTemplateCheck, _templateNameCombo);
            viewStack.Children.Add(row1);

            WpfGrid row2 = CreateThreeColGrid();
            row2.Margin = new Thickness(0, 6, 0, 0);
            _cropSideBox = CreateTextBox(_settings.CropSideMarginMm.ToString("0", CultureInfo.InvariantCulture));
            _cropVertBox = CreateTextBox(_settings.CropVerticalMarginMm.ToString("0", CultureInfo.InvariantCulture));
            _closeLevelTolBox = CreateTextBox(_settings.CloseLevelThresholdMm.ToString("0", CultureInfo.InvariantCulture));

            AddFieldToGrid(row2, 0, CreateLabel("Отступ подрезки по бокам (мм):"), _cropSideBox);
            AddFieldToGrid(row2, 2, CreateLabel("Отступ сверху / снизу (мм):"), _cropVertBox);
            AddFieldToGrid(row2, 4, CreateLabel("Порог сближения уровней (мм):"), _closeLevelTolBox);
            viewStack.Children.Add(row2);

            viewCard.Child = viewStack;
            WpfGrid.SetRow(viewCard, 1);
            root.Children.Add(viewCard);

            // 3. Карточка: Типы аннотаций, шрифт ГОСТ и штриховки
            Border typesCard = CreateCard();
            typesCard.Margin = new Thickness(0, 0, 0, 8);
            StackPanel typesStack = new StackPanel();
            typesStack.Children.Add(CreateSectionTitle("Б–Г. Типы размеров, отметок, шрифт ГОСТ и штриховки (отсутствующие создаются копией)"));

            WpfGrid tRow1 = CreateThreeColGrid();
            tRow1.Margin = new Thickness(0, 6, 0, 0);
            _dimTypeCombo = CreateEditableCombo(dimTypes, _settings.DimensionTypeName);
            _spotElevCombo = CreateEditableCombo(spotTypes, _settings.SpotElevationTypeName);
            _fontNameBox = CreateTextBox(_settings.GostFontName);

            AddFieldToGrid(tRow1, 0, CreateLabel("Тип размера ГОСТ:"), _dimTypeCombo);
            AddFieldToGrid(tRow1, 2, CreateLabel("Тип высотной отметки:"), _spotElevCombo);
            AddFieldToGrid(tRow1, 4, CreateLabel("Шрифт ГОСТ (без Arial):"), _fontNameBox);
            typesStack.Children.Add(tRow1);

            WpfGrid tRow2 = CreateThreeColGrid();
            tRow2.Margin = new Thickness(0, 6, 0, 0);
            _titleTextCombo = CreateEditableCombo(textTypes, _settings.TitleTextTypeName);
            _bodyTextCombo = CreateEditableCombo(textTypes, _settings.BodyTextTypeName);
            _roomTagCombo = CreateEditableCombo(roomTags, _settings.PreferredRoomTagTypeName);

            AddFieldToGrid(tRow2, 0, CreateLabel("Текст заголовков (3,5 мм):"), _titleTextCombo);
            AddFieldToGrid(tRow2, 2, CreateLabel("Текст подписей (2,5 мм):"), _bodyTextCombo);
            AddFieldToGrid(tRow2, 4, CreateLabel("Марка помещения (RoomTag):"), _roomTagCombo);
            typesStack.Children.Add(tRow2);

            WpfGrid tRow3 = CreateThreeColGrid();
            tRow3.Margin = new Thickness(0, 6, 0, 0);
            _patConcreteCombo = CreateEditableCombo(patterns, _settings.ConcretePatternName);
            _patBrickCombo = CreateEditableCombo(patterns, _settings.BrickPatternName);
            _patInsulCombo = CreateEditableCombo(patterns, _settings.InsulationPatternName);

            AddFieldToGrid(tRow3, 0, CreateLabel("Штриховка бетона (по умолч.):"), _patConcreteCombo);
            AddFieldToGrid(tRow3, 2, CreateLabel("Штриховка кирпича / кладки:"), _patBrickCombo);
            AddFieldToGrid(tRow3, 4, CreateLabel("Штриховка утеплителя:"), _patInsulCombo);
            typesStack.Children.Add(tRow3);

            typesCard.Child = typesStack;
            WpfGrid.SetRow(typesCard, 2);
            root.Children.Add(typesCard);

            // 4. Карточка: Состав элементов оформления
            Border optsCard = CreateCard();
            optsCard.Margin = new Thickness(0, 0, 0, 10);
            StackPanel optsStack = new StackPanel();
            optsStack.Children.Add(CreateSectionTitle("В–Е. Автоматически добавляемые элементы"));

            WpfGrid checkGrid = new WpfGrid { Margin = new Thickness(0, 6, 0, 0) };
            checkGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            checkGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            checkGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            StackPanel colL = new StackPanel();
            _addVertDimsCheck = CreateCheck("Вертикальная цепочка размеров справа", _settings.AddVerticalDimensions);
            _addHorizDimsCheck = CreateCheck("Горизонтальная цепочка осей снизу", _settings.AddHorizontalAxisDimensions);
            _addGroundMarksCheck = CreateCheck("Отметки земли и верха фундамента", _settings.AddGroundAndFoundationMarks);
            _tagRoomsCheck = CreateCheck("Подписи помещений (RoomTag / текст)", _settings.TagRooms);
            colL.Children.Add(_addVertDimsCheck);
            colL.Children.Add(_addHorizDimsCheck);
            colL.Children.Add(_addGroundMarksCheck);
            colL.Children.Add(_tagRoomsCheck);

            StackPanel colR = new StackPanel();
            _addCalloutsCheck = CreateCheck("Многослойные выноски (кровля, пол, стена)", _settings.AddMultilayerCallouts);
            _markColumnsBeamsCheck = CreateCheck("Маркировка колонн (К-1) и ригелей (Р-1) по ГОСТ 21.501", _settings.MarkColumnsAndBeams);
            _linkToPlansCheck = CreateCheck("Показать линии разрезов на планах этажей", _settings.EnsureVisibleOnFloorPlans);
            _centerOnSheetCheck = CreateCheck("Центрировать на листе (без смены масштаба)", _settings.CenterOnSheetWithoutChangingScale);
            colR.Children.Add(_addCalloutsCheck);
            colR.Children.Add(_markColumnsBeamsCheck);
            colR.Children.Add(_linkToPlansCheck);
            colR.Children.Add(_centerOnSheetCheck);

            WpfGrid.SetColumn(colL, 0);
            WpfGrid.SetColumn(colR, 2);
            checkGrid.Children.Add(colL);
            checkGrid.Children.Add(colR);
            optsStack.Children.Add(checkGrid);

            optsCard.Child = optsStack;
            WpfGrid.SetRow(optsCard, 3);
            root.Children.Add(optsCard);

            // 5. Кнопки
            StackPanel btnPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            Button cancelBtn = CreateButton("Отмена", false);
            cancelBtn.IsCancel = true;
            cancelBtn.Margin = new Thickness(0, 0, 8, 0);
            cancelBtn.Click += (_, _) => { IsConfirmed = false; Close(); };

            Button runBtn = CreateButton("Оформить разрезы по ГОСТ", true);
            runBtn.IsDefault = true;
            runBtn.Padding = new Thickness(18, 6, 18, 6);
            runBtn.Click += OnConfirmClick;

            btnPanel.Children.Add(cancelBtn);
            btnPanel.Children.Add(runBtn);
            WpfGrid.SetRow(btnPanel, 4);
            root.Children.Add(btnPanel);

            Content = root;
        }

        private void OnConfirmClick(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse((_scaleCombo.Text ?? "").Trim(), out int scale) || scale < 10 || scale > 1000)
            {
                MessageBox.Show(this, "Укажите корректный масштаб от 10 до 1000 (например 100).", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!TryParseDbl(_cropSideBox.Text, out double sideMm) || sideMm < 500 || sideMm > 20000)
            {
                MessageBox.Show(this, "Отступ по бокам должен быть в диапазоне 500–20000 мм.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!TryParseDbl(_cropVertBox.Text, out double vertMm) || vertMm < 500 || vertMm > 15000)
            {
                MessageBox.Show(this, "Отступ сверху/снизу должен быть в диапазоне 500–15000 мм.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!TryParseDbl(_closeLevelTolBox.Text, out double closeMm) || closeMm < 100 || closeMm > 2000)
            {
                MessageBox.Show(this, "Порог сближения уровней должен быть от 100 до 2000 мм.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _settings.TargetScope = _scopeActiveRadio.IsChecked == true
                ? SectionTargetScope.ActiveSectionOnly
                : SectionTargetScope.AllProjectSections;
            _settings.AutoCreateMissingStandardSections = _autoCreateSectionsCheck.IsChecked == true;
            _settings.Scale = scale;
            _settings.DetailMode = _detailCombo.SelectedIndex == 0 ? SectionDetailMode.Medium : SectionDetailMode.Fine;
            _settings.ApplyViewTemplate = _applyTemplateCheck.IsChecked == true;
            _settings.ViewTemplateName = (_templateNameCombo.Text ?? "АР Разрез ЭП").Trim();
            _settings.CropSideMarginMm = sideMm;
            _settings.CropVerticalMarginMm = vertMm;
            _settings.CloseLevelThresholdMm = closeMm;

            _settings.DimensionTypeName = (_dimTypeCombo.Text ?? "ГОСТ_Разрез_Линейный").Trim();
            _settings.SpotElevationTypeName = (_spotElevCombo.Text ?? "Отметка ГОСТ").Trim();
            _settings.GostFontName = (_fontNameBox.Text ?? "GOST type A").Trim();
            _settings.TitleTextTypeName = (_titleTextCombo.Text ?? "ГОСТ тип А 3.5мм").Trim();
            _settings.BodyTextTypeName = (_bodyTextCombo.Text ?? "ГОСТ тип А 2.5мм").Trim();
            _settings.PreferredRoomTagTypeName = (_roomTagCombo.Text ?? string.Empty).Trim();

            _settings.ConcretePatternName = (_patConcreteCombo.Text ?? "ГОСТ_Бетон_45").Trim();
            _settings.BrickPatternName = (_patBrickCombo.Text ?? "ГОСТ_Кирпич_Крест").Trim();
            _settings.InsulationPatternName = (_patInsulCombo.Text ?? "ГОСТ_Утеплитель").Trim();

            _settings.AddVerticalDimensions = _addVertDimsCheck.IsChecked == true;
            _settings.AddHorizontalAxisDimensions = _addHorizDimsCheck.IsChecked == true;
            _settings.AddGroundAndFoundationMarks = _addGroundMarksCheck.IsChecked == true;
            _settings.TagRooms = _tagRoomsCheck.IsChecked == true;
            _settings.AddMultilayerCallouts = _addCalloutsCheck.IsChecked == true;
            _settings.MarkColumnsAndBeams = _markColumnsBeamsCheck.IsChecked == true;
            _settings.EnsureVisibleOnFloorPlans = _linkToPlansCheck.IsChecked == true;
            _settings.CenterOnSheetWithoutChangingScale = _centerOnSheetCheck.IsChecked == true;

            _settings.Save();
            IsConfirmed = true;
            Close();
        }

        private static bool TryParseDbl(string? s, out double val) =>
            double.TryParse((s ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out val);

        private static Border CreateCard() => new Border
        {
            Background = Brushes.White,
            BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11)
        };

        private static TextBlock CreateSectionTitle(string text) => new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
        };

        private static TextBlock CreateLabel(string text) => new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(51, 65, 85)),
            Margin = new Thickness(0, 0, 0, 2)
        };

        private static TextBox CreateTextBox(string text) => new TextBox
        {
            Text = text,
            FontSize = 12,
            Padding = new Thickness(5, 3, 5, 3),
            BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225))
        };

        private static ComboBox CreateEditableCombo(List<string> items, string initialText)
        {
            ComboBox cb = new ComboBox
            {
                IsEditable = true,
                FontSize = 12,
                Padding = new Thickness(5, 3, 5, 3)
            };
            foreach (string it in items) cb.Items.Add(it);
            if (!string.IsNullOrWhiteSpace(initialText) &&
                !items.Contains(initialText, StringComparer.OrdinalIgnoreCase))
            {
                cb.Items.Insert(0, initialText);
            }
            cb.Text = initialText;
            return cb;
        }

        private static CheckBox CreateCheck(string text, bool isChecked) => new CheckBox
        {
            Content = text,
            IsChecked = isChecked,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 4)
        };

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

        private static void AddFieldToGrid(WpfGrid grid, int col, UIElement label, UIElement control)
        {
            StackPanel sp = new StackPanel();
            sp.Children.Add(label);
            sp.Children.Add(control);
            WpfGrid.SetColumn(sp, col);
            grid.Children.Add(sp);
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
