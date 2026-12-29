using System.IO;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public sealed record StoragePortfolioEntry(
    string Category,
    string Label,
    string? Path,
    long AllocatedBytes,
    int FilesMeasured,
    int ReparsePointsSkipped,
    int DuplicateHardLinksSkipped,
    int Errors,
    string? Note);
public static class StoragePortfolioAnalyzer
{
    public static IReadOnlyList<StoragePortfolioEntry> Analyze(
        AppConfiguration configuration,
        IEnumerable<GameAccount> accounts,
        ManagedWindowsAccountService managedAccounts,
        IProgress<StorageScanProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool includeMachineLocations = true)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(managedAccounts);

        var accountList = accounts.ToArray();
        var entries = new List<StoragePortfolioEntry>();
        var identities = new HashSet<(uint Volume, uint High, uint Low)>();
        var sharedRoots = new List<(string Label, string Path)>();
        var managerData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FoxholeMultiboxerV2");
        if (includeMachineLocations)
        {
            if (Directory.Exists(managerData)) sharedRoots.Add(("Foxhole Multiboxer manager data", managerData));
            else entries.Add(new("Foxhole Multiboxer manager data", "MultiBoxer configuration, logs and settings backups", managerData, 0, 0, 0, 0, 0, "The manager data folder is not available."));
        }
        var steamRoot = ExeDirectory(configuration.SteamPath);
        var gameRoot = FoxholeInstallRoot(configuration.FoxholePath);

        if (steamRoot is not null && Directory.Exists(steamRoot)) sharedRoots.Add(("Shared Steam installation", steamRoot));
        else entries.Add(new("Shared installation", "Steam", steamRoot, 0, 0, 0, 0, 0, "The configured Steam executable folder is not available."));

        if (gameRoot is not null && Directory.Exists(gameRoot))
        {
            var alreadyIncluded = sharedRoots.Any(root => IsSameOrDescendant(gameRoot, root.Path));
            if (!alreadyIncluded) sharedRoots.Add(("Shared game installation", gameRoot));
            else entries.Add(new("Shared installation", "Foxhole", gameRoot, 0, 0, 0, 0, 0, "Included in the shared Steam installation measurement above."));
        }
        else entries.Add(new("Shared installation", "Foxhole", gameRoot, 0, 0, 0, 0, 0, "The configured Foxhole installation folder is not available."));

        foreach (var account in accountList.Where(account => account.ManagedWindowsAccount))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ManagedAccountRemovalPlan plan;
            try { plan = managedAccounts.Inspect(account, includeProfileSize: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
            {
                entries.Add(new("Managed profile", account.Label, null, 0, 0, 0, 0, 1, $"Could not verify the managed profile: {ex.Message}"));
                continue;
            }
            if (!plan.IsOwned)
            {
                entries.Add(new("Managed profile", account.Label, null, 0, 0, 0, 0, 0, plan.BlockReason ?? "Foxhole Multiboxer could not verify this account's ownership."));
                continue;
            }
            var profileActive = plan.BlockReason == "Close these processes before removal."
                || plan.BlockReason?.StartsWith("This user's profile is currently loaded.", StringComparison.Ordinal) == true;
            if (plan.BlockReason is not null && !profileActive)
            {
                entries.Add(new("Managed profile", account.Label, plan.ProfilePath, 0, 0, 0, 0, 0, $"Skipped while profile safety checks report: {plan.BlockReason}"));
                continue;
            }
            if (plan.ProfilePath is null || !Directory.Exists(plan.ProfilePath))
            {
                entries.Add(new("Managed profile", account.Label, plan.ProfilePath, 0, 0, 0, 0, 0, "No local profile folder has been created."));
                continue;
            }

            var note = profileActive ? "Profile is active; files may change during this read-only scan." : null;
            try { entries.Add(ToEntry("Managed profile", account.Label, plan.ProfilePath, StorageAnalyzer.Analyze(plan.ProfilePath, identities, progress, $"Profile: {account.Label}", cancellationToken), note)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { entries.Add(new("Managed profile", account.Label, plan.ProfilePath, 0, 0, 0, 0, 1, ex.Message)); }
        }

foreach (var root in sharedRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { entries.Add(ToEntry(root.Label, root.Label, root.Path, StorageAnalyzer.Analyze(root.Path, identities, progress, root.Label, cancellationToken), null)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { entries.Add(new(root.Label, root.Label, root.Path, 0, 0, 0, 0, 1, ex.Message)); }
        }

        return entries;
    }

    private static StoragePortfolioEntry ToEntry(string category, string label, string path, StorageAnalysis analysis, string? note) =>
        new(category, label, path, analysis.AllocatedBytes, analysis.FilesMeasured, analysis.ReparsePointsSkipped, analysis.DuplicateHardLinksSkipped, analysis.Errors, note);

    private static string? ExeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetDirectoryName(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static string? FoxholeInstallRoot(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;
        try
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(executablePath))!);
            for (var current = directory; current is not null; current = current.Parent)
                if (current.Name.Equals("Foxhole", StringComparison.OrdinalIgnoreCase)) return current.FullName;
            return directory.FullName;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static bool IsSameOrDescendant(string path, string root)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = fullRoot + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
