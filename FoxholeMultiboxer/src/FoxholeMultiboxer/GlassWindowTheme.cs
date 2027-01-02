using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Shell;
using System.Windows.Media.Imaging;
using FoxholeMultiboxer.Services;

namespace FoxholeMultiboxer;

internal static class GlassWindowTheme
{
    public static void Apply(Window window)
    {
        ApplyIcon(window);
        window.SetResourceReference(Window.BackgroundProperty, "CanvasBrush");
        window.SetResourceReference(Window.ForegroundProperty, "TextBrush");
        window.FontFamily = new FontFamily("Segoe UI");
        window.WindowStyle = WindowStyle.None;
        window.AllowsTransparency = false;
        window.Background = new SolidColorBrush(Color.FromRgb(20, 21, 24));
        window.SnapsToDevicePixels = true;

        // Make room for the shared title strip while preserving each dialog's
        // original content area and configured min/max bounds.
        const double chromeHeight = 42;
        if (!double.IsNaN(window.Height)) window.Height += chromeHeight;
        if (!double.IsNaN(window.MinHeight)) window.MinHeight += chromeHeight;
        if (!double.IsInfinity(window.MaxHeight)) window.MaxHeight += chromeHeight;

        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = chromeHeight,
            ResizeBorderThickness = window.ResizeMode == ResizeMode.NoResize ? new Thickness(0) : new Thickness(6),
            CornerRadius = new CornerRadius(13),
            GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });

        window.Loaded += (_, _) => AddGlassFrame(window);
    }

    private static void AddGlassFrame(Window window)
    {
        if (window.Content is not UIElement content) return;
        window.Content = null;

        var shell = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = Brush("BorderBrush", new SolidColorBrush(Color.FromRgb(70, 74, 82))),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            ClipToBounds = true
        };
        var layout = new Grid();
        var atmosphere = new Grid { IsHitTestVisible = false };
        atmosphere.Background = UiBackgrounds.CreateBrush();
        EventHandler backgroundChanged = (_, _) => atmosphere.Background = UiBackgrounds.CreateBrush();
        UiBackgrounds.Changed += backgroundChanged;
        window.Closed += (_, _) => UiBackgrounds.Changed -= backgroundChanged;
        atmosphere.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(190, 10, 23, 42)) });
        Grid.SetRowSpan(atmosphere, 2);
        layout.Children.Add(atmosphere);
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new Border
        {
            Background = Brush("SidebarBrush", new SolidColorBrush(Color.FromRgb(23, 24, 27))),
            BorderBrush = Brush("BorderBrush", new SolidColorBrush(Color.FromRgb(70, 74, 82))),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 0, 8, 0)
        };
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition());
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var mark = new Image
        {
            Width = 23, Height = 23,
            Source = new BitmapImage(new Uri("pack://application:,,,/FoxholeMultiboxer;component/Assets/multiboxericon.png", UriKind.Absolute)),
            Stretch = Stretch.Uniform
        };
        headerGrid.Children.Add(mark);
        var title = new TextBlock
        {
            Text = window.Title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(title, 1);
        headerGrid.Children.Add(title);

        var close = new Button
        {
            Content = "×", Tag = "Close", Width = 34, Height = 28,
            Padding = new Thickness(0), Margin = new Thickness(8, 0, 0, 0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            ToolTip = "Close",
            Style = Application.Current.TryFindResource("WindowChromeButtonStyle") as Style
        };
        close.Click += (_, _) => window.Close();
        WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        Grid.SetColumn(close, 2);
        headerGrid.Children.Add(close);
        header.Child = headerGrid;
        Grid.SetRow(header, 0);
        layout.Children.Add(header);

        var presenter = new ContentPresenter { Content = content };
        Grid.SetRow(presenter, 1);
        layout.Children.Add(presenter);
        shell.Child = layout;
        window.Content = shell;
    }

    public static void ApplyIcon(Window window)
    {
        var uri = new Uri("pack://application:,,,/FoxholeMultiboxer;component/FoxholeMultiBoxerIcon.ico", UriKind.Absolute);
        var decoder = BitmapDecoder.Create(uri, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        window.Icon = decoder.Frames.OrderByDescending(frame => frame.PixelWidth).First();
    }

    private static Brush Brush(string key, Brush fallback) => Application.Current.TryFindResource(key) as Brush ?? fallback;
}
