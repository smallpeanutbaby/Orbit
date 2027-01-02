namespace Orbit.UnitTests.Support;

/// <summary>只在用例推进时前进的时钟，到期的定时器在推进时立即触发。</summary>
internal sealed class ManualClock : TimeProvider
{
    // 后台任务也会创建定时器，与推进时钟的用例不在同一线程。
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private TimeSpan _suspended;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => (_now - _suspended).Ticks;
    public override DateTimeOffset GetUtcNow() => _now;

    /// <summary>整机挂起期间单调时钟停止，恢复后只有系统时间前进。</summary>
    internal void Suspend(TimeSpan time)
    {
        _now += time;
        _suspended += time;
    }

    internal void Advance(TimeSpan step)
    {
        ManualTimer[] due;
        lock (_gate)
        {
            _now += step;
            due = [.. _timers.Where(timer => timer.DueAt <= _now)];
        }
        foreach (var timer in due) timer.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class ManualTimer(ManualClock clock, Action callback) : ITimer
    {
        internal DateTimeOffset DueAt { get; private set; }

        internal void Fire()
        {
            Dispose();
            callback();
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Dispose();
            if (dueTime == Timeout.InfiniteTimeSpan) return true;
            lock (clock._gate)
            {
                DueAt = clock._now + dueTime;
                clock._timers.Add(this);
            }
            return true;
        }

        public void Dispose()
        {
            lock (clock._gate) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
