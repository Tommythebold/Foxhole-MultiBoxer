using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;
using Xunit;

namespace FoxholeMultiboxer.Tests;

public sealed class WorkflowAndPreviewPersistenceTests
{
    [Fact]
    public async Task Configuration_store_round_trips_preview_geometry_and_workflow_favorites()
    {
        var path = Path.Combine(Path.GetTempPath(), "FoxholeMultiboxerTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigurationStore(path);
            var workflow = new WorkflowPreset { Name = "Rotate", AccountIds = [Guid.NewGuid()], KeepOnline = true, MaxOnline = 3, CloseFoxhole = true, CloseSteam = true };
            var preset = new PreviewLayoutPreset
            {
                Name = "Cinematic",
                Opacity = 196,
                Slots = [new NormalizedPreviewBounds { X = 0.15, Y = 0.2, Width = 0.4, Height = 0.5, Enabled = false }]
            };
            var account = new GameAccount { Id = workflow.AccountIds[0], Name = "Native", WindowsUserName = "User", WindowsUserSid = "S-1-5-21-1", ManagedWindowsAccount = true };
            var config = new AppConfiguration
            {
                Accounts = [account],
                PreviewSettings = new PreviewLayoutPreset
                {
                    MonitorDevice = "DISPLAY2", Snap = false, MoveTogether = true, ResizeTogether = true,
                    Width = 480, Slots = [new NormalizedPreviewBounds { Opacity = 140, X = 0.2 }]
                },
                WorkflowPresets = [workflow],
                WorkflowFavorites = [workflow.Id, null, null, null, null, null, null, null],
                KeepOnlineRecovery = new KeepOnlineRecovery { WorkflowId = workflow.Id, AccountIds = workflow.AccountIds.ToList(), MaxOnline = 2 },
                PreviewLayouts = [preset],
                PreviewTimerMinutes = new Dictionary<string, int> { [$"account:{account.Id:N}"] = 12 },
                Overlays = new OverlayOptions { ShowGameIdentity = true, ShowStatus = true, FlashOnFocus = true, FontSize = 22, VerticalPosition = "Bottom" }
            };

            await store.SaveAsync(config);
            var loaded = await store.LoadAsync();

            Assert.Equal(account.Id, Assert.Single(loaded.Accounts).Id);
            Assert.Equal(account.WindowsUserSid, loaded.Accounts[0].WindowsUserSid);
            Assert.True(loaded.Accounts[0].ManagedWindowsAccount);
            Assert.Equal(LaunchBackend.NativeWindowsUser, loaded.Accounts[0].Backend);
            Assert.Equal("DISPLAY2", loaded.PreviewSettings.MonitorDevice);
            Assert.False(loaded.PreviewSettings.Snap);
            Assert.True(loaded.PreviewSettings.MoveTogether);
            Assert.True(loaded.PreviewSettings.ResizeTogether);
            Assert.Equal(480, loaded.PreviewSettings.Width);
            Assert.Equal(140, Assert.Single(loaded.PreviewSettings.Slots).Opacity);
            Assert.Single(loaded.PreviewLayouts);
            Assert.Equal(0.15, loaded.PreviewLayouts[0].Slots[0].X, 3);
            Assert.Equal(0.5, loaded.PreviewLayouts[0].Slots[0].Height, 3);
            Assert.False(loaded.PreviewLayouts[0].Slots[0].Enabled);
            Assert.Equal(196, loaded.PreviewLayouts[0].Opacity);
            Assert.Equal(12, loaded.PreviewTimerMinutes[$"account:{account.Id:N}"]);
            Assert.Single(loaded.WorkflowPresets);
            Assert.True(loaded.WorkflowPresets[0].KeepOnline);
            Assert.True(loaded.WorkflowPresets[0].CloseFoxhole);
            Assert.True(loaded.WorkflowPresets[0].CloseSteam);
            Assert.Equal(3, loaded.WorkflowPresets[0].MaxOnline);
            Assert.Equal(workflow.Id, loaded.WorkflowFavorites[0]);
            Assert.Equal(workflow.Id, loaded.KeepOnlineRecovery!.WorkflowId);
            Assert.Equal(workflow.AccountIds, loaded.KeepOnlineRecovery.AccountIds);
            Assert.Equal(2, loaded.KeepOnlineRecovery.MaxOnline);
            Assert.True(loaded.Overlays.ShowGameIdentity);
            Assert.True(loaded.Overlays.FlashOnFocus);
            Assert.Equal(22, loaded.Overlays.FontSize);
            Assert.Equal("Bottom", loaded.Overlays.VerticalPosition);
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task Keep_online_workflow_adopts_attributed_existing_windows_without_duplicate_launches()
    {
        var account = new GameAccount { Name = "Alpha" };
        var existingWindow = new GameWindow((nint)100, 100, "War-Win64-Shipping", "Foxhole", false, account.Label, account.Id);
        var stayingOnline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = 0;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var progress = new InlineProgress<WorkflowProgress>(state =>
        {
            if (state.Status.Contains("Keeping clients online", StringComparison.Ordinal)) stayingOnline.TrySetResult();
        });

        var run = new KeepOnlineWorkflow().RunAsync([account], 1, (_, _) =>
        {
            Interlocked.Increment(ref launches);
            return Task.CompletedTask;
        }, () => [existingWindow], progress, cancellation.Token);
        try
        {
            await stayingOnline.Task.WaitAsync(cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run);
            Assert.Equal(0, launches);
        }
        finally
        {
            cancellation.Cancel();
            try { await run; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void Keep_online_launch_retry_backoff_is_bounded_and_exponential()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), KeepOnlineWorkflow.GetLaunchRetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(4), KeepOnlineWorkflow.GetLaunchRetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(30), KeepOnlineWorkflow.GetLaunchRetryDelay(10));
    }

    [Fact]
    public async Task Keep_online_workflow_rotates_after_a_tracked_window_closes_and_cancels_cleanly()
    {
        var accounts = new[]
        {
            new GameAccount { Name = "Alpha" },
            new GameAccount { Name = "Bravo" }
        };
        var windows = new List<GameWindow>();
        var launches = new List<Guid>();
        var firstDetected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextPid = 100u;
        var service = new KeepOnlineWorkflow();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var progress = new InlineProgress<WorkflowProgress>(state =>
        {
            if (state.Status.StartsWith("Window detected", StringComparison.Ordinal))
            {
                if (state.CompletedAccounts == 1) firstDetected.TrySetResult();
                if (state.CompletedAccounts >= 1 && launches.Count >= 2) secondLaunch.TrySetResult();
            }
        });
        var run = service.RunAsync(accounts, 1, (account, token) =>
        {
            token.ThrowIfCancellationRequested();
            launches.Add(account.Id);
            windows.Add(new GameWindow((nint)nextPid, nextPid++, "MockFoxhole", "Foxhole", false));
            return Task.CompletedTask;
        }, () => windows.ToArray(), progress, cancellation.Token);

        try
        {
            await firstDetected.Task.WaitAsync(cancellation.Token);
            windows.Clear();
            await secondLaunch.Task.WaitAsync(cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run);
            Assert.Equal(new[] { accounts[0].Id, accounts[1].Id }, launches);
        }
        finally
        {
            cancellation.Cancel();
            try { await run; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Steam_process_waiter_reports_process_presence_without_calling_it_signed_in()
    {
        var account = new GameAccount { Name = "Native account" };
        var states = new List<string>();
        var progress = new InlineProgress<WorkflowProgress>(state => states.Add(state.Status));

        await new SteamProcessWaiter().WaitAsync(account, _ => true, TimeSpan.FromSeconds(1), progress, CancellationToken.None);

        Assert.Contains(states, state => state.Contains("sign-in is not verified", StringComparison.OrdinalIgnoreCase));
        await Assert.ThrowsAsync<TimeoutException>(() => new SteamProcessWaiter().WaitAsync(account, _ => false, TimeSpan.Zero, null, CancellationToken.None));
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
