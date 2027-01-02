using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;

namespace FoxholeMultiboxer;

internal static class DesktopWindow
{
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(nint hwnd, int index, int style);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out WindowLayoutService.NativeRect rect);

    public static void Place(Window window, int left, int top, int width, int height, bool passive = false)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (passive) SetWindowLong(handle, -20, GetWindowLong(handle, -20) | 0x08000020);
        SetWindowPos(handle, 0, left, top, width, height, 0x0014);
    }

    public static void Raise(Window window)
        => SetWindowPos(new WindowInteropHelper(window).Handle, -1, 0, 0, 0, 0, 0x0013);

    public static void SetClickThrough(nint handle)
    {
        const int extendedStyle = -20;
        const int transparent = 0x20;
        const int noActivate = 0x08000000;
        SetWindowLong(handle, extendedStyle, GetWindowLong(handle, extendedStyle) | transparent | noActivate);
    }

    public static Rect Bounds(Window window)
    {
        GetWindowRect(new WindowInteropHelper(window).Handle, out var rect);
        return new Rect(rect.Left, rect.Top, Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top));
    }

    public static bool Draw(DwmThumbnailManager manager, GameWindow client, FrameworkElement surface, int opacity, FrameworkElement? viewport = null)
    {
        if (!surface.IsVisible || surface.ActualWidth < 1 || surface.ActualHeight < 1 || PresentationSource.FromVisual(surface) is not { } source)
            return manager.Update(client.Handle, default, 0, false);
        var bounds = surface.TransformToAncestor(source.RootVisual).TransformBounds(new Rect(surface.RenderSize));
        if (viewport is not null)
        {
            var clip = viewport.TransformToAncestor(source.RootVisual).TransformBounds(new Rect(viewport.RenderSize));
            if (!clip.Contains(bounds)) return manager.Update(client.Handle, default, 0, false);
        }
        var pixel = Rect.Transform(bounds, source.CompositionTarget.TransformToDevice);
        var destination = new DwmThumbnailManager.NativeRect
        {
            Left = (int)Math.Round(pixel.Left), Top = (int)Math.Round(pixel.Top),
            Right = (int)Math.Round(pixel.Right), Bottom = (int)Math.Round(pixel.Bottom)
        };
        return manager.Update(client.Handle, destination, (byte)Math.Clamp(opacity, 40, 255));
    }
}

internal sealed record FloatingPreviewTile(GameWindow Client, string Identity,
    IReadOnlyList<(string Text, Color Color)> ActiveActions, string TimerText, Color TimerColor,
    bool TimerRunning, bool ShowTimer, bool TimerAlerting = false, bool TimerFlashOn = false);
internal sealed class FloatingPreviewWorkspace : Window
{
    private readonly Grid _surface = new() { ClipToBounds = true };
    private readonly Window _textOverlay = new()
    {
        WindowStyle = WindowStyle.None,
        ResizeMode = ResizeMode.NoResize,
        AllowsTransparency = true,
        Background = Brushes.Transparent,
        ShowInTaskbar = false,
        ShowActivated = false,
        Topmost = true
    };
    private readonly Grid _textSurface = new() { ClipToBounds = true };
    private readonly Dictionary<nint, TileVisual> _tiles = [];
    private readonly DwmThumbnailManager _manager;
    private readonly System.Windows.Threading.DispatcherTimer _hoverPoll = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Action<GameWindow> _focus;
    private readonly Action<FloatingPreviewWorkspace> _moved;
    private readonly Action<GameWindow, int> _adjustTimer;
    private readonly Action<GameWindow> _startTimer;
    private readonly Action<GameWindow> _stopTimer;
    private readonly Action<GameWindow> _toggleTimer;
    private readonly FrameworkElement _captureRoot;
    private nint _pressedClient;
    private Point _pressPoint;
    private bool _dragging;
    private int _opacity = 230;
    private int _contentWidth = 360;
    private int _contentHeight = 200;
    private int _spacing = 4;
    private bool _horizontal = true;
    private nint _focusedClient;
    private int _textOpacity = 255;

    public FloatingPreviewWorkspace(Action<GameWindow> focus, Action<FloatingPreviewWorkspace> moved,
        Action<GameWindow, int> adjustTimer, Action<GameWindow> startTimer,
        Action<GameWindow> stopTimer, Action<GameWindow> toggleTimer)
    {
        _focus = focus;
        _moved = moved;
        _adjustTimer = adjustTimer;
        _startTimer = startTimer;
        _stopTimer = stopTimer;
        _toggleTimer = toggleTimer;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0, GlassFrameThickness = new Thickness(0), ResizeBorderThickness = new Thickness(7)
        });
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        MinWidth = 120;
        MinHeight = 68;
        Background = Brushes.Transparent;
        Content = _surface;
        _textOverlay.Content = _textSurface;
        _textOverlay.SourceInitialized += (_, _) =>
        {
            var overlayHandle = new WindowInteropHelper(_textOverlay).Handle;
            HwndSource.FromHwnd(overlayHandle)?.AddHook(TextOverlayWindowProc);
        };
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        _manager = new DwmThumbnailManager(hwnd);
        _captureRoot = _surface;
        _surface.PreviewMouseMove += (_, _) => UpdateTileHoverFromCursor();
        _surface.PreviewMouseMove += Workspace_MouseMove;
        _surface.PreviewMouseLeftButtonUp += Workspace_MouseLeftButtonUp;
        _textSurface.PreviewMouseMove += (_, _) => UpdateTileHoverFromCursor();
        _surface.SizeChanged += (_, _) => { DrawAll(); SyncTextOverlayBounds(); };
        LocationChanged += (_, _) => SyncTextOverlayBounds();
        IsVisibleChanged += (_, _) => SyncTextOverlayBounds();
        Loaded += (_, _) => DrawAll();
        _hoverPoll.Tick += (_, _) => UpdateTileHoverFromCursor();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _hoverPoll.Start(); else _hoverPoll.Stop();
        };
        Closed += (_, _) => { _hoverPoll.Stop(); _textOverlay.Close(); _manager.Dispose(); };
    }

    public void UpdateTiles(IReadOnlyList<FloatingPreviewTile> clients, bool horizontal, int tileWidth,
        int opacity, int textOpacity, nint focusedClient, DisplayMonitor monitor)
    {
        var layoutChanged = horizontal != _horizontal;
        var opacityChanged = Math.Clamp(opacity, 40, 255) != _opacity;
        var textOpacityChanged = Math.Clamp(textOpacity, 0, 255) != _textOpacity;
        _horizontal = horizontal;
        _opacity = Math.Clamp(opacity, 40, 255);
        _textOpacity = Math.Clamp(textOpacity, 0, 255);
        var handles = clients.Select(item => item.Client.Handle).ToArray();
        var tilesChanged = layoutChanged || !_tiles.Keys.Order().SequenceEqual(handles.Order());
        if (tilesChanged) RebuildTiles(clients);
        else
            for (var i = 0; i < clients.Count; i++)
            {
                var tile = _tiles[clients[i].Client.Handle];
                UpdateTile(tile, clients[i]);
                if (textOpacityChanged) tile.Text.Opacity = _textOpacity / 255d;
            }
        SetFocused(focusedClient);

        var count = Math.Max(1, clients.Count);
        var ratios = clients.Select(item => Math.Clamp(_manager.GetSourceAspectRatio(item.Client.Handle), 0.7, 2.5)).ToArray();
        var width = Math.Clamp(tileWidth, 120, Math.Max(120, monitor.Width));
        if (horizontal)
        {
            width = Math.Min(width, Math.Max(120, (monitor.Width - _spacing * (count - 1)) / count));
            var tallest = ratios.Length == 0 ? 1 : ratios.Min();
            width = Math.Min(width, Math.Max(120, (int)((monitor.Height - _spacing * (count - 1)) * tallest)));
            _contentWidth = width * count + _spacing * (count - 1);
            _contentHeight = (int)Math.Ceiling(width / (ratios.Length == 0 ? 16d / 9 : ratios.Min()));
        }
        else
        {
            var ratioHeight = ratios.Sum(ratio => 1d / ratio);
            width = Math.Min(width, Math.Max(120, (int)((monitor.Height - _spacing * (count - 1)) / Math.Max(0.01, ratioHeight))));
            _contentWidth = width;
            _contentHeight = (int)Math.Ceiling(ratios.Sum(ratio => width / ratio)) + _spacing * (count - 1);
        }
        Width = Math.Max(120, _contentWidth);
        Height = Math.Max(68, _contentHeight);
        SyncTextOverlayBounds();
        if (tilesChanged || opacityChanged) DrawAll();
    }

    public void SetFocused(nint handle)
    {
        if (_focusedClient == handle) return;
        _focusedClient = handle;
        foreach (var (clientHandle, tile) in _tiles)
        {
            var active = clientHandle == handle;
            tile.Frame.BorderBrush = new SolidColorBrush(active ? Color.FromRgb(74, 222, 128) : Color.FromRgb(72, 82, 98));
            tile.Frame.BorderThickness = new Thickness(active ? 3 : 1);
            tile.Frame.Effect = active ? new DropShadowEffect { BlurRadius = 15, ShadowDepth = 0, Opacity = 0.9, Color = Color.FromRgb(74, 222, 128) } : null;
        }
    }

    public void DrawAll()
    {
        foreach (var tile in _tiles.Values) DesktopWindow.Draw(_manager, tile.Client, tile.Surface, _opacity, _captureRoot);
    }

    private void RebuildTiles(IReadOnlyList<FloatingPreviewTile> clients)
    {
        foreach (var handle in _tiles.Keys.ToArray()) _manager.Unregister(handle);
        _tiles.Clear();
        _focusedClient = 0;
        _surface.Children.Clear();
        _surface.RowDefinitions.Clear();
        _surface.ColumnDefinitions.Clear();
        _textSurface.Children.Clear();
        _textSurface.RowDefinitions.Clear();
        _textSurface.ColumnDefinitions.Clear();
        for (var i = 0; i < clients.Count; i++)
        {
            if (_horizontal) _surface.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            else _surface.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d / Math.Clamp(_manager.GetSourceAspectRatio(clients[i].Client.Handle), 0.7, 2.5), GridUnitType.Star) });
            if (_horizontal) _textSurface.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            else _textSurface.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d / Math.Clamp(_manager.GetSourceAspectRatio(clients[i].Client.Handle), 0.7, 2.5), GridUnitType.Star) });
            var tile = CreateTile(clients[i]);
            if (_horizontal) { Grid.SetColumn(tile.Frame, i); Grid.SetColumn(tile.Overlay, i); }
            else { Grid.SetRow(tile.Frame, i); Grid.SetRow(tile.Overlay, i); }
            _surface.Children.Add(tile.Frame);
            _textSurface.Children.Add(tile.Overlay);
            _tiles[clients[i].Client.Handle] = tile;
            _manager.Register(clients[i].Client.Handle);
        }
        for (var i = 0; i < clients.Count; i++)
        {
            var visual = _tiles[clients[i].Client.Handle];
            visual.Frame.Margin = i == clients.Count - 1 ? new Thickness(0) : _horizontal ? new Thickness(0, 0, _spacing, 0) : new Thickness(0, 0, 0, _spacing);
            visual.Overlay.Margin = visual.Frame.Margin;
            UpdateTile(visual, clients[i]);
        }
    }

    private TileVisual CreateTile(FloatingPreviewTile model)
    {
        var frame = new Border { BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromRgb(72, 82, 98)), ClipToBounds = true };
        var surface = new Border { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), ClipToBounds = true };
        var overlay = new Grid();
        var alertFrame = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(255, 68, 91)),
            BorderThickness = new Thickness(4),
            Opacity = 0,
            IsHitTestVisible = false
        };
        var textStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8, 8, 8, 0),
            MaxWidth = 420,
            IsHitTestVisible = false,
            Opacity = _textOpacity / 255d,
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 8, ShadowDepth = 1, Opacity = 0.95 }
        };
        var timerText = new TextBlock
        {
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            MinWidth = 44,
            Margin = new Thickness(2, 0, 2, 4)
        };
        var minus = CreateTimerButton("−", Color.FromRgb(255, 103, 123), 24, 21);
        var plus = CreateTimerButton("+", Color.FromRgb(69, 222, 155), 24, 21);
        var startStop = CreateTimerButton("Start", Color.FromRgb(111, 179, 255), 58, 21);
        var adjustmentRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        minus.Margin = new Thickness(0, 0, 3, 0);
        plus.Margin = new Thickness(0, 0, 3, 0);
        adjustmentRow.Children.Add(minus);
        adjustmentRow.Children.Add(plus);
        adjustmentRow.Children.Add(startStop);
        var timerControls = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        timerControls.Children.Add(adjustmentRow);
        timerControls.Visibility = Visibility.Collapsed;
        var timerContent = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        timerContent.Children.Add(timerText);
        timerContent.Children.Add(timerControls);
        var timerHud = new Border
        {
            Tag = "PreviewTimerHud",
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(5, 0, 5, 5),
            Child = timerContent,
            ToolTip = "Hover over this preview to show timer controls. Use + or − to adjust by one minute. Scroll up or down over Start or Stop to start or stop."
        };
        overlay.Children.Add(alertFrame);
        overlay.Children.Add(textStack);
        overlay.Children.Add(timerHud);
        frame.Child = surface;
        var visual = new TileVisual(model.Client, frame, surface, overlay, alertFrame, textStack, timerHud, timerText, timerControls, startStop);
        frame.MouseEnter += (_, _) => SetTileHover(visual, true);
        frame.MouseLeave += (_, _) => QueueTileHoverCheck(visual);
        timerHud.MouseEnter += (_, _) => SetTileHover(visual, true);
        timerHud.MouseLeave += (_, _) => QueueTileHoverCheck(visual);
        minus.PreviewMouseWheel += (_, e) =>
        {
            visual.TimerWasAdjusted = true;
            _adjustTimer(visual.Client, e.Delta > 0 ? -1 : 1);
            e.Handled = true;
        };
        plus.PreviewMouseWheel += (_, e) =>
        {
            visual.TimerWasAdjusted = true;
            _adjustTimer(visual.Client, e.Delta > 0 ? 1 : -1);
            e.Handled = true;
        };
        startStop.PreviewMouseWheel += (_, e) =>
        {
            if (e.Delta > 0) _startTimer(visual.Client); else _stopTimer(visual.Client);
            e.Handled = true;
        };
        minus.Click += (_, _) => { visual.TimerWasAdjusted = true; _adjustTimer(visual.Client, -1); };
        plus.Click += (_, _) => { visual.TimerWasAdjusted = true; _adjustTimer(visual.Client, 1); };
        startStop.Click += (_, _) => _toggleTimer(visual.Client);
        frame.PreviewMouseLeftButtonDown += (_, e) =>
        {
            var screenPoint = frame.PointToScreen(e.GetPosition(frame));
            if (IsOverTimerHud(screenPoint)) return;
            _pressedClient = model.Client.Handle;
            _pressPoint = e.GetPosition(_surface);
            _dragging = false;
            Mouse.Capture(frame);
            e.Handled = true;
        };
        return visual;
    }

    public void SyncTextOverlayBounds()
    {
        var bounds = DesktopWindow.Bounds(this);
        var left = (int)Math.Round(bounds.Left);
        var top = (int)Math.Round(bounds.Top);
        var width = Math.Max(1, (int)Math.Round(bounds.Width));
        var height = Math.Max(1, (int)Math.Round(bounds.Height));
        DesktopWindow.Place(_textOverlay, left, top, width, height);
        if (IsVisible && !_textOverlay.IsVisible) _textOverlay.Show();
        if (_textOverlay.IsVisible) DesktopWindow.Raise(_textOverlay);
    }

    private void UpdateTile(TileVisual tile, FloatingPreviewTile model)
    {
        tile.Client = model.Client;
        var timerActive = model.TimerRunning || model.TimerAlerting;
        if (tile.Identity == model.Identity && tile.Actions.SequenceEqual(model.ActiveActions) &&
            tile.TimerText.Text == (timerActive || tile.TimerWasAdjusted ? model.TimerText : "") && tile.TimerText.Foreground is SolidColorBrush currentBrush && currentBrush.Color == model.TimerColor &&
            tile.TimerRunning == model.TimerRunning && tile.ShowTimer == model.ShowTimer &&
            tile.TimerAlerting == model.TimerAlerting && tile.TimerFlashOn == model.TimerFlashOn) return;
        tile.Identity = model.Identity;
        tile.Actions = model.ActiveActions.ToArray();
        tile.TimerAlerting = model.TimerAlerting;
        tile.TimerFlashOn = model.TimerFlashOn;
        tile.TimerRunning = model.TimerRunning;
        tile.ShowTimer = model.ShowTimer;
        tile.AlertFrame.Opacity = model.ShowTimer && model.TimerAlerting ? (model.TimerFlashOn ? 1 : 0.12) : 0;
        tile.TimerText.Text = timerActive || tile.TimerWasAdjusted ? model.TimerText : "";
        tile.TimerText.Foreground = new SolidColorBrush(model.TimerColor);
        tile.StartStop.Content = model.TimerRunning ? "Stop" : "Start";
        var startStopColor = model.TimerRunning ? Color.FromRgb(255, 103, 123) : Color.FromRgb(111, 179, 255);
        tile.StartStop.Foreground = new SolidColorBrush(startStopColor);
        tile.StartStop.BorderBrush = new SolidColorBrush(startStopColor);
        UpdateTimerVisibility(tile);
        tile.Text.Children.Clear();
        tile.Text.Children.Add(new TextBlock
        {
            Text = model.Identity, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = Brushes.White, FontFamily = new FontFamily("Segoe UI"), FontSize = 14,
            FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.NoWrap, MaxWidth = 390
        });
        foreach (var action in tile.Actions)
            tile.Text.Children.Add(new TextBlock
            {
                Text = action.Text, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(action.Color), FontFamily = new FontFamily("Segoe UI"),
                FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.NoWrap
            });
    }

    private void SetTileHover(TileVisual tile, bool isHovered)
    {
        tile.IsHovered = isHovered;
        UpdateTimerVisibility(tile);
    }

    private void QueueTileHoverCheck(TileVisual tile)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!tile.Frame.IsVisible || !GetCursorPos(out var cursor))
            {
                SetTileHover(tile, false);
                return;
            }
            var point = tile.Frame.PointFromScreen(new Point(cursor.X, cursor.Y));
            SetTileHover(tile, point.X >= 0 && point.Y >= 0 && point.X < tile.Frame.ActualWidth && point.Y < tile.Frame.ActualHeight);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void UpdateTileHoverFromCursor()
    {
        if (!GetCursorPos(out var cursor)) return;
        var screenPoint = new Point(cursor.X, cursor.Y);
        foreach (var tile in _tiles.Values)
        {
            var point = tile.Frame.PointFromScreen(screenPoint);
            var hovered = point.X >= 0 && point.Y >= 0 && point.X < tile.Frame.ActualWidth && point.Y < tile.Frame.ActualHeight;
            if (tile.IsHovered != hovered) SetTileHover(tile, hovered);
        }
    }

    private static void UpdateTimerVisibility(TileVisual tile)
    {
        var active = tile.TimerRunning || tile.TimerAlerting;
        tile.TimerText.Visibility = tile.ShowTimer && (active || tile.IsHovered && tile.TimerWasAdjusted) ? Visibility.Visible : Visibility.Collapsed;
        tile.TimerControls.Visibility = tile.ShowTimer && tile.IsHovered ? Visibility.Visible : Visibility.Collapsed;
        tile.TimerHud.Visibility = tile.ShowTimer && (active || tile.IsHovered) ? Visibility.Visible : Visibility.Collapsed;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    private void Workspace_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_pressedClient == 0 || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed || _dragging) return;
        var point = e.GetPosition(_surface);
        if (Math.Abs(point.X - _pressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - _pressPoint.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragging = true;
        Mouse.Capture(null);
        try { DragMove(); }
        catch (InvalidOperationException) { }
        finally { _pressedClient = 0; _moved(this); }
    }

    private void Workspace_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var handle = _pressedClient;
        if (handle == 0) return;
        _pressedClient = 0;
        Mouse.Capture(null);
        if (!_dragging && _tiles.TryGetValue(handle, out var tile)) _focus(tile.Client);
        _dragging = false;
        e.Handled = true;
    }

    private static Button CreateTimerButton(string content, Color color, double width, double height) => new()
    {
        Content = content,
        Width = width,
        Height = height,
        Padding = new Thickness(1, 0, 1, 0),
        Margin = new Thickness(0),
        Background = Brushes.Transparent,
        Foreground = new SolidColorBrush(color),
        BorderBrush = new SolidColorBrush(Color.FromArgb(210, color.R, color.G, color.B)),
        BorderThickness = new Thickness(1),
        Style = Application.Current.TryFindResource("PreviewTimerButtonStyle") as Style,
        FontFamily = new FontFamily("Segoe UI"),
        FontSize = content is "−" or "+" ? 13 : 9,
        FontWeight = FontWeights.SemiBold,
        Cursor = Cursors.Hand
    };

    private nint TextOverlayWindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int wmNcHitTest = 0x0084;
        if (message != wmNcHitTest) return 0;
        var packed = unchecked((int)lParam.ToInt64());
        var screen = new Point((short)(packed & 0xffff), (short)((packed >> 16) & 0xffff));
        if (IsOverTimerHud(screen))
        {
            handled = true;
            return 1;
        }
        handled = true;
        return -1;
    }

    private bool IsOverTimerHud(Point screenPoint)
    {
        var overlayPoint = _textOverlay.PointFromScreen(screenPoint);
        foreach (var tile in _tiles.Values)
        {
            if (!tile.TimerHud.IsVisible || tile.TimerHud.ActualWidth <= 0 || tile.TimerHud.ActualHeight <= 0) continue;
            var bounds = tile.TimerHud.TransformToAncestor(_textSurface).TransformBounds(new Rect(tile.TimerHud.RenderSize));
            if (bounds.Contains(overlayPoint)) return true;
        }
        return false;
    }

    private sealed class TileVisual(GameWindow client, Border frame, Border surface, Grid overlay,
        Border alertFrame, StackPanel text, Border timerHud, TextBlock timerText, StackPanel timerControls, Button startStop)
    {
        public GameWindow Client { get; set; } = client;
        public Border Frame { get; } = frame;
        public Border Surface { get; } = surface;
        public Grid Overlay { get; } = overlay;
        public Border AlertFrame { get; } = alertFrame;
        public StackPanel Text { get; } = text;
        public Border TimerHud { get; } = timerHud;
        public TextBlock TimerText { get; } = timerText;
        public StackPanel TimerControls { get; } = timerControls;
        public Button StartStop { get; } = startStop;
        public string Identity { get; set; } = "";
        public IReadOnlyList<(string Text, Color Color)> Actions { get; set; } = [];
        public bool TimerAlerting { get; set; }
        public bool TimerFlashOn { get; set; }
        public bool TimerRunning { get; set; }
        public bool TimerWasAdjusted { get; set; }
        public bool ShowTimer { get; set; }
        public bool IsHovered { get; set; }
    }
}
