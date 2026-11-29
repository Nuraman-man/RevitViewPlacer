using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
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

        public ElementId RoomId { get; init; } = ElementId.InvalidElementId;
        public string RoomNumber { get; init; } = string.Empty;
        public string RoomName { get; init; } = string.Empty;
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
                }
            }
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

    /// <summary>
    /// Окно настройки библиотек .rfa, пресетов и плана авторасстановки мебели.
    /// </summary>
    public sealed class AutoFurnishWindow : Window
    {
        private readonly Document _doc;
        private readonly AutoFurnishConfig _config;
        private List<FurnitureFamilyEntry> _scannedFamilies = [];
        private readonly ObservableCollection<string> _folderItems = [];
        private readonly ObservableCollection<RoomPlanRowViewModel> _roomRows = [];
        private readonly ObservableCollection<FurnitureFamilyEntry> _familyOptions = [];

        private readonly ListBox _foldersListBox;
        private readonly TextBlock _familyCountLabel;
        private readonly ComboBox _presetCombo;
        private readonly TextBox _gridSpacingBox;
        private readonly TextBox _doorClearanceBox;
        private readonly CheckBox _deletePreviousCheck;
        private readonly DataGrid _roomsGrid;

        public bool IsConfirmed { get; private set; }
        public List<RoomFurnishPlanItem> ResultPlanItems { get; private set; } = [];
        public AutoFurnishConfig ResultConfig => _config;
        public bool DeletePreviousPluginFurniture => _deletePreviousCheck.IsChecked == true;

        public static readonly List<RoleOption> RoleOptions =
        [
            new RoleOption { Value = RoomFunctionalRole.HostelBedroom, Label = "Спальня / Хостел" },
            new RoleOption { Value = RoomFunctionalRole.RestaurantHall, Label = "Зал ресторана / Кафе" },
            new RoleOption { Value = RoomFunctionalRole.OfficeWorkspace, Label = "Офис / Кабинет" },
            new RoleOption { Value = RoomFunctionalRole.LoungeWaiting, Label = "Холл / Лобби / Гостиная" },
            new RoleOption { Value = RoomFunctionalRole.BathroomWC, Label = "Санузел / WC" },
            new RoleOption { Value = RoomFunctionalRole.Kitchen, Label = "Кухня / Пищеблок" },
            new RoleOption { Value = RoomFunctionalRole.LockerRoom, Label = "Гардероб / Раздевалка" },
            new RoleOption { Value = RoomFunctionalRole.Skip, Label = "— Пропустить —" }
        ];

        public static readonly List<StrategyOption> StrategyOptions =
        [
            new StrategyOption { Value = PlacementStrategy.AlongWall, Label = "Вдоль стен" },
            new StrategyOption { Value = PlacementStrategy.CenterGrid, Label = "Сеткой по залу" },
            new StrategyOption { Value = PlacementStrategy.CenterSingle, Label = "1 шт. по центру" },
            new StrategyOption { Value = PlacementStrategy.WallSingle, Label = "1 шт. у стены" }
        ];

        public AutoFurnishWindow(Document doc)
        {
            _doc = doc;
            _config = AutoFurnishEngine.LoadConfig();

            Title = "Авторасстановка мебели (Библиотеки .rfa)";
            Width = 1040;
            Height = 700;
            MinWidth = 880;
            MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = new WpfSolidColorBrush(WpfColor.FromRgb(245, 247, 250));
            FontFamily = new FontFamily("Segoe UI");

            WpfGrid root = new WpfGrid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Заголовок
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Панель папок и пресета
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Таблица помещений
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Низ: опции и кнопки

            // 1. Заголовок
            StackPanel headerPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            headerPanel.Children.Add(new TextBlock
            {
                Text = "Автоматическая расстановка мебели по помещениям",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
            });
            headerPanel.Children.Add(new TextBlock
            {
                Text = "Подключите папки с семействами .rfa, выберите тип заведения и проверьте соответствие комнат перед генерацией.",
                FontSize = 12,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(100, 116, 139)),
                Margin = new Thickness(0, 3, 0, 0)
            });
            WpfGrid.SetRow(headerPanel, 0);
            root.Children.Add(headerPanel);

            // 2. Верхний блок настроек (2 колонки: папки слева, пресет и шаги справа)
            WpfGrid topControls = new WpfGrid { Margin = new Thickness(0, 0, 0, 12) };
            topControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
            topControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            topControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

            // Карточка: Папки с семействами
            Border foldersCard = CreateCard();
            StackPanel foldersStack = new StackPanel();
            WpfGrid foldersHeader = new WpfGrid { Margin = new Thickness(0, 0, 0, 6) };
            foldersHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            foldersHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            foldersHeader.Children.Add(new TextBlock
            {
                Text = "Папки с моделями (.rfa)",
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
            });
            _familyCountLabel = new TextBlock
            {
                Text = "Найдено: 0",
                FontSize = 12,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(37, 99, 235)),
                FontWeight = FontWeights.Medium
            };
            WpfGrid.SetColumn(_familyCountLabel, 1);
            foldersHeader.Children.Add(_familyCountLabel);
            foldersStack.Children.Add(foldersHeader);

            _foldersListBox = new ListBox
            {
                ItemsSource = _folderItems,
                Height = 82,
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

            // Карточка: Пресет и параметры
            Border presetCard = CreateCard();
            StackPanel presetStack = new StackPanel();
            presetStack.Children.Add(new TextBlock
            {
                Text = "Режим / Профиль объекта",
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
                Margin = new Thickness(0, 0, 0, 6)
            });

            _presetCombo = new ComboBox { Height = 28, Margin = new Thickness(0, 0, 0, 10) };
            _presetCombo.Items.Add(new ComboBoxItem { Content = "Универсальный (Авто по названию комнат)", Tag = FurnishPreset.UniversalAuto });
            _presetCombo.Items.Add(new ComboBoxItem { Content = "Хостел / Гостиница", Tag = FurnishPreset.Hostel });
            _presetCombo.Items.Add(new ComboBoxItem { Content = "Ресторан / Кафе / Банкетный зал", Tag = FurnishPreset.Restaurant });
            _presetCombo.Items.Add(new ComboBoxItem { Content = "Офис / Коворкинг", Tag = FurnishPreset.Office });
            _presetCombo.SelectedIndex = 0;
            _presetCombo.SelectionChanged += (_, _) => RebuildRoomPlan();
            presetStack.Children.Add(_presetCombo);

            WpfGrid paramsGrid = new WpfGrid();
            paramsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            paramsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            paramsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            StackPanel gridSpacePanel = new StackPanel();
            gridSpacePanel.Children.Add(new TextBlock { Text = "Шаг сетки в зале (мм):", FontSize = 11.5, Margin = new Thickness(0, 0, 0, 3) });
            _gridSpacingBox = new TextBox { Text = _config.GridSpacingMm.ToString("0"), Height = 26, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 6, 0) };
            gridSpacePanel.Children.Add(_gridSpacingBox);
            WpfGrid.SetColumn(gridSpacePanel, 0);
            paramsGrid.Children.Add(gridSpacePanel);

            StackPanel doorClearPanel = new StackPanel();
            doorClearPanel.Children.Add(new TextBlock { Text = "Отступ от дверей (мм):", FontSize = 11.5, Margin = new Thickness(0, 0, 0, 3) });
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

            // 3. Таблица помещений
            Border gridCard = CreateCard();
            gridCard.Padding = new Thickness(10);
            WpfGrid gridInner = new WpfGrid();
            gridInner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            gridInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            WpfGrid tableToolbar = new WpfGrid { Margin = new Thickness(0, 0, 0, 8) };
            tableToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tableToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            tableToolbar.Children.Add(new TextBlock
            {
                Text = "Помещения проекта и назначенные семейства",
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
            });

            StackPanel selButtons = new StackPanel { Orientation = Orientation.Horizontal };
            Button selectAllBtn = CreateActionButton("Выбрать все", false);
            selectAllBtn.Click += (_, _) => SetAllRowsSelected(true);
            Button clearAllBtn = CreateActionButton("Снять все", false);
            clearAllBtn.Margin = new Thickness(6, 0, 0, 0);
            clearAllBtn.Click += (_, _) => SetAllRowsSelected(false);
            selButtons.Children.Add(selectAllBtn);
            selButtons.Children.Add(clearAllBtn);
            WpfGrid.SetColumn(selButtons, 1);
            tableToolbar.Children.Add(selButtons);
            WpfGrid.SetRow(tableToolbar, 0);
            gridInner.Children.Add(tableToolbar);

            _roomsGrid = new DataGrid
            {
                ItemsSource = _roomRows,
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
                Width = 44
            });
            _roomsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = "№",
                Binding = new WpfBinding(nameof(RoomPlanRowViewModel.RoomNumber)),
                IsReadOnly = true,
                Width = 52
            });
            _roomsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = "Помещение",
                Binding = new WpfBinding(nameof(RoomPlanRowViewModel.RoomName)),
                IsReadOnly = true,
                Width = new DataGridLength(1.1, DataGridLengthUnitType.Star)
            });
            _roomsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = "Этаж",
                Binding = new WpfBinding(nameof(RoomPlanRowViewModel.LevelName)),
                IsReadOnly = true,
                Width = 95
            });
            _roomsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = "S (м²)",
                Binding = new WpfBinding(nameof(RoomPlanRowViewModel.AreaM2)),
                IsReadOnly = true,
                Width = 65
            });
            _roomsGrid.Columns.Add(new DataGridComboBoxColumn
            {
                Header = "Назначение",
                ItemsSource = RoleOptions,
                DisplayMemberPath = nameof(RoleOption.Label),
                SelectedValuePath = nameof(RoleOption.Value),
                SelectedValueBinding = new WpfBinding(nameof(RoomPlanRowViewModel.Role)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = 170
            });
            _roomsGrid.Columns.Add(new DataGridComboBoxColumn
            {
                Header = "Семейство (.rfa)",
                ItemsSource = _familyOptions,
                DisplayMemberPath = nameof(FurnitureFamilyEntry.Name),
                SelectedValuePath = nameof(FurnitureFamilyEntry.FullPath),
                SelectedValueBinding = new WpfBinding(nameof(RoomPlanRowViewModel.SelectedFamilyPath)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = new DataGridLength(1.5, DataGridLengthUnitType.Star)
            });
            _roomsGrid.Columns.Add(new DataGridComboBoxColumn
            {
                Header = "Способ",
                ItemsSource = StrategyOptions,
                DisplayMemberPath = nameof(StrategyOption.Label),
                SelectedValuePath = nameof(StrategyOption.Value),
                SelectedValueBinding = new WpfBinding(nameof(RoomPlanRowViewModel.Strategy)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = 135
            });

            WpfGrid.SetRow(_roomsGrid, 1);
            gridInner.Children.Add(_roomsGrid);
            gridCard.Child = gridInner;
            WpfGrid.SetRow(gridCard, 2);
            root.Children.Add(gridCard);

            // 4. Нижняя панель
            WpfGrid bottomBar = new WpfGrid { Margin = new Thickness(0, 12, 0, 0) };
            bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _deletePreviousCheck = new CheckBox
            {
                Content = "Удалить ранее расставленную плагином мебель перед генерацией",
                IsChecked = true,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12.5,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(51, 65, 85))
            };
            bottomBar.Children.Add(_deletePreviousCheck);

            StackPanel actionBtns = new StackPanel { Orientation = Orientation.Horizontal };
            Button cancelBtn = CreateActionButton("Отмена", false);
            cancelBtn.Width = 100;
            cancelBtn.Height = 34;
            cancelBtn.Click += (_, _) =>
            {
                IsConfirmed = false;
                Close();
            };

            Button runBtn = CreateActionButton("Расставить мебель", true);
            runBtn.Width = 170;
            runBtn.Height = 34;
            runBtn.Margin = new Thickness(10, 0, 0, 0);
            runBtn.Click += OnRunClick;

            actionBtns.Children.Add(cancelBtn);
            actionBtns.Children.Add(runBtn);
            WpfGrid.SetColumn(actionBtns, 1);
            bottomBar.Children.Add(actionBtns);

            WpfGrid.SetRow(bottomBar, 3);
            root.Children.Add(bottomBar);

            Content = root;

            RefreshFoldersAndScan();
            RebuildRoomPlan();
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

            _familyCountLabel.Text = $"Найдено .rfa: {_scannedFamilies.Count}";
        }

        private void RebuildRoomPlan()
        {
            FurnishPreset preset = FurnishPreset.UniversalAuto;
            if (_presetCombo.SelectedItem is ComboBoxItem cbi && cbi.Tag is FurnishPreset p)
            {
                preset = p;
            }

            List<RoomFurnishPlanItem> plan = AutoFurnishEngine.BuildRoomPlan(_doc, preset, _scannedFamilies);
            _roomRows.Clear();
            foreach (RoomFurnishPlanItem item in plan)
            {
                _roomRows.Add(new RoomPlanRowViewModel
                {
                    RoomId = item.RoomId,
                    RoomNumber = item.RoomNumber,
                    RoomName = item.RoomName,
                    LevelName = item.LevelName,
                    AreaM2 = item.AreaM2,
                    IsSelected = item.IsSelected,
                    Role = item.Role,
                    Strategy = item.Strategy,
                    SelectedFamilyPath = item.SelectedFamilyPath
                });
            }
        }

        private void SetAllRowsSelected(bool isSelected)
        {
            foreach (RoomPlanRowViewModel row in _roomRows)
            {
                if (row.Role != RoomFunctionalRole.Skip)
                {
                    row.IsSelected = isSelected;
                }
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

        private void OnRunClick(object sender, RoutedEventArgs e)
        {
            if (double.TryParse(_gridSpacingBox.Text, out double gridMm) && gridMm >= 1000.0)
            {
                _config.GridSpacingMm = gridMm;
            }

            if (double.TryParse(_doorClearanceBox.Text, out double doorMm) && doorMm >= 400.0)
            {
                _config.DoorClearanceMm = doorMm;
            }

            AutoFurnishEngine.SaveConfig(_config);

            ResultPlanItems = _roomRows.Select(r => new RoomFurnishPlanItem
            {
                RoomId = r.RoomId,
                RoomNumber = r.RoomNumber,
                RoomName = r.RoomName,
                LevelName = r.LevelName,
                AreaM2 = r.AreaM2,
                IsSelected = r.IsSelected,
                Role = r.Role,
                Strategy = r.Strategy,
                SelectedFamilyPath = r.SelectedFamilyPath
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
