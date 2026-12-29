using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public sealed record GameWindow(nint Handle, uint ProcessId, string ProcessName, string Title, bool IsMinimized, string AccountLabel = "", Guid? AccountId = null);

public sealed class WindowDiscovery
{
    private delegate bool EnumWindowsCallback(nint hwnd, nint lParam);
    private readonly Dictionary<nint, Guid> _manualAccountAssignments = [];
    private readonly object _manualAssignmentsLock = new();

    public void AssignAccount(GameWindow window, Guid accountId)
    {
        lock (_manualAssignmentsLock) _manualAccountAssignments[window.Handle] = accountId;
    }
    public static bool IsFoxholeClientProcessName(string name) => name.Equals("War-Win64-Shipping", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<GameWindow> Scan(IEnumerable<GameAccount>? accounts = null)
    {
        var windows = new List<GameWindow>();
        var accountList = accounts?.ToArray() ?? [];
        var foxholeProcesses = new Dictionary<uint, Process>();
        var processOwnerSids = new Dictionary<uint, string?>();
        try
        {
            foreach (var process in Process.GetProcessesByName("War-Win64-Shipping"))
            {
                try { foxholeProcesses[unchecked((uint)process.Id)] = process; }
                catch { process.Dispose(); }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        var accountsById = accountList.ToDictionary(account => account.Id);
        var sidToAccounts = new Dictionary<string, List<GameAccount>>(StringComparer.OrdinalIgnoreCase);
        if (accounts is not null)
        {
            foreach (var account in accountList)
            {
                try
                {
                    var sid = GetAccountSid(account);
                    if (!string.IsNullOrEmpty(sid))
                    {
                        if (!sidToAccounts.TryGetValue(sid, out var matches)) sidToAccounts[sid] = matches = [];
                        matches.Add(account);
                    }
                }
                catch (IdentityNotMappedException) { }
                catch (ArgumentException) { }
                catch (SecurityException) { }
            }
        }
        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                GetWindowThreadProcessId(hwnd, out var pid);
                if (!foxholeProcesses.TryGetValue(pid, out var process)) return true;
                try
                {
                    if (process.HasExited) return true;
                    var length = GetWindowTextLength(hwnd);
                    if (length == 0) return true;
                    var title = new StringBuilder(length + 1);
                    GetWindowText(hwnd, title, title.Capacity);
                    var name = process.ProcessName;
                    if (!IsFoxholeClientProcessName(name)) return true;
                    if (!processOwnerSids.TryGetValue(pid, out var sid))
                    {
                        sid = GetProcessOwnerSid(pid);
                        processOwnerSids[pid] = sid;
                    }
                    Guid? accountId = sid is not null && sidToAccounts.TryGetValue(sid, out var matches) ? ResolveUnambiguousAccountId(matches) : null;
                    var accountLabel = accountId is Guid matchedId && accountsById.TryGetValue(matchedId, out var matched) ? matched.Label : "";
                    Guid? assignedId = null;
                    lock (_manualAssignmentsLock)
                        if (_manualAccountAssignments.TryGetValue(hwnd, out var manualId)) assignedId = manualId;
                    if (assignedId is Guid assignedMatchedId && accountsById.TryGetValue(assignedMatchedId, out var assigned))
                    {
                        accountId = assignedMatchedId;
                        accountLabel = assigned.Label;
                    }
                    windows.Add(new GameWindow(hwnd, pid, name, title.ToString(), IsIconic(hwnd), accountLabel, accountId));
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                return true;
            }, 0);
        }
        finally
        {
            foreach (var process in foxholeProcesses.Values) process.Dispose();
        }
        lock (_manualAssignmentsLock)
            foreach (var stale in _manualAccountAssignments.Keys.Where(handle => !IsWindow(handle)).ToArray()) _manualAccountAssignments.Remove(stale);
        return windows;
    }

    internal static string? GetAccountSid(GameAccount account)
    {
        if (account.Backend == LaunchBackend.DesktopWindowsUser)
            return !string.IsNullOrWhiteSpace(account.WindowsUserSid)
                ? account.WindowsUserSid
                : WindowsIdentity.GetCurrent().User?.Value;
        if (account.Backend != LaunchBackend.NativeWindowsUser) return null;
        if (!string.IsNullOrWhiteSpace(account.WindowsUserSid)) return account.WindowsUserSid;
        return new NTAccount(account.WindowsDomain, account.WindowsUserName).Translate(typeof(SecurityIdentifier)).Value;
    }

    internal static Guid? ResolveUnambiguousAccountId(IReadOnlyList<GameAccount> matches) => matches.Count == 1 ? matches[0].Id : null;

    public static string? GetProcessOwnerSid(uint processId)
    {
        var process = OpenProcess(0x1000, false, processId);
        if (process == 0) return null;
        try
        {
            if (!OpenProcessToken(process, 0x0008, out var token)) return null;
            try
            {
                _ = GetTokenInformation(token, 1, 0, 0, out var required);
                if (required == 0) return null;
                var buffer = Marshal.AllocHGlobal(checked((int)required));
                try
                {
                    if (!GetTokenInformation(token, 1, buffer, required, out _)) return null;
                    var sid = Marshal.ReadIntPtr(buffer);
                    if (!ConvertSidToStringSid(sid, out var sidString)) return null;
                    try { return Marshal.PtrToStringUni(sidString); }
                    finally { LocalFree(sidString); }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    public static bool Focus(GameWindow window)
    {
        if (!IsWindow(window.Handle)) return false;
        if (IsIconic(window.Handle)) ShowWindow(window.Handle, 9);
        var currentThread = GetCurrentThreadId();
        var foreground = GetForegroundWindow();
        var foregroundThread = foreground == 0 ? 0 : GetWindowThreadProcessId(foreground, out _);
        var targetThread = GetWindowThreadProcessId(window.Handle, out _);
        _ = BringWindowToTop(window.Handle);
        if (SetForegroundWindow(window.Handle) || GetForegroundWindow() == window.Handle) return true;

        var attachedForeground = foregroundThread != 0 && foregroundThread != currentThread
            && AttachThreadInput(currentThread, foregroundThread, true);
        var attachedTarget = targetThread != 0 && targetThread != currentThread
            && AttachThreadInput(currentThread, targetThread, true);
        try
        {
            _ = BringWindowToTop(window.Handle);
            _ = SetActiveWindow(window.Handle);
            _ = SetFocus(window.Handle);
            return SetForegroundWindow(window.Handle) || GetForegroundWindow() == window.Handle;
        }
        finally
        {
            if (attachedTarget) _ = AttachThreadInput(currentThread, targetThread, false);
            if (attachedForeground) _ = AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    public static bool Close(GameWindow window)
    {
        if (!IsWindow(window.Handle)) return true;
        GetWindowThreadProcessId(window.Handle, out var currentPid);
        if (currentPid != window.ProcessId) return false;
        try
        {
            using var process = Process.GetProcessById((int)currentPid);
            if (!IsFoxholeClientProcessName(process.ProcessName)) return false;
            return PostMessage(window.Handle, 0x0010, 0, 0);
        }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    public static bool SetMinimized(GameWindow window, bool minimized)
    {
        if (!IsWindow(window.Handle)) return false;
        ShowWindow(window.Handle, minimized ? 6 : 9);
        return true;
    }

    public static int FindNextIndex(IReadOnlyList<GameWindow> windows, nint activeHandle, int direction)
    {
        if (windows.Count == 0) return -1;
        var ordered = windows.ToArray();
        var current = Array.FindIndex(ordered, window => window.Handle == activeHandle);
        if (current < 0) return direction < 0 ? ordered.Length - 1 : 0;
        return (current + Math.Sign(direction) + ordered.Length) % ordered.Length;
    }

    public static bool SwapPositions(GameWindow first, GameWindow second)
    {
        if (first.Handle == second.Handle || !IsWindow(first.Handle) || !IsWindow(second.Handle)) return false;
        if (!GetWindowRect(first.Handle, out var a) || !GetWindowRect(second.Handle, out var b)) return false;
        const uint flags = 0x0010 | 0x0004 | 0x0040;
        var firstMoved = SetWindowPos(first.Handle, 0, b.Left, b.Top, b.Right - b.Left, b.Bottom - b.Top, flags);
        if (!firstMoved) return false;
        if (SetWindowPos(second.Handle, 0, a.Left, a.Top, a.Right - a.Left, a.Bottom - a.Top, flags)) return true;
        _ = SetWindowPos(first.Handle, 0, a.Left, a.Top, a.Right - a.Left, a.Bottom - a.Top, flags);
        return false;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SetActiveWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool attach);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out WindowRect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(nint process, uint desiredAccess, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenInformation(nint token, int tokenInformationClass, nint tokenInformation, uint tokenInformationLength, out uint returnLength);
    [DllImport("advapi32.dll", EntryPoint = "ConvertSidToStringSidW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ConvertSidToStringSid(nint sid, out nint stringSid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint LocalFree(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
    [StructLayout(LayoutKind.Sequential)] private struct WindowRect { public int Left, Top, Right, Bottom; }
}
