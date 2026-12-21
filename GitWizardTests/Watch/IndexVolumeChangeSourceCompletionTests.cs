using System.Collections.Concurrent;
using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests.Watch;

/// <summary>
/// A CaughtUp publication is version tagged and never follows a newer state the source already applied:
/// a fault that lands while a recovered drive's reconciliation runs keeps the drive's observation
/// pending, and a fault whose event is still being delivered when readiness is published corrects it
/// through the ordinary fault path. MFTLib's own state can be newer than the event being delivered,
/// so the assertions compare versions rather than reading its state at publication time. Kept in one
/// fixture file with its scripted recovery harness and startup ordering log per one-file-per-fixture rules.
/// </summary>
[TestFixture]
public class IndexVolumeChangeSourceCompletionTests
{

    [TestCase("drive")]
    [TestCase("apply")]
    public async Task StartupObservation_SupersededDuringReconciliation_StaysPending(string kind)
    {
        await using var scenario = await Scenario.CreateAsync(['X'], faultDuringFirstReconciliation: kind);
        var arming = scenario.StartArming(["X"]);
        try
        {
            await scenario.SecondFaultInjected;
            var productionsBefore = scenario.ProductionsAtSecondFault;
            await scenario.Signals.WhenAsync(() => scenario.Productions > productionsBefore);

            var completedAtPendingCheck = scenario.RecordArmStatus("pending-assertion", arming);
            var pendingDiagnostics = scenario.FormatStartupDiagnostics();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(completedAtPendingCheck, Is.False,
                    $"The arm keeps following the newer recovery.{Environment.NewLine}{pendingDiagnostics}");
                Assert.That(scenario.StateOf('X'), Is.EqualTo(WatchState.Recovering), pendingDiagnostics);
                Assert.That(scenario.ReadinessOf('X'), Is.EqualTo(VolumeWatchState.CatchingUp), pendingDiagnostics);
                Assert.That(scenario.Violations, Is.Empty, pendingDiagnostics);
            }

            var armWasCompleteAtRelease = arming.IsCompleted;
            scenario.ReleaseHeldRescan();
            Assert.That(armWasCompleteAtRelease, Is.False,
                $"The arm was already complete when sampled before release.{Environment.NewLine}{scenario.FormatStartupDiagnostics()}");
            var result = await arming;
            scenario.RecordArmStatus("completed-assertion", arming);
            var completedDiagnostics = scenario.FormatStartupDiagnostics();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Errors, Is.Empty, completedDiagnostics);
                Assert.That(scenario.StateOf('X'), Is.EqualTo(WatchState.CaughtUp), completedDiagnostics);
                Assert.That(scenario.ReadinessOf('X'), Is.EqualTo(VolumeWatchState.CaughtUp), completedDiagnostics);
                Assert.That(scenario.Violations, Is.Empty, completedDiagnostics);
            }
        }
        finally
        {
            scenario.ReleaseRescansForCleanup();
        }
    }

    [Test]
    public async Task RecoveryObservation_FaultedAgainDuringReconciliation_DoesNotReadCaughtUp()
    {
        await using var scenario = await Scenario.CreateAsync(['X'], faultDuringFirstReconciliation: "drive",
            faultAfterStartup: false);
        await scenario.Source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        scenario.Scripted.WatchFor('X').FailVolume(new IOException("X failed"));

        await scenario.SecondFaultInjected;
        var productionsBefore = scenario.ProductionsAtSecondFault;
        await scenario.Signals.WhenAsync(() => scenario.Productions > productionsBefore);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scenario.StateOf('X'), Is.EqualTo(WatchState.Recovering));
            Assert.That(scenario.ReadinessOf('X'), Is.EqualTo(VolumeWatchState.CatchingUp));
            Assert.That(scenario.Violations, Is.Empty);
        }

        scenario.ReleaseHeldRescan();
        await scenario.Signals.WhenAsync(() => scenario.ReadinessOf('X') == VolumeWatchState.CaughtUp);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scenario.StateOf('X'), Is.EqualTo(WatchState.CaughtUp));
            Assert.That(scenario.Violations, Is.Empty);
        }
    }

    [Test]
    public async Task RecoveryObservation_ChannelLostDuringReconciliation_DoesNotReadCaughtUp()
    {
        await using var scenario = await Scenario.CreateAsync(['X', 'Y'], faultDuringFirstReconciliation: "channel",
            faultAfterStartup: false);
        await scenario.Source.ArmAndCatchUpAsync(["X", "Y"], CancellationToken.None);
        scenario.Scripted.WatchFor('X').FailVolume(new IOException("X failed"));

        await scenario.SecondFaultInjected;
        await scenario.Signals.WhenAsync(() => scenario.ReadinessOf('X') == VolumeWatchState.Excluded);
        // Neither signal above means the in-flight reconciliation has returned: settle the queued
        // catch-up work so a stale CaughtUp publication cannot land after the negative assertions.
        await scenario.Source.WaitForCatchUpWorkForTestAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scenario.StateOf('X'), Is.EqualTo(WatchState.Faulted));
            Assert.That(scenario.Violations, Is.Empty);
            Assert.That(scenario.CaughtUpPublishedAfterSecondFault, Is.False);
        }
    }

    [TestCase("drive", VolumeWatchState.CatchingUp)]
    [TestCase("channel", VolumeWatchState.Excluded)]
    public async Task FaultJustAfterCaughtUpWasPublished_IsCorrectedByTheFaultPath(string kind, VolumeWatchState expected)
    {
        await using var scenario = await Scenario.CreateAsync(['X', 'Y'], faultDuringFirstReconciliation: null,
            faultAfterStartup: false, faultOnRecoveredCaughtUp: kind);
        await scenario.Source.ArmAndCatchUpAsync(["X", "Y"], CancellationToken.None);
        scenario.Scripted.WatchFor('X').FailVolume(new IOException("X failed"));

        await scenario.SecondFaultInjected;
        await scenario.Signals.WhenAsync(() => scenario.ReadinessOf('X') == expected);
        Assert.That(scenario.StateOf('X'), Is.Not.EqualTo(WatchState.CaughtUp));
    }

    [Test]
    public async Task NewerRecoverySupersedesOlderAndDuplicateCaughtUp()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(
            await files.OpenMftIndexAsync(scripted, 'X'), "X");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        var version = owner.Indices.Single().Status.Watch.StateVersion + 10;
        var fault = SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, 'X', new IOException("recovering"));
        var watch = owner.Indices.Single().Status.Watch;
        source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange('X', watch with { State = WatchState.Recovering, StateVersion = version }, fault));
        source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange('X', watch with { State = WatchState.CaughtUp, StateVersion = version - 1 }, null));
        source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange('X', watch with { State = WatchState.CaughtUp, StateVersion = version }, null));
        Assert.That(source.Readiness.TryGet("X", out var status), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status!.State, Is.EqualTo(VolumeWatchState.CatchingUp));
            Assert.That(status.WatchStateVersion, Is.EqualTo(version));
            Assert.That(source.Readiness.RecentTransitions[^1].State, Is.EqualTo("Recovering"));
            Assert.That(source.Readiness.RecentTransitions.Count(item => item.Version == version), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task RecordedWatchTransition_IsStampedWithTheInjectedClockInstant()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(
            await files.OpenMftIndexAsync(scripted, 'X'), "X");
        var instant = new DateTimeOffset(2031, 4, 5, 6, 7, 8, TimeSpan.Zero);
        var clock = new FakeTimeProvider(instant);
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner)) { Clock = clock };
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        var watch = owner.Indices.Single().Status.Watch;
        var version = watch.StateVersion + 10;
        clock.Advance(TimeSpan.FromMinutes(3));
        var fault = SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, 'X', new IOException("recovering"));

        source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange(
            'X', watch with { State = WatchState.Recovering, StateVersion = version }, fault));

        var transition = source.Readiness.RecentTransitions.Single(item => item.Version == version);
        Assert.That(transition.ObservedAt, Is.EqualTo(instant + TimeSpan.FromMinutes(3)));
    }

    [Test]
    public async Task CaughtUpWork_SupersededBeforeItStarts_DoesNotPublishStaleReadiness()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        var captured = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        source.ReconciliationCapturedForTest = drive =>
        {
            var watch = owner.Indices.Single().Status.Watch;
            var version = watch.StateVersion + 10;
            source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange(drive,
                watch with { State = WatchState.CaughtUp, StateVersion = version }, null));
            source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange(drive,
                watch with { State = WatchState.Recovering, StateVersion = version + 1 }, null));
            captured.TrySetResult(version);
        };
        await using var sourceLifetime = source;
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        var snapshots = new ConcurrentQueue<VolumeReadinessSnapshot>();
        source.ReadinessChanged += snapshots.Enqueue;

        scripted.WatchFor('X').FailVolume(new IOException("X failed"));
        var staleVersion = await captured.Task.WaitAsync(TestContext.CurrentContext.CancellationToken);
        await source.WaitForCatchUpWorkForTestAsync();

        Assert.That(source.Readiness.TryGet("X", out var current), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(current!.State, Is.EqualTo(VolumeWatchState.CatchingUp));
            Assert.That(current.WatchStateVersion, Is.EqualTo(staleVersion + 1));
            Assert.That(snapshots.Any(snapshot => snapshot.TryGet("X", out var status) &&
                status.State == VolumeWatchState.CaughtUp && status.WatchStateVersion == staleVersion), Is.False);
        }
    }

    [Test]
    public async Task TwoDriveVersionsAreIndependent()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(
            await files.OpenMftIndicesAsync(scripted, 'X', 'Y'), "X", "Y");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        await source.ArmAndCatchUpAsync(["X", "Y"], CancellationToken.None);
        var versionX = owner.Indices.Select(owned => owned.Status).Single(d => d.Root == new VolumeKey('X')).Watch.StateVersion;
        var versionY = owner.Indices.Select(owned => owned.Status).Single(d => d.Root == new VolumeKey('Y')).Watch.StateVersion;
        var watchX = owner.Indices.Select(owned => owned.Status).Single(drive => drive.Root == new VolumeKey('X')).Watch;
        var watchY = owner.Indices.Select(owned => owned.Status).Single(drive => drive.Root == new VolumeKey('Y')).Watch;
        source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange('X', watchX with { State = WatchState.Recovering, StateVersion = versionX + 100 },
            SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, 'X', new IOException("X recovering"))));
        source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange('Y', watchY with { State = WatchState.Recovering, StateVersion = versionY + 1 },
            SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, 'Y', new IOException("Y recovering"))));
        var foundX = source.Readiness.TryGet("X", out var statusX);
        Assert.That(foundX, Is.True);
        var statusXVersion = statusX!.WatchStateVersion;
        Assert.That(statusXVersion, Is.EqualTo(versionX + 100));
        var foundY = source.Readiness.TryGet("Y", out var statusY);
        Assert.That(foundY, Is.True);
        var statusYVersion = statusY!.WatchStateVersion;
        Assert.That(statusYVersion, Is.EqualTo(versionY + 1));
    }

    [Test]
    public async Task OlderEventIgnoredAfterNewerSeedOrEvent()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(
            await files.OpenMftIndexAsync(scripted, 'X'), "X");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        using var signals = new WatchSignals(source, owner.Indices);
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        var initialVersion = owner.Indices.Single().Status.Watch.StateVersion;
        var intermediateVersion = initialVersion + 5;
        var watch = owner.Indices.Single().Status.Watch;
        source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange('X', watch with { State = WatchState.Recovering, StateVersion = intermediateVersion },
            SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, 'X', new IOException("recovering"))));
        var countBefore = source.Readiness.RecentTransitions.Count;

        // Deliver older event: should be ignored
        source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange('X', watch with { State = WatchState.CaughtUp, StateVersion = intermediateVersion - 1 }, null));
        Assert.That(source.Readiness.RecentTransitions, Has.Count.EqualTo(countBefore));
        var foundStatus = source.Readiness.TryGet("X", out var status);
        Assert.That(foundStatus, Is.True);
        var statusVersion = status!.WatchStateVersion;
        Assert.That(statusVersion, Is.EqualTo(intermediateVersion));

        // Deliver strictly newer event: should be accepted
        var newerVersion = intermediateVersion + 1;
        source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange('X', watch with { State = WatchState.CaughtUp, StateVersion = newerVersion }, null));
        await signals.WhenAsync(() => source.Readiness.TryGet("X", out var s) && s.WatchStateVersion == newerVersion &&
            s.State == VolumeWatchState.CaughtUp);
        Assert.That(source.Readiness.TryGet("X", out var updated), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated!.State, Is.EqualTo(VolumeWatchState.CaughtUp));
            Assert.That(updated.WatchStateVersion, Is.EqualTo(newerVersion));
            Assert.That(source.Readiness.RecentTransitions, Has.Count.EqualTo(countBefore + 1));
        }
    }

    [Test]
    public async Task ReconciliationJob_SupersededByNewerVersion_DoesNotPublishOlderCaughtUp()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("oldrepo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        files.BeforeProduceAsync = (_, token) => release.Task.WaitAsync(token);

        long next = 0;
        var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        source.ReconciliationCapturedForTest = drive =>
        {
            next = owner.Indices.Select(owned => owned.Status).Single(item => item.Root == new VolumeKey(drive)).Watch.StateVersion + 1;
            var watch = owner.Indices.Select(owned => owned.Status).Single(item => item.Root == new VolumeKey(drive)).Watch;
            source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange(drive, watch with { State = WatchState.Recovering, StateVersion = next },
                SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, drive, new IOException("newer recovery"))));
        };
        await using var sourceLifetime = source;
        using var signals = new WatchSignals(source, owner.Indices);
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        await using var reader = source.WatchAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);

        scripted.WatchFor('X').FailVolume(new IOException("X failed"));
        await signals.WhenAsync(() => owner.Indices.Single().Status.Watch.State == WatchState.Recovering);
        files.AddMarker("newrepo");
        release.SetResult();

        // The reconciliation batch is delivered
        var reconciled = await reader.MoveNextAsync().AsTask().WaitAsync(TestContext.CurrentContext.CancellationToken);
        Assert.That(reconciled, Is.True);
        var reconciliationEntries = reader.Current.Entries;
        Assert.That(reconciliationEntries, Does.Contain(new VolumeChangeEntry(@"X:\newrepo\.git", VolumeEntryKind.Created)));

        // The source still reads CatchingUp at next, not CaughtUp at the older version
        var foundStatus = source.Readiness.TryGet("X", out var status);
        Assert.That(foundStatus, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status!.State, Is.EqualTo(VolumeWatchState.CatchingUp));
            Assert.That(status.WatchStateVersion, Is.EqualTo(next));
        }

        // Submit CaughtUp at next + 1 and wait for that exact published version
        source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange('X', owner.Indices.Single().Status.Watch with { State = WatchState.CaughtUp, StateVersion = next + 1 }, null));
        await signals.WhenAsync(() => source.Readiness.TryGet("X", out var s) && s.WatchStateVersion == next + 1 &&
            s.State == VolumeWatchState.CaughtUp);
        Assert.That(source.Readiness.TryGet("X", out var caughtUp), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(caughtUp!.State, Is.EqualTo(VolumeWatchState.CaughtUp));
            Assert.That(caughtUp.WatchStateVersion, Is.EqualTo(next + 1));
        }
    }

    [Test]
    public void HistorySurvivesSiblingUpdatesAndIsBounded()
    {
        var session = Guid.NewGuid();
        var snapshot = VolumeReadinessSnapshot.Empty;
        for (var version = 1; version <= 70; version++)
        {
            snapshot = snapshot.WithTransition(new VolumeWatchTransition(
                session, "X", version, "Recovering", null, DateTimeOffset.UnixEpoch));
        }

        var previous = snapshot;
        snapshot = snapshot.With(VolumeWatchStatus.CaughtUp("Y", VolumeBlockOrigin.Cold));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot.RecentTransitions.Select(item => item.Version),
                    Is.EqualTo(Enumerable.Range(7, 64).Select(value => (long)value)));
            Assert.That(previous.Volumes, Is.Empty);
            Assert.That(snapshot.RecentTransitions, Is.EqualTo(previous.RecentTransitions));
        }
    }

    /// <summary>
    /// One scripted index and source. The first rescan after the open is held until the drive has
    /// been seen recovering; the second is held until <see cref="ReleaseHeldRescan" />. A second fault is injected once, either while
    /// the first recovery's reconciliation runs or from inside the first recovered CaughtUp
    /// publication, and every CaughtUp publication records whether MFTLib read the drive CaughtUp.
    /// </summary>
    sealed class Scenario : IAsyncDisposable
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

    sealed class StartupObservationLog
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

    static (bool IsCompleted, TaskStatus Status) SampleTaskState(Task task)
    {
        var status = task.Status;
        var isCompleted = status is TaskStatus.RanToCompletion or TaskStatus.Faulted or TaskStatus.Canceled;
        return (isCompleted, status);
    }
}
