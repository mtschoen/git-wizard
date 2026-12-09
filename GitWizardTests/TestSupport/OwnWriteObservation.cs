using GitWizard;
using GitWizard.Watch;
using MFTLib.Index;

namespace GitWizardTests.TestSupport;

/// <summary>
/// Observes one file a real-broker watch test wrote itself, on a live volume other processes also
/// change. Only entries naming <c>path</c> count, so unrelated activity can neither satisfy nor
/// confuse the test. The caller starts its deadline after its own write, not when the watch
/// started. A recovery that swaps in a freshly scanned block mid-test raises no change events for
/// plain files, so the path must be present when the recovered watch reports CaughtUp.
/// </summary>
sealed class OwnWriteObservation : IAsyncDisposable
{
    readonly string _path;
    readonly FileIndex _index;
    readonly TaskCompletionSource _observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationTokenSource _readerStop = new();
    readonly CancellationToken _readerStopToken;
    readonly long _initialVersion;
    Task _reader = Task.CompletedTask;

    public OwnWriteObservation(MftIndexSession session, string path)
    {
        _path = path;
        _index = session.Indices.Single();
        _readerStopToken = _readerStop.Token;
        _initialVersion = _index.Status.Watch.StateVersion;
        _index.WatchStateChanged += OnWatchStateChanged;
    }

    /// <summary>Starts draining the watch stream, keeping only entries for this observation's path.</summary>
    public void StartReading(IndexVolumeChangeSource source) => _reader = ReadAsync(source);

    /// <summary>
    /// Completes once the watch reported the path, or a recovery finished and its block contains it.
    /// Fails the test when <paramref name="window"/> is cancelled first.
    /// </summary>
    public async Task WaitForPathAsync(CancellationToken window)
    {
        try
        {
            await _observed.Task.WaitAsync(window);
        }
        catch (OperationCanceledException) when (window.IsCancellationRequested)
        {
            Assert.Fail($"The watch did not report the deliberately written file after its write: {_path}");
        }
    }

    async Task ReadAsync(IndexVolumeChangeSource source)
    {
        try
        {
            await Task.Yield();
            await foreach (var batch in source.WatchAsync(_readerStop.Token))
            {
                _readerStop.Token.ThrowIfCancellationRequested();
                if (batch.Entries.Any(entry => entry.FullPath.Equals(_path, StringComparison.OrdinalIgnoreCase)))
                {
                    _observed.TrySetResult();
                }
            }

            _observed.TrySetException(new AssertionException(
                $"The watch ended without reporting the deliberately written file: {_path}"));
        }
        catch (OperationCanceledException) when (_readerStop.IsCancellationRequested)
        {
            _observed.TrySetCanceled(_readerStop.Token);
        }
        catch (Exception exception)
        {
            _observed.TrySetException(exception);
        }
    }

    void OnWatchStateChanged(WatchStateChange change)
    {
        // Callers have armed one drive and waited for catch-up. A newer CaughtUp also covers
        // a recovery that was already in flight when this observer subscribed.
        if (change.Watch.State != WatchState.CaughtUp || change.Watch.StateVersion <= _initialVersion)
        {
            return;
        }

        try
        {
            // Query inside the notification, before this pump can apply later live batches.
            if (!_observed.Task.IsCompleted && _index.Find(_path, _readerStopToken) is not null)
            {
                _observed.TrySetResult();
            }
        }
        catch (OperationCanceledException) when (_readerStopToken.IsCancellationRequested)
        {
            _observed.TrySetCanceled(_readerStopToken);
        }
        catch (Exception exception)
        {
            // MFTLib discards subscriber exceptions, so surface a lookup failure to the test.
            _observed.TrySetException(exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _index.WatchStateChanged -= OnWatchStateChanged;
        await _readerStop.CancelAsync();
        await _reader;
        _readerStop.Dispose();
    }
}
