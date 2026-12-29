using MFTLib.Index;

namespace GitWizard.Watch;

public sealed partial class IndexVolumeChangeSource
{
    Task StartWatch(MftIndexSession owner, CancellationToken cancellationToken)
    {
        var indices = owner.Indices.Where(index => index.Status is
        { Producer: ProducerKind.Mft, State: RootState.Ready, Watch.IsSupported: true }).ToArray();
        // Capture resolved root paths while every armed view is ready so routing does not call
        // RootEntry() after a directory view goes offline mid-batch.
        var rootPaths = new List<(RootKey Root, WatchPath Path)>();
        foreach (var index in indices)
        {
            if (IndexRootPath.Read(index, cancellationToken) is { } path)
            {
                rootPaths.Add((index.Status.Root, WatchPath.Parse(path)));
            }
        }
        _watchedRootPaths = [.. rootPaths];
        foreach (var index in indices)
        {
            index.Changed += OnChanged;
            var root = index.Status.Root;
            void ObserveWatch(WatchChange change) => OnWatchChanged(owner, root, change);
            _watchHandlers[index] = ObserveWatch;
            index.WatchChanged += ObserveWatch;
        }

        _watchedIndices = indices;
        SeedWatchStates(indices);
        // Starting means the library pumps were scheduled, not that catch-up has drained.
        return StartWatchAndSignalAsync(indices, cancellationToken);
    }

    async Task StartWatchAndSignalAsync(IReadOnlyList<FileIndex> indices, CancellationToken cancellationToken)
    {
        var starts = await Task.WhenAll(indices.Select(async index =>
            (Index: index, StartOutcome: await index.StartWatchingAsync(cancellationToken).ConfigureAwait(false))))
            .ConfigureAwait(false);
        var owner = Session ?? throw new InvalidOperationException("No index session available.");
        foreach (var (index, result) in starts.Where(start => start.StartOutcome.Outcome == RootOperationOutcome.Failed))
        {
            var drive = owner.VolumeFor(result.Root).Letter;
            var status = index.Status;
            if (IsWatchRecoveringOrActive(status.Watch))
            {
                GitWizardLog.Log(
                    $"Live watch on {drive}: start deferred while MFTLib watch state is {status.Watch.State}.",
                    GitWizardLog.LogType.Verbose);
                continue;
            }

            RecordStartupDriveFailure(drive, FormatStartupFailureMessage(drive, status, result.Exception));
        }

        CompleteWatchOpening();
        _pumpStarted.TrySetResult();
    }

    static bool IsWatchRecoveringOrActive(RootWatchStatus watch) =>
        watch.IsRequested &&
        watch.State is WatchState.Recovering or WatchState.CatchingUp or WatchState.CaughtUp;

    static string FormatStartupFailureMessage(char drive, RootStatus status, Exception? exception)
    {
        if (status.Watch.CheckpointLoss is { } loss &&
            (loss.DetectedDuring != JournalCheckpointLossDetection.RootOpening ||
             status.Block?.Origin == BlockOrigin.WarmStartedFromCache) &&
            exception?.GetType() == typeof(InvalidOperationException))
        {
            return $"Live watch on {drive}: cannot start because its journal checkpoint was lost; a rescan of {drive}: is needed.";
        }

        return exception?.Message ?? "The drive watch could not start.";
    }
}
