using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Autodesk.Revit.DB;
using Microsoft.Win32;
using WpfBinding = System.Windows.Data.Binding;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfGrid = System.Windows.Controls.Grid;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace RevitViewPlacer
{
    public sealed class RoomPlanRowViewModel : INotifyPropertyChanged
    {
        private bool _isSelected;
        private RoomFunctionalRole _role;
        private PlacementStrategy _strategy;
        private string? _selectedFamilyPath;
        private bool _useFullKit = true;
        private string _kitSummary = string.Empty;

        public Action<RoomPlanRowViewModel, string>? RowChangedCallback { get; set; }

        public ElementId RoomId { get; init; } = ElementId.InvalidElementId;
        public ElementId LevelId { get; init; } = ElementId.InvalidElementId;
        public double LevelElevationFt { get; init; }
        public string RoomNumber { get; init; } = string.Empty;
        public string RoomName { get; init; } = string.Empty;
        public string SuggestedRoomName { get; init; } = string.Empty;
        public string DisplayRoomName =>
            string.IsNullOrWhiteSpace(SuggestedRoomName) || string.Equals(RoomName, SuggestedRoomName, StringComparison.Ordinal)
                ? RoomName
                : $"{RoomName}  ➔  {SuggestedRoomName}";
        public string LevelName { get; init; } = string.Empty;
        public double AreaM2 { get; init; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged(nameof(IsSelected));
                    RowChangedCallback?.Invoke(this, nameof(IsSelected));
                }
            }
        }

        public RoomFunctionalRole Role
        {
            get => _role;
            set
            {
                if (_role != value)
                {
                    _role = value;
                    OnPropertyChanged(nameof(Role));
                    RowChangedCallback?.Invoke(this, nameof(Role));
                }
            }
        }

        public PlacementStrategy Strategy
        {
            get => _strategy;
            set
            {
                if (_strategy != value)
                {
                    _strategy = value;
                    OnPropertyChanged(nameof(Strategy));
                    RowChangedCallback?.Invoke(this, nameof(Strategy));
                }
            }
        }

        public string? SelectedFamilyPath
        {
            get => _selectedFamilyPath;
            set
            {
                if (_selectedFamilyPath != value)
                {
                    _selectedFamilyPath = value;
                    OnPropertyChanged(nameof(SelectedFamilyPath));
                    RowChangedCallback?.Invoke(this, nameof(SelectedFamilyPath));
                }
            }
        }

        public bool UseFullKit
        {
            get => _useFullKit;
            set
            {
                if (_useFullKit != value)
                {
                    _useFullKit = value;
                    OnPropertyChanged(nameof(UseFullKit));
                    RowChangedCallback?.Invoke(this, nameof(UseFullKit));
                }
            }
        }

        public string KitSummary
        {
            get => _kitSummary;
            set
            {
                if (_kitSummary != value)
                {
                    _kitSummary = value;
                    OnPropertyChanged(nameof(KitSummary));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(string propName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }

    public sealed class CustomRuleRowViewModel : INotifyPropertyChanged
    {
        private string _nameKeywords = string.Empty;
        private RoomFunctionalRole _role = RoomFunctionalRole.BedroomHotel;
        private PlacementStrategy _strategy = PlacementStrategy.AlongWall;
        private string? _primaryFamilyPath;
        private bool _useFullKit = true;

        public string NameKeywords
        {
            get => _nameKeywords;
            set { _nameKeywords = value; OnPropertyChanged(nameof(NameKeywords)); }
        }

        public RoomFunctionalRole Role
        {
            get => _role;
            set { _role = value; OnPropertyChanged(nameof(Role)); }
        }

        public PlacementStrategy Strategy
        {
            get => _strategy;
            set { _strategy = value; OnPropertyChanged(nameof(Strategy)); }
        }

        public string? PrimaryFamilyPath
        {
            get => _primaryFamilyPath;
            set { _primaryFamilyPath = value; OnPropertyChanged(nameof(PrimaryFamilyPath)); }
        }

        public bool UseFullKit
        {
            get => _useFullKit;
            set { _useFullKit = value; OnPropertyChanged(nameof(UseFullKit)); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(string propName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }

    public sealed class RoleOption
    {
        public RoomFunctionalRole Value { get; init; }
        public string Label { get; init; } = string.Empty;
    }

    public sealed class StrategyOption
    {
        public PlacementStrategy Value { get; init; }
        public string Label { get; init; } = string.Empty;
    }

    internal sealed class FloorFilterEntry
    {
        public ElementId LevelId { get; init; } = ElementId.InvalidElementId;
        public string LevelName { get; init; } = string.Empty;
        public double ElevationFt { get; init; }
        public int RoomCount { get; set; }
        public CheckBox? PopupCheckBox { get; set; }
        public Button? ChipButton { get; set; }
    }

    /// <summary>
    /// Окно настройки библиотек .rfa, словаря названий помещений и авторасстановки комплектов мебели.
    /// </summary>
    public sealed class AutoFurnishWindow : Window
    {
        private readonly Document _doc;
        private readonly AutoFurnishConfig _config;
        private List<FurnitureFamilyEntry> _scannedFamilies = [];
        private readonly ObservableCollection<string> _folderItems = [];
        private readonly ObservableCollection<RoomPlanRowViewModel> _roomRows = [];
        private readonly ObservableCollection<CustomRuleRowViewModel> _customRuleRows = [];
        private readonly ObservableCollection<FurnitureFamilyEntry> _familyOptions = [];

        private readonly ListBox _foldersListBox;
        private readonly TextBlock _familyCountLabel;
        private readonly ComboBox _presetCombo;
        private readonly TextBox _gridSpacingBox;
        private readonly TextBox _doorClearanceBox;
        private readonly CheckBox _syncSameNameCheck;
        private readonly CheckBox _deletePreviousCheck;
        private readonly CheckBox _fixSpellingCheck;
        private readonly Button _floorsPopupBtn;
        private readonly Popup _floorsPopup;
        private readonly StackPanel _floorsPopupListPanel;
        private readonly WrapPanel _floorChipsPanel;
        private readonly TextBlock _floorSelectionStatsLabel;
        private readonly ICollectionView _roomsCollectionView;
        private readonly List<FloorFilterEntry> _availableLevels = [];
        private readonly HashSet<ElementId> _disabledLevelIds = [];
        private readonly DataGrid _roomsGrid;
        private readonly DataGrid _rulesGrid;
        private bool _isUpdatingRows;

        public bool IsConfirmed { get; private set; }
        public bool IsDeleteAllRequested { get; private set; }
        public bool DeleteOnlyPluginFurniture { get; private set; }
        public List<RoomFurnishPlanItem> ResultPlanItems { get; private set; } = [];
        public HashSet<ElementId> SelectedLevelIds { get; private set; } = [];
        public List<string> SelectedLevelNames { get; private set; } = [];
        public AutoFurnishConfig ResultConfig => _config;
        public bool DeletePreviousPluginFurniture => _deletePreviousCheck.IsChecked == true;
        public bool FixRoomSpelling => _fixSpellingCheck.IsChecked == true;

        public static readonly List<RoleOption> RoleOptions =
        [
            new RoleOption { Value = RoomFunctionalRole.HostelDorm, Label = "Хостел / Дормиторий" },
            new RoleOption { Value = RoomFunctionalRole.BedroomHotel, Label = "Спальня / Жилая / Номер" },
            new RoleOption { Value = RoomFunctionalRole.RestaurantHall, Label = "Зал ресторана / Кафе / Столовая" },
            new RoleOption { Value = RoomFunctionalRole.KitchenHot, Label = "Кухня / Горячий цех" },
            new RoleOption { Value = RoomFunctionalRole.KitchenColdPrep, Label = "Холодный / Заготовочный цех" },
            new RoleOption { Value = RoomFunctionalRole.Dishwashing, Label = "Моечная посуды (Общ. мойка)" },
            new RoleOption { Value = RoomFunctionalRole.StoragePantry, Label = "Кладовая / Склад / Холодильная" },
            new RoleOption { Value = RoomFunctionalRole.LaundryRoom, Label = "Постирочная / Прачечная" },
            new RoleOption { Value = RoomFunctionalRole.LockerWardrobe, Label = "Гардероб / Раздевалка" },
            new RoleOption { Value = RoomFunctionalRole.OfficeCabinet, Label = "Кабинет / Офис / Персонал" },
            new RoleOption { Value = RoomFunctionalRole.MeetingRoom, Label = "Переговорная / Конференц-зал" },
            new RoleOption { Value = RoomFunctionalRole.LectureClassroom, Label = "Аудитория / Учебный класс" },
            new RoleOption { Value = RoomFunctionalRole.LoungeLobby, Label = "Холл / Вестибюль / Гостиная" },
            new RoleOption { Value = RoomFunctionalRole.BathroomWC, Label = "Санузел / Туалет / Умывальная" },
            new RoleOption { Value = RoomFunctionalRole.BathroomFull, Label = "Ванная комната" },
            new RoleOption { Value = RoomFunctionalRole.ShowerRoom, Label = "Душевая" },
            new RoleOption { Value = RoomFunctionalRole.MedicalRoom, Label = "Медпункт / Палата" },
            new RoleOption { Value = RoomFunctionalRole.Skip, Label = "— Пропустить —" }
        ];

        public static readonly List<StrategyOption> StrategyOptions =
        [
            new StrategyOption { Value = PlacementStrategy.AlongWall, Label = "Комплект вдоль стен" },
            new StrategyOption { Value = PlacementStrategy.CenterGridAndWalls, Label = "Сетка в зале + стены" },
            new StrategyOption { Value = PlacementStrategy.CenterGrid, Label = "Только сетка в зале" },
            new StrategyOption { Value = PlacementStrategy.CenterSingle, Label = "1 шт. по центру" },
            new StrategyOption { Value = PlacementStrategy.WallSingle, Label = "1 шт. у стены" }
        ];

        public AutoFurnishWindow(Document doc)
        {
            _doc = doc;
            _config = AutoFurnishEngine.LoadConfig();

            Title = "Авторасстановка мебели по названиям помещений (.rfa)";
            Width = 1180;
            Height = 740;
            MinWidth = 960;
            MinHeight = 580;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = new WpfSolidColorBrush(WpfColor.FromRgb(245, 247, 250));
            FontFamily = new FontFamily("Segoe UI");

            WpfGrid root = new WpfGrid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Заголовок
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Панель папок и режима
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Вкладки
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Кнопки внизу

            // 1. Заголовок
            StackPanel headerPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            headerPanel.Children.Add(new TextBlock
            {
                Text = "Автоматическая расстановка мебели по названиям помещений",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
            });
            headerPanel.Children.Add(new TextBlock
            {
                Text = "Плагин читает «Имя» каждого помещения в Revit (Зал, Спальня, Хостел, Санузел, Общ. мойка, Кладовая, Кабинет и др.) и сам собирает подходящий комплект мебели с учётом площади, дверей и колонн.",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(100, 116, 139)),
                Margin = new Thickness(0, 3, 0, 0)
            });
            WpfGrid.SetRow(headerPanel, 0);
            root.Children.Add(headerPanel);

            // 2. Верхний блок настроек
            WpfGrid topControls = new WpfGrid { Margin = new Thickness(0, 0, 0, 10) };
            topControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
            topControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            topControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

            // Карточка папок .rfa
            Border foldersCard = CreateCard();
            StackPanel foldersStack = new StackPanel();
            WpfGrid foldersHeader = new WpfGrid { Margin = new Thickness(0, 0, 0, 6) };
            foldersHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            foldersHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            foldersHeader.Children.Add(new TextBlock
            {
                Text = "Подключённые папки с семействами (.rfa)",
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
            });
            _familyCountLabel = new TextBlock
            {
                Text = "Найдено: 0",
                FontSize = 12,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(37, 99, 235)),
                FontWeight = FontWeights.SemiBold
            };
            WpfGrid.SetColumn(_familyCountLabel, 1);
            foldersHeader.Children.Add(_familyCountLabel);
            foldersStack.Children.Add(foldersHeader);

            _foldersListBox = new ListBox
            {
                ItemsSource = _folderItems,
                Height = 76,
                FontSize = 11.5,
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225)),
                Margin = new Thickness(0, 0, 0, 8)
            };
            foldersStack.Children.Add(_foldersListBox);

            WrapPanel folderButtons = new WrapPanel();
            Button addFolderBtn = CreateActionButton("+ Добавить папку", false);
            addFolderBtn.Click += OnAddFolderClick;
            Button removeFolderBtn = CreateActionButton("Удалить", false);
            removeFolderBtn.Margin = new Thickness(6, 0, 0, 0);
            removeFolderBtn.Click += OnRemoveFolderClick;
            Button resetFolderBtn = CreateActionButton("Стандартные Revit 2026", false);
            resetFolderBtn.Margin = new Thickness(6, 0, 0, 0);
            resetFolderBtn.Click += OnResetFoldersClick;
            folderButtons.Children.Add(addFolderBtn);
            folderButtons.Children.Add(removeFolderBtn);
            folderButtons.Children.Add(resetFolderBtn);
            foldersStack.Children.Add(folderButtons);

            foldersCard.Child = foldersStack;
            WpfGrid.SetColumn(foldersCard, 0);
            topControls.Children.Add(foldersCard);

            // Карточка режима распознавания и отступов
            Border presetCard = CreateCard();
            StackPanel presetStack = new StackPanel();
            presetStack.Children.Add(new TextBlock
            {
                Text = "Распознавание названий помещений",
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
                Margin = new Thickness(0, 0, 0, 6)
            });

            _presetCombo = new ComboBox { Height = 28, Margin = new Thickness(0, 0, 0, 10) };
            _presetCombo.Items.Add(new ComboBoxItem { Content = "Строго по названиям помещений (Рекомендуется)", Tag = FurnishPreset.ByRoomNameStrict });
            _presetCombo.Items.Add(new ComboBoxItem { Content = "По названиям + неизвестные считать Хостелом", Tag = FurnishPreset.HostelFallback });
            _presetCombo.Items.Add(new ComboBoxItem { Content = "По названиям + неизвестные считать Залом кафе", Tag = FurnishPreset.RestaurantFallback });
            _presetCombo.Items.Add(new ComboBoxItem { Content = "По названиям + неизвестные считать Офисом", Tag = FurnishPreset.OfficeFallback });
            _presetCombo.SelectedIndex = 0;
            _presetCombo.SelectionChanged += (_, _) => RebuildRoomPlan();
            presetStack.Children.Add(_presetCombo);

            WpfGrid paramsGrid = new WpfGrid();
            paramsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            paramsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            paramsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            StackPanel gridSpacePanel = new StackPanel();
            gridSpacePanel.Children.Add(new TextBlock { Text = "Шаг столов в зале (мм):", FontSize = 11.5, Margin = new Thickness(0, 0, 0, 3) });
            _gridSpacingBox = new TextBox { Text = _config.GridSpacingMm.ToString("0"), Height = 26, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 6, 0) };
            gridSpacePanel.Children.Add(_gridSpacingBox);
            WpfGrid.SetColumn(gridSpacePanel, 0);
            paramsGrid.Children.Add(gridSpacePanel);

            StackPanel doorClearPanel = new StackPanel();
            doorClearPanel.Children.Add(new TextBlock { Text = "Защитная зона у дверей (мм):", FontSize = 11.5, Margin = new Thickness(0, 0, 0, 3) });
            _doorClearanceBox = new TextBox { Text = _config.DoorClearanceMm.ToString("0"), Height = 26, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 6, 0) };
            doorClearPanel.Children.Add(_doorClearanceBox);
            WpfGrid.SetColumn(doorClearPanel, 2);
            paramsGrid.Children.Add(doorClearPanel);

            presetStack.Children.Add(paramsGrid);
            presetCard.Child = presetStack;
            WpfGrid.SetColumn(presetCard, 2);
            topControls.Children.Add(presetCard);

            WpfGrid.SetRow(topControls, 1);
            root.Children.Add(topControls);

            // 3. Вкладки: [1] Помещения модели | [2] Свои правила по названиям
            TabControl tabs = new TabControl
            {
                Background = Brushes.White,
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225))
            };

            // --- Вкладка 1: Помещения проекта ---
            TabItem roomsTab = new TabItem
            {
                Header = "  Помещения проекта (Автоподбор по названию)  ",
                FontSize = 12.5,
                FontWeight = FontWeights.Medium
            };

            WpfGrid roomsTabGrid = new WpfGrid { Margin = new Thickness(8) };
            roomsTabGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Панель выбора этажей
            roomsTabGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Панель инструментов таблицы
            roomsTabGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Таблица

            // Панель выбора этажей («На какие этажи добавить мебель»)
            Border floorBarBorder = new Border
            {
                Background = new WpfSolidColorBrush(WpfColor.FromRgb(239, 246, 255)),
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(191, 219, 254)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 8)
            };

            WpfGrid floorBarGrid = new WpfGrid();
            floorBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            floorBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            floorBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel floorLeftPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _floorsPopupBtn = new Button
            {
                Content = "🏢 Выбрать этажи: Все ▾",
                Padding = new Thickness(12, 5, 12, 5),
                FontSize = 12.2,
                FontWeight = FontWeights.SemiBold,
                Background = new WpfSolidColorBrush(WpfColor.FromRgb(37, 99, 235)),
                Foreground = Brushes.White,
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(29, 78, 216)),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };

            // Всплывающее меню выбора этажей с галочками и быстрыми кнопками
            Border popupBorder = new Border
            {
                Background = Brushes.White,
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(148, 163, 184)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                MinWidth = 320,
                MaxWidth = 420
            };
            StackPanel popupRoot = new StackPanel();
            popupRoot.Children.Add(new TextBlock
            {
                Text = "На какие этажи добавить мебель:",
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
                Margin = new Thickness(0, 0, 0, 8)
            });

            WrapPanel popupQuickBtns = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            Button btnAllFloors = CreateActionButton("Все этажи", false);
            btnAllFloors.Padding = new Thickness(8, 3, 8, 3);
            btnAllFloors.FontSize = 11.2;
            btnAllFloors.Click += (_, _) => SetLevelsEnabledMode(mode: 0);

            Button btnFirstFloorOnly = CreateActionButton("Только 1-й этаж", false);
            btnFirstFloorOnly.Padding = new Thickness(8, 3, 8, 3);
            btnFirstFloorOnly.FontSize = 11.2;
            btnFirstFloorOnly.Margin = new Thickness(6, 0, 0, 0);
            btnFirstFloorOnly.Click += (_, _) => SetLevelsEnabledMode(mode: 1);

            Button btnClearFloors = CreateActionButton("Снять все", false);
            btnClearFloors.Padding = new Thickness(8, 3, 8, 3);
            btnClearFloors.FontSize = 11.2;
            btnClearFloors.Margin = new Thickness(6, 0, 0, 0);
            btnClearFloors.Click += (_, _) => SetLevelsEnabledMode(mode: 2);

            popupQuickBtns.Children.Add(btnAllFloors);
            popupQuickBtns.Children.Add(btnFirstFloorOnly);
            popupQuickBtns.Children.Add(btnClearFloors);
            popupRoot.Children.Add(popupQuickBtns);

            _floorsPopupListPanel = new StackPanel();
            ScrollViewer popupScroll = new ScrollViewer
            {
                Content = _floorsPopupListPanel,
                MaxHeight = 240,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            popupRoot.Children.Add(popupScroll);

            Button btnClosePopup = CreateActionButton("Готово", true);
            btnClosePopup.Margin = new Thickness(0, 10, 0, 0);
            btnClosePopup.HorizontalAlignment = HorizontalAlignment.Right;
            popupRoot.Children.Add(btnClosePopup);

            popupBorder.Child = popupRoot;
            _floorsPopup = new Popup
            {
                Child = popupBorder,
                PlacementTarget = _floorsPopupBtn,
                Placement = PlacementMode.Bottom,
                StaysOpen = false,
                AllowsTransparency = false
            };
            _floorsPopupBtn.Click += (_, _) => _floorsPopup.IsOpen = !_floorsPopup.IsOpen;
            btnClosePopup.Click += (_, _) => _floorsPopup.IsOpen = false;

            floorLeftPanel.Children.Add(_floorsPopupBtn);
            floorLeftPanel.Children.Add(_floorsPopup);
            WpfGrid.SetColumn(floorLeftPanel, 0);
            floorBarGrid.Children.Add(floorLeftPanel);

            _floorChipsPanel = new WrapPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 10, 0)
            };
            WpfGrid.SetColumn(_floorChipsPanel, 1);
            floorBarGrid.Children.Add(_floorChipsPanel);

            _floorSelectionStatsLabel = new TextBlock
            {
                Text = "К расстановке: 0 помещ.",
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 64, 175))
            };
            WpfGrid.SetColumn(_floorSelectionStatsLabel, 2);
            floorBarGrid.Children.Add(_floorSelectionStatsLabel);

            floorBarBorder.Child = floorBarGrid;
            WpfGrid.SetRow(floorBarBorder, 0);
            roomsTabGrid.Children.Add(floorBarBorder);

            WpfGrid tableToolbar = new WpfGrid { Margin = new Thickness(0, 0, 0, 8) };
            tableToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tableToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _syncSameNameCheck = new CheckBox
            {
                Content = "Синхронизировать настройки для комнат с одинаковым названием",
                IsChecked = true,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(51, 65, 85))
            };
            tableToolbar.Children.Add(_syncSameNameCheck);

            StackPanel selButtons = new StackPanel { Orientation = Orientation.Horizontal };
            Button saveAsRuleBtn = CreateActionButton("★ Запомнить правило для выбранного названия", false);
            saveAsRuleBtn.Click += OnSaveSelectedRowAsRuleClick;
            Button selectAllBtn = CreateActionButton("Выбрать все на этажах", false);
            selectAllBtn.Margin = new Thickness(6, 0, 0, 0);
            selectAllBtn.Click += (_, _) => SetAllRowsSelected(true);
            Button clearAllBtn = CreateActionButton("Снять все", false);
            clearAllBtn.Margin = new Thickness(6, 0, 0, 0);
            clearAllBtn.Click += (_, _) => SetAllRowsSelected(false);
            selButtons.Children.Add(saveAsRuleBtn);
            selButtons.Children.Add(selectAllBtn);
            selButtons.Children.Add(clearAllBtn);
            WpfGrid.SetColumn(selButtons, 1);
            tableToolbar.Children.Add(selButtons);
            WpfGrid.SetRow(tableToolbar, 1);
            roomsTabGrid.Children.Add(tableToolbar);

            _roomsCollectionView = CollectionViewSource.GetDefaultView(_roomRows);
            _roomsCollectionView.Filter = obj =>
                obj is RoomPlanRowViewModel r && !_disabledLevelIds.Contains(r.LevelId);

            _roomsGrid = new DataGrid
            {
                ItemsSource = _roomsCollectionView,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                RowHeight = 30,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HorizontalGridLinesBrush = new WpfSolidColorBrush(WpfColor.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225)),
                Background = Brushes.White
            };

            _roomsGrid.Columns.Add(new DataGridCheckBoxColumn
            {
                Header = "Вкл",
                Binding = new WpfBinding(nameof(RoomPlanRowViewModel.IsSelected)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = 40
            });
            _roomsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = "№",
                Binding = new WpfBinding(nameof(RoomPlanRowViewModel.RoomNumber)),
                IsReadOnly = true,
                Width = 46
            });
            _roomsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = "Название помещения (автоисправление)",
                Binding = new WpfBinding(nameof(RoomPlanRowViewModel.DisplayRoomName)),
                IsReadOnly = true,
                Width = new DataGridLength(1.15, DataGridLengthUnitType.Star)
            });
            _roomsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = "Этаж",
                Binding = new WpfBinding(nameof(RoomPlanRowViewModel.LevelName)),
                IsReadOnly = true,
                Width = 82
            });
            _roomsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = "S (м²)",
                Binding = new WpfBinding(nameof(RoomPlanRowViewModel.AreaM2)),
                IsReadOnly = true,
                Width = 56
            });
            _roomsGrid.Columns.Add(new DataGridComboBoxColumn
            {
                Header = "Тип (по названию)",
                ItemsSource = RoleOptions,
                DisplayMemberPath = nameof(RoleOption.Label),
                SelectedValuePath = nameof(RoleOption.Value),
                SelectedValueBinding = new WpfBinding(nameof(RoomPlanRowViewModel.Role)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = 195
            });
            _roomsGrid.Columns.Add(new DataGridComboBoxColumn
            {
                Header = "Основное семейство (.rfa)",
                ItemsSource = _familyOptions,
                DisplayMemberPath = nameof(FurnitureFamilyEntry.Name),
                SelectedValuePath = nameof(FurnitureFamilyEntry.FullPath),
                SelectedValueBinding = new WpfBinding(nameof(RoomPlanRowViewModel.SelectedFamilyPath)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = new DataGridLength(1.15, DataGridLengthUnitType.Star)
            });
            _roomsGrid.Columns.Add(new DataGridCheckBoxColumn
            {
                Header = "Набор",
                Binding = new WpfBinding(nameof(RoomPlanRowViewModel.UseFullKit)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = 50
            });
            _roomsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = "Состав комплекта для комнаты",
                Binding = new WpfBinding(nameof(RoomPlanRowViewModel.KitSummary)),
                IsReadOnly = true,
                Width = new DataGridLength(1.35, DataGridLengthUnitType.Star)
            });
            _roomsGrid.Columns.Add(new DataGridComboBoxColumn
            {
                Header = "Способ",
                ItemsSource = StrategyOptions,
                DisplayMemberPath = nameof(StrategyOption.Label),
                SelectedValuePath = nameof(StrategyOption.Value),
                SelectedValueBinding = new WpfBinding(nameof(RoomPlanRowViewModel.Strategy)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = 145
            });

            WpfGrid.SetRow(_roomsGrid, 2);
            roomsTabGrid.Children.Add(_roomsGrid);
            roomsTab.Content = roomsTabGrid;
            tabs.Items.Add(roomsTab);

            // --- Вкладка 2: Словарь своих правил по названиям помещений ---
            TabItem rulesTab = new TabItem
            {
                Header = "  Словарь названий → Мебель (Свои правила)  ",
                FontSize = 12.5,
                FontWeight = FontWeights.Medium
            };

            WpfGrid rulesTabGrid = new WpfGrid { Margin = new Thickness(8) };
            rulesTabGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rulesTabGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            WpfGrid rulesToolbar = new WpfGrid { Margin = new Thickness(0, 0, 0, 8) };
            rulesToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rulesToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            rulesToolbar.Children.Add(new TextBlock
            {
                Text = "Добавьте свои ключевые слова в названиях помещений (через запятую), чтобы плагин всегда назначал им нужные семейства во всех проектах:",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(71, 85, 105))
            });

            StackPanel rulesBtns = new StackPanel { Orientation = Orientation.Horizontal };
            Button addRuleBtn = CreateActionButton("+ Добавить правило", false);
            addRuleBtn.Click += OnAddCustomRuleClick;
            Button delRuleBtn = CreateActionButton("Удалить правило", false);
            delRuleBtn.Margin = new Thickness(6, 0, 0, 0);
            delRuleBtn.Click += OnDeleteCustomRuleClick;
            Button applyRulesBtn = CreateActionButton("Применить словарь к проекту", true);
            applyRulesBtn.Margin = new Thickness(8, 0, 0, 0);
            applyRulesBtn.Click += OnApplyCustomRulesClick;
            rulesBtns.Children.Add(addRuleBtn);
            rulesBtns.Children.Add(delRuleBtn);
            rulesBtns.Children.Add(applyRulesBtn);
            WpfGrid.SetColumn(rulesBtns, 1);
            rulesToolbar.Children.Add(rulesBtns);
            WpfGrid.SetRow(rulesToolbar, 0);
            rulesTabGrid.Children.Add(rulesToolbar);

            _rulesGrid = new DataGrid
            {
                ItemsSource = _customRuleRows,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                CanUserDeleteRows = true,
                RowHeight = 30,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HorizontalGridLinesBrush = new WpfSolidColorBrush(WpfColor.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225)),
                Background = Brushes.White
            };

            _rulesGrid.Columns.Add(new DataGridTextColumn
            {
                Header = "Слова в названии помещения (напр.: кальянная, лаунж)",
                Binding = new WpfBinding(nameof(CustomRuleRowViewModel.NameKeywords)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = new DataGridLength(1.3, DataGridLengthUnitType.Star)
            });
            _rulesGrid.Columns.Add(new DataGridComboBoxColumn
            {
                Header = "Назначение (Комплект)",
                ItemsSource = RoleOptions,
                DisplayMemberPath = nameof(RoleOption.Label),
                SelectedValuePath = nameof(RoleOption.Value),
                SelectedValueBinding = new WpfBinding(nameof(CustomRuleRowViewModel.Role)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = 210
            });
            _rulesGrid.Columns.Add(new DataGridComboBoxColumn
            {
                Header = "Основное семейство (.rfa)",
                ItemsSource = _familyOptions,
                DisplayMemberPath = nameof(FurnitureFamilyEntry.Name),
                SelectedValuePath = nameof(FurnitureFamilyEntry.FullPath),
                SelectedValueBinding = new WpfBinding(nameof(CustomRuleRowViewModel.PrimaryFamilyPath)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = new DataGridLength(1.3, DataGridLengthUnitType.Star)
            });
            _rulesGrid.Columns.Add(new DataGridCheckBoxColumn
            {
                Header = "Полный набор",
                Binding = new WpfBinding(nameof(CustomRuleRowViewModel.UseFullKit)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = 95
            });
            _rulesGrid.Columns.Add(new DataGridComboBoxColumn
            {
                Header = "Способ расстановки",
                ItemsSource = StrategyOptions,
                DisplayMemberPath = nameof(StrategyOption.Label),
                SelectedValuePath = nameof(StrategyOption.Value),
                SelectedValueBinding = new WpfBinding(nameof(CustomRuleRowViewModel.Strategy)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = 160
            });

            WpfGrid.SetRow(_rulesGrid, 1);
            rulesTabGrid.Children.Add(_rulesGrid);
            rulesTab.Content = rulesTabGrid;
            tabs.Items.Add(rulesTab);

            WpfGrid.SetRow(tabs, 2);
            root.Children.Add(tabs);

            // 4. Нижняя панель
            WpfGrid bottomBar = new WpfGrid { Margin = new Thickness(0, 12, 0, 0) };
            bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel bottomChecks = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            _fixSpellingCheck = new CheckBox
            {
                Content = "Исправлять орфографические ошибки и опечатки в названиях помещений (ГОСТ)",
                IsChecked = true,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
                Margin = new Thickness(0, 0, 0, 4)
            };
            _deletePreviousCheck = new CheckBox
            {
                Content = "Удалить ранее расставленную плагином мебель на выбранных этажах перед генерацией",
                IsChecked = true,
                FontSize = 12.5,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(51, 65, 85))
            };
            bottomChecks.Children.Add(_fixSpellingCheck);
            bottomChecks.Children.Add(_deletePreviousCheck);
            bottomBar.Children.Add(bottomChecks);

            StackPanel actionBtns = new StackPanel { Orientation = Orientation.Horizontal };

            Button deleteAllBtn = CreateDangerButton("🗑 Удалить всю мебель");
            deleteAllBtn.Height = 36;
            deleteAllBtn.ToolTip = "Удаляет всю расставленную мебель и сантехнику из проекта (можно отменить через Ctrl+Z)";
            deleteAllBtn.Click += OnDeleteAllFurnitureClick;

            Button cancelBtn = CreateActionButton("Отмена", false);
            cancelBtn.Width = 100;
            cancelBtn.Height = 36;
            cancelBtn.Margin = new Thickness(10, 0, 0, 0);
            cancelBtn.Click += (_, _) =>
            {
                IsConfirmed = false;
                Close();
            };

            Button runBtn = CreateActionButton("Расставить мебель по названиям", true);
            runBtn.Width = 230;
            runBtn.Height = 36;
            runBtn.Margin = new Thickness(10, 0, 0, 0);
            runBtn.Click += OnRunClick;

            actionBtns.Children.Add(deleteAllBtn);
            actionBtns.Children.Add(cancelBtn);
            actionBtns.Children.Add(runBtn);
            WpfGrid.SetColumn(actionBtns, 1);
            bottomBar.Children.Add(actionBtns);

            WpfGrid.SetRow(bottomBar, 3);
            root.Children.Add(bottomBar);

            Content = root;

            LoadCustomRuleRowsFromConfig();
            RefreshFoldersAndScan();
            RebuildRoomPlan();
        }

        private void LoadCustomRuleRowsFromConfig()
        {
            _customRuleRows.Clear();
            foreach (CustomRoomNameRule r in _config.CustomRules)
            {
                _customRuleRows.Add(new CustomRuleRowViewModel
                {
                    NameKeywords = r.NameKeywords,
                    Role = r.Role,
                    Strategy = r.Strategy,
                    PrimaryFamilyPath = r.PrimaryFamilyPath,
                    UseFullKit = r.UseFullKit
                });
            }
        }

        private void SyncCustomRulesToConfig()
        {
            _config.CustomRules = _customRuleRows
                .Where(r => !string.IsNullOrWhiteSpace(r.NameKeywords))
                .Select(r => new CustomRoomNameRule
                {
                    NameKeywords = r.NameKeywords.Trim(),
                    Role = r.Role,
                    Strategy = r.Strategy,
                    PrimaryFamilyPath = r.PrimaryFamilyPath,
                    UseFullKit = r.UseFullKit
                })
                .ToList();
        }

        private void RefreshFoldersAndScan()
        {
            _folderItems.Clear();
            foreach (string f in _config.LibraryFolders)
            {
                _folderItems.Add(f);
            }

            _scannedFamilies = AutoFurnishEngine.ScanLibraryFolders(_config.LibraryFolders);
            _familyOptions.Clear();
            foreach (FurnitureFamilyEntry entry in _scannedFamilies)
            {
                _familyOptions.Add(entry);
            }

            _familyCountLabel.Text = $"Найдено моделей .rfa: {_scannedFamilies.Count}";
        }

        private void RebuildRoomPlan()
        {
            SyncCustomRulesToConfig();

            FurnishPreset preset = FurnishPreset.ByRoomNameStrict;
            if (_presetCombo.SelectedItem is ComboBoxItem cbi && cbi.Tag is FurnishPreset p)
            {
                preset = p;
            }

            List<RoomFurnishPlanItem> plan = AutoFurnishEngine.BuildRoomPlan(_doc, preset, _scannedFamilies, _config.CustomRules);
            _isUpdatingRows = true;
            try
            {
                _roomRows.Clear();
                foreach (RoomFurnishPlanItem item in plan)
                {
                    bool levelEnabled = !_disabledLevelIds.Contains(item.LevelId);
                    RoomPlanRowViewModel vm = new RoomPlanRowViewModel
                    {
                        RoomId = item.RoomId,
                        LevelId = item.LevelId,
                        LevelElevationFt = item.LevelElevationFt,
                        RoomNumber = item.RoomNumber,
                        RoomName = item.RoomName,
                        SuggestedRoomName = item.SuggestedRoomName,
                        LevelName = item.LevelName,
                        AreaM2 = item.AreaM2,
                        IsSelected = item.IsSelected && levelEnabled,
                        Role = item.Role,
                        Strategy = item.Strategy,
                        SelectedFamilyPath = item.SelectedFamilyPath,
                        UseFullKit = item.UseFullKit,
                        KitSummary = item.KitSummary,
                        RowChangedCallback = OnRoomRowPropertyChanged
                    };
                    _roomRows.Add(vm);
                }
                RebuildFloorSelectorsUI();
                _roomsCollectionView.Refresh();
                UpdateFloorSelectionSummary();
            }
            finally
            {
                _isUpdatingRows = false;
            }
        }

        private void RebuildFloorSelectorsUI()
        {
            _availableLevels.Clear();
            _floorsPopupListPanel.Children.Clear();
            _floorChipsPanel.Children.Clear();

            var grouped = _roomRows
                .GroupBy(r => r.LevelId)
                .Select(g =>
                {
                    RoomPlanRowViewModel first = g.First();
                    string name = string.IsNullOrWhiteSpace(first.LevelName) ? "Без уровня" : first.LevelName;
                    return new FloorFilterEntry
                    {
                        LevelId = g.Key,
                        LevelName = name,
                        ElevationFt = first.LevelElevationFt,
                        RoomCount = g.Count()
                    };
                })
                .OrderBy(x => x.ElevationFt)
                .ThenBy(x => x.LevelName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (FloorFilterEntry entry in grouped)
            {
                bool isEnabled = !_disabledLevelIds.Contains(entry.LevelId);
                double elevM = entry.ElevationFt * 0.3048;
                string elevStr = Math.Abs(elevM) < 0.005 ? "±0.000" : (elevM > 0 ? $"+{elevM:F3}" : $"{elevM:F3}");

                CheckBox cb = new CheckBox
                {
                    Content = $"{entry.LevelName} (отм. {elevStr}) — {entry.RoomCount} помещ.",
                    IsChecked = isEnabled,
                    FontSize = 12.2,
                    Margin = new Thickness(0, 4, 0, 4),
                    Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
                    Cursor = System.Windows.Input.Cursors.Hand
                };
                ElementId capturedId = entry.LevelId;
                cb.Click += (_, _) => SetSingleLevelEnabled(capturedId, cb.IsChecked == true);

                Button chip = new Button
                {
                    Padding = new Thickness(9, 3, 9, 3),
                    Margin = new Thickness(0, 2, 6, 2),
                    FontSize = 11.5,
                    BorderThickness = new Thickness(1),
                    Cursor = System.Windows.Input.Cursors.Hand
                };
                chip.Click += (_, _) => SetSingleLevelEnabled(capturedId, _disabledLevelIds.Contains(capturedId));

                entry.PopupCheckBox = cb;
                entry.ChipButton = chip;
                StyleFloorChipButton(entry, isEnabled);

                _availableLevels.Add(entry);
                _floorsPopupListPanel.Children.Add(cb);
                _floorChipsPanel.Children.Add(chip);
            }
        }

        private static void StyleFloorChipButton(FloorFilterEntry entry, bool isEnabled)
        {
            if (entry.ChipButton == null)
            {
                return;
            }

            entry.ChipButton.Content = isEnabled
                ? $"✓ {entry.LevelName} ({entry.RoomCount})"
                : $"✕ {entry.LevelName} ({entry.RoomCount})";
            entry.ChipButton.FontWeight = isEnabled ? FontWeights.SemiBold : FontWeights.Normal;
            entry.ChipButton.Background = isEnabled
                ? new WpfSolidColorBrush(WpfColor.FromRgb(219, 234, 254))
                : new WpfSolidColorBrush(WpfColor.FromRgb(241, 245, 249));
            entry.ChipButton.Foreground = isEnabled
                ? new WpfSolidColorBrush(WpfColor.FromRgb(30, 64, 175))
                : new WpfSolidColorBrush(WpfColor.FromRgb(100, 116, 139));
            entry.ChipButton.BorderBrush = isEnabled
                ? new WpfSolidColorBrush(WpfColor.FromRgb(96, 165, 250))
                : new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225));
        }

        private void SetSingleLevelEnabled(ElementId levelId, bool enabled)
        {
            if (enabled)
            {
                _disabledLevelIds.Remove(levelId);
            }
            else
            {
                _disabledLevelIds.Add(levelId);
            }

            ApplyLevelSelectionToRows(specificLevelId: levelId, enabledState: enabled);
        }

        /// <summary>
        /// mode: 0 = все этажи, 1 = только первый (нижний) этаж, 2 = снять все этажи.
        /// </summary>
        private void SetLevelsEnabledMode(int mode)
        {
            _disabledLevelIds.Clear();
            if (mode == 1 && _availableLevels.Count > 0)
            {
                ElementId firstLevelId = _availableLevels[0].LevelId;
                foreach (FloorFilterEntry lv in _availableLevels)
                {
                    if (lv.LevelId != firstLevelId)
                    {
                        _disabledLevelIds.Add(lv.LevelId);
                    }
                }
            }
            else if (mode == 2)
            {
                foreach (FloorFilterEntry lv in _availableLevels)
                {
                    _disabledLevelIds.Add(lv.LevelId);
                }
            }

            ApplyLevelSelectionToRows(specificLevelId: null, enabledState: mode == 0);
        }

        private void ApplyLevelSelectionToRows(ElementId? specificLevelId, bool enabledState)
        {
            bool prevUpdating = _isUpdatingRows;
            _isUpdatingRows = true;
            try
            {
                foreach (RoomPlanRowViewModel row in _roomRows)
                {
                    if (specificLevelId != null && row.LevelId != specificLevelId)
                    {
                        continue;
                    }

                    bool isFloorActive = !_disabledLevelIds.Contains(row.LevelId);
                    if (!isFloorActive)
                    {
                        row.IsSelected = false;
                    }
                    else if (specificLevelId != null ? enabledState : true)
                    {
                        row.IsSelected = row.Role != RoomFunctionalRole.Skip && !string.IsNullOrWhiteSpace(row.SelectedFamilyPath);
                    }
                }

                foreach (FloorFilterEntry entry in _availableLevels)
                {
                    bool active = !_disabledLevelIds.Contains(entry.LevelId);
                    if (entry.PopupCheckBox != null)
                    {
                        entry.PopupCheckBox.IsChecked = active;
                    }
                    StyleFloorChipButton(entry, active);
                }

                _roomsCollectionView.Refresh();
                UpdateFloorSelectionSummary();
            }
            finally
            {
                _isUpdatingRows = prevUpdating;
            }
        }

        private void UpdateFloorSelectionSummary()
        {
            int totalFloors = _availableLevels.Count;
            List<FloorFilterEntry> activeFloors = _availableLevels
                .Where(l => !_disabledLevelIds.Contains(l.LevelId))
                .ToList();
            int activeFloorCount = activeFloors.Count;

            if (totalFloors == 0)
            {
                _floorsPopupBtn.Content = "🏢 Этажи: нет помещений";
            }
            else if (activeFloorCount == totalFloors)
            {
                _floorsPopupBtn.Content = $"🏢 Выбрать этажи: Все ({totalFloors}) ▾";
            }
            else if (activeFloorCount == 0)
            {
                _floorsPopupBtn.Content = $"🏢 Выбрать этажи: Не выбраны (0/{totalFloors}) ▾";
            }
            else if (activeFloorCount == 1)
            {
                _floorsPopupBtn.Content = $"🏢 Этаж: {activeFloors[0].LevelName} (1/{totalFloors}) ▾";
            }
            else
            {
                _floorsPopupBtn.Content = $"🏢 Выбрать этажи: {activeFloorCount} из {totalFloors} ▾";
            }

            int activeRooms = _roomRows.Count(r => r.IsSelected && r.Role != RoomFunctionalRole.Skip && !_disabledLevelIds.Contains(r.LevelId));
            _floorSelectionStatsLabel.Text = $"К расстановке: {activeRooms} помещ. (этажей: {activeFloorCount} из {totalFloors})";
        }

        private void OnRoomRowPropertyChanged(RoomPlanRowViewModel changedRow, string propName)
        {
            if (_isUpdatingRows)
            {
                return;
            }

            _isUpdatingRows = true;
            try
            {
                if (propName == nameof(RoomPlanRowViewModel.Role))
                {
                    if (changedRow.Role == RoomFunctionalRole.Skip)
                    {
                        changedRow.IsSelected = false;
                        changedRow.SelectedFamilyPath = null;
                    }
                    else
                    {
                        changedRow.IsSelected = true;
                        changedRow.SelectedFamilyPath = AutoFurnishEngine.FindPrimaryFamilyForRole(changedRow.Role, _scannedFamilies);
                        if (changedRow.Role == RoomFunctionalRole.RestaurantHall)
                        {
                            changedRow.Strategy = PlacementStrategy.CenterGridAndWalls;
                        }
                        else if (changedRow.Role == RoomFunctionalRole.MeetingRoom)
                        {
                            changedRow.Strategy = PlacementStrategy.CenterSingle;
                        }
                        else if (changedRow.Role == RoomFunctionalRole.LectureClassroom)
                        {
                            changedRow.Strategy = PlacementStrategy.CenterGrid;
                        }
                        else
                        {
                            changedRow.Strategy = PlacementStrategy.AlongWall;
                        }
                    }
                }

                changedRow.KitSummary = AutoFurnishEngine.BuildKitPreviewText(
                    changedRow.Role,
                    changedRow.RoomName,
                    changedRow.AreaM2,
                    changedRow.SelectedFamilyPath,
                    changedRow.UseFullKit,
                    _scannedFamilies);

                // Если включена синхронизация одинаковых названий помещений — обновляем все комнаты с таким же именем
                if (_syncSameNameCheck.IsChecked == true && !string.IsNullOrWhiteSpace(changedRow.RoomName))
                {
                    string targetNorm = AutoFurnishEngine.NormalizeRoomName(changedRow.RoomName);
                    foreach (RoomPlanRowViewModel peer in _roomRows)
                    {
                        if (ReferenceEquals(peer, changedRow))
                        {
                            continue;
                        }

                        if (AutoFurnishEngine.NormalizeRoomName(peer.RoomName) == targetNorm)
                        {
                            bool peerFloorEnabled = !_disabledLevelIds.Contains(peer.LevelId);
                            peer.IsSelected = changedRow.IsSelected && peerFloorEnabled;
                            peer.Role = changedRow.Role;
                            peer.Strategy = changedRow.Strategy;
                            peer.SelectedFamilyPath = changedRow.SelectedFamilyPath;
                            peer.UseFullKit = changedRow.UseFullKit;
                            peer.KitSummary = AutoFurnishEngine.BuildKitPreviewText(
                                peer.Role,
                                peer.RoomName,
                                peer.AreaM2,
                                peer.SelectedFamilyPath,
                                peer.UseFullKit,
                                _scannedFamilies);
                        }
                    }
                }

                UpdateFloorSelectionSummary();
            }
            finally
            {
                _isUpdatingRows = false;
            }
        }

        private void OnSaveSelectedRowAsRuleClick(object sender, RoutedEventArgs e)
        {
            RoomPlanRowViewModel? row = _roomsGrid.SelectedItem as RoomPlanRowViewModel;
            if (row == null || string.IsNullOrWhiteSpace(row.RoomName))
            {
                MessageBox.Show(this, "Выберите строку помещения в таблице, чтобы сохранить её как постоянное правило.", "Выбор строки", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string norm = AutoFurnishEngine.NormalizeRoomName(row.RoomName);
            CustomRuleRowViewModel? existing = _customRuleRows.FirstOrDefault(r =>
                AutoFurnishEngine.NormalizeRoomName(r.NameKeywords) == norm);

            if (existing != null)
            {
                existing.Role = row.Role;
                existing.Strategy = row.Strategy;
                existing.PrimaryFamilyPath = row.SelectedFamilyPath;
                existing.UseFullKit = row.UseFullKit;
            }
            else
            {
                _customRuleRows.Add(new CustomRuleRowViewModel
                {
                    NameKeywords = row.RoomName.Trim(),
                    Role = row.Role,
                    Strategy = row.Strategy,
                    PrimaryFamilyPath = row.SelectedFamilyPath,
                    UseFullKit = row.UseFullKit
                });
            }

            SyncCustomRulesToConfig();
            AutoFurnishEngine.SaveConfig(_config);
            MessageBox.Show(this, $"Правило для названия «{row.RoomName}» сохранено в словарь!", "Правило сохранено", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void OnAddCustomRuleClick(object sender, RoutedEventArgs e)
        {
            string? defaultFam = AutoFurnishEngine.FindPrimaryFamilyForRole(RoomFunctionalRole.BedroomHotel, _scannedFamilies);
            _customRuleRows.Add(new CustomRuleRowViewModel
            {
                NameKeywords = "новое название",
                Role = RoomFunctionalRole.BedroomHotel,
                Strategy = PlacementStrategy.AlongWall,
                PrimaryFamilyPath = defaultFam,
                UseFullKit = true
            });
        }

        private void OnDeleteCustomRuleClick(object sender, RoutedEventArgs e)
        {
            if (_rulesGrid.SelectedItem is CustomRuleRowViewModel sel)
            {
                _customRuleRows.Remove(sel);
                SyncCustomRulesToConfig();
                AutoFurnishEngine.SaveConfig(_config);
            }
        }

        private void OnApplyCustomRulesClick(object sender, RoutedEventArgs e)
        {
            SyncCustomRulesToConfig();
            AutoFurnishEngine.SaveConfig(_config);
            RebuildRoomPlan();
            MessageBox.Show(this, "Словарь правил сохранён и применён к помещениям проекта.", "Готово", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void SetAllRowsSelected(bool isSelected)
        {
            _isUpdatingRows = true;
            try
            {
                foreach (RoomPlanRowViewModel row in _roomRows)
                {
                    if (_disabledLevelIds.Contains(row.LevelId))
                    {
                        row.IsSelected = false;
                        continue;
                    }

                    if (row.Role != RoomFunctionalRole.Skip)
                    {
                        row.IsSelected = isSelected;
                    }
                }
                UpdateFloorSelectionSummary();
            }
            finally
            {
                _isUpdatingRows = false;
            }
        }

        private void OnAddFolderClick(object sender, RoutedEventArgs e)
        {
            OpenFolderDialog dlg = new OpenFolderDialog
            {
                Title = "Выберите папку с семействами Revit (.rfa)",
                Multiselect = false
            };

            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                if (!_config.LibraryFolders.Contains(dlg.FolderName, StringComparer.OrdinalIgnoreCase))
                {
                    _config.LibraryFolders.Add(dlg.FolderName);
                    AutoFurnishEngine.SaveConfig(_config);
                    RefreshFoldersAndScan();
                    RebuildRoomPlan();
                }
            }
        }

        private void OnRemoveFolderClick(object sender, RoutedEventArgs e)
        {
            if (_foldersListBox.SelectedItem is string selected)
            {
                _config.LibraryFolders.RemoveAll(f => string.Equals(f, selected, StringComparison.OrdinalIgnoreCase));
                AutoFurnishEngine.SaveConfig(_config);
                RefreshFoldersAndScan();
                RebuildRoomPlan();
            }
        }

        private void OnResetFoldersClick(object sender, RoutedEventArgs e)
        {
            _config.LibraryFolders = AutoFurnishEngine.GetDefaultRevit2026LibraryFolders();
            AutoFurnishEngine.SaveConfig(_config);
            RefreshFoldersAndScan();
            RebuildRoomPlan();
        }

        private void OnDeleteAllFurnitureClick(object sender, RoutedEventArgs e)
        {
            (int total, int pluginCount, int otherCount) = AutoFurnishEngine.CountDeletableFurniture(_doc);
            if (total == 0)
            {
                MessageBox.Show(
                    this,
                    "В проекте не найдено мебели, сантехники или шкафов для удаления.",
                    "Удаление мебели",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (pluginCount > 0 && otherCount > 0)
            {
                MessageBoxResult res = MessageBox.Show(
                    this,
                    $"Найдено элементов мебели и сантехники в проекте: {total} шт.\n" +
                    $"• Расставлено плагином: {pluginCount} шт.\n" +
                    $"• Остальная мебель/сантехника: {otherCount} шт.\n\n" +
                    $"Нажмите «Да» — удалить ВСЮ мебель ({total} шт.)\n" +
                    $"Нажмите «Нет» — удалить только мебель плагина ({pluginCount} шт.)\n" +
                    $"Нажмите «Отмена» — ничего не удалять.",
                    "Удалить всю мебель?",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Warning);

                if (res == MessageBoxResult.Cancel) return;
                DeleteOnlyPluginFurniture = (res == MessageBoxResult.No);
            }
            else
            {
                MessageBoxResult res = MessageBox.Show(
                    this,
                    $"Удалить всю мебель и сантехнику в проекте ({total} шт.)?\nДействие можно отменить в Revit (Ctrl+Z).",
                    "Удалить всю мебель?",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (res != MessageBoxResult.Yes) return;
                DeleteOnlyPluginFurniture = false;
            }

            IsDeleteAllRequested = true;
            IsConfirmed = false;
            Close();
        }

        private void OnRunClick(object sender, RoutedEventArgs e)
        {
            List<FloorFilterEntry> activeLevels = _availableLevels
                .Where(l => !_disabledLevelIds.Contains(l.LevelId))
                .ToList();

            if (_availableLevels.Count > 0 && activeLevels.Count == 0)
            {
                MessageBox.Show(
                    this,
                    "Выберите хотя бы один этаж с помощью кнопки «🏢 Выбрать этажи», чтобы добавить мебель.",
                    "Не выбраны этажи",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (double.TryParse(_gridSpacingBox.Text, out double gridMm) && gridMm >= 1000.0)
            {
                _config.GridSpacingMm = gridMm;
            }

            if (double.TryParse(_doorClearanceBox.Text, out double doorMm) && doorMm >= 400.0)
            {
                _config.DoorClearanceMm = doorMm;
            }

            SyncCustomRulesToConfig();
            AutoFurnishEngine.SaveConfig(_config);

            SelectedLevelIds = activeLevels.Select(l => l.LevelId).ToHashSet();
            SelectedLevelNames = activeLevels.Select(l => l.LevelName).ToList();

            ResultPlanItems = _roomRows.Select(r => new RoomFurnishPlanItem
            {
                RoomId = r.RoomId,
                LevelId = r.LevelId,
                LevelElevationFt = r.LevelElevationFt,
                RoomNumber = r.RoomNumber,
                RoomName = _fixSpellingCheck.IsChecked == true && !string.IsNullOrWhiteSpace(r.SuggestedRoomName)
                    ? r.SuggestedRoomName
                    : r.RoomName,
                SuggestedRoomName = r.SuggestedRoomName,
                LevelName = r.LevelName,
                AreaM2 = r.AreaM2,
                IsSelected = r.IsSelected && !_disabledLevelIds.Contains(r.LevelId),
                Role = r.Role,
                Strategy = r.Strategy,
                SelectedFamilyPath = r.SelectedFamilyPath,
                UseFullKit = r.UseFullKit,
                KitSummary = r.KitSummary
            }).ToList();

            IsConfirmed = true;
            Close();
        }

        private static Border CreateCard()
        {
            return new Border
            {
                Background = Brushes.White,
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12)
            };
        }

        private static Button CreateDangerButton(string text)
        {
            return new Button
            {
                Content = text,
                Padding = new Thickness(14, 5, 14, 5),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Background = new WpfSolidColorBrush(WpfColor.FromRgb(254, 242, 242)),
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(185, 28, 28)),
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(248, 113, 113)),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
        }

        private static Button CreateActionButton(string text, bool isPrimary)
        {
            return new Button
            {
                Content = text,
                Padding = new Thickness(12, 5, 12, 5),
                FontSize = 12,
                FontWeight = isPrimary ? FontWeights.SemiBold : FontWeights.Normal,
                Background = isPrimary
                    ? new WpfSolidColorBrush(WpfColor.FromRgb(37, 99, 235))
                    : new WpfSolidColorBrush(WpfColor.FromRgb(241, 245, 249)),
                Foreground = isPrimary
                    ? Brushes.White
                    : new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
                BorderBrush = isPrimary
                    ? new WpfSolidColorBrush(WpfColor.FromRgb(29, 78, 216))
                    : new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225)),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
        }
    }
}
