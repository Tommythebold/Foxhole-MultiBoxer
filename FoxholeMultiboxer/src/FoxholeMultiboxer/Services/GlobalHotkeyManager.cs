using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace FoxholeMultiboxer.Services;
public sealed class GlobalHotkeyManager : IDisposable
{
    private const int WhKeyboardLl = 13, WhMouseLl = 14;
    private const int WmKeyDown = 0x0100, WmSysKeyDown = 0x0104, WmKeyUp = 0x0101, WmSysKeyUp = 0x0105;
    private const int WmMouseWheel = 0x020A, WmMButtonDown = 0x0207, WmMButtonUp = 0x0208, WmXButtonDown = 0x020B, WmXButtonUp = 0x020C;
    private const int VkLShift = 0xA0, VkRShift = 0xA1, VkLControl = 0xA2, VkRControl = 0xA3,
        VkLMenu = 0xA4, VkRMenu = 0xA5, VkLWin = 0x5B, VkRWin = 0x5C;
    private readonly Dictionary<string, Trigger> _triggers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _consumedKeys = [];
    private readonly HashSet<int> _consumedMouseButtons = [];
    private HookProc? _keyboardProc;
    private HookProc? _mouseProc;
    private nint _keyboardHook;
    private nint _mouseHook;
    private bool _disposed;
    private bool _suppressNextWinKeyUp;
    private bool _captureWinDown;
    private bool _captureOutputKeyOnly;
    private bool _capturing;
    private bool _wheelAdjustmentsEnabled;
    private Action<string?>? _captureCallback;
    private readonly Lazy<Dispatcher> _hookDispatcher = new(CreateHookDispatcher);

private static Dispatcher CreateHookDispatcher()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            ready.SetResult(dispatcher);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "MultiBoxer input hooks" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    }

    public event Action<string>? ActionTriggered;
    public event Action<int, bool, bool, bool>? MouseWheelTriggered;

    public IReadOnlyList<string> Register(IReadOnlyDictionary<string, string> bindings,
        IReadOnlyDictionary<Guid, string>? accountBindings = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _hookDispatcher.Value.Invoke(() => RegisterCore(bindings, accountBindings));
    }

    private IReadOnlyList<string> RegisterCore(IReadOnlyDictionary<string, string> bindings,
        IReadOnlyDictionary<Guid, string>? accountBindings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Unhook();
        _capturing = false;
        _captureCallback = null;
        _captureWinDown = false;
        _triggers.Clear();
        _consumedKeys.Clear();
        _consumedMouseButtons.Clear();
        var issues = new List<string>();
        foreach (var (action, binding) in bindings)
            AddTrigger(action, binding, issues);
        if (accountBindings is not null)
            foreach (var (accountId, binding) in accountBindings)
                AddTrigger($"AccountSwap:{accountId:D}", binding, issues);

        var module = GetModuleHandle(null);
        if (_triggers.Values.Any(trigger => trigger.MouseButton != 0) || _wheelAdjustmentsEnabled)
        {
            _mouseProc = MouseCallback;
            _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, module, 0);
            if (_mouseHook == 0) issues.Add($"Mouse hotkeys could not be installed (Windows error {Marshal.GetLastWin32Error()}).");
        }
        if (_triggers.Values.Any(trigger => trigger.VirtualKey != 0))
        {
            _keyboardProc = KeyboardCallback;
            _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, module, 0);
            if (_keyboardHook == 0) issues.Add($"Keyboard hotkeys could not be installed (Windows error {Marshal.GetLastWin32Error()}).");
        }
        return issues;
    }

    public void SetWheelAdjustmentsEnabled(bool enabled)
    {
        if (_disposed || !_hookDispatcher.IsValueCreated) return;
        _hookDispatcher.Value.Invoke(() =>
        {
            if (_wheelAdjustmentsEnabled == enabled) return;
            _wheelAdjustmentsEnabled = enabled;
            if (_capturing) return;
            var needsMouse = enabled || _triggers.Values.Any(trigger => trigger.MouseButton != 0);
            if (needsMouse && _mouseHook == 0)
            {
                _mouseProc = MouseCallback;
                _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, GetModuleHandle(null), 0);
            }
            else if (!needsMouse && _mouseHook != 0)
            {
                UnhookWindowsHookEx(_mouseHook);
                _mouseHook = 0;
                _mouseProc = null;
            }
        });
    }

    public void BeginCapture(Action<string?> callback, bool outputKeyOnly = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var caller = Dispatcher.CurrentDispatcher;
        _hookDispatcher.Value.Invoke(() => BeginCaptureCore(value =>
            caller.BeginInvoke(() => callback(value)), outputKeyOnly));
    }

    private void BeginCaptureCore(Action<string?> callback, bool outputKeyOnly)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Unhook();
        _capturing = true;
        _triggers.Clear();
        _consumedKeys.Clear();
        _consumedMouseButtons.Clear();
        _captureCallback = callback;
        _captureOutputKeyOnly = outputKeyOnly;
        _captureWinDown = false;
        _keyboardProc = KeyboardCallback;
        _mouseProc = MouseCallback;
        var module = GetModuleHandle(null);
        _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, module, 0);
        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, module, 0);
        if (_keyboardHook == 0 || _mouseHook == 0)
        {
            var error = Marshal.GetLastWin32Error();
            Unhook();
            _capturing = false;
            _captureCallback = null;
            throw new Win32Exception(error, "The key capture hook could not be started.");
        }
    }

    private void AddTrigger(string action, string binding, List<string> issues)
    {
        if (string.IsNullOrWhiteSpace(binding)) return;
        try
        {
            var trigger = Parse(binding);
            var identity = trigger.Identity;
            if (_triggers.ContainsKey(identity))
            {
                issues.Add($"{binding}: duplicate binding for {action}.");
                return;
            }
            _triggers[identity] = trigger with { Action = action };
        }
        catch (ArgumentException ex) { issues.Add($"{binding}: {ex.Message}"); }
    }

    private nint KeyboardCallback(int code, nint message, nint data)
    {
        if (code < 0) return CallNextHookEx(_keyboardHook, code, message, data);
        var msg = unchecked((int)message);
        var info = Marshal.PtrToStructure<KbdLlHookStruct>(data);
        var vk = unchecked((int)info.VirtualKey);
        var keyId = vk | (unchecked((int)info.ScanCode) << 16);
        if (msg is WmKeyUp or WmSysKeyUp)
        {
            var wasConsumed = _consumedKeys.Remove(keyId);
            if (_captureCallback is not null && (vk is VkLWin or VkRWin)) _captureWinDown = false;
            if (vk is VkLWin or VkRWin && _suppressNextWinKeyUp)
            {
                _suppressNextWinKeyUp = false;
                return 1;
            }
            return wasConsumed ? 1 : CallNextHookEx(_keyboardHook, code, message, data);
        }
        if (msg is not (WmKeyDown or WmSysKeyDown)) return CallNextHookEx(_keyboardHook, code, message, data);

if (_consumedKeys.Contains(keyId)) return 1;

        if (_captureCallback is not null)
        {
            if (vk is VkLWin or VkRWin)
            {
                _captureWinDown = true;
                _consumedKeys.Add(keyId);
                return 1;
            }
            if (vk is 0x10 or 0x11 or 0x12 or VkLShift or VkRShift or VkLControl or VkRControl or VkLMenu or VkRMenu)
                return CallNextHookEx(_keyboardHook, code, message, data);
            var captureModifiers = CurrentModifiers() | (_captureWinDown ? ModWin : 0u);
            if (vk == 0x1B && captureModifiers == 0)
            {
                var cancel = _captureCallback!;
                _captureCallback = null;
                _consumedKeys.Add(keyId);
                cancel(null);
                return 1;
            }
            try
            {
                var name = DisplayKey(vk);
                if (_captureOutputKeyOnly)
                {
                    if (IsSupportedOutputKey(name))
                    {
                        var outputCapture = _captureCallback!; _captureCallback = null; _consumedKeys.Add(keyId); outputCapture(NormalizeOutputKey(name)); return 1;
                    }
                    return CallNextHookEx(_keyboardHook, code, message, data);
                }
                var bindingCapture = _captureCallback!; _captureCallback = null; _consumedKeys.Add(keyId); bindingCapture(FormatBinding(captureModifiers, name)); return 1;
            }
            catch (ArgumentException) { return CallNextHookEx(_keyboardHook, code, message, data); }
        }

        if (!_triggers.Values.Any(candidate => candidate.VirtualKey == vk && candidate.MouseButton == 0))
            return CallNextHookEx(_keyboardHook, code, message, data);
        var modifiers = CurrentModifiers();
        var trigger = _triggers.Values.FirstOrDefault(candidate => candidate.VirtualKey == vk && candidate.Modifiers == modifiers && candidate.MouseButton == 0);
        if (trigger is null) return CallNextHookEx(_keyboardHook, code, message, data);
        _consumedKeys.Add(keyId);
        if ((trigger.Modifiers & ModWin) != 0) _suppressNextWinKeyUp = true;
        ActionTriggered?.Invoke(trigger.Action);
        return 1;
    }

    private nint MouseCallback(int code, nint message, nint data)
    {
        if (code < 0) return CallNextHookEx(_mouseHook, code, message, data);
        var msg = unchecked((int)message);

if (msg is not (WmMouseWheel or WmMButtonDown or WmMButtonUp or WmXButtonDown or WmXButtonUp))
            return CallNextHookEx(_mouseHook, code, message, data);
        var info = Marshal.PtrToStructure<MsLlHookStruct>(data);
        if (_captureCallback is not null && (msg is WmMButtonDown or WmXButtonDown))
        {
            var captureButton = msg == WmMButtonDown ? 1 : unchecked((int)(info.MouseData >> 16)) + 1;
            if (!_captureOutputKeyOnly && captureButton is >= 1 and <= 3)
            {
                var name = captureButton switch { 1 => "MButton", 2 => "XButton1", _ => "XButton2" };
                var modifiers = CurrentModifiers() | (_captureWinDown ? ModWin : 0u);
                var capture = _captureCallback; _captureCallback = null; _consumedMouseButtons.Add(captureButton); capture(FormatBinding(modifiers, name)); return 1;
            }
        }
        if (msg == WmMouseWheel)
        {
            if (!_wheelAdjustmentsEnabled) return CallNextHookEx(_mouseHook, code, message, data);
            var delta = unchecked((short)((info.MouseData >> 16) & 0xFFFF));
            var mods = CurrentModifiers();
            MouseWheelTriggered?.Invoke(delta, (mods & ModShift) != 0, (mods & ModControl) != 0, (mods & ModAlt) != 0);
            return CallNextHookEx(_mouseHook, code, message, data);
        }
        var button = msg == WmMButtonDown || msg == WmMButtonUp ? 1
            : msg == WmXButtonDown || msg == WmXButtonUp ? unchecked((int)(info.MouseData >> 16)) + 1 : 0;
        var isDown = msg is WmMButtonDown or WmXButtonDown;
        var isUp = msg is WmMButtonUp or WmXButtonUp;
        if (button == 0 || (!isDown && !isUp)) return CallNextHookEx(_mouseHook, code, message, data);
        if (isUp)
        {
            var consumed = _consumedMouseButtons.Remove(button);
            return consumed ? 1 : CallNextHookEx(_mouseHook, code, message, data);
        }
        if (_consumedMouseButtons.Contains(button)) return 1;
        var trigger = _triggers.Values.FirstOrDefault(candidate => candidate.MouseButton == button && candidate.Modifiers == CurrentModifiers());
        if (trigger is null) return CallNextHookEx(_mouseHook, code, message, data);
        _consumedMouseButtons.Add(button);
        ActionTriggered?.Invoke(trigger.Action);
        return 1;
    }

    private static uint CurrentModifiers()
    {
        uint result = 0;
        if (Down(0x10) || Down(VkLShift) || Down(VkRShift)) result |= ModShift;
        if (Down(0x11) || Down(VkLControl) || Down(VkRControl)) result |= ModControl;
        if (Down(0x12) || Down(VkLMenu) || Down(VkRMenu)) result |= ModAlt;
        if (Down(VkLWin) || Down(VkRWin)) result |= ModWin;
        return result;
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static Trigger Parse(string binding)
    {
        var text = binding.Trim();
        uint modifiers = 0;
        if (text.Length > 0 && text[0] is '^' or '+' or '!' or '#')
        {
            var index = 0;
            while (index < text.Length)
            {
                var bit = text[index] switch { '^' => ModControl, '+' => ModShift, '!' => ModAlt, '#' => ModWin, _ => 0u };
                if (bit == 0) break;
                if ((modifiers & bit) != 0) throw new ArgumentException("A modifier may only appear once.");
                modifiers |= bit;
                index++;
            }
            text = text[index..];
        }
        else
        {
            var parts = text.Split('+', StringSplitOptions.TrimEntries);
            if (parts.Length > 1)
            {
                for (var i = 0; i < parts.Length - 1; i++)
                {
                    var bit = parts[i].ToUpperInvariant() switch
                    {
                        "CTRL" or "CONTROL" => ModControl, "SHIFT" => ModShift, "ALT" => ModAlt,
                        "WIN" or "WINDOWS" => ModWin, _ => throw new ArgumentException($"Unknown modifier '{parts[i]}'.")
                    };
                    if ((modifiers & bit) != 0) throw new ArgumentException("A modifier may only appear once.");
                    modifiers |= bit;
                }
                text = parts[^1];
            }
        }
        if (TryMouseButton(text, out var mouse)) return new Trigger("", 0, modifiers, mouse);
        var vk = KeyCode(text);
        return new Trigger("", vk, modifiers, 0);
    }

    private static int KeyCode(string name)
    {
        if (name.Length == 1)
        {
            var c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
        }
        if (name.Length >= 2 && name[0] is 'F' or 'f' && int.TryParse(name.AsSpan(1), out var fn) && fn is >= 1 and <= 24) return 0x70 + fn - 1;
        var key = name.Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
        return key switch
        {
            "SPACE" => 0x20, "ENTER" or "RETURN" => 0x0D, "TAB" => 0x09, "ESC" or "ESCAPE" => 0x1B,
            "BACKSPACE" or "BS" => 0x08, "DELETE" or "DEL" => 0x2E, "INSERT" or "INS" => 0x2D,
            "HOME" => 0x24, "END" => 0x23, "PGUP" or "PRIOR" => 0x21, "PGDN" or "NEXT" => 0x22,
            "UP" => 0x26, "DOWN" => 0x28, "LEFT" => 0x25, "RIGHT" => 0x27,
            "CAPSLOCK" => 0x14, "PRINTSCREEN" => 0x2C, "PAUSE" => 0x13, "APPSKEY" or "APPLICATION" => 0x5D,
            "NUMLOCK" => 0x90, "SCROLLLOCK" => 0x91,
            "LSHIFT" => VkLShift, "RSHIFT" => VkRShift, "LCONTROL" or "LCTRL" => VkLControl, "RCONTROL" or "RCTRL" => VkRControl,
            "LALT" => VkLMenu, "RALT" => VkRMenu, "LWIN" => VkLWin, "RWIN" => VkRWin,
            "NUMPAD0" => 0x60, "NUMPAD1" => 0x61, "NUMPAD2" => 0x62, "NUMPAD3" => 0x63, "NUMPAD4" => 0x64,
            "NUMPAD5" => 0x65, "NUMPAD6" => 0x66, "NUMPAD7" => 0x67, "NUMPAD8" => 0x68, "NUMPAD9" => 0x69,
            "NUMPADMULT" or "NUMPADMULTIPLY" => 0x6A, "NUMPADADD" => 0x6B, "NUMPADSUB" or "NUMPADSUBTRACT" => 0x6D,
            "NUMPADDOT" or "NUMPADDECIMAL" => 0x6E, "NUMPADDIV" or "NUMPADDIVIDE" => 0x6F, "NUMPADENTER" => 0x0D,
            ";" or "SC039" => 0xBA, "=" => 0xBB, "," => 0xBC, "-" => 0xBD, "." => 0xBE, "/" => 0xBF,
            "`" or "SC029" => 0xC0, "[" => 0xDB, "\\" => 0xDC, "]" => 0xDD, "'" => 0xDE,
            _ => throw new ArgumentException($"Unsupported key '{name}'.")
        };
    }

    private static bool TryMouseButton(string name, out int button)
    {
        button = name.ToUpperInvariant() switch { "MBUTTON" or "MIDDLE" => 1, "XBUTTON1" => 2, "XBUTTON2" => 3, _ => 0 };
        return button != 0;
    }

    public static bool IsSupportedBinding(string binding)
    {
        try { _ = Parse(binding); return true; }
        catch (ArgumentException) { return false; }
    }

    public static bool IsSupportedOutputKey(string name)
    {
        try
        {
            if (TryMouseButton(name, out _) || name.Equals("Escape", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Win", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("Shift", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Control", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Ctrl", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Alt", StringComparison.OrdinalIgnoreCase)) return false;
            _ = KeyCode(name);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    public static string NormalizeOutputKey(string name)
    {
        if (!IsSupportedOutputKey(name)) throw new ArgumentException($"Unsupported output key '{name}'.");
        if (name.Equals("NumpadEnter", StringComparison.OrdinalIgnoreCase)) return "NumpadEnter";
        return DisplayKey(KeyCode(name));
    }

    public static (int VirtualKey, int ScanCode, bool Extended) OutputKeyInfo(string name)
    {
        var vk = KeyCode(NormalizeOutputKey(name));
        var scan = unchecked((int)MapVirtualKey((uint)vk, 0)) & 0xFF;
        var extended = name.Equals("Insert", StringComparison.OrdinalIgnoreCase) || name.Equals("Delete", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Home", StringComparison.OrdinalIgnoreCase) || name.Equals("End", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Pg", StringComparison.OrdinalIgnoreCase) || name.Equals("Up", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Down", StringComparison.OrdinalIgnoreCase) || name.Equals("Left", StringComparison.OrdinalIgnoreCase) || name.Equals("Right", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("RControl", StringComparison.OrdinalIgnoreCase) || name.Equals("RAlt", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("NumpadDiv", StringComparison.OrdinalIgnoreCase) || name.Equals("NumpadEnter", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("AppsKey", StringComparison.OrdinalIgnoreCase);
        return (vk, scan, extended);
    }

    public static string NormalizeBinding(string binding)
    {
        var trigger = Parse(binding);
        var mods = new List<string>();
        if ((trigger.Modifiers & ModControl) != 0) mods.Add("Ctrl");
        if ((trigger.Modifiers & ModShift) != 0) mods.Add("Shift");
        if ((trigger.Modifiers & ModAlt) != 0) mods.Add("Alt");
        if ((trigger.Modifiers & ModWin) != 0) mods.Add("Win");
        var key = trigger.MouseButton switch { 1 => "MButton", 2 => "XButton1", 3 => "XButton2", _ => DisplayKey(trigger.VirtualKey) };
        mods.Add(key);
        return string.Join('+', mods);
    }

    private static string DisplayKey(int vk)
    {
        if (vk is >= 'A' and <= 'Z' or >= '0' and <= '9') return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x87) return $"F{vk - 0x70 + 1}";
        return vk switch
        {
            0x20 => "Space", 0x0D => "Enter", 0x09 => "Tab", 0x1B => "Escape", 0x08 => "Backspace", 0x2E => "Delete", 0x2D => "Insert",
            0x24 => "Home", 0x23 => "End", 0x21 => "PgUp", 0x22 => "PgDn", 0x26 => "Up", 0x28 => "Down", 0x25 => "Left", 0x27 => "Right",
            0x14 => "CapsLock", 0x2C => "PrintScreen", 0x13 => "Pause", 0x5D => "AppsKey", 0x90 => "NumLock", 0x91 => "ScrollLock",
            >= 0x60 and <= 0x69 => "Numpad" + (vk - 0x60), 0x6A => "NumpadMult", 0x6B => "NumpadAdd", 0x6D => "NumpadSub", 0x6E => "NumpadDot", 0x6F => "NumpadDiv",
            0xBA => ";", 0xBB => "=", 0xBC => ",", 0xBD => "-", 0xBE => ".", 0xBF => "/", 0xC0 => "`", 0xDB => "[", 0xDC => "\\", 0xDD => "]", 0xDE => "'",
            VkLShift => "LShift", VkRShift => "RShift", VkLControl => "LControl", VkRControl => "RControl", VkLMenu => "LAlt", VkRMenu => "RAlt", VkLWin => "LWin", VkRWin => "RWin",
            _ => throw new ArgumentException($"Unsupported key code {vk}.")
        };
    }

    private static string FormatBinding(uint modifiers, string key)
    {
        var parts = new List<string>();
        if ((modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((modifiers & ModShift) != 0) parts.Add("Shift");
        if ((modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & ModWin) != 0) parts.Add("Win");
        parts.Add(key);
        return string.Join('+', parts);
    }

    private void Unhook()
    {
        if (_keyboardHook != 0) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = 0; }
        if (_mouseHook != 0) { UnhookWindowsHookEx(_mouseHook); _mouseHook = 0; }
        _keyboardProc = null;
        _mouseProc = null;
        _captureWinDown = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_hookDispatcher.IsValueCreated)
        {
            var dispatcher = _hookDispatcher.Value;
            dispatcher.Invoke(Unhook);
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        }
        _disposed = true;
        _captureCallback = null;
        _triggers.Clear();
        GC.SuppressFinalize(this);
    }

    private const uint ModControl = 0x0002, ModShift = 0x0004, ModAlt = 0x0001, ModWin = 0x0008;
    private sealed record Trigger(string Action, int VirtualKey, uint Modifiers, int MouseButton)
    {
        public string Identity => $"{VirtualKey}:{Modifiers}:{MouseButton}";
    }
    [StructLayout(LayoutKind.Sequential)] private struct KbdLlHookStruct { public uint VirtualKey, ScanCode, Flags, Time; public nuint ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MsLlHookStruct { public Point Point; public uint MouseData, Flags, Time; public nuint ExtraInfo; }
    private delegate nint HookProc(int code, nint message, nint data);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int idHook, HookProc callback, nint module, uint threadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint GetModuleHandle(string? moduleName);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
}
