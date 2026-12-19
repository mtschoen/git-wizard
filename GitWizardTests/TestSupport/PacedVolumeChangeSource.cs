using System.Runtime.CompilerServices;
using System.Threading.Channels;
using GitWizard.Watch;

namespace GitWizardTests.TestSupport;

// A volume change source whose batches the test writes one at a time, so a debounce test can
// order each batch against the FakeTimeProvider that drives RepositoryWatchService's window.
sealed class PacedVolumeChangeSource(Action<CancellationToken>? batchApplied = null) : IVolumeChangeSource
{
    readonly Channel<VolumeChangeBatch> _batches = Channel.CreateUnbounded<VolumeChangeBatch>();
    readonly Channel<VolumeChangeBatch> _consumed = Channel.CreateUnbounded<VolumeChangeBatch>();

    // Explicit, empty-bodied implementation: this double never dies, so it never raises the
    // event, but a plain field-like `event` declaration that's never invoked triggers CS0067.
    event Action<string>? IVolumeChangeSource.SourceDied
    {
        add { }
        remove { }
    }

    public ChannelWriter<VolumeChangeBatch> Batches => _batches.Writer;

    /// <summary>
    /// Completes with each batch once the consumer has asked for the next one, so the consumer has
    /// finished applying it.
    /// </summary>
    public ValueTask<VolumeChangeBatch> NextConsumedAsync(CancellationToken token) =>
        _consumed.Reader.ReadAsync(token);

    /// <summary>
    /// Writes each batch, expires its debounce window, then receives that window's events before
    /// writing the next batch. Returns every event in delivery order.
    /// </summary>
    public async Task<List<RepositoryChangeEvent>> DeliverEachInItsOwnWindowAsync(
        TimerSignalingClock clock,
        IAsyncEnumerable<RepositoryChangeEvent> events,
        IEnumerable<(VolumeChangeBatch Batch, int EventCount)> batches,
        CancellationToken token)
    {
        var received = new List<RepositoryChangeEvent>();
        await using var enumerator = events.GetAsyncEnumerator(token);
        var nextEvent = enumerator.MoveNextAsync().AsTask();
        foreach ((var batch, var eventCount) in batches)
        {
            await _batches.Writer.WriteAsync(batch, token);
            clock.Advance(await clock.NextTimerAsync(token));
            for (var index = 0; index < eventCount; index++)
            {
                Assert.That(await nextEvent, Is.True,
                    "The watch ended before delivering the window's events.");
                received.Add(enumerator.Current);
                nextEvent = enumerator.MoveNextAsync().AsTask();
            }
        }

        _batches.Writer.TryComplete();
        Assert.That(await nextEvent, Is.False, "The watch delivered an unexpected event.");
        return received;
    }

    public Task<VolumeArmResult> ArmAndCatchUpAsync(
        IReadOnlyCollection<string> volumes, CancellationToken ct) =>
        Task.FromResult(new VolumeArmResult(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []));

    public async IAsyncEnumerable<VolumeChangeBatch> WatchAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var batch in _batches.Reader.ReadAllAsync(ct))
        {
            yield return batch;
            batchApplied?.Invoke(ct);
            _consumed.Writer.TryWrite(batch);
        }
    }

    public ValueTask DisposeAsync()
    {
        _batches.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
