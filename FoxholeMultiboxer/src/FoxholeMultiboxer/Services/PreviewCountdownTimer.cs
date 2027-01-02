namespace FoxholeMultiboxer.Services;

public sealed class PreviewCountdownTimer(int minutes = 1)
{
    public const int MaximumMinutes = 24 * 60;
    public int Minutes { get; private set; } = Math.Clamp(minutes, 1, MaximumMinutes);
    public DateTimeOffset? Deadline { get; private set; }
    public bool IsAlerting { get; private set; }
    public bool IsRunning => Deadline is not null;

    public TimeSpan Remaining(DateTimeOffset now)
    {
        if (Deadline is not { } deadline) return TimeSpan.FromMinutes(Minutes);
        return deadline > now ? deadline - now : TimeSpan.Zero;
    }

    public bool Advance(DateTimeOffset now)
    {
        if (Deadline is not { } deadline || deadline > now) return false;
        Deadline = null;
        IsAlerting = true;
        return true;
    }

    public void Adjust(int minuteDelta, DateTimeOffset now)
    {
        if (minuteDelta == 0) return;
        Minutes = Math.Clamp(Minutes + minuteDelta, 1, MaximumMinutes);
        IsAlerting = false;
        if (IsRunning) Deadline = now.AddMinutes(Minutes);
    }

    public void Start(DateTimeOffset now)
    {
        IsAlerting = false;
        Deadline = now.AddMinutes(Minutes);
    }

    public void Stop()
    {
        Deadline = null;
        IsAlerting = false;
    }

    public void Dismiss() => IsAlerting = false;
}
