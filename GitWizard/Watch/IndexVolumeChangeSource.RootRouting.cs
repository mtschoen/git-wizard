using MFTLib.Index;

namespace GitWizard.Watch;

public sealed partial class IndexVolumeChangeSource
{
    readonly Dictionary<RootKey, RootWatchStatus> _rootWatches = [];
    bool _watchOpeningComplete;

    void ObserveRootWatchState(MftIndexSession owner, VolumeKey volume, WatchChange change)
    {
        var root = change.Root;
        lock (_watchStateLock)
        {
            if (_watchStatesStopped || !RecordRootWatch(root, change.Watch))
            {
                return;
            }
            if (!owner.TryGetVolume(root, out _))
            {
                owner.ObserveVolume(root, volume);
                AddUsableDrive(volume.Letter);
                // This publication overwrites whatever a sibling view recorded, so the state
                // accepted below must be published again.
                _watchStates.Remove(char.ToUpperInvariant(volume.Letter));
                PublishVolumeState(VolumeWatchStatus.CatchingUp(volume.ToString(), OriginOf(owner.IndexFor(root)?.Status)));
            }
            if (_watchedIndices.Length == 1)
            {
                ApplyWatchState(volume.Letter, change);
                return;
            }
            AcceptWatchState(volume.Letter, AggregateWatch(owner, volume, change.Watch,
                    _watchedIndices.Select(index => index.Status.Root)),
                change.Fault, recordTransition: true);
        }
    }

    bool RecordRootWatch(RootKey root, RootWatchStatus watch)
    {
        if (_rootWatches.TryGetValue(root, out var previous) && watch.Version <= previous.Version)
        {
            return false;
        }
        _rootWatches[root] = watch;
        return true;
    }

    RootWatchStatus AggregateWatch(MftIndexSession owner, VolumeKey volume, RootWatchStatus current,
        IEnumerable<RootKey> roots)
    {
        // Shared scans update every sibling's Status before delivering their callbacks one by one.
        // Counting undelivered states would let each callback reopen the same caught-up volume.
        var states = roots.Where(root => !owner.TryGetVolume(root, out var observed) || observed == volume)
            .Select(root => _rootWatches.GetValueOrDefault(root)?.State ?? WatchState.NotStarted).ToArray();
        var state = WatchState.CatchingUp;
        if (states.Contains(WatchState.Faulted))
        {
            state = WatchState.Faulted;
        }
        else if (states.Contains(WatchState.Recovering))
        {
            state = WatchState.Recovering;
        }
        else if (_watchOpeningComplete && states.All(item => item == WatchState.CaughtUp))
        {
            state = WatchState.CaughtUp;
        }
        return current with { State = state, Version = _watchStateVersions.GetValueOrDefault(volume.Letter) + 1 };
    }

    void CompleteWatchOpening()
    {
        lock (_watchStateLock)
        {
            _watchOpeningComplete = true;
            if (_watchedIndices.Length <= 1 || Session is not { } owner)
            {
                return;
            }
            var statuses = _watchedIndices.Select(index => index.Status).ToArray();
            // A startup snapshot can precede its notification; seed both state and version
            // so that a delayed duplicate cannot reopen catch-up after the arm completes.
            foreach (var status in statuses)
            {
                RecordRootWatch(status.Root, status.Watch);
            }
            foreach (var status in statuses.DistinctBy(status => owner.VolumeFor(status.Root)))
            {
                var volume = owner.VolumeFor(status.Root);
                AcceptWatchState(volume.Letter, AggregateWatch(owner, volume, status.Watch,
                    statuses.Select(item => item.Root)), null, recordTransition: false);
            }
        }
    }
}
