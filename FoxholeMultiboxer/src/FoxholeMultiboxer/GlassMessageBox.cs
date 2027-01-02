using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FoxholeMultiboxer.Services;

namespace FoxholeMultiboxer;
internal static class MessageBox
{
    public static System.Windows.MessageBoxResult Show(string text, string caption,
        System.Windows.MessageBoxButton button = System.Windows.MessageBoxButton.OK,
        System.Windows.MessageBoxImage icon = System.Windows.MessageBoxImage.None) =>
        Show(null, text, caption, button, icon);

    public static System.Windows.MessageBoxResult Show(Window? owner, string text, string caption = "Foxhole Multiboxer",
        System.Windows.MessageBoxButton button = System.Windows.MessageBoxButton.OK,
        System.Windows.MessageBoxImage icon = System.Windows.MessageBoxImage.None)
    {
        var result = System.Windows.MessageBoxResult.Cancel;
        var dialog = new Window
        {
            Title = caption,
            Width = 520,
            MinWidth = 420,
            MaxWidth = 620,
            MaxHeight = 700,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Foreground = Brush("TextBrush", Brushes.White),
            FontFamily = new FontFamily("Segoe UI"),
            ShowInTaskbar = false,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Owner = owner
        };

        var shell = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = Brush("BorderBrush", Brushes.Gray),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            ClipToBounds = true
        };
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Border
        {
            Background = Brush("PopupHeaderBrush", new SolidColorBrush(Color.FromArgb(235, 23, 24, 27))),
            BorderBrush = Brush("BorderBrush", Brushes.Gray),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 13, 12, 13),
            Cursor = Cursors.SizeAll
        };
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition());
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.Children.Add(new TextBlock { Text = caption, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var close = new Button
        {
            Content = "×", Tag = "Close", Width = 32, Height = 28, Padding = new Thickness(0), Margin = new Thickness(8, 0, 0, 0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Style = Application.Current.TryFindResource("WindowChromeButtonStyle") as Style
        };
        close.Click += (_, _) => dialog.Close();
        Grid.SetColumn(close, 1);
        headerGrid.Children.Add(close);
        header.Child = headerGrid;
        header.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) dialog.DragMove(); };
        layout.Children.Add(header);

        var body = new Grid { Margin = new Thickness(20, 18, 20, 16) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        var iconText = icon switch
        {
            System.Windows.MessageBoxImage.Error or System.Windows.MessageBoxImage.Stop or System.Windows.MessageBoxImage.Hand => "×",
            System.Windows.MessageBoxImage.Warning or System.Windows.MessageBoxImage.Exclamation => "!",
            System.Windows.MessageBoxImage.Question => "?",
            _ => "i"
        };
        var iconBrush = icon switch
        {
            System.Windows.MessageBoxImage.Error or System.Windows.MessageBoxImage.Stop or System.Windows.MessageBoxImage.Hand => Brush("DangerBrush", Brushes.IndianRed),
            System.Windows.MessageBoxImage.Warning or System.Windows.MessageBoxImage.Exclamation => Brush("WarningBrush", Brushes.Goldenrod),
            _ => Brush("AccentBrush", Brushes.LightGray)
        };
        var iconBadge = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(11),
            Background = Brush("AccentSurfaceBrush", new SolidColorBrush(Color.FromArgb(100, 70, 70, 75))),
            BorderBrush = iconBrush, BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = iconText, Foreground = iconBrush, FontSize = 18, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        body.Children.Add(iconBadge);
        var message = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 19, VerticalAlignment = VerticalAlignment.Center };
        var messageScroll = new ScrollViewer
        {
            Content = message,
            MaxHeight = 490,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(14, 0, 0, 0)
        };
        Grid.SetColumn(message, 1);
        Grid.SetColumn(messageScroll, 1);
        body.Children.Add(messageScroll);
        Grid.SetRow(body, 1);
        layout.Children.Add(body);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 0, 16, 16) };
        foreach (var (label, value, isDefault) in Buttons(button))
        {
            var action = new Button
            {
                Content = label,
                MinWidth = 76,
                Margin = new Thickness(7, 0, 0, 0),
                IsDefault = isDefault,
                IsCancel = value == System.Windows.MessageBoxResult.Cancel,
                Style = isDefault ? Application.Current.TryFindResource("AccentButtonStyle") as Style : null
            };
            action.Click += (_, _) => { result = value; dialog.DialogResult = true; };
            footer.Children.Add(action);
        }
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);
        var atmosphere = new Grid { IsHitTestVisible = false };
        atmosphere.Background = UiBackgrounds.CreateBrush();
        atmosphere.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(238, 10, 23, 42)) });
        Grid.SetRowSpan(atmosphere, 3);
        var glass = new Grid();
        glass.Children.Add(atmosphere);
        glass.Children.Add(layout);
        shell.Child = glass;
        dialog.Content = shell;
        dialog.ShowDialog();
        return result;
    }

    private static Brush Brush(string key, Brush fallback) => Application.Current.TryFindResource(key) as Brush ?? fallback;

    private static IReadOnlyList<(string Label, System.Windows.MessageBoxResult Result, bool Default)> Buttons(System.Windows.MessageBoxButton button) => button switch
    {
        System.Windows.MessageBoxButton.OKCancel => [("Cancel", System.Windows.MessageBoxResult.Cancel, false), ("OK", System.Windows.MessageBoxResult.OK, true)],
        System.Windows.MessageBoxButton.YesNo => [("No", System.Windows.MessageBoxResult.No, false), ("Yes", System.Windows.MessageBoxResult.Yes, true)],
        System.Windows.MessageBoxButton.YesNoCancel => [("Cancel", System.Windows.MessageBoxResult.Cancel, false), ("No", System.Windows.MessageBoxResult.No, false), ("Yes", System.Windows.MessageBoxResult.Yes, true)],
        _ => [("OK", System.Windows.MessageBoxResult.OK, true)]
    };
}
