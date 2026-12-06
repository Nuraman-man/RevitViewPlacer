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
using WpfVisibility = System.Windows.Visibility;

namespace RevitViewPlacer
{
    /// <summary>
    /// Окно WPF настроек команды «Фундаменты по колоннам» (Столбчатые / Ленточные / Плита).
    /// </summary>
    public sealed class ColumnFoundationsWindow : Window
    {
        private readonly Document _doc;
        private readonly ColumnFoundationsSettings _settings;
        private readonly string? _catalogPath;
        private List<FoundationFamilyOption> _isolatedTypes;
        private List<FoundationFamilyOption> _stripFamilyTypes;
        private List<FoundationWallTypeOption> _wallTypes;
        private List<FoundationSlabTypeOption> _slabTypes;
        private List<FoundationSlabTypeOption> _leanFloorTypes;

        private readonly TextBlock _catalogStatusText;
        private readonly Button _catalogLoadBtn;

        private readonly RadioButton _modeIsolatedRadio;
        private readonly RadioButton _modeStripRadio;
        private readonly RadioButton _modeSlabRadio;

        private readonly RadioButton _scopeViewRadio;
        private readonly RadioButton _scopeModelRadio;
        private readonly CheckBox _lowestOnlyCheck;

        // Панель режима 1: Столбчатые
        private readonly Border _isolatedPanel;
        private readonly ComboBox _isolatedTypeCombo;
        private readonly TextBlock _isolatedWarnText;
        private readonly TextBox _isoMarginBox;
        private readonly TextBox _isoRoundBox;
        private readonly TextBox _isoThicknessBox;
        private readonly TextBox _paramLenBox;
        private readonly TextBox _paramWidBox;
        private readonly TextBox _paramThkBox;

        // Панель режима 2: Ленточные
        private readonly Border _stripPanel;
        private readonly RadioButton _stripWallRadio;
        private readonly RadioButton _stripFamilyRadio;
        private readonly ComboBox _stripWallCombo;
        private readonly ComboBox _stripFamilyCombo;
        private readonly TextBox _stripWidthBox;
        private readonly TextBox _stripHeightBox;
        private readonly ComboBox _stripDirCombo;
        private readonly TextBox _stripTolBox;
        private readonly TextBox _stripMaxSpanBox;

        // Панель режима 3: Плита
        private readonly Border _slabPanel;
        private readonly ComboBox _slabTypeCombo;
        private readonly TextBlock _slabWarnText;
        private readonly TextBox _slabMarginBox;

        // Общие настройки отметок, колонн, бетонной подготовки, дублей
        private readonly TextBox _topElevBox;
        private readonly CheckBox _extendColsCheck;
        private readonly CheckBox _leanConcreteCheck;
        private readonly ComboBox _leanTypeCombo;
        private readonly CheckBox _joinGeomCheck;
        private readonly CheckBox _replaceExistingCheck;

        public bool IsConfirmed { get; private set; }
        public ColumnFoundationsSettings ResultSettings => _settings;
        public ElementId? SelectedIsolatedSymbolId { get; private set; }
        public ElementId? SelectedStripWallTypeId { get; private set; }
        public ElementId? SelectedStripFamilySymbolId { get; private set; }
        public ElementId? SelectedSlabTypeId { get; private set; }
        public ElementId? SelectedLeanConcreteTypeId { get; private set; }

        private sealed class DirOption
        {
            public GridDirectionMode Value { get; init; }
            public string Label { get; init; } = string.Empty;
            public override string ToString() => Label;
        }

        public ColumnFoundationsWindow(
            Document doc,
            ColumnFoundationsSettings settings,
            int selectedStructColsCount,
            string? activeViewName)
        {
            _doc = doc;
            _settings = settings;
            _catalogPath = TechnonicolCatalogService.ResolveCatalogFilePath();
            _isolatedTypes = BuildIsolatedTypeOptions(doc);
            _stripFamilyTypes = BuildStripFamilyTypeOptions(doc);
            _wallTypes = ColumnFoundationsEngine.CollectStructuralWallTypes(doc);
            _slabTypes = BuildSlabTypeOptions(doc);
            _leanFloorTypes = ColumnFoundationsEngine.CollectFoundationSlabTypes(doc, foundationSlabsOnly: false);

            Title = "Фундаменты по колоннам";
            Width = 650;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new WpfSolidColorBrush(WpfColor.FromRgb(245, 247, 250));
            FontFamily = new FontFamily("Segoe UI");

            WpfGrid root = new WpfGrid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: Заголовок
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: Режим + Поиск колонн
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: Встроенный каталог ТЕХНОНИКОЛЬ
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 3: Динамическая панель режима
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 4: Отметки, связи, дубли
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 5: Кнопки

            // 1. Заголовок
            StackPanel hdr = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            hdr.Children.Add(new TextBlock
            {
                Text = "Автоматическое построение фундаментов по колоннам",
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
            });
            hdr.Children.Add(new TextBlock
            {
                Text = "Подбирает фундаменты под несущими колоннами (столбчатые ФМ-1/ФМ-2, ленточные по осям или общую фундаментную плиту по выпуклой оболочке). Всё в одной операции отмены Ctrl+Z.",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(100, 116, 139)),
                Margin = new Thickness(0, 3, 0, 0)
            });
            WpfGrid.SetRow(hdr, 0);
            root.Children.Add(hdr);

            // 2. Карточка: Режим и область поиска
            Border topCard = CreateCard();
            topCard.Margin = new Thickness(0, 0, 0, 8);
            StackPanel topStack = new StackPanel();
            topStack.Children.Add(CreateSectionTitle("Режим построения и область поиска колонн (OST_StructuralColumns)"));

            StackPanel modeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 8) };
            _modeIsolatedRadio = new RadioButton
            {
                Content = "1. Столбчатые",
                GroupName = "FoundMode",
                FontWeight = FontWeights.SemiBold,
                IsChecked = _settings.Mode == FoundationMode.Isolated,
                Margin = new Thickness(0, 0, 18, 0),
                FontSize = 12.5
            };
            _modeStripRadio = new RadioButton
            {
                Content = "2. Ленточные",
                GroupName = "FoundMode",
                FontWeight = FontWeights.SemiBold,
                IsChecked = _settings.Mode == FoundationMode.Strip,
                Margin = new Thickness(0, 0, 18, 0),
                FontSize = 12.5
            };
            _modeSlabRadio = new RadioButton
            {
                Content = "3. Плита (Convex Hull)",
                GroupName = "FoundMode",
                FontWeight = FontWeights.SemiBold,
                IsChecked = _settings.Mode == FoundationMode.Slab,
                FontSize = 12.5
            };
            _modeIsolatedRadio.Checked += (_, _) => UpdateModePanels();
            _modeStripRadio.Checked += (_, _) => UpdateModePanels();
            _modeSlabRadio.Checked += (_, _) => UpdateModePanels();
            modeRow.Children.Add(_modeIsolatedRadio);
            modeRow.Children.Add(_modeStripRadio);
            modeRow.Children.Add(_modeSlabRadio);
            topStack.Children.Add(modeRow);

            if (selectedStructColsCount > 0)
            {
                Border badge = new Border
                {
                    Background = new WpfSolidColorBrush(WpfColor.FromRgb(239, 246, 255)),
                    BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(147, 197, 253)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                badge.Child = new TextBlock
                {
                    Text = $"Выделено несущих колонн: {selectedStructColsCount} — построение будет выполнено строго по выделению.",
                    FontSize = 11.5,
                    Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 64, 175))
                };
                topStack.Children.Add(badge);
            }

            StackPanel scopeRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                IsEnabled = selectedStructColsCount == 0,
                Margin = new Thickness(0, 0, 0, 4)
            };
            string vName = string.IsNullOrWhiteSpace(activeViewName) ? "" : $" ({activeViewName})";
            _scopeViewRadio = new RadioButton
            {
                Content = $"Активный вид{vName}",
                GroupName = "ColScope",
                IsChecked = _settings.SearchScope == ColumnSearchScope.ActiveView,
                Margin = new Thickness(0, 0, 18, 0),
                FontSize = 12
            };
            _scopeModelRadio = new RadioButton
            {
                Content = "Вся модель (связанные файлы игнорируются)",
                GroupName = "ColScope",
                IsChecked = _settings.SearchScope == ColumnSearchScope.EntireModel,
                FontSize = 12
            };
            scopeRow.Children.Add(_scopeViewRadio);
            scopeRow.Children.Add(_scopeModelRadio);
            topStack.Children.Add(scopeRow);

            _lowestOnlyCheck = new CheckBox
            {
                Content = "Для многоэтажных колонн по одной вертикали брать только самую нижнюю колонну",
                IsChecked = _settings.LowestColumnPerStackOnly,
                FontSize = 11.5
            };
            topStack.Children.Add(_lowestOnlyCheck);

            topCard.Child = topStack;
            WpfGrid.SetRow(topCard, 1);
            root.Children.Add(topCard);

            // 2.5. Карточка встроенного каталога ТЕХНОНИКОЛЬ v6.1 (подпапка Catalogs\ рядом с DLL)
            bool hasCatalog = !string.IsNullOrWhiteSpace(_catalogPath);
            Border catalogCard = new Border
            {
                Background = new WpfSolidColorBrush(hasCatalog ? WpfColor.FromRgb(240, 249, 255) : WpfColor.FromRgb(254, 242, 242)),
                BorderBrush = new WpfSolidColorBrush(hasCatalog ? WpfColor.FromRgb(125, 211, 252) : WpfColor.FromRgb(252, 165, 165)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 8)
            };
            WpfGrid catalogGrid = new WpfGrid();
            catalogGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            catalogGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel catalogInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            catalogInfo.Children.Add(new TextBlock
            {
                Text = "Встроенная библиотека: Каталог систем ТЕХНОНИКОЛЬ v6.1",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(hasCatalog ? WpfColor.FromRgb(12, 74, 110) : WpfColor.FromRgb(153, 27, 27))
            });
            _catalogStatusText = new TextBlock
            {
                Text = hasCatalog
                    ? $"Подключён: {TechnonicolCatalogService.GetCatalogDisplaySummary(_catalogPath)}"
                    : "Файл каталога (.rvt) не найден в папке Catalogs\\ рядом с плагином.",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new WpfSolidColorBrush(hasCatalog ? WpfColor.FromRgb(3, 105, 161) : WpfColor.FromRgb(185, 28, 28)),
                Margin = new Thickness(0, 1, 8, 0)
            };
            catalogInfo.Children.Add(_catalogStatusText);
            WpfGrid.SetColumn(catalogInfo, 0);
            catalogGrid.Children.Add(catalogInfo);

            _catalogLoadBtn = CreateButton("Загрузить фундаменты...", false);
            _catalogLoadBtn.IsEnabled = hasCatalog;
            _catalogLoadBtn.VerticalAlignment = VerticalAlignment.Center;
            _catalogLoadBtn.Background = Brushes.White;
            _catalogLoadBtn.BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(56, 189, 248));
            _catalogLoadBtn.Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(3, 105, 161));
            _catalogLoadBtn.FontWeight = FontWeights.SemiBold;
            _catalogLoadBtn.Click += OnOpenTechnonicolCatalogClick;
            WpfGrid.SetColumn(_catalogLoadBtn, 1);
            catalogGrid.Children.Add(_catalogLoadBtn);

            catalogCard.Child = catalogGrid;
            WpfGrid.SetRow(catalogCard, 2);
            root.Children.Add(catalogCard);

            // 3. Динамическая область параметров режима (3 карточки в одной строке)
            WpfGrid modeContainer = new WpfGrid { Margin = new Thickness(0, 0, 0, 8) };

            // --- 3A. Столбчатые ---
            _isolatedPanel = CreateCard();
            StackPanel isoStack = new StackPanel();
            isoStack.Children.Add(CreateSectionTitle("Параметры столбчатых фундаментов (ФМ-1, ФМ-2...)"));

            isoStack.Children.Add(CreateLabel("Базовое семейство и тип (OST_StructuralFoundation):", 6));
            _isolatedTypeCombo = new ComboBox
            {
                ItemsSource = _isolatedTypes,
                DisplayMemberPath = nameof(FoundationFamilyOption.DisplayName),
                FontSize = 12,
                Padding = new Thickness(6, 4, 6, 4)
            };
            SelectCombo(_isolatedTypeCombo, _isolatedTypes,
                o => o.FamilyName.Equals(_settings.IsolatedFamilyName, StringComparison.OrdinalIgnoreCase) &&
                     o.TypeName.Equals(_settings.IsolatedTypeName, StringComparison.OrdinalIgnoreCase));
            isoStack.Children.Add(_isolatedTypeCombo);

            bool hasRealIsolated = _isolatedTypes.Any(o => o.SymbolId != ElementId.InvalidElementId);
            _isolatedWarnText = new TextBlock
            {
                Text = "В проекте пока нет семейств OST_StructuralFoundation — плагин создаст параметрическое семейство «Фундамент_Столбчатый_Авто» автоматически при запуске (либо загрузите из каталога ТЕХНОНИКОЛЬ выше).",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(3, 105, 161)),
                Margin = new Thickness(0, 4, 0, 0),
                Visibility = hasRealIsolated ? WpfVisibility.Collapsed : WpfVisibility.Visible
            };
            isoStack.Children.Add(_isolatedWarnText);

            WpfGrid isoNums = CreateThreeColGrid();
            isoNums.Margin = new Thickness(0, 6, 0, 0);
            _isoMarginBox = CreateTextBox(_settings.IsolatedMarginMm.ToString("0", CultureInfo.InvariantCulture));
            _isoRoundBox = CreateTextBox(_settings.IsolatedRoundingModuleMm.ToString("0", CultureInfo.InvariantCulture));
            _isoThicknessBox = CreateTextBox(_settings.IsolatedThicknessMm.ToString("0", CultureInfo.InvariantCulture));
            AddField(isoNums, 0, CreateLabel("Отступ от грани колонны (мм):", 0), _isoMarginBox);
            AddField(isoNums, 2, CreateLabel("Округление вверх до модуля (мм):", 0), _isoRoundBox);
            AddField(isoNums, 4, CreateLabel("Толщина плиты подошвы (мм):", 0), _isoThicknessBox);
            isoStack.Children.Add(isoNums);

            isoStack.Children.Add(CreateLabel("Сопоставление имён параметров типа (оставьте пустым для автоподбора):", 6));
            WpfGrid isoParams = CreateThreeColGrid();
            _paramLenBox = CreateTextBox(_settings.ParamLengthName);
            _paramWidBox = CreateTextBox(_settings.ParamWidthName);
            _paramThkBox = CreateTextBox(_settings.ParamThicknessName);
            AddField(isoParams, 0, CreateLabel("Длина (напр. Длина / Length):", 0), _paramLenBox);
            AddField(isoParams, 2, CreateLabel("Ширина (напр. Ширина / Width):", 0), _paramWidBox);
            AddField(isoParams, 4, CreateLabel("Толщина (напр. Толщина):", 0), _paramThkBox);
            isoStack.Children.Add(isoParams);

            _isolatedPanel.Child = isoStack;
            modeContainer.Children.Add(_isolatedPanel);

            // --- 3B. Ленточные ---
            _stripPanel = CreateCard();
            StackPanel stripStack = new StackPanel();
            stripStack.Children.Add(CreateSectionTitle("Параметры ленточных фундаментов"));

            StackPanel stripKindRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };
            _stripWallRadio = new RadioButton
            {
                Content = "Фундаментная несущая стена (Wall)",
                GroupName = "StripKind",
                IsChecked = _settings.StripKind == StripElementKind.StructuralWall,
                Margin = new Thickness(0, 0, 16, 0),
                FontSize = 12
            };
            _stripFamilyRadio = new RadioButton
            {
                Content = "Линейное семейство OST_StructuralFoundation",
                GroupName = "StripKind",
                IsChecked = _settings.StripKind == StripElementKind.LineBasedFoundationFamily,
                FontSize = 12
            };
            _stripWallRadio.Checked += (_, _) => UpdateStripKindControls();
            _stripFamilyRadio.Checked += (_, _) => UpdateStripKindControls();
            stripKindRow.Children.Add(_stripWallRadio);
            stripKindRow.Children.Add(_stripFamilyRadio);
            stripStack.Children.Add(stripKindRow);

            WpfGrid stripTypeGrid = CreateTwoColGrid();
            _stripWallCombo = new ComboBox
            {
                ItemsSource = _wallTypes,
                DisplayMemberPath = nameof(FoundationWallTypeOption.DisplayName),
                FontSize = 12,
                Padding = new Thickness(5, 3, 5, 3)
            };
            SelectCombo(_stripWallCombo, _wallTypes, w => w.Name.Equals(_settings.StripWallTypeName, StringComparison.OrdinalIgnoreCase));

            _stripFamilyCombo = new ComboBox
            {
                ItemsSource = _stripFamilyTypes,
                DisplayMemberPath = nameof(FoundationFamilyOption.DisplayName),
                FontSize = 12,
                Padding = new Thickness(5, 3, 5, 3)
            };
            SelectCombo(_stripFamilyCombo, _stripFamilyTypes,
                o => o.FamilyName.Equals(_settings.StripFamilyName, StringComparison.OrdinalIgnoreCase) &&
                     o.TypeName.Equals(_settings.StripFamilyTypeName, StringComparison.OrdinalIgnoreCase));

            AddField(stripTypeGrid, 0, CreateLabel("Тип фундаментной стены:", 0), _stripWallCombo);
            AddField(stripTypeGrid, 2, CreateLabel("Линейное семейство фундамента:", 0), _stripFamilyCombo);
            stripStack.Children.Add(stripTypeGrid);

            WpfGrid stripDimGrid = CreateThreeColGrid();
            stripDimGrid.Margin = new Thickness(0, 6, 0, 0);
            _stripWidthBox = CreateTextBox(_settings.StripWidthMm.ToString("0", CultureInfo.InvariantCulture));
            _stripHeightBox = CreateTextBox(_settings.StripHeightMm.ToString("0", CultureInfo.InvariantCulture));
            List<DirOption> dirOpts =
            [
                new DirOption { Value = GridDirectionMode.Auto, Label = "Авто (сетка / поворот)" },
                new DirOption { Value = GridDirectionMode.ProjectAxesXY, Label = "Оси проекта X / Y" },
                new DirOption { Value = GridDirectionMode.ColumnRotation, Label = "Поворот колонн" }
            ];
            _stripDirCombo = new ComboBox { ItemsSource = dirOpts, FontSize = 12, Padding = new Thickness(5, 3, 5, 3) };
            _stripDirCombo.SelectedItem = dirOpts.FirstOrDefault(d => d.Value == _settings.StripDirectionMode) ?? dirOpts[0];

            AddField(stripDimGrid, 0, CreateLabel("Ширина ленты (мм):", 0), _stripWidthBox);
            AddField(stripDimGrid, 2, CreateLabel("Высота ленты (мм):", 0), _stripHeightBox);
            AddField(stripDimGrid, 4, CreateLabel("Направление осей:", 0), _stripDirCombo);
            stripStack.Children.Add(stripDimGrid);

            WpfGrid stripPairGrid = CreateTwoColGrid();
            stripPairGrid.Margin = new Thickness(0, 6, 0, 0);
            _stripTolBox = CreateTextBox(_settings.StripAlignmentToleranceMm.ToString("0", CultureInfo.InvariantCulture));
            _stripMaxSpanBox = CreateTextBox(_settings.StripMaxSpanMm.ToString("0", CultureInfo.InvariantCulture));
            AddField(stripPairGrid, 0, CreateLabel("Допуск выравнивания (± мм):", 0), _stripTolBox);
            AddField(stripPairGrid, 2, CreateLabel("Максимальный шаг колонн (мм):", 0), _stripMaxSpanBox);
            stripStack.Children.Add(stripPairGrid);

            _stripPanel.Child = stripStack;
            modeContainer.Children.Add(_stripPanel);

            // --- 3C. Плита ---
            _slabPanel = CreateCard();
            StackPanel slabStack = new StackPanel();
            slabStack.Children.Add(CreateSectionTitle("Параметры общей фундаментной плиты (выпуклая оболочка)"));

            slabStack.Children.Add(CreateLabel("Тип фундаментной плиты (IsFoundationSlab или система ТН-ФУНДАМЕНТ):", 6));
            _slabTypeCombo = new ComboBox
            {
                ItemsSource = _slabTypes,
                DisplayMemberPath = nameof(FoundationSlabTypeOption.DisplayName),
                FontSize = 12,
                Padding = new Thickness(6, 4, 6, 4)
            };
            SelectCombo(_slabTypeCombo, _slabTypes, s => s.Name.Equals(_settings.SlabFloorTypeName, StringComparison.OrdinalIgnoreCase));
            slabStack.Children.Add(_slabTypeCombo);

            bool hasRealSlab = _slabTypes.Any(s => s.FloorTypeId != ElementId.InvalidElementId);
            _slabWarnText = new TextBlock
            {
                Text = "В проекте пока нет типа фундаментной плиты — плагин создаст бетонную плиту «ФП_400мм_Авто» (400 мм) автоматически при запуске (либо загрузите ТН-ФУНДАМЕНТ из каталога выше).",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(3, 105, 161)),
                Margin = new Thickness(0, 4, 0, 0),
                Visibility = hasRealSlab ? WpfVisibility.Collapsed : WpfVisibility.Visible
            };
            slabStack.Children.Add(_slabWarnText);

            slabStack.Children.Add(CreateLabel("Отступ контура плиты от центров крайних колонн (мм):", 6));
            _slabMarginBox = CreateTextBox(_settings.SlabMarginMm.ToString("0", CultureInfo.InvariantCulture));
            _slabMarginBox.Width = 180;
            _slabMarginBox.HorizontalAlignment = HorizontalAlignment.Left;
            slabStack.Children.Add(_slabMarginBox);

            _slabPanel.Child = slabStack;
            modeContainer.Children.Add(_slabPanel);

            WpfGrid.SetRow(modeContainer, 3);
            root.Children.Add(modeContainer);

            // 4. Карточка: Отметки, удлинение колонн, бетонная подготовка, соединения, дубли
            Border commonCard = CreateCard();
            commonCard.Margin = new Thickness(0, 0, 0, 12);
            StackPanel commonStack = new StackPanel();
            commonStack.Children.Add(CreateSectionTitle("Отметки, связи с колоннами, бетонная подготовка и дубли"));

            WpfGrid elevRow = CreateTwoColGrid();
            elevRow.Margin = new Thickness(0, 6, 0, 6);
            _topElevBox = CreateTextBox(_settings.TopElevationMm.ToString("0", CultureInfo.InvariantCulture));
            _leanTypeCombo = new ComboBox
            {
                ItemsSource = _leanFloorTypes,
                DisplayMemberPath = nameof(FoundationSlabTypeOption.DisplayName),
                FontSize = 12,
                Padding = new Thickness(5, 3, 5, 3)
            };
            SelectCombo(_leanTypeCombo, _leanFloorTypes,
                f => f.Name.Equals(_settings.LeanConcreteFloorTypeName, StringComparison.OrdinalIgnoreCase) ||
                     (string.IsNullOrWhiteSpace(_settings.LeanConcreteFloorTypeName) &&
                      (f.Name.Contains("подготов", StringComparison.OrdinalIgnoreCase) ||
                       f.Name.Contains("lean", StringComparison.OrdinalIgnoreCase) ||
                       (f.ThicknessMm > 50 && f.ThicknessMm <= 120))));

            _leanConcreteCheck = new CheckBox
            {
                Content = "Бетонная подготовка под фундаментом (100 мм):",
                IsChecked = _settings.CreateLeanConcrete,
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 0, 2)
            };
            _leanConcreteCheck.Checked += (_, _) => _leanTypeCombo.IsEnabled = true;
            _leanConcreteCheck.Unchecked += (_, _) => _leanTypeCombo.IsEnabled = false;
            _leanTypeCombo.IsEnabled = _settings.CreateLeanConcrete;

            AddField(elevRow, 0, CreateLabel("Отметка верха фундамента от 0.000 (мм):", 0), _topElevBox);
            AddField(elevRow, 2, _leanConcreteCheck, _leanTypeCombo);
            commonStack.Children.Add(elevRow);

            _extendColsCheck = new CheckBox
            {
                Content = "Удлинить основания колонн до верха фундамента (меняет базовое смещение колонн)",
                IsChecked = _settings.ExtendColumnsToFoundation,
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 4)
            };
            _joinGeomCheck = new CheckBox
            {
                Content = "Соединять геометрию (JoinGeometry, приоритет у колонны)",
                IsChecked = _settings.JoinGeometryWithColumns,
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 4)
            };
            _replaceExistingCheck = new CheckBox
            {
                Content = "Заменить существующие фундаменты под этими колоннами (иначе пропускать дубликаты)",
                IsChecked = _settings.ReplaceExisting,
                FontSize = 12
            };

            commonStack.Children.Add(_extendColsCheck);
            commonStack.Children.Add(_joinGeomCheck);
            commonStack.Children.Add(_replaceExistingCheck);

            commonCard.Child = commonStack;
            WpfGrid.SetRow(commonCard, 4);
            root.Children.Add(commonCard);

            // 5. Кнопки
            StackPanel btns = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            Button cancelBtn = CreateButton("Отмена", false);
            cancelBtn.IsCancel = true;
            cancelBtn.Margin = new Thickness(0, 0, 8, 0);
            cancelBtn.Click += (_, _) => { IsConfirmed = false; Close(); };

            Button okBtn = CreateButton("Создать фундаменты", true);
            okBtn.IsDefault = true;
            okBtn.Padding = new Thickness(18, 6, 18, 6);
            okBtn.Click += OnConfirmClick;

            btns.Children.Add(cancelBtn);
            btns.Children.Add(okBtn);
            WpfGrid.SetRow(btns, 5);
            root.Children.Add(btns);

            Content = root;
            UpdateModePanels();
            UpdateStripKindControls();
        }

        private void UpdateModePanels()
        {
            _isolatedPanel.Visibility = _modeIsolatedRadio.IsChecked == true ? WpfVisibility.Visible : WpfVisibility.Collapsed;
            _stripPanel.Visibility = _modeStripRadio.IsChecked == true ? WpfVisibility.Visible : WpfVisibility.Collapsed;
            _slabPanel.Visibility = _modeSlabRadio.IsChecked == true ? WpfVisibility.Visible : WpfVisibility.Collapsed;
        }

        private void UpdateStripKindControls()
        {
            bool isWall = _stripWallRadio.IsChecked == true;
            _stripWallCombo.IsEnabled = isWall;
            _stripFamilyCombo.IsEnabled = !isWall;
        }

        private void OnOpenTechnonicolCatalogClick(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_catalogPath))
            {
                MessageBox.Show(this,
                    "Файл каталога ТЕХНОНИКОЛЬ не найден в папке Catalogs\\ рядом с DLL плагина.",
                    "Каталог не найден", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ColumnBeamsProgressWindow? progressWin = null;
            Document? catalogDoc = null;
            try
            {
                progressWin = new ColumnBeamsProgressWindow("Каталог ТЕХНОНИКОЛЬ v6.1");
                progressWin.Owner = this;
                progressWin.Show();
                progressWin.Report(15, 100, "Открытие каталога ТЕХНОНИКОЛЬ v6.1 (может занять 5–15 сек)...", forceRefresh: true);

                catalogDoc = TechnonicolCatalogService.OpenCatalogDocument(_doc.Application, _catalogPath);
                progressWin.Report(60, 100, "Сканирование семейств и систем фундаментов...", forceRefresh: true);

                List<CatalogElementItem> items = TechnonicolCatalogService.ScanCatalog(catalogDoc, _doc);
                progressWin.Hide();

                TechnonicolCatalogWindow catWin = new TechnonicolCatalogWindow(
                    items,
                    TechnonicolCatalogService.GetCatalogDisplaySummary(_catalogPath))
                {
                    Owner = this
                };
                catWin.ShowDialog();

                if (!catWin.IsConfirmed)
                {
                    return;
                }

                List<CatalogElementItem> selected = catWin.SelectedItems;
                if (selected.Count == 0) return;

                progressWin.Show();
                progressWin.Report(10, 100, $"Загрузка {selected.Count} позиций в текущий проект...", forceRefresh: true);

                TechnonicolImportResult importRes = TechnonicolCatalogService.ImportItems(
                    catalogDoc,
                    _doc,
                    selected,
                    (cur, tot, msg) => progressWin.Report(cur, Math.Max(1, tot), msg, forceRefresh: true));

                RefreshProjectTypes(importRes);

                string summary = $"Загружено из ТЕХНОНИКОЛЬ: {importRes.ImportedTotal} " +
                                 $"(семейств: {importRes.ImportedFoundationFamilies}, плит: {importRes.ImportedSlabTypes}, " +
                                 $"стен: {importRes.ImportedWallTypes}, лент: {importRes.ImportedWallFoundations}" +
                                 (importRes.ImportedOtherTypes > 0 ? $", прочих: {importRes.ImportedOtherTypes}" : "") + ").";
                _catalogStatusText.Text = summary;

                if (importRes.Errors.Count > 0)
                {
                    MessageBox.Show(this,
                        summary + "\n\nЗамечания при копировании:\n- " + string.Join("\n- ", importRes.Errors.Take(8)),
                        "Каталог ТЕХНОНИКОЛЬ", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this,
                    $"Не удалось загрузить данные из каталога ТЕХНОНИКОЛЬ:\n{ex.Message}",
                    "Ошибка каталога ТЕХНОНИКОЛЬ", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (catalogDoc != null)
                {
                    try { catalogDoc.Close(false); } catch { }
                }
                if (progressWin != null)
                {
                    try { progressWin.Close(); } catch { }
                }
            }
        }

        private void RefreshProjectTypes(TechnonicolImportResult importRes)
        {
            ElementId? prevIsoId = (_isolatedTypeCombo.SelectedItem as FoundationFamilyOption)?.SymbolId;
            ElementId? prevWallId = (_stripWallCombo.SelectedItem as FoundationWallTypeOption)?.WallTypeId;
            ElementId? prevStripFamId = (_stripFamilyCombo.SelectedItem as FoundationFamilyOption)?.SymbolId;
            ElementId? prevSlabId = (_slabTypeCombo.SelectedItem as FoundationSlabTypeOption)?.FloorTypeId;
            ElementId? prevLeanId = (_leanTypeCombo.SelectedItem as FoundationSlabTypeOption)?.FloorTypeId;

            _isolatedTypes = BuildIsolatedTypeOptions(_doc);
            _stripFamilyTypes = BuildStripFamilyTypeOptions(_doc);
            _wallTypes = ColumnFoundationsEngine.CollectStructuralWallTypes(_doc);
            _slabTypes = BuildSlabTypeOptions(_doc);
            _leanFloorTypes = ColumnFoundationsEngine.CollectFoundationSlabTypes(_doc, foundationSlabsOnly: false);

            _isolatedTypeCombo.ItemsSource = _isolatedTypes;
            SelectComboPrefer(_isolatedTypeCombo, _isolatedTypes,
                o => importRes.FirstImportedIsolatedSymbolId != null && o.SymbolId == importRes.FirstImportedIsolatedSymbolId,
                o => prevIsoId != null && prevIsoId != ElementId.InvalidElementId && o.SymbolId == prevIsoId);
            _isolatedWarnText.Visibility = _isolatedTypes.Any(o => o.SymbolId != ElementId.InvalidElementId)
                ? WpfVisibility.Collapsed : WpfVisibility.Visible;

            _stripWallCombo.ItemsSource = _wallTypes;
            SelectComboPrefer(_stripWallCombo, _wallTypes,
                w => importRes.FirstImportedWallTypeId != null && w.WallTypeId == importRes.FirstImportedWallTypeId,
                w => prevWallId != null && w.WallTypeId == prevWallId);

            _stripFamilyCombo.ItemsSource = _stripFamilyTypes;
            SelectComboPrefer(_stripFamilyCombo, _stripFamilyTypes,
                o => importRes.FirstImportedIsolatedSymbolId != null && o.SymbolId == importRes.FirstImportedIsolatedSymbolId,
                o => prevStripFamId != null && prevStripFamId != ElementId.InvalidElementId && o.SymbolId == prevStripFamId);

            _slabTypeCombo.ItemsSource = _slabTypes;
            SelectComboPrefer(_slabTypeCombo, _slabTypes,
                s => importRes.FirstImportedSlabTypeId != null && s.FloorTypeId == importRes.FirstImportedSlabTypeId,
                s => prevSlabId != null && prevSlabId != ElementId.InvalidElementId && s.FloorTypeId == prevSlabId);
            _slabWarnText.Visibility = _slabTypes.Any(s => s.FloorTypeId != ElementId.InvalidElementId)
                ? WpfVisibility.Collapsed : WpfVisibility.Visible;

            _leanTypeCombo.ItemsSource = _leanFloorTypes;
            SelectComboPrefer(_leanTypeCombo, _leanFloorTypes,
                f => prevLeanId != null && f.FloorTypeId == prevLeanId,
                f => f.Name.Contains("подготов", StringComparison.OrdinalIgnoreCase) ||
                     f.Name.Contains("подбетон", StringComparison.OrdinalIgnoreCase));
        }

        private static List<FoundationFamilyOption> BuildIsolatedTypeOptions(Document doc)
        {
            List<FoundationFamilyOption> list = ColumnFoundationsEngine.CollectIsolatedFoundationTypes(doc);
            if (list.Count == 0)
            {
                list.Add(new FoundationFamilyOption
                {
                    SymbolId = ElementId.InvalidElementId,
                    FamilyName = AutoFoundationFamilyBuilder.AutoIsolatedFamilyName,
                    TypeName = "создастся автоматически"
                });
            }
            return list;
        }

        private static List<FoundationFamilyOption> BuildStripFamilyTypeOptions(Document doc)
        {
            List<FoundationFamilyOption> list = ColumnFoundationsEngine.CollectLineBasedFoundationTypes(doc);
            if (list.Count == 0)
            {
                list.Add(new FoundationFamilyOption
                {
                    SymbolId = ElementId.InvalidElementId,
                    FamilyName = AutoFoundationFamilyBuilder.AutoStripFamilyName,
                    TypeName = "создастся автоматически"
                });
            }
            return list;
        }

        private static List<FoundationSlabTypeOption> BuildSlabTypeOptions(Document doc)
        {
            List<FoundationSlabTypeOption> list = ColumnFoundationsEngine.CollectFoundationSlabTypes(doc, foundationSlabsOnly: true);
            if (list.Count == 0)
            {
                list.Add(new FoundationSlabTypeOption
                {
                    FloorTypeId = ElementId.InvalidElementId,
                    Name = $"{AutoFoundationFamilyBuilder.AutoSlabFloorTypeName} — создастся автоматически",
                    ThicknessMm = 400.0,
                    IsFoundationSlab = false
                });
            }
            return list;
        }

        private static void SelectComboPrefer<T>(ComboBox cb, List<T> items, Func<T, bool> primary, Func<T, bool> secondary)
        {
            if (items.Count == 0) return;
            T? match = items.FirstOrDefault(primary) ?? items.FirstOrDefault(secondary);
            cb.SelectedItem = match != null ? match : items[0];
        }

        private void OnConfirmClick(object sender, RoutedEventArgs e)
        {
            FoundationMode mode = _modeIsolatedRadio.IsChecked == true
                ? FoundationMode.Isolated
                : (_modeStripRadio.IsChecked == true ? FoundationMode.Strip : FoundationMode.Slab);

            if (!TryParseDbl(_topElevBox.Text, out double topElevMm) || topElevMm < -20000 || topElevMm > 20000)
            {
                MessageBox.Show(this, "Укажите корректную отметку верха фундамента (мм).", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (mode == FoundationMode.Isolated)
            {
                if (!TryParseDbl(_isoMarginBox.Text, out double mMm) || mMm < 0 || mMm > 5000 ||
                    !TryParseDbl(_isoRoundBox.Text, out double rMm) || rMm < 10 || rMm > 1000 ||
                    !TryParseDbl(_isoThicknessBox.Text, out double tMm) || tMm < 100 || tMm > 5000)
                {
                    MessageBox.Show(this, "Проверьте числовые параметры столбчатого фундамента (отступ, модуль, толщина).", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (_isolatedTypeCombo.SelectedItem is FoundationFamilyOption isoOpt &&
                    isoOpt.SymbolId != ElementId.InvalidElementId)
                {
                    SelectedIsolatedSymbolId = isoOpt.SymbolId;
                    _settings.IsolatedFamilyName = isoOpt.FamilyName;
                    _settings.IsolatedTypeName = isoOpt.TypeName;
                }
                else
                {
                    // Движок автоматически создаст параметрическое семейство Фундамент_Столбчатый_Авто
                    SelectedIsolatedSymbolId = null;
                    _settings.IsolatedFamilyName = AutoFoundationFamilyBuilder.AutoIsolatedFamilyName;
                    _settings.IsolatedTypeName = null;
                }

                _settings.IsolatedMarginMm = mMm;
                _settings.IsolatedRoundingModuleMm = rMm;
                _settings.IsolatedThicknessMm = tMm;
                _settings.ParamLengthName = (_paramLenBox.Text ?? string.Empty).Trim();
                _settings.ParamWidthName = (_paramWidBox.Text ?? string.Empty).Trim();
                _settings.ParamThicknessName = (_paramThkBox.Text ?? string.Empty).Trim();
            }
            else if (mode == FoundationMode.Strip)
            {
                bool useWall = _stripWallRadio.IsChecked == true;
                if (useWall)
                {
                    if (_stripWallCombo.SelectedItem is not FoundationWallTypeOption wOpt)
                    {
                        MessageBox.Show(this, "Выберите тип фундаментной стены.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    SelectedStripWallTypeId = wOpt.WallTypeId;
                    _settings.StripWallTypeName = wOpt.Name;
                }
                else
                {
                    if (_stripFamilyCombo.SelectedItem is FoundationFamilyOption fOpt &&
                        fOpt.SymbolId != ElementId.InvalidElementId)
                    {
                        SelectedStripFamilySymbolId = fOpt.SymbolId;
                        _settings.StripFamilyName = fOpt.FamilyName;
                        _settings.StripFamilyTypeName = fOpt.TypeName;
                    }
                    else
                    {
                        // Движок автоматически создаст линейное семейство Фундамент_Ленточный_Авто
                        SelectedStripFamilySymbolId = null;
                        _settings.StripFamilyName = AutoFoundationFamilyBuilder.AutoStripFamilyName;
                        _settings.StripFamilyTypeName = null;
                    }
                }

                if (!TryParseDbl(_stripWidthBox.Text, out double swMm) || swMm < 150 || swMm > 5000 ||
                    !TryParseDbl(_stripHeightBox.Text, out double shMm) || shMm < 150 || shMm > 5000 ||
                    !TryParseDbl(_stripTolBox.Text, out double tolMm) || tolMm < 1 || tolMm > 2000 ||
                    !TryParseDbl(_stripMaxSpanBox.Text, out double spanMm) || spanMm < 500 || spanMm > 100000)
                {
                    MessageBox.Show(this, "Проверьте числовые параметры ленточного фундамента.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                _settings.StripKind = useWall ? StripElementKind.StructuralWall : StripElementKind.LineBasedFoundationFamily;
                _settings.StripWidthMm = swMm;
                _settings.StripHeightMm = shMm;
                _settings.StripAlignmentToleranceMm = tolMm;
                _settings.StripMaxSpanMm = spanMm;
                _settings.StripDirectionMode = _stripDirCombo.SelectedItem is DirOption dOpt ? dOpt.Value : GridDirectionMode.Auto;
            }
            else
            {
                if (!TryParseDbl(_slabMarginBox.Text, out double smMm) || smMm < 0 || smMm > 5000)
                {
                    MessageBox.Show(this, "Укажите корректный отступ контура плиты (0–5000 мм).", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (_slabTypeCombo.SelectedItem is FoundationSlabTypeOption sOpt &&
                    sOpt.FloorTypeId != ElementId.InvalidElementId)
                {
                    SelectedSlabTypeId = sOpt.FloorTypeId;
                    _settings.SlabFloorTypeName = sOpt.Name;
                }
                else
                {
                    // Движок автоматически создаст бетонную плиту ФП_400мм_Авто
                    SelectedSlabTypeId = null;
                    _settings.SlabFloorTypeName = AutoFoundationFamilyBuilder.AutoSlabFloorTypeName;
                }
                _settings.SlabMarginMm = smMm;
            }

            // Запоминаем также выбранную плиту на случай переключения при пересечении столбчатых
            if (SelectedSlabTypeId == null &&
                _slabTypeCombo.SelectedItem is FoundationSlabTypeOption anySlab &&
                anySlab.FloorTypeId != ElementId.InvalidElementId)
            {
                SelectedSlabTypeId = anySlab.FloorTypeId;
                _settings.SlabFloorTypeName = anySlab.Name;
            }

            if (_leanConcreteCheck.IsChecked == true && _leanTypeCombo.SelectedItem is FoundationSlabTypeOption leanOpt)
            {
                SelectedLeanConcreteTypeId = leanOpt.FloorTypeId;
                _settings.LeanConcreteFloorTypeName = leanOpt.Name;
            }

            _settings.Mode = mode;
            _settings.SearchScope = _scopeModelRadio.IsChecked == true ? ColumnSearchScope.EntireModel : ColumnSearchScope.ActiveView;
            _settings.LowestColumnPerStackOnly = _lowestOnlyCheck.IsChecked == true;
            _settings.TopElevationMm = topElevMm;
            _settings.ExtendColumnsToFoundation = _extendColsCheck.IsChecked == true;
            _settings.CreateLeanConcrete = _leanConcreteCheck.IsChecked == true;
            _settings.JoinGeometryWithColumns = _joinGeomCheck.IsChecked == true;
            _settings.ReplaceExisting = _replaceExistingCheck.IsChecked == true;

            _settings.Save();
            IsConfirmed = true;
            Close();
        }

        private static void SelectCombo<T>(ComboBox cb, List<T> items, Func<T, bool> predicate)
        {
            if (items.Count == 0) return;
            T? match = items.FirstOrDefault(predicate);
            cb.SelectedItem = match != null ? match : items[0];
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

        private static TextBlock CreateLabel(string text, double topMargin) => new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(51, 65, 85)),
            Margin = new Thickness(0, topMargin, 0, 2)
        };

        private static TextBox CreateTextBox(string text) => new TextBox
        {
            Text = text,
            FontSize = 12,
            Padding = new Thickness(5, 3, 5, 3),
            BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225))
        };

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
