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
    /// Окно настройки замены американских стандартов аннотаций на российские ГОСТ
    /// и загрузки семейств из встроенной папки Annotations\ (184 .rfa).
    /// </summary>
    public sealed class GostAnnotationsWindow : Window
    {
        private readonly CheckBox _lvlCheck;
        private readonly CheckBox _gridCheck;
        private readonly CheckBox _secCalloutCheck;
        private readonly CheckBox _spotCheck;
        private readonly CheckBox _elevTitleCheck;
        private readonly CheckBox _tagsCheck;
        private readonly CheckBox _dimsCheck;
        private readonly TextBox _fontBox;
        private readonly List<(string FolderKey, CheckBox Box)> _folderChecks = [];

        public bool IsConfirmed { get; private set; }
        public GostAnnotationsOptions ResultOptions { get; private set; } = new();

        public GostAnnotationsWindow(List<GostAnnotationsFolderInfo> folders, int totalRfaCount)
        {
            Title = "Стандарты ГОСТ — российские аннотации (.rfa)";
            Width = 620;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new WpfSolidColorBrush(WpfColor.FromRgb(245, 247, 250));
            FontFamily = new FontFamily("Segoe UI");

            WpfGrid root = new WpfGrid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Заголовок
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Замена стандартов
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Загрузка папок
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Кнопки

            // 1. Заголовок
            StackPanel hdr = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            hdr.Children.Add(new TextBlock
            {
                Text = "Замена американских аннотаций на российские стандарты ГОСТ",
                FontSize = 16.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59))
            });
            hdr.Children.Add(new TextBlock
            {
                Text = $"Встроено в плагин: {totalRfaCount} российских семейств аннотаций (.rfa). Заменяет системные головки, размещённые марки, типы по умолчанию (клавиша TG) и размеры в одной операции Ctrl+Z.",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(100, 116, 139)),
                Margin = new Thickness(0, 3, 0, 0)
            });
            WpfGrid.SetRow(hdr, 0);
            root.Children.Add(hdr);

            // 2. Карточка: Замена американских стандартов
            Border coreCard = CreateCard();
            coreCard.Margin = new Thickness(0, 0, 0, 10);
            StackPanel coreStack = new StackPanel();
            coreStack.Children.Add(CreateSectionTitle("1. Автоматическая замена стандартов в текущем проекте"));

            _lvlCheck = CreateCheck("Уровни — треугольник ГОСТ вместо американского кружка", true);
            _gridCheck = CreateCheck("Оси — российская окружность 5 мм ГОСТ", true);
            _secCalloutCheck = CreateCheck("Разрезы и фрагменты — российские штрихи и стрелки с ссылкой на лист", true);
            _spotCheck = CreateCheck("Высотные отметки — стрелка ГОСТ и формат метров (±0,000 / +3,600)", true);
            _elevTitleCheck = CreateCheck("Фасады и заголовки видов на листах (без американского кружка номера вида)", true);
            _tagsCheck = CreateCheck("Марки элементов (двери, окна, стены, колонны, ригели, фундаменты, помещения...) + по умолчанию для TG", true);
            _dimsCheck = CreateCheck("Линейные размеры — миллиметры, засечка 45° и шрифт ГОСТ", true);

            coreStack.Children.Add(_lvlCheck);
            coreStack.Children.Add(_gridCheck);
            coreStack.Children.Add(_secCalloutCheck);
            coreStack.Children.Add(_spotCheck);
            coreStack.Children.Add(_elevTitleCheck);
            coreStack.Children.Add(_tagsCheck);
            coreStack.Children.Add(_dimsCheck);

            WpfGrid fontRow = new WpfGrid { Margin = new Thickness(0, 6, 0, 0) };
            fontRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            fontRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
            TextBlock fontLbl = new TextBlock
            {
                Text = "Шрифт ГОСТ для размеров и отметок:",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(51, 65, 85))
            };
            _fontBox = new TextBox
            {
                Text = "GOST type A",
                FontSize = 12,
                Padding = new Thickness(6, 3, 6, 3),
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225))
            };
            WpfGrid.SetColumn(fontLbl, 0);
            WpfGrid.SetColumn(_fontBox, 1);
            fontRow.Children.Add(fontLbl);
            fontRow.Children.Add(_fontBox);
            coreStack.Children.Add(fontRow);

            coreCard.Child = coreStack;
            WpfGrid.SetRow(coreCard, 1);
            root.Children.Add(coreCard);

            // 3. Карточка: Дополнительная пакетная загрузка папок из Annotations\
            Border libCard = CreateCard();
            libCard.Margin = new Thickness(0, 0, 0, 12);
            StackPanel libStack = new StackPanel();

            WpfGrid libHdr = new WpfGrid { Margin = new Thickness(0, 0, 0, 6) };
            libHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            libHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock libTitle = CreateSectionTitle("2. Дополнительно загрузить разделы библиотеки «Аннотации»");
            libTitle.VerticalAlignment = VerticalAlignment.Center;
            WpfGrid.SetColumn(libTitle, 0);
            libHdr.Children.Add(libTitle);

            StackPanel quickBtns = new StackPanel { Orientation = Orientation.Horizontal };
            Button selAllBtn = CreateSmallButton($"Выбрать все ({totalRfaCount})");
            selAllBtn.Margin = new Thickness(0, 0, 6, 0);
            selAllBtn.Click += (_, _) => { foreach (var (_, cb) in _folderChecks) cb.IsChecked = true; };

            Button clearAllBtn = CreateSmallButton("Снять все");
            clearAllBtn.Click += (_, _) => { foreach (var (_, cb) in _folderChecks) cb.IsChecked = false; };

            quickBtns.Children.Add(selAllBtn);
            quickBtns.Children.Add(clearAllBtn);
            WpfGrid.SetColumn(quickBtns, 1);
            libHdr.Children.Add(quickBtns);
            libStack.Children.Add(libHdr);

            WpfGrid folderGrid = new WpfGrid();
            folderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            folderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            folderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            StackPanel leftCol = new StackPanel();
            StackPanel rightCol = new StackPanel();

            for (int i = 0; i < folders.Count; i++)
            {
                GostAnnotationsFolderInfo fi = folders[i];
                bool defaultChecked = fi.FolderKey.Equals("Для России", StringComparison.OrdinalIgnoreCase);
                CheckBox cb = CreateCheck($"{fi.DisplayName} ({fi.FileCount} шт.)", defaultChecked);
                _folderChecks.Add((fi.FolderKey, cb));
                if (i % 2 == 0) leftCol.Children.Add(cb);
                else rightCol.Children.Add(cb);
            }

            WpfGrid.SetColumn(leftCol, 0);
            WpfGrid.SetColumn(rightCol, 2);
            folderGrid.Children.Add(leftCol);
            folderGrid.Children.Add(rightCol);
            libStack.Children.Add(folderGrid);

            libCard.Child = libStack;
            WpfGrid.SetRow(libCard, 2);
            root.Children.Add(libCard);

            // 4. Кнопки
            StackPanel btns = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            Button cancelBtn = CreateMainButton("Отмена", false);
            cancelBtn.IsCancel = true;
            cancelBtn.Margin = new Thickness(0, 0, 8, 0);
            cancelBtn.Click += (_, _) => { IsConfirmed = false; Close(); };

            Button okBtn = CreateMainButton("Применить стандарты ГОСТ", true);
            okBtn.IsDefault = true;
            okBtn.Padding = new Thickness(18, 6, 18, 6);
            okBtn.Click += OnConfirmClick;

            btns.Children.Add(cancelBtn);
            btns.Children.Add(okBtn);
            WpfGrid.SetRow(btns, 3);
            root.Children.Add(btns);

            Content = root;
        }

        private void OnConfirmClick(object sender, RoutedEventArgs e)
        {
            GostAnnotationsOptions opts = new GostAnnotationsOptions
            {
                ReplaceLevelHeads = _lvlCheck.IsChecked == true,
                ReplaceGridHeads = _gridCheck.IsChecked == true,
                ReplaceSectionAndCalloutHeads = _secCalloutCheck.IsChecked == true,
                ReplaceSpotElevationSymbols = _spotCheck.IsChecked == true,
                ReplaceElevationAndViewTitles = _elevTitleCheck.IsChecked == true,
                ReplacePlacedTagsAndDefaults = _tagsCheck.IsChecked == true,
                ConvertDimensionsToGost = _dimsCheck.IsChecked == true,
                GostFontName = (_fontBox.Text ?? "GOST type A").Trim()
            };

            foreach (var (key, cb) in _folderChecks)
            {
                if (cb.IsChecked == true) opts.ExtraFoldersToLoad.Add(key);
            }

            ResultOptions = opts;
            IsConfirmed = true;
            Close();
        }

        private static Border CreateCard() => new Border
        {
            Background = Brushes.White,
            BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12)
        };

        private static TextBlock CreateSectionTitle(string text) => new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
            Margin = new Thickness(0, 0, 0, 5)
        };

        private static CheckBox CreateCheck(string text, bool isChecked) => new CheckBox
        {
            Content = text,
            IsChecked = isChecked,
            FontSize = 11.8,
            Margin = new Thickness(0, 2, 0, 3)
        };

        private static Button CreateSmallButton(string text) => new Button
        {
            Content = text,
            Padding = new Thickness(8, 3, 8, 3),
            FontSize = 11,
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
