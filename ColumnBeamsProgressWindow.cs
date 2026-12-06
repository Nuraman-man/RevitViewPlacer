using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using WpfColor = System.Windows.Media.Color;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace RevitViewPlacer
{
    /// <summary>
    /// Компактное окно прогресса с возможностью отмены операции.
    /// Обеспечивает отзывчивость UI при обработке 500+ колонн без блокировки окна Revit.
    /// </summary>
    public sealed class ColumnBeamsProgressWindow : Window
    {
        private readonly TextBlock _statusText;
        private readonly ProgressBar _progressBar;
        private readonly TextBlock _percentText;
        private readonly Button _cancelButton;
        private readonly Stopwatch _uiRefreshTimer = Stopwatch.StartNew();
        private bool _isCancelled;

        public bool IsCancellationRequested => _isCancelled;

        public ColumnBeamsProgressWindow(string windowTitle = "Ригели по колоннам — выполнение")
        {
            Title = windowTitle;
            Width = 440;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.ToolWindow;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new WpfSolidColorBrush(WpfColor.FromRgb(245, 247, 250));
            FontFamily = new FontFamily("Segoe UI");

            Border card = new Border
            {
                Background = Brushes.White,
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14),
                Margin = new Thickness(12)
            };

            StackPanel stack = new StackPanel();
            _statusText = new TextBlock
            {
                Text = "Подготовка...",
                FontSize = 12.5,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 0, 8)
            };
            stack.Children.Add(_statusText);

            _progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 16,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(37, 99, 235)),
                Background = new WpfSolidColorBrush(WpfColor.FromRgb(226, 232, 240))
            };
            stack.Children.Add(_progressBar);

            DockPanel footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            _percentText = new TextBlock
            {
                Text = "0%",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(100, 116, 139))
            };
            DockPanel.SetDock(_percentText, Dock.Left);
            footer.Children.Add(_percentText);

            _cancelButton = new Button
            {
                Content = "Отмена",
                Padding = new Thickness(14, 4, 14, 4),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Right,
                Background = new WpfSolidColorBrush(WpfColor.FromRgb(241, 245, 249)),
                Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(30, 41, 59)),
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromRgb(203, 213, 225)),
                BorderThickness = new Thickness(1)
            };
            _cancelButton.Click += (_, _) =>
            {
                _isCancelled = true;
                _cancelButton.IsEnabled = false;
                _statusText.Text = "Отмена операции и откат изменений...";
            };
            DockPanel.SetDock(_cancelButton, Dock.Right);
            footer.Children.Add(_cancelButton);

            stack.Children.Add(footer);
            card.Child = stack;
            Content = card;

            Closing += (_, e) =>
            {
                if (!_isCancelled && _progressBar.Value < 100)
                {
                    _isCancelled = true;
                }
            };
        }

        /// <summary>
        /// Обновляет индикатор прогресса и прокачивает очередь сообщений WPF (не чаще раза в ~60 мс).
        /// </summary>
        public void Report(int current, int total, string status, bool forceRefresh = false)
        {
            double pct = total > 0 ? Math.Max(0.0, Math.Min(100.0, (100.0 * current) / total)) : 0.0;

            if (!forceRefresh && pct < 100.0 && _uiRefreshTimer.ElapsedMilliseconds < 60)
            {
                return;
            }

            _uiRefreshTimer.Restart();
            _statusText.Text = status;
            _progressBar.Value = pct;
            _percentText.Text = $"{pct:0}%";

            try
            {
                Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            }
            catch
            {
                // Игнорируем, если окно уже закрывается
            }
        }
    }
}
