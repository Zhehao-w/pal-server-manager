namespace HaoHaoTianTian.PalHR.Services;

/// <summary>Only a continuous series of fresh, empty player lists permits idle shutdown.</summary>
public sealed class ShutdownScheduler
{
    private static readonly TimeSpan MaxSampleGap = TimeSpan.FromSeconds(30);
    private DateTimeOffset? _lastEmpty;
    public DateTimeOffset? IdleDeadline { get; private set; }
    public DateTimeOffset? ScheduledAt { get; private set; }

    public void Schedule(DateTimeOffset? target)
    {
        ScheduledAt = target;
        ResetIdle();
    }

    public void ResetIdle() => IdleDeadline = _lastEmpty = null;

    public void Observe(DateTimeOffset now, int count, TimeSpan duration)
    {
        if (count != 0 || ScheduledAt is not null)
        {
            ResetIdle();
            return;
        }
        ExpireStaleSample(now);
        _lastEmpty = now;
        IdleDeadline ??= now + duration;
    }

    public void ExpireStaleSample(DateTimeOffset now)
    {
        if (_lastEmpty is { } last && (now < last || now - last > MaxSampleGap)) ResetIdle();
    }

    public void RetryIdle(DateTimeOffset now)
    {
        if (IdleDeadline is not null) IdleDeadline = now.AddMinutes(5);
    }
}
