using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public sealed record SteamShutdownResult(int Closed, IReadOnlyList<string> Issues);
public sealed record SteamExitResult(int Exited, IReadOnlyList<string> Issues);
public sealed class SteamShutdownService
{
    internal static bool CanCloseAccount(GameAccount account) =>
        account.Backend == LaunchBackend.DesktopWindowsUser ||
        !account.IsMain && account.Backend == LaunchBackend.NativeWindowsUser;

    internal static bool MatchesIsolatedNativeIdentity(GameAccount account, string? accountSid, string? currentSid,
        string? ownerSid, string? actualPath, string expectedPath) =>
        account.Backend == LaunchBackend.NativeWindowsUser && CanCloseAccount(account) &&
        !string.IsNullOrWhiteSpace(accountSid) && !string.IsNullOrWhiteSpace(currentSid) &&
        !string.Equals(accountSid, currentSid, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(accountSid, ownerSid, StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(actualPath) && string.Equals(actualPath, expectedPath, StringComparison.OrdinalIgnoreCase);

    public async Task<SteamShutdownResult> CloseSelectedAsync(IReadOnlyList<GameAccount> accounts, IReadOnlySet<Guid> selectedIds)
    {
        var issues = accounts.Where(account => selectedIds.Contains(account.Id) && !CanCloseAccount(account))
            .Select(account => $"{account.Label}: main Steam is protected.").ToList();
        var selected = accounts.Where(account => selectedIds.Contains(account.Id) && CanCloseAccount(account))
            .Select(account => account.Id).ToHashSet();
        if (selected.Count == 0) return new(0, issues);

        var targets = SteamWindowManager.FindSteamWindowTargets(accounts)
            .Where(target => selected.Contains(target.AccountId))
            .DistinctBy(target => target.Handle).ToArray();
        foreach (var id in selected.Except(targets.Select(target => target.AccountId)))
            issues.Add($"{accounts.First(account => account.Id == id).Label}: no visible Steam window could be safely associated with this account.");

        var requested = new List<SteamWindowTarget>();
        foreach (var target in targets)
        {
            if (SteamWindowManager.RequestGracefulClose(target, accounts)) requested.Add(target);
            else issues.Add($"{target.AccountLabel}: ownership could not be verified; Steam was left open.");
        }

        var deadline = DateTime.UtcNow.AddSeconds(10);
        var remaining = requested.ToList();
        while (remaining.Count > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(250);
            remaining.RemoveAll(target => !SteamWindowManager.IsSteamWindowVisible(target.Handle));
        }
        foreach (var target in remaining)
            issues.Add($"{target.AccountLabel}: the Steam window did not respond to its normal close request. No force close was attempted.");
        var remainingHandles = remaining.Select(target => target.Handle).ToHashSet();
        var closedAccounts = requested.GroupBy(target => target.AccountId)
            .Count(group => group.All(target => !remainingHandles.Contains(target.Handle)));
        return new(closedAccounts, issues);
    }

    public async Task<SteamExitResult> ExitSelectedAsync(IReadOnlyList<GameAccount> accounts, GameAccount account,
        string? desktopSteamPath = null, bool includeMainAccount = false)
    {
        if (!includeMainAccount && !CanCloseAccount(account)) return new(0, [$"{account.Label}: main Steam is protected."]);
        if (account.Backend == LaunchBackend.DesktopWindowsUser)
            return await ExitDesktopSteamAsync(accounts, account, desktopSteamPath);
        var targets = SteamWindowManager.FindSteamProcesses(accounts)
            .Where(target => target.AccountId == account.Id).ToArray();
        if (targets.Length == 0) return new(0, []);

        new NativeWindowsUserLauncher().ExitAccountSteamClient(account);
        await Task.CompletedTask;
        return new(1, []);
    }

    public async Task<SteamExitResult> ExitConfirmedUnresponsiveAsync(IReadOnlyList<GameAccount> accounts,
        GameAccount account, string? desktopSteamPath)
    {
        if (account.Backend == LaunchBackend.NativeWindowsUser)
            return await ExitSelectedAsync(accounts, account, desktopSteamPath, includeMainAccount: true);
        if (account.Backend != LaunchBackend.DesktopWindowsUser || string.IsNullOrWhiteSpace(desktopSteamPath) ||
            !File.Exists(desktopSteamPath)) return new(0, [$"{account.Label}: the Steam installation could not be verified."]);

        try
        {
            var accountSid = WindowDiscovery.GetAccountSid(account);
            var currentSid = WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrWhiteSpace(accountSid) || !string.Equals(accountSid, currentSid, StringComparison.OrdinalIgnoreCase) ||
                accounts.Count(other => string.Equals(WindowDiscovery.GetAccountSid(other), accountSid, StringComparison.OrdinalIgnoreCase)) != 1)
                return new(0, [$"{account.Label}: the Windows account identity is ambiguous or does not match the current user."]);

            var expectedSteam = Path.GetFullPath(desktopSteamPath);
            var expectedHelper = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(expectedSteam)!, "bin", "cef", "cef.win64", "steamwebhelper.exe"));
            var targets = new List<Process>();
            foreach (var name in new[] { "steam", "steamwebhelper" })
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    var keep = false;
                    try
                    {
                        var ownerSid = WindowDiscovery.GetProcessOwnerSid(checked((uint)process.Id));
                        var imagePath = NativeWindowsUserLauncher.GetProcessImagePath(process.Id);
                        var expectedPath = name.Equals("steam", StringComparison.OrdinalIgnoreCase) ? expectedSteam : expectedHelper;
                        if (string.Equals(ownerSid, accountSid, StringComparison.OrdinalIgnoreCase) && imagePath is not null &&
                            string.Equals(Path.GetFullPath(imagePath), expectedPath, StringComparison.OrdinalIgnoreCase))
                        {
                            targets.Add(process);
                            keep = true;
                        }
                    }
                    finally { if (!keep) process.Dispose(); }
                }
            }
            if (!targets.Any(process => process.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var process in targets) process.Dispose();
                return new(0, [$"{account.Label}: the matching Steam client could not be verified."]);
            }

            try
            {
                foreach (var process in targets)
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { }
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline && targets.Any(process => !process.HasExited)) await Task.Delay(200);
                return targets.Any(process => !process.HasExited)
                    ? new(0, [$"{account.Label}: some verified Steam processes did not exit."])
                    : new(1, []);
            }
            finally { foreach (var process in targets) process.Dispose(); }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IdentityNotMappedException or
                                   System.ComponentModel.Win32Exception or IOException or SecurityException or UnauthorizedAccessException)
        {
            return new(0, [$"{account.Label}: Steam could not be safely exited: {ex.Message}"]);
        }
    }

    public async Task<IReadOnlyList<SteamExitResult>> ExitAllAsync(IReadOnlyList<GameAccount> accounts, string? desktopSteamPath = null)
    {
        var exits = accounts.Select(account => Task.Run(() => ExitSelectedAsync(accounts, account, desktopSteamPath, includeMainAccount: true)));
        return await Task.WhenAll(exits);
    }

    private static async Task<SteamExitResult> ExitDesktopSteamAsync(IReadOnlyList<GameAccount> accounts,
        GameAccount account, string? steamPath)
    {
        if (string.IsNullOrWhiteSpace(steamPath) || !File.Exists(steamPath))
            return new(0, [$"{account.Label}: the configured desktop Steam executable was not found."]);
        var accountSid = WindowDiscovery.GetAccountSid(account);
        var currentSid = WindowsIdentity.GetCurrent().User?.Value;
        if (string.IsNullOrWhiteSpace(accountSid) || !string.Equals(accountSid, currentSid, StringComparison.OrdinalIgnoreCase))
            return new(0, [$"{account.Label}: the desktop Steam identity does not match the current Windows user."]);

        var expectedPath = Path.GetFullPath(steamPath);
        var targets = SteamWindowManager.FindSteamProcesses(accounts)
            .Where(target => target.AccountId == account.Id)
            .Where(target => NativeWindowsUserLauncher.GetProcessImagePath(target.ProcessId) is { } path &&
                string.Equals(Path.GetFullPath(path), expectedPath, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (targets.Length == 0) return new(0, []);

        try
        {
            using var request = Process.Start(new ProcessStartInfo(expectedPath, "-shutdown")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(expectedPath)!
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return new(0, [$"{account.Label}: Steam's normal exit request failed: {ex.Message}"]);
        }

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && targets.Any(target => IsProcessRunning(target.ProcessId))) await Task.Delay(200);
        return targets.Any(target => IsProcessRunning(target.ProcessId))
            ? new(0, [$"{account.Label}: Steam did not exit after its normal shutdown request."])
            : new(1, []);
    }

    private static bool IsProcessRunning(int processId)
    {
        try { using var process = Process.GetProcessById(processId); return !process.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

}
