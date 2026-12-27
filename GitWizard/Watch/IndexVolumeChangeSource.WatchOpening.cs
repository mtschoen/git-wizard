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
        var results = await Task.WhenAll(indices.Select(index => index.StartWatchingAsync(cancellationToken)))
            .ConfigureAwait(false);
        foreach (var result in results.Where(result => result.Outcome == RootOperationOutcome.Failed))
        {
            RecordStartupDriveFailure((Session ?? throw new InvalidOperationException("No index session available."))
                .VolumeFor(result.Root).Letter, result.Exception?.Message ?? "The drive watch could not start.");
        }

        CompleteWatchOpening();
        _pumpStarted.TrySetResult();
    }
}
