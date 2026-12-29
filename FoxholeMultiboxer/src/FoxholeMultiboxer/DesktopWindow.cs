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
    IReadOnlyList<(string Text, Color Color)> ActiveActions);
internal sealed class FloatingPreviewWorkspace : Window
{
    private readonly Grid _surface = new() { ClipToBounds = true };
    private readonly Dictionary<nint, TileVisual> _tiles = [];
    private readonly DwmThumbnailManager _manager;
    private readonly Action<GameWindow> _focus;
    private readonly Action<FloatingPreviewWorkspace> _moved;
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

    public FloatingPreviewWorkspace(Action<GameWindow> focus, Action<FloatingPreviewWorkspace> moved)
    {
        _focus = focus;
        _moved = moved;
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
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        _manager = new DwmThumbnailManager(hwnd);
        _captureRoot = _surface;
        _surface.PreviewMouseMove += Workspace_MouseMove;
        _surface.PreviewMouseLeftButtonUp += Workspace_MouseLeftButtonUp;
        _surface.SizeChanged += (_, _) => DrawAll();
        Loaded += (_, _) => DrawAll();
        Closed += (_, _) => _manager.Dispose();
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
        for (var i = 0; i < clients.Count; i++)
        {
            if (_horizontal) _surface.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            else _surface.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d / Math.Clamp(_manager.GetSourceAspectRatio(clients[i].Client.Handle), 0.7, 2.5), GridUnitType.Star) });
            var tile = CreateTile(clients[i]);
            if (_horizontal) Grid.SetColumn(tile.Frame, i); else Grid.SetRow(tile.Frame, i);
            _surface.Children.Add(tile.Frame);
            _tiles[clients[i].Client.Handle] = tile;
            _manager.Register(clients[i].Client.Handle);
        }
        for (var i = 0; i < clients.Count; i++)
        {
            var visual = _tiles[clients[i].Client.Handle];
            visual.Frame.Margin = i == clients.Count - 1 ? new Thickness(0) : _horizontal ? new Thickness(0, 0, _spacing, 0) : new Thickness(0, 0, 0, _spacing);
            UpdateTile(visual, clients[i]);
        }
    }

    private TileVisual CreateTile(FloatingPreviewTile model)
    {
        var frame = new Border { BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromRgb(72, 82, 98)), ClipToBounds = true };
        var grid = new Grid();
        var surface = new Border { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), ClipToBounds = true };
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
        grid.Children.Add(surface);
        grid.Children.Add(textStack);
        Panel.SetZIndex(textStack, 3);
        frame.Child = grid;
        frame.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _pressedClient = model.Client.Handle;
            _pressPoint = e.GetPosition(_surface);
            _dragging = false;
            Mouse.Capture(frame);
            e.Handled = true;
        };
        return new TileVisual(model.Client, frame, surface, textStack);
    }

    private void UpdateTile(TileVisual tile, FloatingPreviewTile model)
    {
        tile.Client = model.Client;
        if (tile.Identity == model.Identity && tile.Actions.SequenceEqual(model.ActiveActions)) return;
        tile.Identity = model.Identity;
        tile.Actions = model.ActiveActions.ToArray();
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

    private sealed class TileVisual(GameWindow client, Border frame, Border surface, StackPanel text)
    {
        public GameWindow Client { get; set; } = client;
        public Border Frame { get; } = frame;
        public Border Surface { get; } = surface;
        public StackPanel Text { get; } = text;
        public string Identity { get; set; } = "";
        public IReadOnlyList<(string Text, Color Color)> Actions { get; set; } = [];
    }
}
