using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;
public sealed class OverlayManager : IDisposable
{
    private readonly Dictionary<nint, PassiveOverlayWindow> _identity = [];
    private readonly PassiveOverlayWindow _status = new(OverlayKind.Status);
    private readonly PassiveOverlayWindow _focusFlash = new(OverlayKind.FocusFlash);
    private nint _lastForeground;
    private DateTimeOffset _focusFlashStarted;
    private bool _disposed;

    public void Update(IReadOnlyList<GameWindow> windows, OverlayOptions options, string statusText)
    {
        if (_disposed) return;
        var foreground = GetForegroundWindow();
        var liveHandles = windows.Select(w => w.Handle).ToHashSet();
        foreach (var stale in _identity.Keys.Where(hwnd => !liveHandles.Contains(hwnd) || !IsWindow(hwnd)).ToArray())
        {
            _identity[stale].Close();
            _identity.Remove(stale);
        }

        if (options.ShowStatus)
        {
            _status.SetText(string.IsNullOrWhiteSpace(statusText) ? "Ready" : statusText);
            var width = Math.Min(900, Math.Max(280, SystemParameters.PrimaryScreenWidth - 32));
            _status.SetFontSize(13);
            _status.ShowAtDip((SystemParameters.PrimaryScreenWidth - width) / 2,
                Math.Max(8, SystemParameters.WorkArea.Top + 8), width, 32);
        }
        else _status.Hide();

        var focused = windows.FirstOrDefault(w => w.Handle == foreground && !w.IsMinimized);
        if (options.ShowGameIdentity && focused is not null)
        {
            var targetRect = ReadRect(focused.Handle);
            if (targetRect.IsEmpty || targetRect.Width < 1 || targetRect.Height < 1)
            {
                if (_identity.TryGetValue(focused.Handle, out var previous)) previous.Hide();
            }
            else
            {
                if (!_identity.TryGetValue(focused.Handle, out var identity))
                {
                    identity = new PassiveOverlayWindow(OverlayKind.Identity);
                    _identity.Add(focused.Handle, identity);
                }
                var identityText = IdentityOverlayPlacement.BuildText(focused, windows, options);
                identity.SetText(identityText);
                var dpi = Math.Max(96u, GetDpiForWindow(focused.Handle));
                var scale = dpi / 96d;
                var font = Math.Clamp(options.FontSize, 10, 48);
                var dipFont = font / scale;
                var dipWidth = Math.Clamp(identity.MeasureWidth(identityText, dipFont), 90 / scale, 560 / scale);
                var dipHeight = Math.Max(30, dipFont * 1.9);
                var widthPx = dipWidth * scale;
                var heightPx = dipHeight * scale;
                var position = IdentityOverlayPlacement.Compute(targetRect, widthPx, heightPx, options.VerticalPosition, options.HorizontalPosition, 10);
                var statusBounds = _status.GetScreenBounds();
                if (options.ShowStatus && !statusBounds.IsEmpty && position.IntersectsWith(statusBounds))
                {
                    var belowStatus = statusBounds.Bottom + 12;
                    var lowestVisible = targetRect.Bottom - heightPx;
                    position.Y = belowStatus <= lowestVisible ? belowStatus : Math.Max(targetRect.Top, statusBounds.Top - heightPx - 12);
                }
                identity.SetFontSize(dipFont);
                identity.ShowAt(position, dipWidth, dipHeight, widthPx, heightPx);
            }
        }
        foreach (var (handle, overlay) in _identity)
            if (focused is null || handle != focused.Handle || !options.ShowGameIdentity) overlay.Hide();

        if (options.FlashOnFocus && focused is not null && foreground != _lastForeground)
        {
            _focusFlash.SetText(IdentityOverlayPlacement.BuildText(focused, windows, options));
            _focusFlash.SetFontSize(30);
            var width = Math.Min(560, SystemParameters.PrimaryScreenWidth - 40);
            var height = 58d;
            _focusFlash.SetOpacity(1);
            _focusFlash.ShowAtDip((SystemParameters.PrimaryScreenWidth - width) / 2,
                (SystemParameters.PrimaryScreenHeight - height) / 2, width, height);
            _focusFlashStarted = DateTimeOffset.UtcNow;
        }
        _lastForeground = foreground;
        if (_focusFlash.IsVisible)
        {
            var elapsed = (DateTimeOffset.UtcNow - _focusFlashStarted).TotalMilliseconds;
            if (elapsed >= 500) _focusFlash.Hide();
        }
        if (!options.FlashOnFocus) _focusFlash.Hide();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var overlay in _identity.Values) overlay.Close();
        _identity.Clear();
        _status.Close();
        _focusFlash.Close();
    }

    private static Rect ReadRect(nint hwnd)
    {
        if (GetWindowRect(hwnd, out var rect)) return new Rect(rect.Left, rect.Top, Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top));
        return Rect.Empty;
    }

    private enum OverlayKind { Identity, Status, FocusFlash }

    private sealed class PassiveOverlayWindow : Window
    {
        private const int GwlExStyle = -20;
        private const int WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
        private static readonly nint HwndTopmost = new(-1);
        private const uint SwpNoActivate = 0x0010, SwpNoOwnerZOrder = 0x0200, SwpShowWindow = 0x0040;
        private readonly TextBlock _text;
        private nint _handle;
        private (Rect Bounds, double Width, double Height, double PixelWidth, double PixelHeight)? _lastBounds;
        private (double X, double Y, double Width, double Height)? _lastDipBounds;

        public PassiveOverlayWindow(OverlayKind kind)
        {
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            SizeToContent = SizeToContent.Manual;
            _text = new TextBlock
            {
                Text = "", Foreground = Brushes.White, FontFamily = new FontFamily("Segoe UI"),
                FontWeight = FontWeights.SemiBold, FontSize = kind == OverlayKind.FocusFlash ? 30 : 20,
                TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.NoWrap,
                Margin = kind == OverlayKind.FocusFlash ? new Thickness(4, 2, 4, 2)
                    : kind == OverlayKind.Status ? new Thickness(8, 0, 8, 0) : new Thickness(18, 8, 18, 8),
                IsHitTestVisible = false,
                Effect = new DropShadowEffect { Color = Color.FromRgb(5, 10, 18), BlurRadius = kind == OverlayKind.FocusFlash ? 8 : 12, ShadowDepth = 1, Opacity = 0.95 }
            };
            var border = new Border
            {
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(12), Child = _text,
                IsHitTestVisible = false
            };
            Content = border;
            SourceInitialized += (_, _) => ApplyNoActivateStyles();
        }

        public void SetText(string value) { if (_text.Text != value) _text.Text = value; }
        public void SetFontSize(double value) { value = Math.Clamp(value, 10, 42); if (_text.FontSize != value) _text.FontSize = value; }
        public void SetOpacity(double value) { value = Math.Clamp(value, 0, 1); if (Opacity != value) Opacity = value; }
        public Rect GetScreenBounds() => _handle != 0 && GetWindowRect(_handle, out var rect)
            ? new Rect(rect.Left, rect.Top, Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top))
            : Rect.Empty;

        public double MeasureWidth(string value, double fontSize) => Math.Clamp(value.Length * fontSize * 0.62 + 44, 100, 560);

        public void ShowAt(Rect bounds, double dipWidth, double dipHeight, double pixelWidth, double pixelHeight)
        {
            var placement = (bounds, dipWidth, dipHeight, pixelWidth, pixelHeight);
            if (IsVisible && _lastBounds == placement) return;
            Width = dipWidth;
            Height = dipHeight;
            if (!IsVisible) Show();
            _handle = new WindowInteropHelper(this).Handle;
            _ = SetWindowPos(_handle, HwndTopmost, (int)Math.Round(bounds.X), (int)Math.Round(bounds.Y),
                (int)Math.Round(pixelWidth), (int)Math.Round(pixelHeight), SwpNoActivate | SwpNoOwnerZOrder | SwpShowWindow);
            _lastBounds = placement;
            _lastDipBounds = null;
        }

        public void ShowAtDip(double x, double y, double width, double height)
        {
            var placement = (x, y, width, height);
            if (IsVisible && _lastDipBounds == placement) return;
            Left = x; Top = y; Width = width; Height = height;
            if (!IsVisible) Show();
            _handle = new WindowInteropHelper(this).Handle;
            _ = SetWindowPos(_handle, HwndTopmost, 0, 0, 0, 0, SwpNoActivate | SwpNoOwnerZOrder | SwpShowWindow | 0x0001 | 0x0002);
            _lastDipBounds = placement;
            _lastBounds = null;
        }

        private void ApplyNoActivateStyles()
        {
            _handle = new WindowInteropHelper(this).Handle;
            var styles = GetWindowLongPtr(_handle, GwlExStyle).ToInt64();
            styles |= WsExTransparent | WsExToolWindow | WsExNoActivate;
            _ = SetWindowLongPtr(_handle, GwlExStyle, new nint(styles));
            _ = SetWindowPos(_handle, HwndTopmost, 0, 0, 0, 0, SwpNoActivate | SwpNoOwnerZOrder | 0x0001 | 0x0002 | 0x0020);
        }

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)] private static extern nint GetWindowLongPtr(nint hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
        [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    }

    public static class IdentityOverlayPlacement
    {
        public static Rect Compute(Rect target, double overlayWidth, double overlayHeight, string vertical, string horizontal, double margin)
        {
            var x = horizontal.Equals("Right", StringComparison.OrdinalIgnoreCase) ? target.Right - overlayWidth - margin
                : horizontal.Equals("Center", StringComparison.OrdinalIgnoreCase) ? target.Left + (target.Width - overlayWidth) / 2
                : target.Left + margin;
            var y = vertical.Equals("Bottom", StringComparison.OrdinalIgnoreCase) ? target.Bottom - overlayHeight - margin
                : vertical.Equals("Middle", StringComparison.OrdinalIgnoreCase) ? target.Top + (target.Height - overlayHeight) / 2
                : target.Top + margin;
            x = Math.Clamp(x, target.Left, Math.Max(target.Left, target.Right - overlayWidth));
            y = Math.Clamp(y, target.Top, Math.Max(target.Top, target.Bottom - overlayHeight));
            return new Rect(x, y, overlayWidth, overlayHeight);
        }

        public static string BuildText(GameWindow window, IReadOnlyList<GameWindow> windows, OverlayOptions options)
        {
            var parts = new List<string>();
            if (options.ShowSlot)
            {
                var slot = 0;
                var ordered = windows.ToArray();
                for (var i = 0; i < ordered.Length; i++)
                    if (ordered[i].Handle == window.Handle) { slot = i + 1; break; }
                parts.Add($"Client {Math.Max(1, slot)}");
            }
            if (options.ShowAccount && !string.IsNullOrWhiteSpace(window.AccountLabel)) parts.Add(window.AccountLabel);
            if (parts.Count == 0) parts.Add("Foxhole");
            return string.Join("  ·  ", parts);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
}
