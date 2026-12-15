using System.Threading.Channels;

namespace GitWizardTests.TestSupport;

sealed class ControlledDelayClock : TimeProvider
{
    long _timestamp;
    readonly Channel<ScheduledTimer> _createdTimers = Channel.CreateUnbounded<ScheduledTimer>();

    public ScheduledTimer? Timer { get; private set; }

    public int CreatedTimerCount { get; private set; }

    // Completes with each timer in creation order, once per timer, so a test awaits the arming instead of polling Timer.
    public ValueTask<ScheduledTimer> NextTimerAsync(CancellationToken cancellationToken = default) =>
        _createdTimers.Reader.ReadAsync(cancellationToken);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    // The wall-clock reading; tests that expire entries by age set it directly.
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

    public override DateTimeOffset GetUtcNow() => Now;

    public override long GetTimestamp() => _timestamp;

    public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;

    public override ITimer CreateTimer(TimerCallback callback, object? state,
        TimeSpan dueTime, TimeSpan period)
    {
        CreatedTimerCount++;
        var timer = new ScheduledTimer(callback, state, dueTime, period);
        Timer = timer;
        _createdTimers.Writer.TryWrite(timer);
        return timer;
    }

    internal sealed class ScheduledTimer(TimerCallback callback, object? state,
        TimeSpan dueTime, TimeSpan period) : ITimer
    {
        readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan DueTime { get; private set; } = dueTime;
        public TimeSpan Period { get; private set; } = period;
        public bool IsDisposed { get; private set; }

        // Completes when the timer is disposed, so a test awaits a cancellation made off its thread instead of polling IsDisposed.
        public Task Disposed => _disposed.Task;

        public void Fire()
        {
            if (!IsDisposed)
            {
                callback(state);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (IsDisposed)
            {
                return false;
            }

            DueTime = dueTime;
            Period = period;
            return true;
        }

        public void Dispose() => MarkDisposed();

        public ValueTask DisposeAsync()
        {
            MarkDisposed();
            return ValueTask.CompletedTask;
        }

        void MarkDisposed()
        {
            IsDisposed = true;
            _disposed.TrySetResult();
        }
    }
}
