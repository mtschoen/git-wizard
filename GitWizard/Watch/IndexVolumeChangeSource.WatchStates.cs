using MFTLib.Index;

namespace GitWizard.Watch;

public sealed partial class IndexVolumeChangeSource
{
    readonly Lock _watchStateLock = new();
    readonly Dictionary<char, long> _watchStateVersions = [];
    // Each drive's state and the version that brought it there. Every event takes a new version, a fault
    // that leaves the state as it was included, so only a change of state is published.
    readonly Dictionary<char, (WatchState State, long Version)> _watchStates = [];
    readonly Dictionary<char, Task> _catchUpWork = [];
    readonly Guid _watchSessionId = Guid.NewGuid();
    TaskCompletionSource _watchStateChanged = NewStateSignal();
    bool _watchStatesStopped;

    static TaskCompletionSource NewStateSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    void PulseWatchStateLocked()
    {
        var previous = _watchStateChanged;
        _watchStateChanged = NewStateSignal();
        previous.TrySetResult();
    }

    internal void ApplyWatchState(WatchChange change)
    {
        try
        {
            AcceptWatchState(change.Volume.Letter, change.Watch, change.Fault, recordTransition: true);
        }
        catch (Exception exception)
        {
            FailWatchState(change.Volume.Letter, exception);
        }
    }

    void SeedWatchStates(IEnumerable<FileIndex> indices)
    {
        foreach (var status in indices.Select(index => index.Status))
        {
            if (Session?.TryGetVolume(status.Root, out var volume) == true)
            {
                AcceptWatchState(volume.Letter, status.Watch, null,
                    recordTransition: status.Watch.State == WatchState.Recovering);
            }
        }
    }

    void FailWatchState(char drive, Exception exception)
    {
        lock (_watchStateLock)
        {
            if (_watchStatesStopped)
            {
                return;
            }

            _output.Writer.TryComplete(exception);
        }
        RecordStartupDriveFailure(drive, exception.Message);
    }

    void AcceptWatchState(char driveLetter, RootWatchStatus watch, WatchFault? fault, bool recordTransition)
    {
        var drive = char.ToUpperInvariant(driveLetter);
        lock (_watchStateLock)
        {
            if (_watchStatesStopped || !ContainsUsableDrive(drive) ||
                (_watchStateVersions.TryGetValue(drive, out var version) && watch.Version <= version))
            {
                return;
            }

            _watchStateVersions[drive] = watch.Version;
            if (!_watchStates.TryGetValue(drive, out var current) || current.State != watch.State)
            {
                PublishWatchStateChangeLocked(drive, watch, fault, recordTransition);
            }
        }
        RefreshJournalWarningForState(drive, watch);
        ClearCapacityWarningIfRescanned(drive);
    }

    void PublishWatchStateChangeLocked(char drive, RootWatchStatus watch, WatchFault? fault, bool recordTransition)
    {
        _watchStates[drive] = (watch.State, watch.Version);
        if (recordTransition)
        {
            lock (_faultLock)
            {
                _readiness = _readiness.WithTransition(new VolumeWatchTransition(
                    _watchSessionId, drive.ToString(), watch.Version, watch.State.ToString(),
                    fault?.Exception.Message, Clock.GetUtcNow()));
            }
        }
        var previous = Readiness.TryGet(drive.ToString(), out var status) ? status : null;
        var origin = previous?.Origin ?? VolumeBlockOrigin.Unknown;
        // The fault of a WatchChanged event and failed start results own terminal exclusion;
        // a raw state never kills the source.
        PublishVolumeState(VolumeWatchStatus.CatchingUp(drive.ToString(), origin)
            with
        { WatchStateVersion = watch.Version });
        if (watch.State == WatchState.CaughtUp)
        {
            QueueCaughtUpLocked(drive, watch.Version);
        }

        PulseWatchStateLocked();
    }
}
