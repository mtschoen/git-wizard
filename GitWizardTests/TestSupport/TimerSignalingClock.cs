using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests.TestSupport;

/// <summary>
/// A <see cref="FakeTimeProvider"/> that reports each timer it creates, so a test advances the
/// clock only after the code under test has started the window it means to expire.
/// </summary>
sealed class TimerSignalingClock : FakeTimeProvider
{
    readonly Channel<TimeSpan> _created = Channel.CreateUnbounded<TimeSpan>();

    int _createdTimerCount;

    public int CreatedTimerCount => Volatile.Read(ref _createdTimerCount);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        Interlocked.Increment(ref _createdTimerCount);
        _created.Writer.TryWrite(dueTime);
        return timer;
    }

    /// <summary>Completes with the due time of the next timer created on this clock.</summary>
    public ValueTask<TimeSpan> NextTimerAsync(CancellationToken token) => _created.Reader.ReadAsync(token);
}
