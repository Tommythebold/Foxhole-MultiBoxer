using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;
public sealed class SequentialLaunchWorkflow
{
    public async Task RunSequentialAsync(
        IReadOnlyList<GameAccount> accounts,
        int maxOpenGames,
        Func<GameAccount, CancellationToken, Task> launchSteam,
        Func<GameAccount, CancellationToken, Task> launchFoxhole,
        Func<IReadOnlyList<GameWindow>> scanWindows,
        Func<IReadOnlyList<GameAccount>, CancellationToken, Task>? closePassedSteam,
        bool closePassedAccounts,
        TimeSpan gameStartTimeout,
        IProgress<WorkflowProgress>? progress,
        CancellationToken cancellationToken,
        bool repeatSequence = false)
    {
        if (accounts.Count == 0) throw new ArgumentException("Select at least one account for the workflow.", nameof(accounts));
        if (maxOpenGames is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(maxOpenGames), "Sequential workflows support one to ten open Foxhole clients.");
        var steamStarted = new HashSet<Guid>();
        var activeGames = new Dictionary<uint, int>();
        var completedAccounts = 0;

        async Task CompleteClosedGamesAsync(IEnumerable<uint> pids)
        {
            foreach (var pid in pids)
            {
                if (!activeGames.Remove(pid, out var accountIndex)) continue;
                var finishedAccount = accounts[accountIndex];
                completedAccounts++;
                progress?.Report(new WorkflowProgress(completedAccounts, accounts.Count, finishedAccount.Label,
                    $"Foxhole closed ({activeGames.Count}/{maxOpenGames} open)"));
                if (closePassedAccounts && closePassedSteam is not null)
                {
                    progress?.Report(new WorkflowProgress(completedAccounts, accounts.Count, finishedAccount.Label, "Closing Steam for this closed account"));
                    await closePassedSteam([finishedAccount], cancellationToken);
                    steamStarted.Remove(finishedAccount.Id);
                }
            }
        }

        var index = 0;
        var cycle = 1;
        while (index < accounts.Count || repeatSequence)
        {
            if (index >= accounts.Count)
            {
                if (!repeatSequence) break;
                index = 0;
                cycle++;
                progress?.Report(new WorkflowProgress(completedAccounts, accounts.Count, accounts[0].Label, $"Cycle {cycle}: returning to the start account"));
            }
            cancellationToken.ThrowIfCancellationRequested();
            var account = accounts[index];

            while (activeGames.Count >= maxOpenGames || activeGames.Values.Contains(index))
            {
                var openCount = activeGames.Count;
                var needsSlot = activeGames.Count >= maxOpenGames;
                progress?.Report(new WorkflowProgress(completedAccounts, accounts.Count, account.Label,
                    !needsSlot && activeGames.Values.Contains(index)
                        ? $"Waiting for this account's existing Foxhole window ({openCount}/{maxOpenGames} clients open)"
                        : $"Waiting for a slot ({openCount}/{maxOpenGames} Foxhole clients open)"));
                var pidsToWait = !needsSlot && activeGames.Values.Contains(index)
                    ? activeGames.Where(pair => pair.Value == index).Select(pair => pair.Key)
                    : activeGames.Keys;
                var closedPids = await WaitForClosedPidsAsync(pidsToWait, scanWindows, cancellationToken);
                await CompleteClosedGamesAsync(closedPids);
            }

            var preloadEnd = Math.Min(accounts.Count, index + 3);
            for (var preloadIndex = index; preloadIndex < preloadEnd; preloadIndex++)
            {
                var queuedAccount = accounts[preloadIndex];
                if (!steamStarted.Add(queuedAccount.Id)) continue;
                progress?.Report(new WorkflowProgress(index, accounts.Count, queuedAccount.Label,
                    preloadIndex == index ? "Starting Steam" : $"Preloading Steam ({preloadIndex - index} ahead)"));
                await launchSteam(queuedAccount, cancellationToken);
            }

            var knownWindows = await ScanWindowsAsync(scanWindows, cancellationToken);
            var knownPids = knownWindows.Select(window => window.ProcessId).ToHashSet();
            var alreadyOpen = knownWindows.Where(window => window.AccountId == account.Id).Select(window => window.ProcessId).Distinct().ToArray();
            if (alreadyOpen.Length > 0)
            {
                foreach (var pid in alreadyOpen) activeGames[pid] = index;
                progress?.Report(new WorkflowProgress(completedAccounts, accounts.Count, account.Label,
                    $"Foxhole already open ({activeGames.Count}/{maxOpenGames} at once)"));
                index++;
                continue;
            }
            progress?.Report(new WorkflowProgress(index, accounts.Count, account.Label, "Launching Foxhole"));
            await launchFoxhole(account, cancellationToken);
            progress?.Report(new WorkflowProgress(index, accounts.Count, account.Label, "Waiting for a new Foxhole window"));
            var deadline = DateTime.UtcNow + gameStartTimeout;
            HashSet<uint>? gamePids = null;
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var started = (await ScanWindowsAsync(scanWindows, cancellationToken))
                    .Where(window => window.AccountId == account.Id && !knownPids.Contains(window.ProcessId))
                    .Select(window => window.ProcessId).ToHashSet();
                if (started.Count > 0)
                {
                    gamePids = started;
                    break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            }
            if (gamePids is null)
                throw new TimeoutException($"Timed out waiting for a new Foxhole window for '{account.Label}' after {gameStartTimeout.TotalSeconds:N0} seconds.");

            foreach (var pid in gamePids) activeGames[pid] = index;
            progress?.Report(new WorkflowProgress(completedAccounts, accounts.Count, account.Label,
                $"Foxhole open ({activeGames.Count}/{maxOpenGames} at once)"));
            index++;
        }

        while (activeGames.Count > 0)
        {
            var closedPids = await WaitForClosedPidsAsync(activeGames.Keys, scanWindows, cancellationToken);
            await CompleteClosedGamesAsync(closedPids);
        }
        progress?.Report(new WorkflowProgress(accounts.Count, accounts.Count, accounts[^1].Label, "Sequential cycle complete"));
    }

    private static async Task<uint[]> WaitForClosedPidsAsync(IEnumerable<uint> activePids,
        Func<IReadOnlyList<GameWindow>> scanWindows, CancellationToken cancellationToken)
    {
        var tracked = activePids.ToArray();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var openPids = (await ScanWindowsAsync(scanWindows, cancellationToken)).Select(window => window.ProcessId).ToHashSet();
            var closed = tracked.Where(pid => !openPids.Contains(pid)).ToArray();
            if (closed.Length > 0) return closed;
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }

public async Task RunAsync(
        IReadOnlyList<GameAccount> accounts,
        Func<GameAccount, CancellationToken, Task> launchFoxhole,
        Func<IReadOnlyList<GameWindow>> scanWindows,
        TimeSpan perAccountTimeout,
        IProgress<WorkflowProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (accounts.Count == 0) throw new ArgumentException("Select at least one account for the workflow.", nameof(accounts));
        for (var index = 0; index < accounts.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var account = accounts[index];
            var knownPids = (await ScanWindowsAsync(scanWindows, cancellationToken)).Select(window => window.ProcessId).ToHashSet();
            progress?.Report(new WorkflowProgress(index, accounts.Count, account.Label, "Launching Foxhole"));
            await launchFoxhole(account, cancellationToken);
            progress?.Report(new WorkflowProgress(index, accounts.Count, account.Label, "Waiting for a new Foxhole window"));
            var deadline = DateTime.UtcNow + perAccountTimeout;
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((await ScanWindowsAsync(scanWindows, cancellationToken)).Any(window => !knownPids.Contains(window.ProcessId)))
                {
                    progress?.Report(new WorkflowProgress(index + 1, accounts.Count, account.Label, "Foxhole window detected"));
                    break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            }
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Timed out waiting for a new Foxhole window for '{account.Label}' after {perAccountTimeout.TotalSeconds:N0} seconds.");
        }
    }

    private static Task<IReadOnlyList<GameWindow>> ScanWindowsAsync(
        Func<IReadOnlyList<GameWindow>> scanWindows, CancellationToken cancellationToken) =>
        Task.Run(scanWindows, cancellationToken);
}
