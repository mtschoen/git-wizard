using System.Threading.Channels;
using GitWizard.Discovery;

namespace GitWizard.Watch;

public sealed partial class RepositoryWatchService
{
    async Task PumpAsync(
        IReadOnlyDictionary<string, RepositoryChangeFilter> filtersByVolume,
        ChannelWriter<RepositoryChangeEvent> writer, CancellationToken ct)
    {
        try
        {
            await using var enumerator = _source.WatchAsync(ct).GetAsyncEnumerator(ct);
            var pending = new PendingChanges();
            // Batches buffered while discovery armed and reconciled membership are classified
            // first, in journal order, through the same path as live batches - a Modified
            // event for a tracked repository or a delete/create rename pair captured during
            // catch-up must reach the consumer, not vanish with the buffer.
            if (_startup is { StartupBatches.Count: > 0 })
            {
                var reconciledRoots = new HashSet<string>(_trackedRoots, WatchPath.StringComparer);
                foreach (var batch in _startup.StartupBatches)
                {
                    ct.ThrowIfCancellationRequested();
                    ApplyBatch(filtersByVolume, batch, pending, reconciledRoots);
                }

                await FlushAsync(pending, writer, ct).ConfigureAwait(false);
            }
            await PumpLoopAsync(enumerator, filtersByVolume, pending, writer, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on RunAsync cancellation or source death; nothing left to flush.
        }
        finally
        {
            MarkTerminal();
            writer.TryComplete();
        }
    }

    async Task PumpLoopAsync(
        IAsyncEnumerator<VolumeChangeBatch> enumerator,
        IReadOnlyDictionary<string, RepositoryChangeFilter> filtersByVolume,
        PendingChanges pending, ChannelWriter<RepositoryChangeEvent> writer, CancellationToken ct)
    {
        var nextBatch = enumerator.MoveNextAsync().AsTask();
        // Captured separately from nextBatch, which the loop below reassigns on every
        // iteration: the ContinueWith callback can run well after that reassignment, and must
        // still judge readiness against this run's FIRST read, not whatever nextBatch currently
        // points to.
        var firstBatch = nextBatch;
        // Ready must not be published before the source's read pump is confirmed active, and
        // never when the very first read already ended the stream - that is source death, not
        // readiness. Calling MoveNextAsync only starts the underlying pump; for a Task.Run-based
        // pump (FanotifyVolumeChangeSource's PumpEventsAsync on Linux) that call merely queues the
        // work, so an immediate faulted/cancelled check on firstBatch cannot tell a queued-but-
        // not-yet-running pump from an active one. A source that implements IPumpLifecycle reports
        // exactly when its pump began: already complete for a source that started and awaited its
        // pump earlier, during arming (the index-backed source), or completing later, from the
        // pump's own thread, once it has actually begun reading (the fanotify source). A source
        // without that signal has no better proxy than its own first read having begun, so the
        // same completed-false guard is applied to it immediately instead.
        if (_source is IPumpLifecycle pumpLifecycle)
        {
            _ = pumpLifecycle.PumpStarted.ContinueWith(
                _ => TryMarkStartupDelivered(firstBatch, ct),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        else
        {
            TryMarkStartupDelivered(firstBatch, ct);
        }

        var cancellationWait = Task.Delay(Timeout.InfiniteTimeSpan, ct);
        var idle = cancellationWait;
        var flushScheduled = false;

        try
        {
            while (true)
            {
                var winner = await Task.WhenAny(nextBatch, idle).ConfigureAwait(false);
                if (flushScheduled && idle.IsCompleted)
                {
                    winner = idle;
                }
                if (winner == nextBatch)
                {
                    if (!await nextBatch.ConfigureAwait(false))
                    {
                        break;
                    }

                    var hasRelevantChanges = ApplyBatch(filtersByVolume, enumerator.Current, pending);
                    nextBatch = enumerator.MoveNextAsync().AsTask();
                    if (hasRelevantChanges && !flushScheduled)
                    {
                        idle = Task.Delay(_debounce, DebounceClock, ct);
                        flushScheduled = true;
                    }
                    continue;
                }

                await idle.ConfigureAwait(false);
                await FlushAsync(pending, writer, ct).ConfigureAwait(false);
                idle = cancellationWait;
                flushScheduled = false;
            }
        }
        finally
        {
            // If idle won the race above (or ct cancelled between iterations), nextBatch's
            // MoveNextAsync may still be outstanding when this method returns/throws. The
            // caller's `await using` then disposes the enumerator immediately - and a
            // compiler-generated async-iterator enumerator throws NotSupportedException if
            // DisposeAsync races a still-in-flight MoveNextAsync. Observing it here first
            // (swallowing only the expected cancellation) makes that always safe.
            await ObserveCancellationAsync(nextBatch).ConfigureAwait(false);
        }

        await FlushAsync(pending, writer, ct).ConfigureAwait(false);
    }

    // Publishes the startup fence only when the pump is confirmed active (or, for a source with
    // no such signal, on its first enumeration) and the first read has not already ended the
    // stream. That last check covers a MoveNextAsync that completed successfully with false
    // before or concurrently with the pump-started signal - source death, never readiness.
    void TryMarkStartupDelivered(Task<bool> nextBatch, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || nextBatch.IsFaulted || nextBatch.IsCanceled)
        {
            return;
        }
        // Because short-circuiting proves successful completion, reading Result cannot block.
        if (nextBatch.IsCompletedSuccessfully && !nextBatch.Result)
        {
            return;
        }

        MarkStartupDelivered();
    }

    static async Task ObserveCancellationAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            // Expected: task shares the same cancellation token as the loop that awaited it.
        }
    }

    static bool ApplyBatch(
        IReadOnlyDictionary<string, RepositoryChangeFilter> filtersByVolume,
        VolumeChangeBatch batch, PendingChanges pending, HashSet<string>? reconciledRoots = null)
    {
        if (!filtersByVolume.TryGetValue(batch.Volume, out var filter))
        {
            return false;
        }

        var hasRelevantChanges = false;
        string? pairedDeletedRoot = null;
        foreach (var entry in batch.Entries)
        {
            // Startup batches already ran through ReconcileBatches against current disk state;
            // descendants in reconciledRoots survived or were rebuilt, so historical buffered
            // parent deletions must not evict them, while replay-added descendants still evict.
            foreach (var descendant in filter.FindDeletedDescendants(entry))
            {
                if (reconciledRoots is not null && reconciledRoots.Contains(descendant))
                {
                    continue;
                }

                filter.RemoveRepositoryRoot(descendant);
                pending.Add(descendant, RepositoryChangeKind.Deleted);
                hasRelevantChanges = true;
            }

            if (entry.Kind == VolumeEntryKind.MovedIn)
            {
                hasRelevantChanges |= pending.AddMovedInDescendants(entry.FullPath, entry.FullPath, filter, isPairedRename: false);
                if (batch.IsPairedDirectoryRename)
                {
                    var seedExactRoot = pairedDeletedRoot is not null &&
                        WatchPath.Parse(pairedDeletedRoot).IsEqualTo(WatchPath.Parse(batch.Entries[0].FullPath));
                    hasRelevantChanges |= pending.AddMovedInDescendants(
                        batch.Entries[0].FullPath, entry.FullPath, filter, isPairedRename: true, seedExactRoot);
                }
            }

            if (filter.TryClassifyMovedInCandidate(entry, out var candidate))
            {
                hasRelevantChanges = true;
                pending.AddMovedInCandidate(candidate, filter);
                continue;
            }

            if (entry.Kind == VolumeEntryKind.MovedIn)
            {
                var path = WatchPath.Parse(entry.FullPath);
                var movedInCandidate = path.TryGetGitDirectoryParent(out var parent) ? parent : path;
                if (pending.HasDeletedRoot(movedInCandidate) && filter.AdmitsWithinSearchRoot(movedInCandidate))
                {
                    hasRelevantChanges = true;
                    pending.AddMovedInCandidate(movedInCandidate.Original, filter);
                    continue;
                }
            }

            var classification = filter.ClassifyEntry(entry, out var createdBareCandidate);
            if (createdBareCandidate is not null)
            {
                hasRelevantChanges = true;
                pending.AddMovedInCandidate(createdBareCandidate, filter);
                continue;
            }

            if (classification is null)
            {
                continue;
            }

            if (ApplyClassification(batch, entry, filter, pending, classification.Value, ref pairedDeletedRoot))
            {
                hasRelevantChanges = true;
            }
        }

        return hasRelevantChanges;
    }

    static bool ApplyClassification(
        VolumeChangeBatch batch, VolumeChangeEntry entry, RepositoryChangeFilter filter,
        PendingChanges pending, (RepositoryChangeKind Kind, string Root) classification,
        ref string? pairedDeletedRoot)
    {
        var (kind, root) = classification;
        switch (kind)
        {
            case RepositoryChangeKind.Created when !AdmitsOnDisk(filter, root):
                return false;
            case RepositoryChangeKind.Created:
                filter.AddRepositoryRoot(root);
                break;
            case RepositoryChangeKind.Deleted:
                filter.RemoveRepositoryRoot(root);
                if (batch.IsPairedDirectoryRename && entry.Kind == VolumeEntryKind.Deleted)
                {
                    pairedDeletedRoot = root;
                }
                break;
            case RepositoryChangeKind.Changed:
                break;
            case RepositoryChangeKind.Renamed:
                throw new InvalidOperationException("Rename correlation belongs to the watch consumer.");
            default:
                throw new ArgumentOutOfRangeException(nameof(batch), kind, "Unknown repository change kind.");
        }

        if (pending.Add(root, kind) && kind == RepositoryChangeKind.Changed)
        {
            GitWizardLog.Log(
                $"Live watch: {root} changed; first triggering path {entry.FullPath}",
                GitWizardLog.LogType.Verbose);
        }

        return true;
    }

    async Task FlushAsync(
        PendingChanges pending,
        ChannelWriter<RepositoryChangeEvent> writer, CancellationToken ct)
    {
        var createdRoots = new HashSet<string>(WatchPath.StringComparer);
        foreach (var changeEvent in pending.DrainEvents())
        {
            switch (changeEvent.Kind)
            {
                case RepositoryChangeKind.Created:
                    createdRoots.Add(changeEvent.RepoRoot);
                    break;
                case RepositoryChangeKind.Deleted:
                    createdRoots.Remove(changeEvent.RepoRoot);
                    break;
                case RepositoryChangeKind.Changed:
                    break;
                case RepositoryChangeKind.Renamed:
                    throw new InvalidOperationException("Rename correlation belongs to the watch consumer.");
                default:
                    throw new ArgumentOutOfRangeException(nameof(pending), changeEvent.Kind, "Unknown repository change kind.");
            }

            await writer.WriteAsync(changeEvent, ct).ConfigureAwait(false);
        }

        // Candidates flush after the window's regular events, so a same-window rename delivers
        // Deleted(old) before the probe-emitted Created(new) - the UI's pending-delete rename
        // correlation depends on that order. Path-only exclusions ran in RepositoryChangeFilter;
        // once a repository is confirmed on disk, Windows Hidden-attribute admission runs here too.
        foreach (var (candidate, filter) in pending.DrainMovedInCandidates())
        {
            if (createdRoots.Contains(candidate) ||
                filter.ContainsExactRepositoryRoot(candidate) ||
                !LooksLikeRepository(candidate) ||
                !AdmitsOnDisk(filter, candidate))
            {
                continue;
            }

            filter.AddRepositoryRoot(candidate);
            createdRoots.Add(candidate);
            await writer.WriteAsync(new RepositoryChangeEvent(candidate, RepositoryChangeKind.Created), ct).ConfigureAwait(false);
        }
    }

    static bool AdmitsOnDisk(RepositoryChangeFilter filter, string rootPath)
    {
        if (!filter.SkipHiddenDirectories)
        {
            return true;
        }

        var candidate = WatchPath.Parse(rootPath);
        return filter.AdmitsWithinSearchRoot(candidate, DiskHiddenAncestors.For(candidate));
    }

    bool LooksLikeRepository(string path) =>
        CandidateExists(path, RepositoryCandidateKind.Ordinary) ||
        CandidateExists(path, RepositoryCandidateKind.GitFile) ||
        CandidateExists(path, RepositoryCandidateKind.Bare);
}
