namespace RaceIT.ProjectManager.Tests;

internal sealed class ManualClock : TimeProvider
{
    private readonly List<ManualTimer> timers = [];
    private TimeSpan elapsed;
    public int CreatedTimers => timers.Count;
    public int ActiveTimers => timers.Count(timer => !timer.Disposed);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => elapsed.Ticks;
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => Now;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state, dueTime, period);
        timers.Add(timer);
        return timer;
    }
    public void Advance(TimeSpan duration)
    {
        elapsed += duration;
        Now += duration;
        foreach (var timer in timers.ToArray()) timer.FireDue();
    }
    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) : ITimer
    {
        private TimeSpan next = clock.elapsed + dueTime;
        private TimeSpan interval = period;
        public bool Disposed { get; private set; }
        public bool Change(TimeSpan due, TimeSpan repeated)
        {
            if (Disposed) return false;
            next = due == global::System.Threading.Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : clock.elapsed + due;
            interval = repeated;
            return true;
        }
        public void FireDue()
        {
            while (!Disposed && next <= clock.elapsed)
            {
                next = interval <= TimeSpan.Zero ? TimeSpan.MaxValue : next + interval;
                callback(state);
            }
        }
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
