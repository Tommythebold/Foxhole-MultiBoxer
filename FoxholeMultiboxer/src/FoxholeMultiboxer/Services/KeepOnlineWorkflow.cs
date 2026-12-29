using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;
public sealed class KeepOnlineWorkflow
{
    private const int MaxLaunchAttempts = 3;

    public async Task RunAsync(
        IReadOnlyList<GameAccount> accounts,
        int maxOnline,
        Func<GameAccount, CancellationToken, Task> launchFoxhole,
        Func<IReadOnlyList<GameWindow>> scanWindows,
        IProgress<WorkflowProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (accounts.Count == 0) throw new ArgumentException("Select at least one account for keep-online rotation.", nameof(accounts));
        maxOnline = Math.Clamp(maxOnline, 1, Math.Min(10, accounts.Count));
        var accountIds = accounts.Select(account => account.Id).ToHashSet();
        var ownedWindows = new Dictionary<uint, Guid>();
        foreach (var window in scanWindows().Where(window => window.AccountId is Guid accountId && accountIds.Contains(accountId))
                     .OrderBy(window => window.ProcessId).Take(maxOnline))
            ownedWindows.TryAdd(window.ProcessId, window.AccountId!.Value);
        var nextAccount = 0;
        var launchOrdinal = 0;

        async Task LaunchAndTrackAsync()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var activeAccounts = ownedWindows.Values.ToHashSet();
            var availableAccount = Enumerable.Range(0, accounts.Count)
                .Select(offset => (nextAccount + offset) % accounts.Count)
                .FirstOrDefault(index => !activeAccounts.Contains(accounts[index].Id), -1);
            var accountIndex = availableAccount >= 0 ? availableAccount : nextAccount % accounts.Count;
            nextAccount = (accountIndex + 1) % accounts.Count;
            var account = accounts[accountIndex];
            var before = scanWindows().Select(window => window.ProcessId).ToHashSet();
            progress?.Report(new WorkflowProgress(ownedWindows.Count, maxOnline, account.Label, "Launching replacement Foxhole client"));
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await launchFoxhole(account, cancellationToken);
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (attempt < MaxLaunchAttempts)
                {
                    var delay = GetLaunchRetryDelay(attempt);
                    progress?.Report(new WorkflowProgress(ownedWindows.Count, maxOnline, account.Label, $"Launch failed ({ex.Message}); retry {attempt + 1}/{MaxLaunchAttempts} after {delay.TotalSeconds:0}s"));
                    await Task.Delay(delay, cancellationToken);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Launching Foxhole for '{account.Label}' failed {MaxLaunchAttempts} times. The workflow stopped after bounded retries.", ex);
                }
            }
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(2);
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var newWindow = scanWindows().FirstOrDefault(window => !before.Contains(window.ProcessId) && !ownedWindows.ContainsKey(window.ProcessId));
                var newPid = newWindow?.ProcessId;
                if (newPid is uint pid && pid != 0)
                {
                    ownedWindows[pid] = account.Id;
                    launchOrdinal++;
                    progress?.Report(new WorkflowProgress(ownedWindows.Count, maxOnline, account.Label, $"Window detected (rotation {launchOrdinal})"));
                    return;
                }
                await Task.Delay(500, cancellationToken);
            }
            throw new TimeoutException($"Timed out waiting for a new Foxhole window for '{account.Label}'. The keep-online workflow stopped.");
        }

        if (ownedWindows.Count > 0)
            progress?.Report(new WorkflowProgress(ownedWindows.Count, maxOnline, "Recovered clients", $"Adopted {ownedWindows.Count} existing client window(s); only the remaining slots will launch"));
        while (ownedWindows.Count < maxOnline) await LaunchAndTrackAsync();
        progress?.Report(new WorkflowProgress(ownedWindows.Count, maxOnline, "All accounts", "Keeping clients online; cancel to stop rotation"));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var alive = scanWindows().Select(window => window.ProcessId).ToHashSet();
            foreach (var pid in ownedWindows.Keys.Where(pid => !alive.Contains(pid)).ToArray()) ownedWindows.Remove(pid);
            if (ownedWindows.Count < maxOnline)
            {
                await Task.Delay(800, cancellationToken);
                var afterSettle = scanWindows().Select(window => window.ProcessId).ToHashSet();
                foreach (var pid in ownedWindows.Keys.Where(pid => !afterSettle.Contains(pid)).ToArray()) ownedWindows.Remove(pid);
                if (ownedWindows.Count < maxOnline) await LaunchAndTrackAsync();
            }
            else
            {
                await Task.Delay(1000, cancellationToken);
            }
        }
    }

    internal static TimeSpan GetLaunchRetryDelay(int failedAttempt) =>
        TimeSpan.FromSeconds(Math.Clamp(2 * (1 << Math.Clamp(failedAttempt - 1, 0, 4)), 2, 30));
}
