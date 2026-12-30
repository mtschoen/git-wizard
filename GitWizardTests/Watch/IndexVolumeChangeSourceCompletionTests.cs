using System.Collections.Concurrent;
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
/// so the assertions compare versions rather than reading its state at publication time. The scripted
/// recovery harness and startup ordering log live in IndexVolumeChangeSourceCompletionFixture.
/// </summary>
[TestFixture]
public class IndexVolumeChangeSourceCompletionTests : IndexVolumeChangeSourceCompletionFixture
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
        var version = owner.Indices.Single().Status.Watch.Version + 10;
        var statusSnapshot = owner.Indices.Single().Status;
        var fault = SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, statusSnapshot.Root, new IOException("recovering"));
        var watch = statusSnapshot.Watch;
        source.ApplyWatchState('X', SyntheticNotifications.CreateWatchChange(statusSnapshot.Root, watch with { State = WatchState.Recovering, Version = version }, fault));
        source.ApplyWatchState('X', SyntheticNotifications.CreateWatchChange(statusSnapshot.Root, watch with { State = WatchState.CaughtUp, Version = version - 1 }, null));
        source.ApplyWatchState('X', SyntheticNotifications.CreateWatchChange(statusSnapshot.Root, watch with { State = WatchState.CaughtUp, Version = version }, null));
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
        var status = owner.Indices.Single().Status;
        var watch = status.Watch;
        var version = watch.Version + 10;
        clock.Advance(TimeSpan.FromMinutes(3));
        var fault = SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, status.Root, new IOException("recovering"));

        source.ApplyWatchState('X', SyntheticNotifications.CreateWatchChange(
            status.Root, watch with { State = WatchState.Recovering, Version = version }, fault));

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
            var version = watch.Version + 10;
            source.ApplyWatchState(drive, SyntheticNotifications.CreateWatchChange(new VolumeKey(drive),
                watch with { State = WatchState.CatchingUp, Version = version - 1 }, null));
            source.ApplyWatchState(drive, SyntheticNotifications.CreateWatchChange(new VolumeKey(drive),
                watch with { State = WatchState.CaughtUp, Version = version }, null));
            source.ApplyWatchState(drive, SyntheticNotifications.CreateWatchChange(new VolumeKey(drive),
                watch with { State = WatchState.Recovering, Version = version + 1 }, null));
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
    public async Task EventThatLeavesTheState_DuringCaughtUpCompletion_DoesNotDropTheCaughtUp()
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
            source.ApplyWatchState(drive, SyntheticNotifications.CreateWatchChange(new VolumeKey(drive),
                watch with { State = WatchState.CaughtUp, Version = watch.Version + 10 },
                SyntheticNotifications.CreateWatchFault(WatchFaultKind.CapacityExhausted, new VolumeKey(drive), new IOException("full"))));
            captured.TrySetResult(watch.Version);
        };
        await using var sourceLifetime = source;
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        using var signals = new WatchSignals(source, owner.Indices);

        scripted.WatchFor('X').FailVolume(new IOException("X failed"));
        var caughtUpVersion = await captured.Task.WaitAsync(TestContext.CurrentContext.CancellationToken);

        await signals.WhenAsync(() => source.Readiness.TryGet("X", out var status) &&
            status.State == VolumeWatchState.CaughtUp && status.WatchStateVersion == caughtUpVersion);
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
        var versionX = owner.Indices.Select(owned => owned.Status).Single(d => d.Root == new VolumeKey('X')).Watch.Version;
        var versionY = owner.Indices.Select(owned => owned.Status).Single(d => d.Root == new VolumeKey('Y')).Watch.Version;
        var watchX = owner.Indices.Select(owned => owned.Status).Single(drive => drive.Root == new VolumeKey('X')).Watch;
        var watchY = owner.Indices.Select(owned => owned.Status).Single(drive => drive.Root == new VolumeKey('Y')).Watch;
        source.ApplyWatchState('X', SyntheticNotifications.CreateWatchChange(new VolumeKey('X'), watchX with { State = WatchState.Recovering, Version = versionX + 100 },
            SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, new VolumeKey('X'), new IOException("X recovering"))));
        source.ApplyWatchState('Y', SyntheticNotifications.CreateWatchChange(new VolumeKey('Y'), watchY with { State = WatchState.Recovering, Version = versionY + 1 },
            SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, new VolumeKey('Y'), new IOException("Y recovering"))));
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
        var initialVersion = owner.Indices.Single().Status.Watch.Version;
        var intermediateVersion = initialVersion + 5;
        var watch = owner.Indices.Single().Status.Watch;
        source.ApplyWatchState('X', SyntheticNotifications.CreateWatchChange(new VolumeKey('X'), watch with { State = WatchState.Recovering, Version = intermediateVersion },
            SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, new VolumeKey('X'), new IOException("recovering"))));
        var countBefore = source.Readiness.RecentTransitions.Count;

        // Deliver older event: should be ignored
        source.ApplyWatchState('X', SyntheticNotifications.CreateWatchChange(new VolumeKey('X'), watch with { State = WatchState.CaughtUp, Version = intermediateVersion - 1 }, null));
        Assert.That(source.Readiness.RecentTransitions, Has.Count.EqualTo(countBefore));
        var foundStatus = source.Readiness.TryGet("X", out var status);
        Assert.That(foundStatus, Is.True);
        var statusVersion = status!.WatchStateVersion;
        Assert.That(statusVersion, Is.EqualTo(intermediateVersion));

        // Deliver strictly newer event: should be accepted
        var newerVersion = intermediateVersion + 1;
        source.ApplyWatchState('X', SyntheticNotifications.CreateWatchChange(new VolumeKey('X'), watch with { State = WatchState.CaughtUp, Version = newerVersion }, null));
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
            next = owner.Indices.Select(owned => owned.Status).Single(item => item.Root == new VolumeKey(drive)).Watch.Version + 1;
            var watch = owner.Indices.Select(owned => owned.Status).Single(item => item.Root == new VolumeKey(drive)).Watch;
            source.ApplyWatchState(drive, SyntheticNotifications.CreateWatchChange(new VolumeKey(drive), watch with { State = WatchState.Recovering, Version = next },
                SyntheticNotifications.CreateWatchFault(WatchFaultKind.Volume, new VolumeKey(drive), new IOException("newer recovery"))));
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
        source.ApplyWatchState('X', SyntheticNotifications.CreateWatchChange(new VolumeKey('X'), owner.Indices.Single().Status.Watch with { State = WatchState.CaughtUp, Version = next + 1 }, null));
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
}
