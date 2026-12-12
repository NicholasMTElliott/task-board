namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>
/// A TimeProvider with a monotonic clock and a wall clock that move separately. <see cref="Advance"/> moves both
/// (and fires due timers); <see cref="Jump"/> moves only the wall clock, like a machine that was suspended
/// (a Linux monotonic clock does not count suspended time).
/// </summary>
internal sealed class JumpTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<FakeTimer> _timers = [];
    private readonly DateTimeOffset _wallStart = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private long _mono;          // ticks of TimeSpan
    private long _wallExtra;     // ticks the wall clock is ahead of the monotonic clock

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (_gate) return _mono; }
    public override DateTimeOffset GetUtcNow() { lock (_gate) return _wallStart + TimeSpan.FromTicks(_mono + _wallExtra); }

    public TimeSpan Mono { get { lock (_gate) return TimeSpan.FromTicks(_mono); } }

    /// <summary>Moves the wall clock forward without moving the monotonic clock or firing timers.</summary>
    public void Jump(TimeSpan gap) { lock (_gate) _wallExtra += gap.Ticks; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var t = new FakeTimer(this, callback, state);
        t.Change(dueTime, period);
        return t;
    }

    public void Advance(TimeSpan by)
    {
        long target;
        lock (_gate) target = _mono + by.Ticks;
        while (true)
        {
            FakeTimer? next;
            lock (_gate)
            {
                next = _timers.Where(t => t.Due is not null && t.Due <= target).OrderBy(t => t.Due).FirstOrDefault();
                if (next is null) { _mono = target; return; }
                if (next.Due > _mono) _mono = next.Due!.Value;
                next.Due = next.Period > 0 ? _mono + next.Period : null;
            }
            next.Fire();
        }
    }

    private sealed class FakeTimer(JumpTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public long? Due;
        public long Period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                owner._timers.Remove(this);
                Period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
                if (dueTime == Timeout.InfiniteTimeSpan) { Due = null; return true; }
                Due = owner._mono + dueTime.Ticks;
                owner._timers.Add(this);
            }
            return true;
        }

        public void Fire() => callback(state);
        public void Dispose() { lock (owner._gate) owner._timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
