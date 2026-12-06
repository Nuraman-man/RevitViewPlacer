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
    /// Окно настроек команды «Ригели по колоннам».
    /// </summary>
    public sealed class ColumnBeamsWindow : Window
    {
        private readonly Document _doc;
        private readonly List<BeamTypeOption> _beamTypes;
        private readonly ColumnBeamsSettings _settings;
        private readonly int _selectedStructCols;
        private readonly int _selectedArchCols;

        private readonly ComboBox _beamTypeCombo;
        private readonly TextBlock _beamDimsText;
        private readonly Border _selectionBadge;
        private readonly TextBlock _selectionBadgeText;
        private readonly StackPanel _scopePanel;
        private readonly RadioButton _scopeActiveViewRadio;
        private readonly RadioButton _scopeEntireModelRadio;
        private readonly CheckBox _includeArchColumnsCheck;
        private readonly CheckBox _includeLinkedColumnsCheck;
        private readonly ComboBox _directionModeCombo;
        private readonly TextBox _toleranceMmBox;
        private readonly TextBox _maxSpanMmBox;
        private readonly RadioButton _elevAtTopRadio;
        private readonly RadioButton _elevOffsetRadio;
        private readonly TextBox _offsetMmBox;
        private readonly CheckBox _replacePreviousBeamsCheck;
        private readonly CheckBox _joinGeometryCheck;
        private readonly TextBox _commentBox;

        public bool IsConfirmed { get; private set; }
        public bool IsDeleteAllRequested { get; private set; }
        public bool DeleteOnlyPluginBeams { get; private set; }
        public ElementId SelectedBeamSymbolId { get; private set; } = ElementId.InvalidElementId;
        public ColumnBeamsSettings ResultSettings => _settings;

        private sealed class EnumOption<T>
        {
            public T Value { get; init; } = default!;
            public string Label { get; init; } = string.Empty;
            public override string ToString() => Label;
        }

        public ColumnBeamsWindow(
            Document doc,
            List<BeamTypeOption> beamTypes,
            ColumnBeamsSettings settings,
            int selectedStructColumnsCount,
            int selectedArchColumnsCount,
            string? activeViewName)
        {
            _doc = doc;
            _beamTypes = beamTypes;
            _settings = settings;
            _selectedStructCols = selectedStructColumnsCount;
            _selectedArchCols = selectedArchColumnsCount;

            Title = "Ригели по колоннам";
            Width = 560;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new WpfSolidColorBrush(WpfColor.FromRgb(245, 247, 250));
            FontFamily = new FontFamily("Segoe UI");

            WpfGrid root = new WpfGrid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Заголовок
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Карточка типа балки
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Карточка поиска колонн
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Карточка геометрии и отметки
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Кнопки

            // 1. Заголовок
            StackPanel header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = "Автоматическая расстановка ригелей по колоннам",
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
            });
            header.Children.Add(new TextBlock
            {
                Text = "Находит вертикальные колонны, группирует по верхнему уровню и создаёт ортогональные ригели без диагоналей и дубликатов. Отмена Ctrl+Z откатывает всю операцию целиком.",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(100, 116, 139)),
                Margin = new Thickness(0, 3, 0, 0)
            });
            WpfGrid.SetRow(header, 0);
            root.Children.Add(header);

            // 2. Карточка: Выбор типа балки
            Border beamCard = CreateCard();
            beamCard.Margin = new Thickness(0, 0, 0, 10);
            StackPanel beamStack = new StackPanel();
            beamStack.Children.Add(CreateSectionTitle("Тип ригеля (Несущий каркас / OST_StructuralFraming)"));

            _beamTypeCombo = new ComboBox
            {
                ItemsSource = _beamTypes,
                DisplayMemberPath = nameof(BeamTypeOption.DisplayName),
                FontSize = 12.5,
                Padding = new Thickness(6, 5, 6, 5),
                Margin = new Thickness(0, 6, 0, 5)
            };
            _beamTypeCombo.SelectionChanged += (_, _) => UpdateBeamDimsLabel();
            beamStack.Children.Add(_beamTypeCombo);

            _beamDimsText = new TextBlock
            {
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(37, 99, 235))
            };
            beamStack.Children.Add(_beamDimsText);
            beamCard.Child = beamStack;
            WpfGrid.SetRow(beamCard, 1);
            root.Children.Add(beamCard);

            // 3. Карточка: Поиск колонн
            Border searchCard = CreateCard();
            searchCard.Margin = new Thickness(0, 0, 0, 10);
            StackPanel searchStack = new StackPanel();
            searchStack.Children.Add(CreateSectionTitle("Область поиска колонн"));

            _selectionBadge = new Border
            {
                Background = new WpfSolidColorBrush(WpfColor.FromRgb(239, 246, 255)),
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(147, 197, 253)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 6, 0, 6),
                Visibility = WpfVisibility.Collapsed
            };
            _selectionBadgeText = new TextBlock
            {
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 64, 175))
            };
            _selectionBadge.Child = _selectionBadgeText;
            searchStack.Children.Add(_selectionBadge);

            _scopePanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 6, 0, 6)
            };
            string viewSuffix = string.IsNullOrWhiteSpace(activeViewName) ? "" : $" ({activeViewName})";
            _scopeActiveViewRadio = new RadioButton
            {
                Content = $"Активный вид{viewSuffix}",
                GroupName = "SearchScope",
                IsChecked = _settings.SearchScope == ColumnSearchScope.ActiveView,
                Margin = new Thickness(0, 0, 18, 0),
                FontSize = 12
            };
            _scopeEntireModelRadio = new RadioButton
            {
                Content = "Вся модель",
                GroupName = "SearchScope",
                IsChecked = _settings.SearchScope == ColumnSearchScope.EntireModel,
                FontSize = 12
            };
            _scopePanel.Children.Add(_scopeActiveViewRadio);
            _scopePanel.Children.Add(_scopeEntireModelRadio);
            searchStack.Children.Add(_scopePanel);

            _includeArchColumnsCheck = new CheckBox
            {
                Content = "Включать архитектурные колонны (OST_Columns)",
                IsChecked = _settings.IncludeArchitecturalColumns,
                FontSize = 12,
                Margin = new Thickness(0, 2, 0, 4)
            };
            _includeArchColumnsCheck.Checked += (_, _) => UpdateSelectionState();
            _includeArchColumnsCheck.Unchecked += (_, _) => UpdateSelectionState();
            _includeLinkedColumnsCheck = new CheckBox
            {
                Content = "Учитывать колонны из связанных файлов (RevitLinkInstance)",
                IsChecked = _settings.IncludeLinkedColumns,
                FontSize = 12
            };
            searchStack.Children.Add(_includeArchColumnsCheck);
            searchStack.Children.Add(_includeLinkedColumnsCheck);
            searchCard.Child = searchStack;
            WpfGrid.SetRow(searchCard, 2);
            root.Children.Add(searchCard);

            // 4. Карточка: Логика соединения и отметка ригелей
            Border geomCard = CreateCard();
            geomCard.Margin = new Thickness(0, 0, 0, 12);
            StackPanel geomStack = new StackPanel();
            geomStack.Children.Add(CreateSectionTitle("Направление сетки, допуски и отметка"));

            // Направление сетки
            geomStack.Children.Add(CreateFieldLabel("Направление соединения колонн:", 6));
            List<EnumOption<GridDirectionMode>> dirOptions =
            [
                new EnumOption<GridDirectionMode> { Value = GridDirectionMode.Auto, Label = "Авто (по сетке / доминирующему повороту колонн)" },
                new EnumOption<GridDirectionMode> { Value = GridDirectionMode.ProjectAxesXY, Label = "Вдоль осей проекта (X и Y)" },
                new EnumOption<GridDirectionMode> { Value = GridDirectionMode.ColumnRotation, Label = "Вдоль локального поворота каждой колонны" }
            ];
            _directionModeCombo = new ComboBox
            {
                ItemsSource = dirOptions,
                FontSize = 12,
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(0, 3, 0, 8)
            };
            _directionModeCombo.SelectedItem = dirOptions.FirstOrDefault(o => o.Value == _settings.DirectionMode) ?? dirOptions[0];
            geomStack.Children.Add(_directionModeCombo);

            // Допуск и макс пролёт в 2 колонки
            WpfGrid numGrid = new WpfGrid { Margin = new Thickness(0, 0, 0, 8) };
            numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            StackPanel tolPanel = new StackPanel();
            tolPanel.Children.Add(CreateFieldLabel("Допуск выравнивания (± мм):", 0));
            _toleranceMmBox = CreateTextBox(_settings.AlignmentToleranceMm.ToString("0.#", CultureInfo.InvariantCulture));
            tolPanel.Children.Add(_toleranceMmBox);
            WpfGrid.SetColumn(tolPanel, 0);
            numGrid.Children.Add(tolPanel);

            StackPanel spanPanel = new StackPanel();
            spanPanel.Children.Add(CreateFieldLabel("Максимальный пролёт (мм):", 0));
            _maxSpanMmBox = CreateTextBox(_settings.MaxSpanMm.ToString("0.#", CultureInfo.InvariantCulture));
            spanPanel.Children.Add(_maxSpanMmBox);
            WpfGrid.SetColumn(spanPanel, 2);
            numGrid.Children.Add(spanPanel);

            geomStack.Children.Add(numGrid);

            // Отметка верха балки
            geomStack.Children.Add(CreateFieldLabel("Отметка верха ригеля:", 2));
            WpfGrid elevGrid = new WpfGrid { Margin = new Thickness(0, 4, 0, 8) };
            elevGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            elevGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            elevGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });

            _elevAtTopRadio = new RadioButton
            {
                Content = "Верх колонны",
                GroupName = "ElevMode",
                IsChecked = _settings.ElevationMode == BeamTopElevationMode.AtColumnTop,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 14, 0),
                FontSize = 12
            };
            _elevOffsetRadio = new RadioButton
            {
                Content = "Смещение от верха (мм):",
                GroupName = "ElevMode",
                IsChecked = _settings.ElevationMode == BeamTopElevationMode.OffsetFromColumnTop,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                FontSize = 12
            };
            _offsetMmBox = CreateTextBox(_settings.TopOffsetMm.ToString("0.#", CultureInfo.InvariantCulture));
            _offsetMmBox.Margin = new Thickness(0);

            _elevAtTopRadio.Checked += (_, _) => UpdateOffsetBoxState();
            _elevOffsetRadio.Checked += (_, _) => UpdateOffsetBoxState();

            WpfGrid.SetColumn(_elevAtTopRadio, 0);
            WpfGrid.SetColumn(_elevOffsetRadio, 1);
            WpfGrid.SetColumn(_offsetMmBox, 2);
            elevGrid.Children.Add(_elevAtTopRadio);
            elevGrid.Children.Add(_elevOffsetRadio);
            elevGrid.Children.Add(_offsetMmBox);
            geomStack.Children.Add(elevGrid);

            // Удаление старых ригелей, соединение геометрии и комментарий
            _replacePreviousBeamsCheck = new CheckBox
            {
                Content = "Удалять ранее созданные плагином ригели перед построением новых",
                IsChecked = _settings.ReplacePreviousAutoBeams,
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 4)
            };
            geomStack.Children.Add(_replacePreviousBeamsCheck);

            _joinGeometryCheck = new CheckBox
            {
                Content = "Соединять геометрию с колоннами (колонна вырезает балку)",
                IsChecked = _settings.JoinGeometryWithColumns,
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 8)
            };
            geomStack.Children.Add(_joinGeometryCheck);

            WpfGrid commentGrid = new WpfGrid();
            commentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            commentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            TextBlock commentLbl = new TextBlock
            {
                Text = "Комментарий ригелей:",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(51, 65, 85))
            };
            _commentBox = CreateTextBox(_settings.BeamComment);
            _commentBox.Margin = new Thickness(0);
            WpfGrid.SetColumn(commentLbl, 0);
            WpfGrid.SetColumn(_commentBox, 1);
            commentGrid.Children.Add(commentLbl);
            commentGrid.Children.Add(_commentBox);
            geomStack.Children.Add(commentGrid);

            geomCard.Child = geomStack;
            WpfGrid.SetRow(geomCard, 3);
            root.Children.Add(geomCard);

            // 5. Нижняя панель кнопок
            WpfGrid buttonsRow = new WpfGrid();
            buttonsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            buttonsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttonsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Button deleteAllBtn = CreateDangerButton("🗑 Удалить все ригели");
            deleteAllBtn.ToolTip = "Удаляет все ригели/балки (Каркас несущий) из проекта (можно отменить через Ctrl+Z)";
            deleteAllBtn.Click += OnDeleteAllBeamsClick;
            WpfGrid.SetColumn(deleteAllBtn, 0);
            buttonsRow.Children.Add(deleteAllBtn);

            StackPanel buttonsPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            Button cancelBtn = CreateActionButton("Отмена", isPrimary: false);
            cancelBtn.IsCancel = true;
            cancelBtn.Margin = new Thickness(0, 0, 8, 0);
            cancelBtn.Click += (_, _) =>
            {
                IsConfirmed = false;
                Close();
            };

            Button okBtn = CreateActionButton("Создать ригели", isPrimary: true);
            okBtn.IsDefault = true;
            okBtn.Padding = new Thickness(18, 6, 18, 6);
            okBtn.Click += OnConfirmClick;

            buttonsPanel.Children.Add(cancelBtn);
            buttonsPanel.Children.Add(okBtn);
            WpfGrid.SetColumn(buttonsPanel, 2);
            buttonsRow.Children.Add(buttonsPanel);

            WpfGrid.SetRow(buttonsRow, 4);
            root.Children.Add(buttonsRow);

            Content = root;

            SelectSavedBeamType();
            UpdateBeamDimsLabel();
            UpdateOffsetBoxState();
            UpdateSelectionState();
        }

        private void UpdateSelectionState()
        {
            bool includeArch = _includeArchColumnsCheck.IsChecked == true;
            int activeSelected = _selectedStructCols + (includeArch ? _selectedArchCols : 0);

            if (activeSelected > 0)
            {
                _selectionBadgeText.Text = $"В модели выделено колонн для обработки: {activeSelected}. Будет выполнено построение по выделению.";
                _selectionBadge.Visibility = WpfVisibility.Visible;
                _scopePanel.IsEnabled = false;
                _includeLinkedColumnsCheck.IsEnabled = false;
            }
            else if (_selectedArchCols > 0)
            {
                _selectionBadgeText.Text = $"Выделено архитектурных колонн: {_selectedArchCols}. Включите галочку «архитектурные колонны», чтобы работать по выделению.";
                _selectionBadge.Visibility = WpfVisibility.Visible;
                _scopePanel.IsEnabled = true;
                _includeLinkedColumnsCheck.IsEnabled = true;
            }
            else
            {
                _selectionBadge.Visibility = WpfVisibility.Collapsed;
                _scopePanel.IsEnabled = true;
                _includeLinkedColumnsCheck.IsEnabled = true;
            }
        }

        private void SelectSavedBeamType()
        {
            if (_beamTypes.Count == 0) return;

            BeamTypeOption? match = null;
            if (!string.IsNullOrWhiteSpace(_settings.SelectedBeamFamilyName) &&
                !string.IsNullOrWhiteSpace(_settings.SelectedBeamTypeName))
            {
                match = _beamTypes.FirstOrDefault(b =>
                    b.FamilyName.Equals(_settings.SelectedBeamFamilyName, StringComparison.OrdinalIgnoreCase) &&
                    b.TypeName.Equals(_settings.SelectedBeamTypeName, StringComparison.OrdinalIgnoreCase));
            }

            if (match == null && !string.IsNullOrWhiteSpace(_settings.SelectedBeamTypeName))
            {
                match = _beamTypes.FirstOrDefault(b =>
                    b.TypeName.Equals(_settings.SelectedBeamTypeName, StringComparison.OrdinalIgnoreCase));
            }

            _beamTypeCombo.SelectedItem = match ?? _beamTypes[0];
        }

        private void UpdateBeamDimsLabel()
        {
            if (_beamTypeCombo.SelectedItem is BeamTypeOption opt)
            {
                _beamDimsText.Text = $"Размеры сечения: {opt.DimensionsText}";
            }
            else
            {
                _beamDimsText.Text = "Выберите типоразмер балки";
            }
        }

        private void UpdateOffsetBoxState()
        {
            _offsetMmBox.IsEnabled = _elevOffsetRadio.IsChecked == true;
        }

        private void OnDeleteAllBeamsClick(object sender, RoutedEventArgs e)
        {
            string comment = (_commentBox.Text ?? string.Empty).Trim();
            (int total, int pluginCount, int otherCount) = ColumnBeamsEngine.CountDeletableBeams(_doc, comment);
            if (total == 0)
            {
                MessageBox.Show(
                    this,
                    "В проекте не найдено ригелей / балок (Каркас несущий) для удаления.",
                    "Удаление ригелей",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (pluginCount > 0 && otherCount > 0)
            {
                MessageBoxResult res = MessageBox.Show(
                    this,
                    $"Найдено ригелей / балок в проекте: {total} шт.\n" +
                    $"• Создано плагином: {pluginCount} шт.\n" +
                    $"• Остальные балки (ручные): {otherCount} шт.\n\n" +
                    $"Нажмите «Да» — удалить ВСЕ ригели и балки ({total} шт.)\n" +
                    $"Нажмите «Нет» — удалить только созданные плагином ({pluginCount} шт.)\n" +
                    $"Нажмите «Отмена» — ничего не удалять.",
                    "Удалить все ригели?",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Warning);

                if (res == MessageBoxResult.Cancel) return;
                DeleteOnlyPluginBeams = (res == MessageBoxResult.No);
            }
            else
            {
                MessageBoxResult res = MessageBox.Show(
                    this,
                    $"Удалить все ригели / балки в проекте ({total} шт.)?\nДействие можно отменить в Revit (Ctrl+Z).",
                    "Удалить все ригели?",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (res != MessageBoxResult.Yes) return;
                DeleteOnlyPluginBeams = false;
            }

            _settings.BeamComment = string.IsNullOrWhiteSpace(comment) ? "Ригель (авто)" : comment;
            IsDeleteAllRequested = true;
            IsConfirmed = false;
            Close();
        }

        private void OnConfirmClick(object sender, RoutedEventArgs e)
        {
            if (_beamTypeCombo.SelectedItem is not BeamTypeOption selectedBeam)
            {
                MessageBox.Show(this, "Выберите тип балки из списка.", "Ригели по колоннам", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!TryParseDouble(_toleranceMmBox.Text, out double tolMm) || tolMm < 1.0 || tolMm > 2000.0)
            {
                MessageBox.Show(this, "Укажите корректный допуск выравнивания от 1 до 2000 мм.", "Некорректное значение", MessageBoxButton.OK, MessageBoxImage.Warning);
                _toleranceMmBox.Focus();
                return;
            }

            if (!TryParseDouble(_maxSpanMmBox.Text, out double maxSpanMm) || maxSpanMm < 500.0 || maxSpanMm > 100000.0)
            {
                MessageBox.Show(this, "Укажите корректный максимальный пролёт от 500 до 100 000 мм.", "Некорректное значение", MessageBoxButton.OK, MessageBoxImage.Warning);
                _maxSpanMmBox.Focus();
                return;
            }

            double topOffsetMm = 0.0;
            if (_elevOffsetRadio.IsChecked == true)
            {
                if (!TryParseDouble(_offsetMmBox.Text, out topOffsetMm) || topOffsetMm < -5000.0 || topOffsetMm > 5000.0)
                {
                    MessageBox.Show(this, "Укажите корректное смещение от верха колонны от -5000 до +5000 мм.", "Некорректное значение", MessageBoxButton.OK, MessageBoxImage.Warning);
                    _offsetMmBox.Focus();
                    return;
                }
            }

            _settings.SelectedBeamFamilyName = selectedBeam.FamilyName;
            _settings.SelectedBeamTypeName = selectedBeam.TypeName;
            _settings.SearchScope = _scopeEntireModelRadio.IsChecked == true
                ? ColumnSearchScope.EntireModel
                : ColumnSearchScope.ActiveView;
            _settings.IncludeArchitecturalColumns = _includeArchColumnsCheck.IsChecked == true;
            _settings.IncludeLinkedColumns = _includeLinkedColumnsCheck.IsChecked == true;
            _settings.DirectionMode = _directionModeCombo.SelectedItem is EnumOption<GridDirectionMode> dirOpt
                ? dirOpt.Value
                : GridDirectionMode.Auto;
            _settings.AlignmentToleranceMm = tolMm;
            _settings.MaxSpanMm = maxSpanMm;
            _settings.ElevationMode = _elevOffsetRadio.IsChecked == true
                ? BeamTopElevationMode.OffsetFromColumnTop
                : BeamTopElevationMode.AtColumnTop;
            _settings.TopOffsetMm = topOffsetMm;
            _settings.ReplacePreviousAutoBeams = _replacePreviousBeamsCheck.IsChecked == true;
            _settings.JoinGeometryWithColumns = _joinGeometryCheck.IsChecked == true;
            _settings.BeamComment = _commentBox.Text?.Trim() ?? string.Empty;

            _settings.Save();

            SelectedBeamSymbolId = selectedBeam.SymbolId;
            IsConfirmed = true;
            Close();
        }

        private static bool TryParseDouble(string? text, out double value)
        {
            string norm = (text ?? string.Empty).Trim().Replace(',', '.');
            return double.TryParse(norm, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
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

        private static TextBlock CreateSectionTitle(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
            };
        }

        private static TextBlock CreateFieldLabel(string text, double topMargin)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 12,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(51, 65, 85)),
                Margin = new Thickness(0, topMargin, 0, 2)
            };
        }

        private static TextBox CreateTextBox(string initialText)
        {
            return new TextBox
            {
                Text = initialText,
                FontSize = 12,
                Padding = new Thickness(6, 4, 6, 4),
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225)),
                Margin = new Thickness(0, 2, 0, 0)
            };
        }

        private static Button CreateDangerButton(string text)
        {
            return new Button
            {
                Content = text,
                Padding = new Thickness(14, 6, 14, 6),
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
                Padding = new Thickness(14, 6, 14, 6),
                FontSize = 12.5,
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
