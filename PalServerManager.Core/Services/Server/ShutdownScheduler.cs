using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed record ScheduledShutdown(DateTimeOffset At, ServerProcessSnapshot Server);

/// <summary>Only a continuous series of fresh, empty player lists permits idle shutdown.</summary>
public sealed class ShutdownScheduler
{
    private static readonly TimeSpan MaxSampleGap = TimeSpan.FromSeconds(30);
    private DateTimeOffset? _lastEmpty;
    private static readonly int[] Warnings = [600, 300, 60, 10];
    private int _nextWarning;
    public DateTimeOffset? IdleDeadline { get; private set; }
    public ScheduledShutdown? Scheduled { get; private set; }

    public void Schedule(ScheduledShutdown? target, DateTimeOffset? now = null)
    {
        _nextWarning = 0;
        if (target is { } due && now is { } start) SkipElapsedWarnings((due.At - start).TotalSeconds);
        Scheduled = target;
        ResetIdle();
    }

    private void SkipElapsedWarnings(double remaining)
    {
        while (_nextWarning < Warnings.Length && remaining <= Warnings[_nextWarning]) _nextWarning++;
    }

    // A stalled UI clock must not broadcast several obsolete countdowns after resuming.
    public int? TakeWarning(DateTimeOffset now)
    {
        if (Scheduled is not { } target) return null;
        var remaining = (target.At - now).TotalSeconds;
        var previous = _nextWarning;
        SkipElapsedWarnings(remaining);
        return remaining > 0 && previous != _nextWarning ? (int)Math.Ceiling(remaining) : null;
    }

    public void ResetIdle() => IdleDeadline = _lastEmpty = null;

    public void Observe(DateTimeOffset now, int count, TimeSpan duration)
    {
        if (count != 0 || Scheduled is not null)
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
