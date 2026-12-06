using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WpfColor = System.Windows.Media.Color;
using WpfGrid = System.Windows.Controls.Grid;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace RevitViewPlacer
{
    /// <summary>
    /// Окно выбора и загрузки систем/семейств из встроенного каталога ТЕХНОНИКОЛЬ v6.1 в текущий проект.
    /// По умолчанию отфильтровано на фундаменты (семейства, плиты, фундаментные стены, ленты).
    /// </summary>
    public sealed class TechnonicolCatalogWindow : Window
    {
        private readonly List<CatalogElementItem> _allItems;
        private readonly RadioButton _foundationsOnlyRadio;
        private readonly RadioButton _allCatalogRadio;
        private readonly TextBox _searchBox;
        private readonly StackPanel _listPanel;
        private readonly TextBlock _selectedCounterText;
        private readonly Button _importBtn;
        private List<CatalogElementItem> _visibleItems = [];

        public bool IsConfirmed { get; private set; }
        public List<CatalogElementItem> SelectedItems => _allItems.Where(i => i.IsSelected).ToList();

        public TechnonicolCatalogWindow(List<CatalogElementItem> items, string catalogSummary)
        {
            _allItems = items;

            int famCount = items.Count(i => i.Kind == CatalogItemKind.FoundationFamilySymbol);
            int slabCount = items.Count(i => i.Kind == CatalogItemKind.FoundationSlabType);
            int wallCount = items.Count(i => i.Kind == CatalogItemKind.FoundationWallType);
            int wfCount = items.Count(i => i.Kind == CatalogItemKind.WallFoundationSystemType);
            int foundTotal = items.Count(i => i.IsFoundationRelated);

            Title = "Каталог систем ТЕХНОНИКОЛЬ v6.1 — загрузка в проект";
            Width = 720;
            Height = 600;
            MinWidth = 600;
            MinHeight = 460;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new WpfSolidColorBrush(WpfColor.FromRgb(245, 247, 250));
            FontFamily = new FontFamily("Segoe UI");

            WpfGrid root = new WpfGrid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Заголовок
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Фильтры и поиск
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Список
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Нижняя панель

            // 1. Заголовок
            StackPanel hdr = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            hdr.Children.Add(new TextBlock
            {
                Text = "Каталог систем ТЕХНОНИКОЛЬ v6.1",
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
            });
            hdr.Children.Add(new TextBlock
            {
                Text = $"Источник: {catalogSummary}\nНайдено фундаментных позиций: {foundTotal} (семейств: {famCount}, плит: {slabCount}, стен: {wallCount}, лент: {wfCount}) | Всего типов в каталоге: {items.Count}",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(71, 85, 105)),
                Margin = new Thickness(0, 3, 0, 0)
            });
            WpfGrid.SetRow(hdr, 0);
            root.Children.Add(hdr);

            // 2. Карточка фильтров
            Border filterCard = new Border
            {
                Background = Brushes.White,
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 10)
            };
            StackPanel filterStack = new StackPanel();

            StackPanel modeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            _foundationsOnlyRadio = new RadioButton
            {
                Content = $"Только фундаменты ({foundTotal})",
                GroupName = "CatFilter",
                IsChecked = foundTotal > 0,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12,
                Margin = new Thickness(0, 0, 18, 0)
            };
            _allCatalogRadio = new RadioButton
            {
                Content = $"Весь каталог — кровли, стены, полы, фундаменты ({items.Count})",
                GroupName = "CatFilter",
                IsChecked = foundTotal == 0,
                FontSize = 12
            };
            _foundationsOnlyRadio.Checked += (_, _) => RebuildList();
            _allCatalogRadio.Checked += (_, _) => RebuildList();
            modeRow.Children.Add(_foundationsOnlyRadio);
            modeRow.Children.Add(_allCatalogRadio);
            filterStack.Children.Add(modeRow);

            WpfGrid searchRow = new WpfGrid();
            searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _searchBox = new TextBox
            {
                FontSize = 12,
                Padding = new Thickness(7, 4, 7, 4),
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225)),
                ToolTip = "Введите часть названия типа, системы или семейства..."
            };
            _searchBox.TextChanged += (_, _) => RebuildList();
            WpfGrid.SetColumn(_searchBox, 0);
            searchRow.Children.Add(_searchBox);

            StackPanel quickBtns = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Button selVisibleBtn = CreateSmallButton("Выбрать все");
            selVisibleBtn.Margin = new Thickness(0, 0, 6, 0);
            selVisibleBtn.Click += (_, _) =>
            {
                foreach (CatalogElementItem item in _visibleItems) item.IsSelected = true;
                RebuildList();
            };

            Button selNewBtn = CreateSmallButton("Только новые");
            selNewBtn.Margin = new Thickness(0, 0, 6, 0);
            selNewBtn.Click += (_, _) =>
            {
                foreach (CatalogElementItem item in _visibleItems) item.IsSelected = !item.AlreadyInProject;
                RebuildList();
            };

            Button clearBtn = CreateSmallButton("Снять все");
            clearBtn.Click += (_, _) =>
            {
                foreach (CatalogElementItem item in _visibleItems) item.IsSelected = false;
                RebuildList();
            };

            quickBtns.Children.Add(selVisibleBtn);
            quickBtns.Children.Add(selNewBtn);
            quickBtns.Children.Add(clearBtn);
            WpfGrid.SetColumn(quickBtns, 1);
            searchRow.Children.Add(quickBtns);

            filterStack.Children.Add(new TextBlock
            {
                Text = "Поиск по названию:",
                FontSize = 11,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(100, 116, 139)),
                Margin = new Thickness(0, 0, 0, 2)
            });
            filterStack.Children.Add(searchRow);
            filterCard.Child = filterStack;
            WpfGrid.SetRow(filterCard, 1);
            root.Children.Add(filterCard);

            // 3. Прокручиваемый список элементов
            Border listBorder = new Border
            {
                Background = Brushes.White,
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Margin = new Thickness(0, 0, 0, 12)
            };
            _listPanel = new StackPanel { Margin = new Thickness(8) };
            ScrollViewer sv = new ScrollViewer
            {
                Content = _listPanel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            listBorder.Child = sv;
            WpfGrid.SetRow(listBorder, 2);
            root.Children.Add(listBorder);

            // 4. Нижняя панель
            WpfGrid footer = new WpfGrid();
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _selectedCounterText = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 64, 175))
            };
            WpfGrid.SetColumn(_selectedCounterText, 0);
            footer.Children.Add(_selectedCounterText);

            StackPanel actionBtns = new StackPanel { Orientation = Orientation.Horizontal };
            Button cancelBtn = CreateMainButton("Отмена", false);
            cancelBtn.IsCancel = true;
            cancelBtn.Margin = new Thickness(0, 0, 8, 0);
            cancelBtn.Click += (_, _) => { IsConfirmed = false; Close(); };

            _importBtn = CreateMainButton("Загрузить выбранные в проект", true);
            _importBtn.IsDefault = true;
            _importBtn.Click += (_, _) =>
            {
                if (_allItems.All(i => !i.IsSelected))
                {
                    MessageBox.Show(this, "Отметьте хотя бы один тип или семейство для загрузки.", "Ничего не выбрано",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                IsConfirmed = true;
                Close();
            };

            actionBtns.Children.Add(cancelBtn);
            actionBtns.Children.Add(_importBtn);
            WpfGrid.SetColumn(actionBtns, 1);
            footer.Children.Add(actionBtns);

            WpfGrid.SetRow(footer, 3);
            root.Children.Add(footer);

            Content = root;
            RebuildList();
        }

        private void RebuildList()
        {
            _listPanel.Children.Clear();
            bool foundOnly = _foundationsOnlyRadio.IsChecked == true;
            string query = (_searchBox.Text ?? string.Empty).Trim();

            _visibleItems = _allItems.Where(item =>
            {
                if (foundOnly && !item.IsFoundationRelated) return false;
                if (!string.IsNullOrEmpty(query))
                {
                    bool hit = item.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                               item.GroupName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                               item.CategoryName.Contains(query, StringComparison.OrdinalIgnoreCase);
                    if (!hit) return false;
                }
                return true;
            }).ToList();

            if (_visibleItems.Count == 0)
            {
                _listPanel.Children.Add(new TextBlock
                {
                    Text = foundOnly
                        ? "По фильтру фундаментов ничего не найдено. Переключитесь на «Весь каталог», чтобы просмотреть все типы."
                        : "По вашему поисковому запросу ничего не найдено.",
                    FontSize = 12,
                    Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(100, 116, 139)),
                    Margin = new Thickness(8, 16, 8, 8),
                    TextWrapping = TextWrapping.Wrap
                });
                UpdateCounter();
                return;
            }

            foreach (IGrouping<string, CatalogElementItem> group in _visibleItems.GroupBy(i => i.GroupName))
            {
                Border groupHeader = new Border
                {
                    Background = new WpfSolidColorBrush(WpfColor.FromRgb(241, 245, 249)),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 6, 0, 4)
                };
                groupHeader.Child = new TextBlock
                {
                    Text = $"{group.Key} ({group.Count()})",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
                };
                _listPanel.Children.Add(groupHeader);

                foreach (CatalogElementItem item in group)
                {
                    WpfGrid row = new WpfGrid { Margin = new Thickness(4, 2, 4, 2) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    CheckBox cb = new CheckBox
                    {
                        IsChecked = item.IsSelected,
                        Content = item.DisplayTitle,
                        FontSize = 12,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Foreground = item.AlreadyInProject
                            ? new WpfSolidColorBrush(WpfColor.FromRgb(100, 116, 139))
                            : new WpfSolidColorBrush(WpfColor.FromRgb(15, 23, 42))
                    };
                    cb.Checked += (_, _) => { item.IsSelected = true; UpdateCounter(); };
                    cb.Unchecked += (_, _) => { item.IsSelected = false; UpdateCounter(); };
                    WpfGrid.SetColumn(cb, 0);
                    row.Children.Add(cb);

                    if (item.AlreadyInProject)
                    {
                        Border tag = new Border
                        {
                            Background = new WpfSolidColorBrush(WpfColor.FromRgb(220, 252, 231)),
                            CornerRadius = new CornerRadius(4),
                            Padding = new Thickness(6, 1, 6, 1),
                            Margin = new Thickness(8, 0, 0, 0),
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        tag.Child = new TextBlock
                        {
                            Text = "уже в проекте",
                            FontSize = 10.5,
                            Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(22, 101, 52))
                        };
                        WpfGrid.SetColumn(tag, 1);
                        row.Children.Add(tag);
                    }

                    _listPanel.Children.Add(row);
                }
            }

            UpdateCounter();
        }

        private void UpdateCounter()
        {
            int totalSelected = _allItems.Count(i => i.IsSelected);
            _selectedCounterText.Text = $"Выбрано для загрузки в проект: {totalSelected}";
            _importBtn.IsEnabled = totalSelected > 0;
        }

        private static Button CreateSmallButton(string text) => new Button
        {
            Content = text,
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 11.5,
            Background = new WpfSolidColorBrush(WpfColor.FromRgb(241, 245, 249)),
            Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
            BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225)),
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand
        };

        private static Button CreateMainButton(string text, bool primary) => new Button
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
