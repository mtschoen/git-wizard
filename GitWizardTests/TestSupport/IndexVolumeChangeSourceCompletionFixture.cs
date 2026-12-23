using GitWizard;
using GitWizard.Watch;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.TestSupport;

// The scripted recovery harness and startup ordering log of IndexVolumeChangeSourceCompletionTests.
public abstract class IndexVolumeChangeSourceCompletionFixture
{
    /// <summary>
    /// One scripted index and source. The first rescan after the open is held until the drive has
    /// been seen recovering; the second is held until <see cref="ReleaseHeldRescan" />. A second fault is injected once, either while
    /// the first recovery's reconciliation runs or from inside the first recovered CaughtUp
    /// publication, and every CaughtUp publication records whether MFTLib read the drive CaughtUp.
    /// </summary>
    private protected sealed class Scenario : IAsyncDisposable
    {
        readonly PackedIndexFixture _files = new();
        readonly TaskCompletionSource _heldRescan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _firstRescan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _secondFaultInjected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly List<string> _violations = [];
        readonly StartupObservationLog? _startupObservations;
        int _productions;
        int _productionsAtSecondFault;
        int _secondFault;
        int _caughtUpAfterSecondFault;
        int _startupFaulted;

        Scenario(StartupObservationLog? startupObservations)
        {
            _startupObservations = startupObservations;
        }

        public ScriptedWatchSource Scripted { get; } = new() { CatchUpOnStart = true };
        MftIndexSession Owner { get; set; } = null!;
        public IndexVolumeChangeSource Source { get; private set; } = null!;
        public WatchSignals Signals { get; private set; } = null!;
        public Task SecondFaultInjected => _secondFaultInjected.Task;
        public bool CaughtUpPublishedAfterSecondFault => Volatile.Read(ref _caughtUpAfterSecondFault) != 0;
        public int Productions => Volatile.Read(ref _productions);
        public int ProductionsAtSecondFault => Volatile.Read(ref _productionsAtSecondFault);

        public string[] Violations
        {
            get
            {
                lock (_violations)
                {
                    return [.. _violations];
                }
            }
        }

        public static async Task<Scenario> CreateAsync(char[] drives, string? faultDuringFirstReconciliation,
            bool faultAfterStartup = true, string? faultOnRecoveredCaughtUp = null)
        {
            var startupObservations = faultAfterStartup
                ? new StartupObservationLog(faultDuringFirstReconciliation ?? "none")
                : null;
            var scenario = new Scenario(startupObservations);
            scenario._files.AddMarker("repo");
            var index = await scenario._files.OpenMftIndicesAsync(scenario.Scripted, drives);
            scenario._files.BeforeProduceAsync = (_, token) => scenario.WaitBeforeProduceAsync(token);
            // The startup fault releases the first rescan itself once it has seen the drive recovering.
            if (!faultAfterStartup)
            {
                scenario._firstRescan.SetResult();
            }

            scenario.Owner = PackedIndexFixture.Owner(index, [.. drives.Select(drive => drive.ToString())]);
            var owner = scenario.Owner;
            scenario.Source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner))
            {
                StartupCatchUpSettledForTest = faultAfterStartup
                    ? scenario.FaultAfterStartupOnceAsync
                    : null,
                ReconciliationCapturedForTest = faultDuringFirstReconciliation is null
                    ? null
                    : drive =>
                    {
                        scenario.RecordStartupObservation($"reconciliation-captured(drive={drive})");
                        scenario.InjectSecondFault(drive, faultDuringFirstReconciliation,
                            awaitSourceApplied: true);
                    }
            };
            scenario.Source.ReadinessChanged += snapshot =>
                scenario.OnReadinessChanged(snapshot, faultOnRecoveredCaughtUp);
            scenario.Signals = new WatchSignals(scenario.Source, owner.Indices);
            return scenario;
        }

        public Task<VolumeArmResult> StartArming(IReadOnlyCollection<string> volumes) =>
            _startupObservations is null
                ? Source.ArmAndCatchUpAsync(volumes, CancellationToken.None)
                : _startupObservations.StartArming(volumes, Source);

        public bool RecordArmStatus(string stage, Task<VolumeArmResult> arming)
        {
            var (completed, status) = SampleTaskState(arming);
            var readiness = ReadinessOf('X');
            var producerState = StateOf('X');
            RecordStartupObservation(() =>
                $"arm-status(stage={stage}, isCompleted={completed}, status={status}, readiness={readiness}, producerState={producerState}, productions={Productions})");
            return completed;
        }

        public string FormatStartupDiagnostics() =>
            _startupObservations?.FormatSnapshot() ?? string.Empty;

        void RecordStartupObservation(string detail) =>
            _startupObservations?.Record(detail);

        void RecordStartupObservation(Func<string> detailFactory) =>
            _startupObservations?.Record(detailFactory);

        Task WaitBeforeProduceAsync(CancellationToken token)
        {
            var production = _startupObservations is null
                ? Interlocked.Increment(ref _productions)
                : _startupObservations.RecordRescanEntered(ref _productions);
            Signals.Notify();
            return production == 1
                ? _firstRescan.Task.WaitAsync(token)
                : _heldRescan.Task.WaitAsync(token);
        }

        Task FaultAfterStartupOnceAsync(char drive)
        {
            if (Interlocked.Exchange(ref _startupFaulted, 1) != 0)
            {
                return Task.CompletedTask;
            }

            RecordStartupObservation($"startup-catch-up-settled(drive={drive})");
            RecordStartupObservation($"first-fault-requested(drive={drive}, kind=volume)");
            var appliedBefore = AppliedVersionOf(drive);
            Scripted.WatchFor(drive).FailVolume(new IOException($"{drive} failed after its first catch-up"));
            return ReleaseFirstRescanWhenRecoveringAsync(drive, appliedBefore);
        }

        async Task ReleaseFirstRescanWhenRecoveringAsync(char drive, long appliedBefore)
        {
            await Signals.WhenAsync(() => StateOf(drive) == WatchState.Recovering);
            var version = WatchVersionOf(drive);
            RecordStartupObservation(() =>
                $"producer-recovering-observed(drive={drive}, version={version}, productions={Productions})");
            RecordStartupObservation(() =>
                $"first-rescan-release-requested(drive={drive}, productions={Productions})");
            _firstRescan.TrySetResult();

            // MFTLib records the recovering state before it delivers the event, and the arm resumes as soon
            // as this hook returns and reads the source's published readiness. Returning while that still
            // reads the earlier CaughtUp lets the arm finish before the fault is applied, which is the
            // ordering the arm legitimately cannot distinguish from a fault landing after it finished.
            await Signals.WhenAsync(() => SourceHasApplied(drive, appliedBefore, WatchState.Recovering));
            RecordStartupObservation($"startup-hook-returning(drive={drive})");
        }

        // Runs inside the source's delivery gate or its readiness publication, so it waits on
        // MFTLib's own state and never on the source's fault handler. Inside the delivery gate the
        // source holds no state lock, so it can also wait until it has applied the settled state's
        // event: MFTLib records a state before it delivers the event, and a fault that settles in
        // the library but is not yet applied is indistinguishable from one that lands after the
        // arm finished. A readiness publication holds the source's locks, so it cannot wait that way.
        void InjectSecondFault(char drive, string kind, bool awaitSourceApplied = false)
        {
            if (Interlocked.Exchange(ref _secondFault, 1) != 0)
            {
                return;
            }

            var productionsBefore = Volatile.Read(ref _productions);
            var appliedBefore = AppliedVersionOf(drive);
            Volatile.Write(ref _productionsAtSecondFault, productionsBefore);
            RecordStartupObservation(
                $"superseding-fault-requested(drive={drive}, kind={kind}, productions={productionsBefore})");
            switch (kind)
            {
                case "drive":
                    Scripted.WatchFor(drive).FailVolume(new IOException($"{drive} failed again"));
                    break;
                case "apply":
                    Scripted.WatchFor(drive).FailApply(new IOException($"{drive} apply failed"));
                    break;
                default:
                    Scripted.WatchFor(drive).LoseChannel(new IOException($"{drive} channel lost"));
                    break;
            }
            var settled = kind == "channel" ? WatchState.Faulted : WatchState.Recovering;
            FileIndexTestAccess.WaitForWatchCondition(IndexOf(drive), () => StateOf(drive) == settled, CancellationToken.None);
            var settledVersion = WatchVersionOf(drive);
            RecordStartupObservation(
                $"superseding-fault-producer-settlement-observed(drive={drive}, kind={kind}, state={settled}, version={settledVersion})");
            if (awaitSourceApplied)
            {
                FileIndexTestAccess.WaitForWatchCondition(IndexOf(drive),
                    () => SourceHasApplied(drive, appliedBefore, settled), CancellationToken.None);
                RecordStartupObservation(
                    $"superseding-fault-source-application-observed(drive={drive}, kind={kind}, version={settledVersion})");
            }
            _secondFaultInjected.TrySetResult();
        }

        void OnReadinessChanged(VolumeReadinessSnapshot snapshot, string? faultOnRecoveredCaughtUp)
        {
            _startupObservations?.ObserveReadiness(snapshot);
            if (!snapshot.TryGet("X", out var status) || status.State != VolumeWatchState.CaughtUp)
            {
                return;
            }

            // MFTLib records a state under its state lock and delivers the event after releasing it, so a
            // read of Drives at callback time can be newer than the CaughtUp being published; the later
            // event corrects the publication. The ordering the source owns is version based: it must
            // never publish a CaughtUp older than a transition it already applied for the drive.
            var publishedVersion = status.WatchStateVersion;
            var newerApplied = snapshot.RecentTransitions
                .Where(transition => transition.Volume == "X" && transition.Version > publishedVersion)
                .Select(transition => transition.Version)
                .DefaultIfEmpty()
                .Max();
            if (newerApplied != 0)
            {
                lock (_violations)
                {
                    _violations.Add(
                        $"CaughtUp version {publishedVersion} published after version {newerApplied} was applied");
                }
            }
            if (Volatile.Read(ref _secondFault) != 0)
            {
                Volatile.Write(ref _caughtUpAfterSecondFault, 1);
            }
            else if (faultOnRecoveredCaughtUp is not null && Volatile.Read(ref _productions) >= 1)
            {
                InjectSecondFault('X', faultOnRecoveredCaughtUp);
            }
        }

        // The source numbers the transitions it applies itself when it watches more than one root, so its
        // versions are not MFTLib's: compare only against what the source had applied before the fault,
        // and name the state the fault must produce, or an earlier recovered CaughtUp satisfies the wait.
        long AppliedVersionOf(char drive) =>
            Source.Readiness.RecentTransitions
                .Where(transition => transition.Volume == drive.ToString())
                .Select(transition => transition.Version)
                .DefaultIfEmpty()
                .Max();

        bool SourceHasApplied(char drive, long appliedBefore, WatchState state) =>
            Source.Readiness.RecentTransitions.Any(transition =>
                transition.Volume == drive.ToString() && transition.Version > appliedBefore
                && transition.State == state.ToString());

        public void ReleaseHeldRescan()
        {
            RecordStartupObservation(() => $"held-rescan-release-requested(productions={Productions})");
            _heldRescan.TrySetResult();
        }

        public void ReleaseRescansForCleanup()
        {
            _firstRescan.TrySetResult();
            _heldRescan.TrySetResult();
        }

        FileIndex IndexOf(char drive) =>
            Owner.Indices.First(owned => owned.Status.Root == new VolumeKey(drive));

        long WatchVersionOf(char drive) =>
            Owner.Indices.Select(owned => owned.Status).First(status => status.Root == new VolumeKey(drive)).Watch.StateVersion;

        public WatchState? StateOf(char drive) =>
            Owner.Indices.Select(owned => owned.Status).FirstOrDefault(status => status.Root == new VolumeKey(drive))?.Watch.State;

        public VolumeWatchState? ReadinessOf(char drive) =>
            Source.Readiness.TryGet(drive.ToString(), out var status) ? status.State : null;

        public async ValueTask DisposeAsync()
        {
            ReleaseRescansForCleanup();
            try
            {
                await Source.DisposeAsync();
            }
            finally
            {
                Signals.Dispose();
                _files.Dispose();
            }
        }
    }

    private protected sealed class StartupObservationLog
    {
        readonly Lock _gate = new();
        readonly List<string> _entries = [];
        readonly string _faultKind;
        Task<VolumeArmResult>? _arming;
        long? _lastTransitionVersion;
        (VolumeWatchState State, long? Version)? _lastPublishedStatus;
        FirstRecoveringSample? _firstRecovering;

        public StartupObservationLog(string faultKind)
        {
            _faultKind = faultKind;
        }

        sealed record FirstRecoveringSample(
            long Version,
            bool ArmPublished,
            bool ArmCompleted,
            TaskStatus? ArmStatus);

        public Task<VolumeArmResult> StartArming(
            IReadOnlyCollection<string> volumes,
            IndexVolumeChangeSource source)
        {
            lock (_gate)
            {
                RecordLocked($"arm-start(faultKind={_faultKind})");
                var arming = source.ArmAndCatchUpAsync(volumes, CancellationToken.None);
                _arming = arming;
                return arming;
            }
        }

        public void Record(string detail)
        {
            lock (_gate)
            {
                RecordLocked(detail);
            }
        }

        public void Record(Func<string> detailFactory)
        {
            lock (_gate)
            {
                RecordLocked(detailFactory());
            }
        }

        public int RecordRescanEntered(ref int productions)
        {
            lock (_gate)
            {
                var production = Volatile.Read(ref productions) + 1;
                RecordLocked(production == 1
                    ? "first-rescan-entered(production=1)"
                    : $"held-rescan-entered(production={production})");
                Volatile.Write(ref productions, production);
                return production;
            }
        }

        public void ObserveReadiness(VolumeReadinessSnapshot snapshot)
        {
            lock (_gate)
            {
                ObserveTransitionsLocked(snapshot.RecentTransitions);
                if (snapshot.TryGet("X", out var status))
                {
                    var currentStatus = (status.State, status.WatchStateVersion);
                    if (_lastPublishedStatus != currentStatus)
                    {
                        _lastPublishedStatus = currentStatus;
                        var versionText = status.WatchStateVersion is { } version ? $"{version}" : "none";
                        var armSample = SampleArmLocked(out _, out _, out _);
                        RecordLocked(
                            $"readiness-published(volume=X, state={status.State}, version={versionText}, arm={armSample})");
                    }
                }
            }
        }

        public string FormatSnapshot()
        {
            string firstRecoveringSummary;
            string[] entries;
            lock (_gate)
            {
                firstRecoveringSummary = DescribeFirstRecoveringLocked();
                entries = [.. _entries];
            }

            return $"Fault kind: {_faultKind}{Environment.NewLine}" +
                   $"{firstRecoveringSummary}{Environment.NewLine}" +
                   $"Observed sequence ({entries.Length}):{Environment.NewLine}  " +
                   string.Join($"{Environment.NewLine}  ", entries);
        }

        void ObserveTransitionsLocked(IReadOnlyList<VolumeWatchTransition> transitions)
        {
            foreach (var transition in transitions)
            {
                if (transition.Volume != "X" ||
                    (_lastTransitionVersion.HasValue && transition.Version <= _lastTransitionVersion.Value))
                {
                    continue;
                }

                _lastTransitionVersion = transition.Version;
                var armSample = SampleArmLocked(out var published, out var completed, out var status);
                if (_firstRecovering is null && transition.State == nameof(WatchState.Recovering))
                {
                    _firstRecovering = new FirstRecoveringSample(transition.Version, published, completed, status);
                    RecordLocked(
                        $"transition-delivered(volume=X, state={transition.State}, version={transition.Version}, firstRecovering=true, arm={armSample})");
                }
                else
                {
                    RecordLocked(
                        $"transition-delivered(volume=X, state={transition.State}, version={transition.Version}, arm={armSample})");
                }
            }
        }

        string SampleArmLocked(out bool published, out bool completed, out TaskStatus? status)
        {
            if (_arming is null)
            {
                published = false;
                completed = false;
                status = null;
                return "unpublished";
            }

            published = true;
            (completed, var sampledStatus) = SampleTaskState(_arming);
            status = sampledStatus;
            var stateLabel = completed ? "completed" : "pending";
            return $"{stateLabel}(isCompleted={completed}, status={sampledStatus})";
        }

        string DescribeFirstRecoveringLocked()
        {
            if (_firstRecovering is null)
            {
                return "First GitWizard Recovering notification for X: no Recovering notification was observed.";
            }

            if (!_firstRecovering.ArmPublished)
            {
                return $"First GitWizard Recovering notification for X (version {_firstRecovering.Version}): " +
                       "arm task reference was not yet published when the callback ran.";
            }

            var state = _firstRecovering.ArmCompleted ? "COMPLETE" : "PENDING";
            return $"Arm was {state} when sampled in the first Recovering callback for X (version {_firstRecovering.Version}, " +
                   $"IsCompleted={_firstRecovering.ArmCompleted}, status={_firstRecovering.ArmStatus}). " +
                   "This sample does not establish whether the arm completed before the source received Recovering.";
        }

        void RecordLocked(string detail) =>
            _entries.Add($"#{_entries.Count + 1} {detail}");
    }

    private protected static (bool IsCompleted, TaskStatus Status) SampleTaskState(Task task)
    {
        var status = task.Status;
        var isCompleted = status is TaskStatus.RanToCompletion or TaskStatus.Faulted or TaskStatus.Canceled;
        return (isCompleted, status);
    }
}
