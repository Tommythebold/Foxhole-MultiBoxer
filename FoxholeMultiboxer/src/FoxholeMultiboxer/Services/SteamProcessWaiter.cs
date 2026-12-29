using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;
public sealed class SteamProcessWaiter
{
    public async Task WaitAsync(
        GameAccount account,
        Func<GameAccount, bool> processIsRunning,
        TimeSpan timeout,
        IProgress<WorkflowProgress>? progress,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (processIsRunning(account))
            {
                progress?.Report(new WorkflowProgress(0, 0, account.Label, "Steam process detected; sign-in is not verified"));
                return;
            }
            progress?.Report(new WorkflowProgress(0, 0, account.Label, "Waiting for the account-owned Steam process"));
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
        throw new TimeoutException($"Steam did not start a process attributable to '{account.Label}' within {timeout.TotalSeconds:N0} seconds. Foxhole was not requested for this account.");
    }
}
