using MFTLib.Index;

namespace GitWizard.Watch;

public sealed partial class IndexVolumeChangeSource : IVolumeReadiness
{
    const string NotWatchableReason = "Live watch is not supported for this drive's index.";
    VolumeReadinessSnapshot _readiness = VolumeReadinessSnapshot.Empty;

    public WatchReadinessMode Mode => WatchReadinessMode.JournalBacklog;

    public VolumeReadinessSnapshot Readiness
    {
        get
        {
            lock (_faultLock)
            {
                return _readiness;
            }
        }
    }

    public event Action<VolumeReadinessSnapshot>? ReadinessChanged;

    void PublishVolumeState(VolumeWatchStatus status)
    {
        lock (_faultLock)
        {
            var snapshot = _readiness = _readiness.With(status);
            try
            {
                ReadinessChanged?.Invoke(snapshot);
            }
            catch (Exception exception)
            {
                // Readiness is observational; a subscriber fault must never fail an arm or a wait.
                GitWizardLog.LogException(exception, "A Live readiness subscriber failed.");
            }
        }
    }

    static VolumeBlockOrigin OriginOf(RootStatus? status) => status?.Block?.Origin switch
    {
        BlockOrigin.WarmStartedFromCache => VolumeBlockOrigin.Warm,
        BlockOrigin.ProducedByScan => VolumeBlockOrigin.Cold,
        _ => VolumeBlockOrigin.Unknown
    };

    static VolumeBlockOrigin CurrentOrigin(MftIndexSession owner, char drive) =>
        OriginOf(owner.IndexFor(new VolumeKey(drive))?.Status);

    // Called once per arm, after ProcessArmedDrive decided _usableDrives and before the pump
    // starts, so every requested drive has a state before any catch-up marker can arrive.
    void PublishArmedDrives(MftIndexSession owner, IReadOnlyList<string> requested, Dictionary<string, string> errors)
    {
        var statuses = owner.CaptureRootStatuses()
            .ToDictionary(status => status.Drive, StringComparer.OrdinalIgnoreCase);
        foreach (var root in RootKeyProjection.ParseRootKeys(requested))
        {
            var status = statuses.GetValueOrDefault(root.ToString());
            if (!owner.TryGetVolume(root, out var volume))
            {
                if (status?.IndexStatus?.Watch.IsSupported != true)
                {
                    PublishVolumeState(VolumeWatchStatus.Excluded(root.ToString(), OriginOf(status?.IndexStatus),
                        errors.GetValueOrDefault(root.ToString(), NotWatchableReason)));
                }
                continue;
            }
            var letter = volume.Letter;
            var origin = OriginOf(status?.IndexStatus);
            var usable = ContainsUsableDrive(letter);
            if (usable)
            {
                PublishVolumeState(VolumeWatchStatus.CatchingUp(letter.ToString(), origin));
            }
            else
            {
                PublishVolumeState(VolumeWatchStatus.Excluded(letter.ToString(), origin,
                    errors.GetValueOrDefault(root.ToString(), NotWatchableReason)));
            }
        }
    }

    // The arm reports the exclusions this source already decided (a terminal fault, a failed
    // start, a failed state handler) and never judges the index's watch state itself: that reads
    // Faulted between a recoverable fault and the recovery MFTLib queues for it (issue 1244).
    void CollectExcludedDrives(IEnumerable<char> drives, Dictionary<string, string> errors)
    {
        var readiness = Readiness;
        foreach (var drive in drives.Select(letter => letter.ToString()))
        {
            if (readiness.TryGet(drive, out var status) && status.State == VolumeWatchState.Excluded)
            {
                errors[drive] = status.ExclusionReason ?? NotWatchableReason;
            }
        }
    }
}
