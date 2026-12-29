using System.Runtime.InteropServices;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public static class WindowLayoutService
{
    public static IReadOnlyList<DisplayMonitor> GetMonitors()
    {
        var monitors = new List<(string Name, NativeRect Bounds)>();
        EnumDisplayMonitors(0, 0, (handle, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = "" };

if (GetMonitorInfo(handle, ref info)) monitors.Add((info.Device, info.Monitor));
            return true;
        }, 0);
        return monitors.OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top)
            .Select((m, i) => new DisplayMonitor(i, m.Name, m.Bounds.Left, m.Bounds.Top, m.Bounds.Right - m.Bounds.Left, m.Bounds.Bottom - m.Bounds.Top)).ToArray();
    }

    public static IReadOnlyList<NormalizedWindowBounds> CalculateGrid(int count, int width, int height, int gap = 8)
    {
        if (count <= 0 || width <= 0 || height <= 0) return [];
        var columns = (int)Math.Ceiling(Math.Sqrt(count));
        var rows = (int)Math.Ceiling(count / (double)columns);
        var cellWidth = (width - gap * (columns + 1)) / (double)columns;
        var cellHeight = (height - gap * (rows + 1)) / (double)rows;
        return Enumerable.Range(0, count).Select(index =>
        {
            var col = index % columns;
            var row = index / columns;
            return new NormalizedWindowBounds
            {
                X = (gap + col * (cellWidth + gap)) / width,
                Y = (gap + row * (cellHeight + gap)) / height,
                Width = cellWidth / width,
                Height = cellHeight / height
            };
        }).ToArray();
    }

    public static WindowLayoutPreset Capture(string name, DisplayMonitor monitor, IReadOnlyList<GameWindow> windows)
    {
        var slots = new List<NormalizedWindowBounds>();
        foreach (var window in windows)
        {
            if (!GetWindowRect(window.Handle, out var rect)) continue;
            var windowMonitor = GetMonitorForRect(rect, monitor);
            var left = Math.Clamp(rect.Left, windowMonitor.Left, windowMonitor.Left + windowMonitor.Width - 1);
            var top = Math.Clamp(rect.Top, windowMonitor.Top, windowMonitor.Top + windowMonitor.Height - 1);
            var right = Math.Clamp(rect.Right, left + 1, windowMonitor.Left + windowMonitor.Width);
            var bottom = Math.Clamp(rect.Bottom, top + 1, windowMonitor.Top + windowMonitor.Height);
            slots.Add(new NormalizedWindowBounds
            {
                X = (left - windowMonitor.Left) / (double)windowMonitor.Width,
                Y = (top - windowMonitor.Top) / (double)windowMonitor.Height,
                Width = (right - left) / (double)windowMonitor.Width,
                Height = (bottom - top) / (double)windowMonitor.Height,
                MonitorDevice = windowMonitor.DeviceName,
                AspectRatio = (right - left) / (double)Math.Max(1, bottom - top)
            });
        }
        return new WindowLayoutPreset { Name = name, MonitorDevice = monitor.DeviceName, Slots = slots };
    }

    private static readonly Dictionary<nint, int> OriginalStyles = [];
    private const int WindowStyleIndex = -16;
    private const int OverlappedWindowStyle = unchecked((int)0x00CF0000);
    private const int PopupStyle = unchecked((int)0x80000000);

    public static void SetBorderless(GameWindow window, bool borderless)
    {
        var style = GetWindowLong(window.Handle, WindowStyleIndex);
        if (borderless)
        {
            var borderlessStyle = (style & ~OverlappedWindowStyle) | PopupStyle;
            if (style == borderlessStyle) return;
            if (!OriginalStyles.ContainsKey(window.Handle)) OriginalStyles[window.Handle] = style;
            SetWindowLong(window.Handle, WindowStyleIndex, borderlessStyle);
        }
        else if (OriginalStyles.Remove(window.Handle, out var original))
        {
            if (style == original) return;
            SetWindowLong(window.Handle, WindowStyleIndex, original);
        }
        else return;

SetWindowPos(window.Handle, 0, 0, 0, 0, 0, 0x4027);
    }

    public static int Apply(WindowLayoutPreset preset, IReadOnlyList<GameWindow> windows, DisplayMonitor monitor, bool preserveMinimized = false, bool forceBorderless = false)
    {
        var ordered = windows.ToArray();
        var monitors = GetMonitors();
        var placed = 0;

var applyCount = preset.FillDisplay ? ordered.Length : Math.Min(ordered.Length, preset.Slots.Count);
        for (var i = 0; i < applyCount; i++)
        {
            if (preserveMinimized && ordered[i].IsMinimized) continue;
            var slot = preset.Slots.Count == 0 ? null : preset.Slots[Math.Min(i, preset.Slots.Count - 1)];
            var device = preset.FillDisplay ? preset.MonitorDevice : slot?.MonitorDevice;
            var slotMonitor = string.IsNullOrWhiteSpace(device) ? monitor :
                monitors.FirstOrDefault(candidate => candidate.DeviceName.Equals(device, StringComparison.OrdinalIgnoreCase)) ?? monitor;
            var target = preset.FillDisplay
                ? new NativeRect { Left = slotMonitor.Left, Top = slotMonitor.Top, Right = slotMonitor.Width, Bottom = slotMonitor.Height }
                : GetTargetRect(slot!, slotMonitor);
            SetBorderless(ordered[i], forceBorderless || preset.FillDisplay);
            if (!preserveMinimized && IsIconic(ordered[i].Handle))
                ShowWindow(ordered[i].Handle, 4);
            if (IsAtTarget(ordered[i], target) ||
                SetWindowPos(ordered[i].Handle, 0, target.Left, target.Top, target.Width, target.Height, 0x0010 | 0x0004 | 0x4000)) placed++;
        }
        return placed;
    }

    private static bool IsAtTarget(GameWindow window, NativeRect target, int tolerancePixels = 2)
    {
        if (!GetWindowRect(window.Handle, out var actual)) return false;
        return Math.Abs(actual.Left - target.Left) <= tolerancePixels &&
            Math.Abs(actual.Top - target.Top) <= tolerancePixels &&
            Math.Abs((actual.Right - actual.Left) - target.Width) <= tolerancePixels &&
            Math.Abs((actual.Bottom - actual.Top) - target.Height) <= tolerancePixels;
    }

    public static bool IsSatisfied(WindowLayoutPreset preset, IReadOnlyList<GameWindow> windows, DisplayMonitor fallbackMonitor, int tolerancePixels = 4)
    {
        var ordered = windows.ToArray();
        var monitors = GetMonitors();
        var checkCount = preset.FillDisplay ? ordered.Length : Math.Min(ordered.Length, preset.Slots.Count);
        for (var i = 0; i < checkCount; i++)
        {
            var window = ordered[i];
            if (window.IsMinimized) continue;
            if (!GetWindowRect(window.Handle, out var actual)) return false;
            if (preset.FillDisplay)
            {
                var fullscreen = string.IsNullOrWhiteSpace(preset.MonitorDevice) ? fallbackMonitor :
                    monitors.FirstOrDefault(candidate => candidate.DeviceName.Equals(preset.MonitorDevice, StringComparison.OrdinalIgnoreCase)) ?? fallbackMonitor;
                if (Math.Abs(actual.Left - fullscreen.Left) > tolerancePixels || Math.Abs(actual.Top - fullscreen.Top) > tolerancePixels ||
                    Math.Abs(actual.Right - actual.Left - fullscreen.Width) > tolerancePixels || Math.Abs(actual.Bottom - actual.Top - fullscreen.Height) > tolerancePixels) return false;
                continue;
            }
            var slot = preset.Slots[i];
            var monitor = string.IsNullOrWhiteSpace(slot.MonitorDevice) ? fallbackMonitor :
                monitors.FirstOrDefault(candidate => candidate.DeviceName.Equals(slot.MonitorDevice, StringComparison.OrdinalIgnoreCase)) ?? fallbackMonitor;
            var target = GetTargetRect(slot, monitor);
            if (Math.Abs(actual.Left - target.Left) > tolerancePixels || Math.Abs(actual.Top - target.Top) > tolerancePixels ||
                Math.Abs((actual.Right - actual.Left) - target.Width) > tolerancePixels ||
                Math.Abs((actual.Bottom - actual.Top) - target.Height) > tolerancePixels) return false;
        }
        return true;
    }

    internal static NativeRect GetTargetRect(NormalizedWindowBounds slot, DisplayMonitor monitor)
    {
        var x = Math.Clamp(double.IsFinite(slot.X) ? slot.X : 0, 0, 1 - 160d / monitor.Width);
        var y = Math.Clamp(double.IsFinite(slot.Y) ? slot.Y : 0, 0, 1 - 120d / monitor.Height);
        var normalizedWidth = Math.Clamp(double.IsFinite(slot.Width) ? slot.Width : 0.5, 0.01, 1 - x);
        var normalizedHeight = Math.Clamp(double.IsFinite(slot.Height) ? slot.Height : 0.5, 0.01, 1 - y);
        if (slot.KeepAspect && double.IsFinite(slot.AspectRatio) && slot.AspectRatio > 0)
        {
            var widthPx = normalizedWidth * monitor.Width;
            var heightPx = widthPx / slot.AspectRatio;
            if (heightPx > normalizedHeight * monitor.Height)
            {
                heightPx = normalizedHeight * monitor.Height;
                widthPx = heightPx * slot.AspectRatio;
            }
            normalizedWidth = Math.Clamp(widthPx / monitor.Width, 0.01, 1 - x);
            normalizedHeight = Math.Clamp(heightPx / monitor.Height, 0.01, 1 - y);
        }
        return new NativeRect
        {
            Left = monitor.Left + (int)Math.Round(x * monitor.Width),
            Top = monitor.Top + (int)Math.Round(y * monitor.Height),
            Right = Math.Clamp((int)Math.Round(normalizedWidth * monitor.Width), 160, monitor.Width),
            Bottom = Math.Clamp((int)Math.Round(normalizedHeight * monitor.Height), 120, monitor.Height)
        };
    }

    public static int Tile(IReadOnlyList<GameWindow> windows, DisplayMonitor monitor, bool preserveMinimized = false)
    {
        var ordered = windows.ToArray();
        var slots = CalculateGrid(ordered.Length, monitor.Width, monitor.Height);
        var preset = new WindowLayoutPreset { Name = "Tile", Slots = slots.ToList() };
        return Apply(preset, ordered, monitor);
    }

    public static IReadOnlyList<string> ValidatePreset(WindowLayoutPreset preset)
    {
        var errors = new List<string>();
        if (preset.Slots.Count == 0) errors.Add("A layout must contain at least one slot.");
        for (var i = 0; i < preset.Slots.Count; i++)
        {
            var slot = preset.Slots[i];
            if (!double.IsFinite(slot.X) || !double.IsFinite(slot.Y) || !double.IsFinite(slot.Width) || !double.IsFinite(slot.Height) ||
                slot.X < 0 || slot.Y < 0 || slot.Width <= 0 || slot.Height <= 0 || slot.X + slot.Width > 1.000001 || slot.Y + slot.Height > 1.000001)
                errors.Add($"Slot {i + 1} must stay within its monitor with a positive size.");
        }
        if (preset.PreventOverlap)
        {
            for (var i = 0; i < preset.Slots.Count; i++)
                for (var j = i + 1; j < preset.Slots.Count; j++)
                {
                    var a = preset.Slots[i]; var b = preset.Slots[j];
                    var monitorA = string.IsNullOrWhiteSpace(a.MonitorDevice) ? preset.MonitorDevice : a.MonitorDevice;
                    var monitorB = string.IsNullOrWhiteSpace(b.MonitorDevice) ? preset.MonitorDevice : b.MonitorDevice;
                    if (!string.IsNullOrWhiteSpace(monitorA) && !string.IsNullOrWhiteSpace(monitorB) &&
                        !monitorA.Equals(monitorB, StringComparison.OrdinalIgnoreCase)) continue;
                    var overlap = a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
                    if (overlap) errors.Add($"Slots {i + 1} and {j + 1} overlap on the same monitor.");
                }
        }
        return errors;
    }

    public static void SplitHorizontally(IReadOnlyList<NormalizedWindowBounds> slots, DisplayMonitor monitor, int gapPixels = 8)
    {
        if (slots.Count == 0 || monitor.Width <= gapPixels * (slots.Count + 1) || monitor.Height <= gapPixels * 2)
            throw new ArgumentOutOfRangeException(nameof(slots), "The display is too small for the selected slot count.");
        var cellWidth = (monitor.Width - gapPixels * (slots.Count + 1d)) / slots.Count;
        foreach (var (slot, index) in slots.Select((slot, index) => (slot, index)))
        {
            slot.MonitorDevice = monitor.DeviceName;
            slot.X = (gapPixels + index * (cellWidth + gapPixels)) / monitor.Width;
            slot.Y = gapPixels / (double)monitor.Height;
            slot.Width = cellWidth / monitor.Width;
            slot.Height = (monitor.Height - gapPixels * 2d) / monitor.Height;
            slot.KeepAspect = false;
            slot.AspectRatio = cellWidth / (monitor.Height - gapPixels * 2d);
        }
    }

    public static int FitRemainingSlots(IReadOnlyList<NormalizedWindowBounds> slots, NormalizedWindowBounds anchor, DisplayMonitor monitor, int gapPixels = 8)
    {
        if (!slots.Contains(anchor)) throw new ArgumentException("The anchor slot must belong to the layout.", nameof(anchor));
        var targets = slots.Where(slot => !ReferenceEquals(slot, anchor) &&
            (string.IsNullOrWhiteSpace(slot.MonitorDevice) || slot.MonitorDevice.Equals(monitor.DeviceName, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (targets.Length == 0) return 0;
        var anchorLeft = Math.Clamp(anchor.X, 0, 1) * monitor.Width;
        var anchorTop = Math.Clamp(anchor.Y, 0, 1) * monitor.Height;
        var anchorRight = Math.Clamp(anchor.X + anchor.Width, 0, 1) * monitor.Width;
        var anchorBottom = Math.Clamp(anchor.Y + anchor.Height, 0, 1) * monitor.Height;
        var regions = new[]
        {
            new PixelRegion(0, 0, monitor.Width, anchorTop - gapPixels),
            new PixelRegion(0, anchorBottom + gapPixels, monitor.Width, monitor.Height - anchorBottom - gapPixels),
            new PixelRegion(0, anchorTop, anchorLeft - gapPixels, anchorBottom - anchorTop),
            new PixelRegion(anchorRight + gapPixels, anchorTop, monitor.Width - anchorRight - gapPixels, anchorBottom - anchorTop)
        }.Where(region => region.Width >= 160 && region.Height >= 120).ToList();
        var plans = new List<(PixelRegion Region, NormalizedWindowBounds[] Slots, PixelRect[] Rects)>();
        var remaining = targets.Length;
        while (remaining > 0)
        {
            var candidates = regions.Select(region => (Region: region, Plan: FindRegionPlan(region, remaining, gapPixels)))
                .Where(candidate => candidate.Plan.Count > 0)
                .OrderByDescending(candidate => candidate.Plan.Count)
                .ThenByDescending(candidate => candidate.Plan.Score).ToArray();
            if (candidates.Length == 0) throw new ArgumentOutOfRangeException(nameof(slots), "There is not enough space around the anchor to fit every remaining slot.");
            var selected = candidates[0];
            var affected = targets.Skip(targets.Length - remaining).Take(selected.Plan.Count).ToArray();
            plans.Add((selected.Region, affected, selected.Plan.Rects));
            regions.Remove(selected.Region);
            remaining -= selected.Plan.Count;
        }
        foreach (var plan in plans)
            for (var i = 0; i < plan.Slots.Length; i++)
            {
                var rect = plan.Rects[i];
                var slot = plan.Slots[i];
                slot.MonitorDevice = monitor.DeviceName;
                slot.X = rect.X / monitor.Width;
                slot.Y = rect.Y / monitor.Height;
                slot.Width = rect.Width / monitor.Width;
                slot.Height = rect.Height / monitor.Height;
                slot.KeepAspect = false;
                slot.AspectRatio = rect.Width / Math.Max(1, rect.Height);
            }
        return targets.Length;
    }

    private static (int Count, double Score, PixelRect[] Rects) FindRegionPlan(PixelRegion region, int needed, int gap)
    {
        for (var count = needed; count > 0; count--)
        {
            var bestScore = 0d;
            PixelRect[] best = [];
            for (var columns = 1; columns <= count; columns++)
            {
                var rows = (int)Math.Ceiling(count / (double)columns);
                var cellWidth = (region.Width - gap * (columns + 1d)) / columns;
                var cellHeight = (region.Height - gap * (rows + 1d)) / rows;
                if (cellWidth < 160 || cellHeight < 120) continue;
                var score = Math.Min(cellWidth / 160, cellHeight / 120) * cellWidth * cellHeight;
                if (score <= bestScore) continue;
                bestScore = score;
                best = Enumerable.Range(0, count).Select(index => new PixelRect(
                    region.X + gap + index % columns * (cellWidth + gap),
                    region.Y + gap + index / columns * (cellHeight + gap), cellWidth, cellHeight)).ToArray();
            }
            if (best.Length > 0) return (count, bestScore, best);
        }
        return (0, 0, []);
    }

    private readonly record struct PixelRegion(double X, double Y, double Width, double Height);
    private readonly record struct PixelRect(double X, double Y, double Width, double Height);

    private static DisplayMonitor GetMonitorForRect(NativeRect rect, DisplayMonitor fallback)
    {
        var monitors = GetMonitors();
        var centerX = rect.Left + (rect.Right - rect.Left) / 2;
        var centerY = rect.Top + (rect.Bottom - rect.Top) / 2;
        return monitors.FirstOrDefault(candidate => centerX >= candidate.Left && centerX < candidate.Left + candidate.Width &&
            centerY >= candidate.Top && centerY < candidate.Top + candidate.Height) ?? fallback;
    }

    [StructLayout(LayoutKind.Sequential)] internal struct NativeRect { public int Left, Top, Right, Bottom; public int Width => Right; public int Height => Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)] private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    private delegate bool MonitorEnumProc(nint monitor, nint dc, nint rect, nint data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorEnumProc callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
}
