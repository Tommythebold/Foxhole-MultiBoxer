using FoxholeMultiboxer.Services;
using Xunit;

namespace FoxholeMultiboxer.Tests;

public sealed class PreviewCountdownTimerTests
{
    [Fact]
    public void Start_stop_and_restart_keep_the_selected_duration()
    {
        var now = DateTimeOffset.UtcNow;
        var timer = new PreviewCountdownTimer(7);

        timer.Start(now);
        Assert.Equal(now.AddMinutes(7), timer.Deadline);
        timer.Stop();

        Assert.Equal(7, timer.Minutes);
        Assert.False(timer.IsRunning);
        timer.Start(now.AddMinutes(1));
        Assert.Equal(now.AddMinutes(8), timer.Deadline);
    }

    [Fact]
    public void Expiry_alerts_until_dismissed_or_adjusted()
    {
        var now = DateTimeOffset.UtcNow;
        var timer = new PreviewCountdownTimer(2);
        timer.Start(now);

        Assert.False(timer.Advance(now.AddSeconds(119)));
        Assert.True(timer.Advance(now.AddMinutes(2)));
        Assert.True(timer.IsAlerting);
        Assert.False(timer.IsRunning);

        timer.Adjust(1, now.AddMinutes(2));
        Assert.False(timer.IsAlerting);
        Assert.Equal(3, timer.Minutes);
        timer.Start(now.AddMinutes(2));
        timer.Advance(now.AddMinutes(5));
        timer.Dismiss();
        Assert.False(timer.IsAlerting);
    }

    [Fact]
    public void Duration_changes_clamp_to_one_minute_through_one_day()
    {
        var timer = new PreviewCountdownTimer(1);
        timer.Adjust(-1, DateTimeOffset.UtcNow);
        Assert.Equal(1, timer.Minutes);

        timer.Adjust(PreviewCountdownTimer.MaximumMinutes, DateTimeOffset.UtcNow);
        Assert.Equal(PreviewCountdownTimer.MaximumMinutes, timer.Minutes);
    }
}
