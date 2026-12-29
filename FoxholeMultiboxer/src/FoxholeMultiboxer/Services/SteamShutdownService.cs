using System.Diagnostics;
using System.IO;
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
        string? desktopSteamPath = null)
    {
        if (!CanCloseAccount(account)) return new(0, [$"{account.Label}: main Steam is protected."]);
        if (account.Backend == LaunchBackend.DesktopWindowsUser)
            return await ExitDesktopSteamAsync(accounts, account, desktopSteamPath);
        var targets = SteamWindowManager.FindSteamProcesses(accounts)
            .Where(target => target.AccountId == account.Id).ToArray();
        if (targets.Length == 0) return new(0, []);

        new NativeWindowsUserLauncher().ExitAccountSteamClient(account);
        await Task.CompletedTask;
        return new(1, []);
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
