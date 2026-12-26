using MFTLib.Index;

namespace GitWizard.Discovery;

/// <summary>
/// Forwards the library's per-directory walk samples to an <see cref="IUpdateHandler" /> as running totals.
/// Samples arrive on the walking threads, and separate roots can walk concurrently, so totals and delivery share
/// one lock. Disposal detaches the handler: an index that outlives discovery keeps this sink in its options, and
/// its later rescans must not report into a finished discovery.
/// </summary>
sealed class DiscoveryScanProgress(IUpdateHandler updateHandler) : IProgress<IndexScanProgress>, IDisposable
{
    readonly Lock _lock = new();
    readonly Dictionary<RootKey, uint> _latestRowCounts = [];
    IUpdateHandler? _updateHandler = updateHandler;
    long _entryCount;
    long _directoryCount;

    public void Report(IndexScanProgress value)
    {
        if (value.Phase != IndexScanPhase.Enumerating)
        {
            return;
        }

        lock (_lock)
        {
            if (_updateHandler is not { } handler)
            {
                return;
            }

            // The library counts rows per scan, so a count below the root's previous one starts another scan of it.
            var previous = _latestRowCounts.GetValueOrDefault(value.Root);
            _entryCount += value.WrittenRowCount >= previous ? value.WrittenRowCount - previous : value.WrittenRowCount;
            _latestRowCounts[value.Root] = value.WrittenRowCount;
            _directoryCount++;

            try
            {
                handler.ReportDiscoveryProgress(new DiscoveryProgress(_entryCount, _directoryCount, value.CurrentDirectory));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Progress is best-effort: a throw would fail the walk, and a retry would log once per directory.
                _updateHandler = null;
                GitWizardLog.LogException(exception, "Exception thrown by discovery ReportDiscoveryProgress callback.");
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _updateHandler = null;
        }
    }
}
