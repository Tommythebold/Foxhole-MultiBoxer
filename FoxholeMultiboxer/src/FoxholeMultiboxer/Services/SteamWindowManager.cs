using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Text;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public sealed record SteamWindowVisibilityResult(int MatchedWindows, int ChangedWindows, bool Minimized);
public sealed record SteamProcessTarget(int ProcessId, string AccountLabel, Guid AccountId, string OwnerSid, string WindowTitle);
public sealed record SteamWindowTarget(nint Handle, int ProcessId, string ProcessName, string AccountLabel, Guid AccountId, string OwnerSid, string WindowTitle);
public static class SteamWindowManager
{
    private delegate bool EnumWindowsCallback(nint hwnd, nint data);
    public static bool IsWindowOpen(nint handle) => IsWindow(handle);
    public static bool IsSteamWindowVisible(nint handle) => IsWindow(handle) && IsWindowVisible(handle);

    public static IReadOnlyList<nint> FindSelectedSteamWindows(IEnumerable<GameAccount> accounts)
    {
        var allAccounts = accounts.ToArray();
        var selectedIds = allAccounts.Where(account => account.Selected).Select(account => account.Id).ToHashSet();
        return FindSteamUiTargets(allAccounts)
            .Where(target => selectedIds.Contains(target.AccountId))
            .Select(target => target.Handle)
            .ToArray();
    }

    public static int RestoreAccountSteamWindows(GameAccount account, IEnumerable<GameAccount> accounts)
    {
        var allAccounts = accounts.ToArray();
        var changed = 0;
        foreach (var target in FindSteamUiTargets(allAccounts).Where(target => target.AccountId == account.Id))
        {
            if (!IsWindow(target.Handle)) continue;
            ShowWindow(target.Handle, 9);
            changed++;
        }
        return changed;
    }

    public static int MinimizeAccountSteamWindows(GameAccount account, IEnumerable<GameAccount> accounts)
    {
        var allAccounts = accounts.ToArray();
        var changed = 0;
        foreach (var target in FindSteamUiTargets(allAccounts).Where(target => target.AccountId == account.Id && IsWindowVisible(target.Handle)))
        {
            if (!IsWindow(target.Handle)) continue;

if (PostMessage(target.Handle, 0x0010, 0, 0)) changed++;
        }
        return changed;
    }

    public static SteamWindowVisibilityResult Toggle(IEnumerable<GameAccount> accounts)
    {
        var windows = FindSelectedSteamWindows(accounts);
        if (windows.Count == 0) return new SteamWindowVisibilityResult(0, 0, false);
        var minimize = windows.Any(IsWindowVisible) && windows.Any(hwnd => !IsIconic(hwnd));
        var changed = 0;
        foreach (var hwnd in windows)
        {
            if (!IsWindow(hwnd)) continue;
            if (minimize) PostMessage(hwnd, 0x0010, 0, 0);
            else ShowWindow(hwnd, 9);
            changed++;
        }
        return new SteamWindowVisibilityResult(windows.Count, changed, minimize);
    }
    public static IReadOnlyList<SteamProcessTarget> FindSteamProcesses(IEnumerable<GameAccount> accounts)
    {
        var allAccounts = accounts.ToArray();
        var unique = BuildUniqueSidMap(allAccounts);
        var result = new List<SteamProcessTarget>();
        foreach (var process in Process.GetProcessesByName("steam"))
        {
            using (process)
            {
                var pid = (uint)process.Id;
                var sid = WindowDiscovery.GetProcessOwnerSid(pid);
                if (sid is null || !unique.TryGetValue(sid, out var account)) continue;
                string title;
                try { title = process.MainWindowTitle; } catch (InvalidOperationException) { title = ""; }
                result.Add(new SteamProcessTarget(process.Id, account.Label, account.Id, sid, title));
            }
        }
        return result;
    }

    public static IReadOnlyList<SteamWindowTarget> FindSteamWindowTargets(IEnumerable<GameAccount> accounts)
    {
        var allAccounts = accounts.ToArray();
        return FindSteamUiTargets(allAccounts).Where(target => IsWindowVisible(target.Handle)).ToArray();
    }

    public static bool HasAccountSteamUiWindow(GameAccount account, IEnumerable<GameAccount> accounts) =>
        FindSteamUiTargets(accounts.ToArray()).Any(target => target.AccountId == account.Id);

    public static bool HasAccountUnresponsiveSteamUi(GameAccount account)
    {
        string? sid;
        try { sid = WindowDiscovery.GetAccountSid(account); }
        catch (Exception ex) when (ex is IdentityNotMappedException or ArgumentException or SecurityException) { return false; }
        if (string.IsNullOrWhiteSpace(sid)) return false;
        foreach (var process in Process.GetProcessesByName("steamwebhelper"))
        {
            using (process)
            {
                try
                {
                    if (!string.Equals(WindowDiscovery.GetProcessOwnerSid(checked((uint)process.Id)), sid, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!process.Responding || process.MainWindowTitle.Contains("not responding", StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { return true; }
                catch (System.ComponentModel.Win32Exception) { return true; }
            }
        }
        return false;
    }

    public static IReadOnlyList<GameAccount> FindAccountsWithConfirmedSteamWebHelperHangDialog(
        IEnumerable<GameAccount> accounts, string? desktopSteamPath)
    {
        var allAccounts = accounts.ToArray();
        var unique = BuildUniqueSidMap(allAccounts);
        if (unique.Count == 0) return [];
        var confirmed = new HashSet<Guid>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var length = GetWindowTextLength(hwnd);
            if (length == 0) return true;
            var title = new StringBuilder(Math.Clamp(length + 1, 2, 2048));
            _ = GetWindowText(hwnd, title, title.Capacity);
            if (!title.ToString().Contains("Steamwebhelper is not responding", StringComparison.OrdinalIgnoreCase)) return true;

            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return true;
            try
            {
                using var process = Process.GetProcessById(checked((int)pid));
                var processName = process.ProcessName;
                if (!processName.Equals("steam", StringComparison.OrdinalIgnoreCase) &&
                    !processName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase)) return true;
                var sid = WindowDiscovery.GetProcessOwnerSid(pid);
                if (sid is null || !unique.TryGetValue(sid, out var account)) return true;
                var imagePath = NativeWindowsUserLauncher.GetProcessImagePath(process.Id);
                if (!IsExpectedSteamProcessPath(account, processName, imagePath, desktopSteamPath)) return true;
                confirmed.Add(account.Id);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
            return true;
        }, 0);

        return allAccounts.Where(account => confirmed.Contains(account.Id)).ToArray();
    }

    public static bool IsAccountFoxholeRunningOrUnverifiable(GameAccount account, out string reason)
    {
        string? accountSid;
        try { accountSid = WindowDiscovery.GetAccountSid(account); }
        catch (Exception ex) when (ex is IdentityNotMappedException or ArgumentException or SecurityException)
        {
            reason = "the Windows account identity could not be verified";
            return true;
        }
        if (string.IsNullOrWhiteSpace(accountSid))
        {
            reason = "the Windows account identity could not be verified";
            return true;
        }

        foreach (var process in Process.GetProcessesByName("War-Win64-Shipping"))
        {
            using (process)
            {
                try
                {
                    if (process.HasExited) continue;
                    var ownerSid = WindowDiscovery.GetProcessOwnerSid(checked((uint)process.Id));
                    if (ownerSid is null)
                    {
                        reason = "a running Foxhole process has an unreadable owner, so Steam was left open";
                        return true;
                    }
                    if (string.Equals(ownerSid, accountSid, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = "Foxhole is still running";
                        return true;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or SecurityException)
                {
                    reason = "a Foxhole process could not be checked safely, so Steam was left open";
                    return true;
                }
            }
        }
        reason = "";
        return false;
    }

    private static bool IsExpectedSteamProcessPath(GameAccount account, string processName, string? imagePath, string? desktopSteamPath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return false;
        try
        {
            var expectedSteam = account.Backend == LaunchBackend.NativeWindowsUser
                ? Path.Combine(NativeSteamInstanceService.InstanceDirectory(account.Id), "steam.exe")
                : desktopSteamPath;
            if (string.IsNullOrWhiteSpace(expectedSteam)) return false;
            expectedSteam = Path.GetFullPath(expectedSteam);
            var expected = processName.Equals("steam", StringComparison.OrdinalIgnoreCase)
                ? expectedSteam
                : Path.Combine(Path.GetDirectoryName(expectedSteam)!, "bin", "cef", "cef.win64", "steamwebhelper.exe");
            return string.Equals(Path.GetFullPath(imagePath), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static IReadOnlyList<SteamWindowTarget> FindSteamUiTargets(IReadOnlyList<GameAccount> allAccounts)
    {
        var unique = BuildUniqueSidMap(allAccounts);
        if (unique.Count == 0) return [];
        var targets = new List<SteamWindowTarget>();
        EnumWindows((hwnd, _) =>
        {
            if (GetWindowTextLength(hwnd) == 0) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return true;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                if (!process.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase) &&
                    !process.ProcessName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase)) return true;
                var sid = WindowDiscovery.GetProcessOwnerSid(pid);
                if (sid is null || !unique.TryGetValue(sid, out var account)) return true;
                var title = new StringBuilder(Math.Clamp(GetWindowTextLength(hwnd) + 1, 2, 2048));
                _ = GetWindowText(hwnd, title, title.Capacity);
                targets.Add(new SteamWindowTarget(hwnd, (int)pid, process.ProcessName, account.Label, account.Id, sid, title.ToString()));
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return true;
        }, 0);

return targets.DistinctBy(target => target.Handle)
            .Where(target => IsSteamClientWindowTitle(target.WindowTitle))
            .GroupBy(target => target.AccountId)
            .Select(group => group
                .OrderByDescending(target => IsWindowVisible(target.Handle))
                .ThenBy(target => target.WindowTitle.Equals("Steam", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(target => target.ProcessName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .First())
            .ToArray();
    }

    private static bool IsSteamClientWindowTitle(string title) =>
        title.Equals("Steam", StringComparison.OrdinalIgnoreCase) ||
        title.StartsWith("Sign in to Steam", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("not responding", StringComparison.OrdinalIgnoreCase);
    internal static bool RequestGracefulClose(SteamWindowTarget target, IReadOnlyList<GameAccount> accounts)
    {
        var matches = accounts.Where(account => account.Id == target.AccountId).ToArray();
        if (matches.Length != 1 || !SteamShutdownService.CanCloseAccount(matches[0]) ||
            (!target.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase) &&
             !target.ProcessName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase)) || !IsWindow(target.Handle)) return false;
        var account = matches[0];
        GetWindowThreadProcessId(target.Handle, out var pid);
        if (pid != target.ProcessId) return false;
        try
        {
            using var process = Process.GetProcessById(target.ProcessId);
            if (!process.ProcessName.Equals(target.ProcessName, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(target.OwnerSid) ||
                !string.Equals(WindowDiscovery.GetProcessOwnerSid((uint)process.Id), target.OwnerSid, StringComparison.OrdinalIgnoreCase)) return false;
            var sid = WindowDiscovery.GetAccountSid(account);
            var currentSid = WindowsIdentity.GetCurrent().User?.Value;
            if (account.Backend == LaunchBackend.DesktopWindowsUser)
            {
                if (string.IsNullOrWhiteSpace(sid) || !string.Equals(sid, currentSid, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(sid, target.OwnerSid, StringComparison.OrdinalIgnoreCase) ||
                    accounts.Any(other => other.Id != account.Id && string.Equals(WindowDiscovery.GetAccountSid(other), sid, StringComparison.OrdinalIgnoreCase)))
                    return false;
                var desktopPath = NativeWindowsUserLauncher.GetProcessImagePath(process.Id);
                if (desktopPath is null || !Path.GetFileName(desktopPath).Equals("steam.exe", StringComparison.OrdinalIgnoreCase) &&
                    !Path.GetFileName(desktopPath).Equals("steamwebhelper.exe", StringComparison.OrdinalIgnoreCase)) return false;
                return PostMessage(target.Handle, 0x0010, 0, 0);
            }
            var instanceRoot = Path.GetFullPath(NativeSteamInstanceService.InstanceDirectory(account.Id));
            var expectedPath = Path.GetFullPath(Path.Combine(instanceRoot, "steam.exe"));
            var targetPath = NativeWindowsUserLauncher.GetProcessImagePath(process.Id);
            var verifiedSteamPath = target.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase)
                ? targetPath
                : GetVerifiedSteamPathForOwner(sid, currentSid, target.OwnerSid, expectedPath);
            var expectedTargetPath = target.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase)
                ? expectedPath
                : Path.GetFullPath(Path.Combine(instanceRoot, "bin", "cef", "cef.win64", "steamwebhelper.exe"));
            if (!SteamShutdownService.MatchesIsolatedNativeIdentity(account, sid, currentSid, target.OwnerSid,
                    verifiedSteamPath is null ? null : Path.GetFullPath(verifiedSteamPath), expectedPath) ||
                targetPath is null || !string.Equals(Path.GetFullPath(targetPath), expectedTargetPath, StringComparison.OrdinalIgnoreCase)) return false;

            if (accounts.Any(other => other.Id != account.Id && string.Equals(WindowDiscovery.GetAccountSid(other), sid, StringComparison.OrdinalIgnoreCase))) return false;
            return PostMessage(target.Handle, 0x0010, 0, 0);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (IdentityNotMappedException) { return false; }
        catch (SecurityException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
        catch (IOException) { return false; }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (BadImageFormatException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string? GetVerifiedSteamPathForOwner(string? accountSid, string? currentSid, string ownerSid, string expectedPath)
    {
        if (string.IsNullOrWhiteSpace(accountSid) || string.IsNullOrWhiteSpace(currentSid) ||
            string.Equals(accountSid, currentSid, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(accountSid, ownerSid, StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var steam in Process.GetProcessesByName("steam"))
        {
            using (steam)
            {
                if (!string.Equals(WindowDiscovery.GetProcessOwnerSid((uint)steam.Id), accountSid, StringComparison.OrdinalIgnoreCase)) continue;
                var path = NativeWindowsUserLauncher.GetProcessImagePath(steam.Id);
                if (path is not null && string.Equals(Path.GetFullPath(path), expectedPath, StringComparison.OrdinalIgnoreCase)) return path;
            }
        }
        return null;
    }

    private static Dictionary<string, GameAccount> BuildUniqueSidMap(IEnumerable<GameAccount> accounts)
    {
        var groups = new Dictionary<string, List<GameAccount>>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts)
        {
            try
            {
                var sid = WindowDiscovery.GetAccountSid(account);
                if (string.IsNullOrWhiteSpace(sid)) continue;
                if (!groups.TryGetValue(sid, out var group)) groups[sid] = group = [];
                group.Add(account);
            }
            catch (IdentityNotMappedException) { }
            catch (ArgumentException) { }
            catch (SecurityException) { }
        }
        return groups.Where(entry => entry.Value.Count == 1).ToDictionary(entry => entry.Key, entry => entry.Value[0], StringComparer.OrdinalIgnoreCase);
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, nint data);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);
}
