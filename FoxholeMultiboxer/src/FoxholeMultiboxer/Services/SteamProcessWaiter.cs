using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;
public sealed class SteamProcessWaiter
{
    public async Task WaitAsync(
        GameAccount account,
        Func<GameAccount, bool> processIsRunning,
        TimeSpan timeout,
        IProgress<WorkflowProgress>? progress,
        CancellationToken cancellationToken,
        Func<GameAccount, bool>? confirmedErrorIsVisible = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        DateTime? readySince = null;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (confirmedErrorIsVisible?.Invoke(account) == true)
                throw new InvalidOperationException($"Steam for '{account.Label}' is showing the 'Steamwebhelper is not responding' dialog.");
            if (processIsRunning(account))
            {
                readySince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - readySince.Value >= TimeSpan.FromMilliseconds(500))
                {
                    progress?.Report(new WorkflowProgress(0, 0, account.Label, "Steam process stable; sign-in is not verified"));
                    return;
                }
            }
            else
            {
                readySince = null;
                progress?.Report(new WorkflowProgress(0, 0, account.Label, "Waiting for the account-owned Steam process"));
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
        throw new TimeoutException($"Steam did not start a process attributable to '{account.Label}' within {timeout.TotalSeconds:N0} seconds. Foxhole was not requested for this account.");
    }
}
