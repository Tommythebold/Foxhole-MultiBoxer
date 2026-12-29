using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading.Channels;

namespace FoxholeMultiboxer.Services;
public sealed class WindowEventMonitor : IDisposable
{
    private const uint EventObjectCreate = 0x8000, EventObjectHide = 0x8003;
    private const uint EventSystemForeground = 0x0003;
    private const uint SkipOwnProcess = 0x0002;
    private readonly WinEventCallback _callback;
    private readonly WinEventCallback _foregroundCallback;
    private readonly Channel<uint> _pendingEvents = Channel.CreateBounded<uint>(new BoundedChannelOptions(512)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _eventWorker;
    private nint _hook;
    private nint _foregroundHook;
    private readonly Dictionary<uint, (bool IsFoxhole, long Expires)> _processCache = [];
    public event EventHandler? WindowsChanged;
    public event EventHandler? ForegroundChanged;
    public bool IsAvailable => _hook != 0;

    public WindowEventMonitor()
    {
        _callback = OnWinEvent;
        _foregroundCallback = OnForegroundWinEvent;
        _eventWorker = Task.Run(ProcessEventsAsync);
        _hook = SetWinEventHook(EventObjectCreate, EventObjectHide, 0, _callback, 0, 0, SkipOwnProcess);
        _foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground, 0, _foregroundCallback, 0, 0, SkipOwnProcess);
    }

    private void OnForegroundWinEvent(nint hook, uint eventType, nint hwnd, int objectId, int childId, uint eventThread, uint eventTime)
    {
        if (hwnd != 0) ForegroundChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnWinEvent(nint hook, uint eventType, nint hwnd, int objectId, int childId, uint eventThread, uint eventTime)
    {
        if (hwnd == 0 || objectId != 0 || childId != 0) return;
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != 0) _pendingEvents.Writer.TryWrite(pid);
    }

    private async Task ProcessEventsAsync()
    {
        try
        {
            await foreach (var pid in _pendingEvents.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
                if (IsFoxholeProcess(pid)) WindowsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    private bool IsFoxholeProcess(uint pid)
    {
        var now = Environment.TickCount64;
        if (_processCache.TryGetValue(pid, out var entry) && entry.Expires > now) return entry.IsFoxhole;
        var matches = false;
        try
        {
            using var process = Process.GetProcessById(checked((int)pid));
            matches = WindowDiscovery.IsFoxholeClientProcessName(process.ProcessName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or OverflowException) { }
        if (_processCache.Count >= 512) _processCache.Clear();
        _processCache[pid] = (matches, now + 30_000);
        return matches;
    }

    public void Dispose()
    {
        if (_hook != 0)
        {
            UnhookWinEvent(_hook);
            _hook = 0;
        }
        if (_foregroundHook != 0)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = 0;
        }
        _shutdown.Cancel();
        _pendingEvents.Writer.TryComplete();
    }

    private delegate void WinEventCallback(nint hook, uint eventType, nint hwnd, int objectId, int childId, uint eventThread, uint eventTime);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint eventHookModule, WinEventCallback callback, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
}
