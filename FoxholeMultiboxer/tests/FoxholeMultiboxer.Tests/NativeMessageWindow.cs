using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace FoxholeMultiboxer.Tests;

internal sealed class NativeMessageWindow : IDisposable
{
    private readonly ConcurrentQueue<(uint Message, nint WParam, nint LParam)> _received = new();
    private readonly ManualResetEventSlim _ready = new();
    private readonly Thread _thread;
    private readonly WindowProc _callback;
    private readonly string _className = $"FoxholeMultiboxerTestWindow-{Guid.NewGuid():N}";
    private nint _handle;
    private nint _instance;

    public nint Handle => _handle;
    public IReadOnlyList<(uint Message, nint WParam, nint LParam)> Messages => _received.ToArray();

    public NativeMessageWindow()
    {
        _callback = WindowProcedure;
        _thread = new Thread(Pump) { IsBackground = true, Name = "Foxhole Foxhole Multiboxer controlled Win32 test window" };
        _thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("The controlled Win32 test window did not start.");
        if (_handle == 0) throw new InvalidOperationException("The controlled Win32 test window could not be created.");
    }

    private void Pump()
    {
        _instance = GetModuleHandle(null);
        var wc = new WindowClass
        {
            Size = (uint)Marshal.SizeOf<WindowClass>(),
            Callback = _callback,
            Instance = _instance,
            ClassName = _className
        };
        if (RegisterClassEx(ref wc) == 0) { _ready.Set(); return; }
        _handle = CreateWindowEx(0, _className, "Foxhole Multiboxer controlled input target", 0x80000000,
            -32000, -32000, 100, 100, 0, 0, _instance, 0);
        _ready.Set();
        if (_handle == 0) { UnregisterClass(_className, _instance); return; }
        while (GetMessage(out var message, 0, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }
        UnregisterClass(_className, _instance);
    }

    private nint WindowProcedure(nint hwnd, uint message, nint wParam, nint lParam)
    {
        if (message == 0x0010) { DestroyWindow(hwnd); return 0; }
        if (message == 0x0002) { PostQuitMessage(0); return 0; }
        _received.Enqueue((message, wParam, lParam));
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    public bool Contains(uint message) => _received.Any(item => item.Message == message);

    public void Dispose()
    {
        if (_handle != 0) PostMessage(_handle, 0x0010, 0, 0);
        _thread.Join(TimeSpan.FromSeconds(3));
        _ready.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Size;
        public uint Style;
        public WindowProc Callback;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public string? MenuName;
        public string ClassName;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Value;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    private delegate nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? moduleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WindowClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool UnregisterClass(string className, nint instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);
}
