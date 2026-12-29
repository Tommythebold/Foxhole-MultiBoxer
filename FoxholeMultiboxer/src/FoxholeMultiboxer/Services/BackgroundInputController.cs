using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public sealed record BackgroundInputState(nint Window, BackgroundInputAction Action, bool IsRunning, string? Error = null);
public sealed class BackgroundInputController(AppConfiguration configuration) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<(nint Window, BackgroundInputAction Action), ActiveAction> _active = new();
    private readonly ConcurrentDictionary<nint, int> _autoClickIntervals = new();
    private volatile bool _disposed;
    public event EventHandler<BackgroundInputState>? StateChanged;

    public bool IsRunning(nint window, BackgroundInputAction action) => _active.ContainsKey((window, action));
    public bool HasWheelAdjustments => _active.Keys.Any(key => key.Action is BackgroundInputAction.AutoClick or BackgroundInputAction.TrainSlow);

    public int AdjustAutoClickInterval(nint window, int delta, int defaultInterval)
    {
        var current = _autoClickIntervals.GetOrAdd(window, Math.Clamp(defaultInterval, 10, 500));
        var next = current > 500 ? (delta < 0 ? 500 : current) : delta > 0 && current >= 500 ? 501 : Math.Clamp(current + delta, 10, 500);
        _autoClickIntervals[window] = next;
        return next;
    }

    public int GetAutoClickInterval(nint window, int defaultInterval) => _autoClickIntervals.GetOrAdd(window, Math.Clamp(defaultInterval, 10, 500));

    public async Task<bool> ToggleAsync(nint window, BackgroundInputAction action, int? autoClickInterval = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = (window, action);
        if (_active.ContainsKey(key))
        {
            await StopAsync(window, action);
            return false;
        }
        return await StartAsync(window, action, autoClickInterval);
    }

    public async Task<bool> StartAsync(nint window, BackgroundInputAction action, int? autoClickInterval = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsWindow(window)) throw new InvalidOperationException("The selected Foxhole window is no longer available.");
        var key = (window, action);
        if (_active.ContainsKey(key)) return false;

        foreach (var conflict in Conflicts(action)) await StopAsync(window, conflict);
        var actionState = new ActiveAction();
        if (action is BackgroundInputAction.AutoClick or BackgroundInputAction.RightHold)
            actionState.MousePoint = CapturePhysicalCursorPoint(window);
        if (action == BackgroundInputAction.AutoClick && autoClickInterval.HasValue)
            _autoClickIntervals.TryAdd(window, Math.Clamp(autoClickInterval.Value, 10, 500));
        if (!_active.TryAdd(key, actionState)) return false;
        StateChanged?.Invoke(this, new BackgroundInputState(window, action, true));
        actionState.Runner = Task.Run(() => RunAsync(window, action, actionState));
        return true;
    }

    public async Task StopAsync(nint window, BackgroundInputAction action)
    {
        if (!_active.TryRemove((window, action), out var active)) return;
        active.Cancellation.Cancel();
        try { await active.Runner.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally
        {
            active.Cancellation.Dispose();
            StateChanged?.Invoke(this, new BackgroundInputState(window, action, false));
        }
    }

    public async Task StopWindowAsync(nint window)
    {
        foreach (var pair in _active.Keys.Where(k => k.Window == window).ToArray())
            await StopAsync(window, pair.Action);
    }

    public async Task StopAllAsync()
    {
        foreach (var key in _active.Keys.ToArray()) await StopAsync(key.Window, key.Action);
    }

    private async Task RunAsync(nint hwnd, BackgroundInputAction action, ActiveAction active)
    {
        var token = active.Cancellation.Token;
        var key = 0;
        nint lParamDown = 0;
        nint lParamUp = 0;
        nint point = 0;
        var inputPrepared = false;
        try
        {
            if (action is BackgroundInputAction.AutoWalk or BackgroundInputAction.AutoReverse or BackgroundInputAction.VSpam or BackgroundInputAction.TrainSlow)
            {
                var keyInfo = GlobalHotkeyManager.OutputKeyInfo(OutputKey(action));
                key = keyInfo.VirtualKey;
                var flags = (uint)(1u | (keyInfo.ScanCode << 16) | (keyInfo.Extended ? 1u << 24 : 0));
                lParamDown = (nint)flags;
                lParamUp = (nint)(flags | (1u << 30) | (1u << 31));
            }
            inputPrepared = true;
            if (action is BackgroundInputAction.AutoWalk or BackgroundInputAction.AutoReverse)
                Post(hwnd, 0x0100, key, lParamDown);
            while (!token.IsCancellationRequested && IsWindow(hwnd))
            {
                switch (action)
                {
                    case BackgroundInputAction.AutoClick:
                        var clickInterval = _autoClickIntervals.GetOrAdd(hwnd, Math.Clamp(configuration.AutoClickIntervalMs, 10, 500));
                        if (clickInterval > 500) { await Delay(50, token); break; }
                        point = active.MousePoint;
                        Post(hwnd, 0x0201, 0x0001, point);
                        Post(hwnd, 0x0202, 0, point);
                        var restorePoint = CapturePhysicalCursorPoint(hwnd);
                        if (restorePoint != 0) Post(hwnd, 0x0200, 0, restorePoint);
                        await Delay(clickInterval, token);
                        break;
                    case BackgroundInputAction.RightHold:
                        point = active.MousePoint;
                        Post(hwnd, 0x0204, 0x0002, point);
                        await Delay(200, token);
                        break;
                    case BackgroundInputAction.AutoWalk:
                    case BackgroundInputAction.AutoReverse:

Post(hwnd, 0x0100, key, lParamDown);
                        await Delay(50, token);
                        break;
                    case BackgroundInputAction.VSpam:
                        Post(hwnd, 0x0100, key, lParamDown);
                        Post(hwnd, 0x0101, key, lParamUp);
                        await Delay(50, token);
                        break;
                    case BackgroundInputAction.TrainSlow:
                        Post(hwnd, 0x0100, key, lParamDown);
                        await Delay(configuration.TrainSlowHoldMs, token);
                        Post(hwnd, 0x0101, key, lParamUp);
                        var rest = Math.Max(10, configuration.TrainSlowIntervalMs - configuration.TrainSlowHoldMs);
                        await Delay(rest, token);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            StateChanged?.Invoke(this, new BackgroundInputState(hwnd, action, false, ex.Message));
        }
        finally
        {
            if (inputPrepared && IsWindow(hwnd)) Release(hwnd, action, key, lParamUp, point);
            if (_active.TryRemove((hwnd, action), out _))
            {
                active.Cancellation.Dispose();
                StateChanged?.Invoke(this, new BackgroundInputState(hwnd, action, false));
            }
        }
    }

    private static async Task Delay(int milliseconds, CancellationToken token) =>
        await Task.Delay(Math.Clamp(milliseconds, 10, 60_000), token).ConfigureAwait(false);

    private string OutputKey(BackgroundInputAction action)
    {
        var name = action switch
        {
            BackgroundInputAction.AutoWalk => "AutoWalk",
            BackgroundInputAction.AutoReverse => "AutoReverse",
            BackgroundInputAction.VSpam => "VSpam",
            BackgroundInputAction.TrainSlow => "TrainSlow",
            _ => ""
        };
        return name.Length > 0 && configuration.InputOutputKeys.TryGetValue(name, out var value) ? value : "W";
    }

    private static IEnumerable<BackgroundInputAction> Conflicts(BackgroundInputAction action) => action switch
    {
        BackgroundInputAction.AutoWalk => [BackgroundInputAction.AutoReverse, BackgroundInputAction.TrainSlow],
        BackgroundInputAction.AutoReverse => [BackgroundInputAction.AutoWalk, BackgroundInputAction.TrainSlow],
        BackgroundInputAction.TrainSlow => [BackgroundInputAction.AutoWalk, BackgroundInputAction.AutoReverse],
        _ => []
    };

    private static void Release(nint hwnd, BackgroundInputAction action, int key, nint keyUp, nint point)
    {
        switch (action)
        {
            case BackgroundInputAction.AutoClick: TryPost(hwnd, 0x0202, 0, point); break;
            case BackgroundInputAction.RightHold: TryPost(hwnd, 0x0205, 0, point); break;
            case BackgroundInputAction.AutoWalk:
            case BackgroundInputAction.AutoReverse:
            case BackgroundInputAction.TrainSlow:
            case BackgroundInputAction.VSpam: TryPost(hwnd, 0x0101, key, keyUp); break;
        }
    }

    private static void Post(nint hwnd, uint message, nint wParam, nint lParam)
    {
        if (!IsWindow(hwnd)) throw new InvalidOperationException("The Foxhole window closed while an input action was running.");
        if (!PostMessage(hwnd, message, wParam, lParam)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows rejected a background input message.");
    }

    private static void TryPost(nint hwnd, uint message, nint wParam, nint lParam)
    {
        if (IsWindow(hwnd)) PostMessage(hwnd, message, wParam, lParam);
    }

    private static nint CapturePhysicalCursorPoint(nint hwnd)
    {
        var point = new NativePoint();
        if (!GetCursorPos(out point) || !ScreenToClient(hwnd, ref point)) return 0;
        var client = new NativeRect();
        if (GetClientRect(hwnd, out client))
        {
            point.X = Math.Clamp(point.X, 0, Math.Max(0, client.Right - 1));
            point.Y = Math.Clamp(point.Y, 0, Math.Max(0, client.Bottom - 1));
        }
        return Pack(point.X, point.Y);
    }

    private static nint Pack(int x, int y) => (nint)(((y & 0xFFFF) << 16) | (x & 0xFFFF));

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAllAsync();
    }

    private sealed class ActiveAction
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Runner { get; set; } = Task.CompletedTask;
        public nint MousePoint { get; set; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X; public int Y; }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref NativePoint point);
}
