using System.Collections.Concurrent;
using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests.Watch;

/// <summary>
/// A checkpoint lost while a drive is watched, driven through the library's journal window
/// override rather than a hand-built status. The override is process-global, so the fixture is
/// non-parallel and the scope outlives every awaited step; the source and index are disposed
/// before it.
/// </summary>
[TestFixture]
[NonParallelizable]
public class IndexVolumeChangeSourceCheckpointLossTests
{
    static readonly SyntheticJournalWindow Healthy = new(PackedIndexFixture.JournalIdentifier, 0, 5_000, 64, 8_192);
    static readonly SyntheticJournalWindow Lost = new(PackedIndexFixture.JournalIdentifier, 1_500, 5_000, 64, 8_192);

    [Test]
    public async Task MidWatchCheckpointLoss_RecoversTheDriveWhileTheHealthyDriveKeepsDelivering()
    {
        var windows = new ConcurrentDictionary<char, SyntheticJournalWindow>
        {
            ['X'] = Healthy,
            ['Y'] = Healthy
        };
        using var scope = JournalIsolation.OverrideJournalWindow(
            drive => windows.TryGetValue(drive.Letter, out var window) ? window : null);
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = new MftIndexSession(await files.OpenMftIndicesAsync(scripted, 'X', 'Y'), null, ["X", "Y"],
            new Dictionary<string, string>());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        files.BeforeProduceAsync = (_, token) => release.Task.WaitAsync(token);
        var warnings = new ConcurrentQueue<JournalWarning>();
        using var cancellation = new CancellationTokenSource();
        IAsyncEnumerator<VolumeChangeBatch>? reader = null;
        var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        try
        {
            source.JournalWarningDetected += warnings.Enqueue;
            using var signals = new WatchSignals(source, owner.Indices);
            await source.ArmAndCatchUpAsync(["X", "Y"], CancellationToken.None);
            reader = source.WatchAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);

            windows['X'] = Lost;
            scripted.WatchFor('X').FailVolume(new IOException("X journal moved on"));
            await signals.WhenAsync(() =>
                owner.Indices.Select(owned => owned.Status).Single(drive => drive.Root == new VolumeKey('X')).Watch.State ==
                WatchState.Recovering &&
                source.Readiness.TryGet("X", out var recovering) &&
                recovering.State == VolumeWatchState.CatchingUp &&
                warnings.Any(warning => warning.Loss.DetectedDuring == JournalCheckpointLossDetection.LiveWatch));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(source.Readiness.TryGet("X", out var recovering), Is.True);
                Assert.That(recovering!.State, Is.EqualTo(VolumeWatchState.CatchingUp));
                Assert.That(source.Readiness.TryGet("Y", out var healthy), Is.True);
                Assert.That(healthy!.State, Is.EqualTo(VolumeWatchState.CaughtUp));
                Assert.That(warnings.Select(warning => warning.Loss.DetectedDuring),
                    Is.EqualTo([JournalCheckpointLossDetection.LiveWatch]));
            }

            await scripted.WatchFor('Y').PublishBatchAsync([PackedIndexFixture.Entry(50, 6, "while-x-recovers", SyntheticJournalReason.FileCreate)], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
            var delivered = await reader.MoveNextAsync().AsTask().WaitAsync(TestContext.CurrentContext.CancellationToken);
            Assert.That(delivered, Is.True);
            var current = reader.Current;
            Assert.That(current.Volume, Is.EqualTo("Y"));

            // The recovery rescan reads a journal that holds its new cursor.
            windows['X'] = Healthy;
            release.SetResult();
            await signals.WhenAsync(() => source.Readiness.TryGet("X", out var caughtUp) &&
                                          caughtUp.State == VolumeWatchState.CaughtUp);
            await scripted.WatchFor('X').PublishBatchAsync([PackedIndexFixture.Entry(51, 6, "after-recovery", SyntheticJournalReason.FileCreate)], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1003), TestContext.CurrentContext.CancellationToken);

            var recovered = await reader.MoveNextAsync().AsTask().WaitAsync(TestContext.CurrentContext.CancellationToken);
            Assert.That(recovered, Is.True);
            var recoveredBatch = reader.Current;
            Assert.That(recoveredBatch.Volume, Is.EqualTo("X"));
            var recoveryStartCount = scripted.Starts.Count(start => start.Volume == 'X');
            Assert.That(recoveryStartCount, Is.EqualTo(2));
            // The hint the consumers hold follows the drive to the end of the same episode.
            await VerifyFinalWarningsAsync(warnings, signals);
        }
        finally
        {
            if (reader is not null)
            {
                await reader.DisposeAsync();
            }

            await source.DisposeAsync();
            await owner.DisposeAsync();
        }
    }

    [Test]
    public async Task FaultStillAwaitingItsRecoveryAsTheArmEnds_DoesNotExcludeTheDrive()
    {
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var faultReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFaultReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The library reads the journal before it settles a fault into its recovery, so holding that
        // read ends the arm with the fault pending and the drive's status still at CaughtUp.
        using var scope = JournalIsolation.OverrideJournalWindow(_ =>
        {
            faultReading.TrySetResult();
            releaseFaultReading.Task.Wait(cancellation);
            return Healthy;
        });
        using var files = new PackedIndexFixture();
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        var index = owner.Indices.Single();
        var sourceUnderTest = new TaskCompletionSource<IndexVolumeChangeSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner))
        {
            StartupCatchUpSettledForTest = async drive =>
            {
                var live = await sourceUnderTest.Task;
                using var hookSignals = new WatchSignals(live, owner.Indices);
                await hookSignals.WhenAsync(() => live.Readiness.TryGet("X", out var published) &&
                                                  published.State == VolumeWatchState.CaughtUp);
                scripted.WatchFor(drive).FailVolume(new IOException("X failed as the arm ended"));
                await faultReading.Task;
            }
        };
        using var signals = new WatchSignals(source, owner.Indices);
        sourceUnderTest.SetResult(source);
        try
        {
            var result = await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(index.Status.Watch.State, Is.EqualTo(WatchState.CaughtUp), "The arm ended inside the window.");
                Assert.That(result.Errors, Is.Empty);
                Assert.That(source.Readiness.TryGet("X", out var armed), Is.True);
                Assert.That(armed!.State, Is.Not.EqualTo(VolumeWatchState.Excluded));
            }

            releaseFaultReading.SetResult();
            await signals.WhenAsync(() => scripted.Starts.Count == 2 &&
                                          index.Status.Watch.State == WatchState.CaughtUp &&
                                          source.Readiness.TryGet("X", out var recovered) &&
                                          recovered.State == VolumeWatchState.CaughtUp &&
                                          recovered.WatchStateVersion == index.Status.Watch.Version);
        }
        finally
        {
            // Disposal waits for the pump, which a failed assertion would leave parked in the read.
            releaseFaultReading.TrySetResult();
        }
    }

    static async Task VerifyFinalWarningsAsync(ConcurrentQueue<JournalWarning> warnings, WatchSignals signals)
    {
        await signals.WhenAsync(() => warnings.Last().WatchState == WatchState.CaughtUp);
        var finalWarnings = warnings.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(finalWarnings.Select(warning => warning.Loss).Distinct().Count(), Is.EqualTo(1));
            Assert.That(finalWarnings[^1].Message, Does.Contain("was rescanned and the watch has caught up"));
            Assert.That(finalWarnings[^1].Message, Does.Not.Contain("is being rescanned"));
        }
    }

    [Test]
    public async Task RefusedStartWhileRecovering_KeepsDriveVisibleAndDeliversEventsAfterRecovery()
    {
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var windows = new ConcurrentDictionary<char, SyntheticJournalWindow> { ['X'] = Healthy };
        using var scope = JournalIsolation.OverrideJournalWindow(
            drive => windows.TryGetValue(drive.Letter, out var window) ? window : null);
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var sharedSource = SyntheticIndexSource.Create(files.Producer, scripted);
        var second = await files.OpenMftIndexAsync(sharedSource, 'X');
        var first = await files.OpenMftIndexAsync(sharedSource, 'X');
        var recoveringReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecoveringGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveryScanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecoveryScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = PackedIndexFixture.Owner(second, "X");
        var clock = new FakeTimeProvider(FixedTime.Offset);
        var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner)) { Clock = clock };
        IAsyncEnumerator<VolumeChangeBatch>? reader = null;
        try
        {
            await first.StartWatchingAsync(cancellation);
            await first.WaitForCatchUpAsync(cancellation);
            first.WatchChanged += change =>
            {
                if (change.Watch.State == WatchState.Recovering)
                {
                    recoveringReached.TrySetResult();
                    releaseRecoveringGate.Task.Wait(cancellation);
                }
            };
            files.BeforeProduceAsync = (_, token) =>
            {
                recoveryScanStarted.TrySetResult();
                return releaseRecoveryScan.Task.WaitAsync(token);
            };
            windows['X'] = Lost;
            scripted.WatchFor('X').FailVolume(new IOException("X journal moved on"));
            await recoveringReached.Task.WaitAsync(cancellation);

            var initialFailure = second.Status.Watch.FailureMessage;
            var driveFailures = new ConcurrentQueue<(string Drive, string Message)>();
            var deaths = new ConcurrentQueue<string>();
            source.DriveFailed += (drive, message) => driveFailures.Enqueue((drive, message));
            source.SourceDied += deaths.Enqueue;
            var arming = source.ArmAndCatchUpAsync(["X"], cancellation);
            while (string.Equals(second.Status.Watch.FailureMessage, initialFailure, StringComparison.Ordinal))
            {
                cancellation.ThrowIfCancellationRequested();
                await Task.Yield();
            }

            releaseRecoveringGate.TrySetResult();
            await source.PumpStarted.WaitAsync(cancellation);
            await recoveryScanStarted.Task.WaitAsync(cancellation);

            AssertRecoveringDuringRefusedStart(source, second, scripted, clock, arming, driveFailures, deaths);

            windows['X'] = Healthy;
            releaseRecoveryScan.TrySetResult();
            var armResult = await arming.WaitAsync(cancellation);
            reader = source.WatchAsync(cancellation).GetAsyncEnumerator(cancellation);
            await scripted.WatchFor('X').PublishBatchAsync(
                [PackedIndexFixture.Entry(52, 6, "post-recovery", SyntheticJournalReason.FileCreate)],
                new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1004), cancellation);
            var delivered = await reader.MoveNextAsync().AsTask().WaitAsync(cancellation);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(armResult.Errors, Is.Empty);
                Assert.That(driveFailures, Is.Empty);
                Assert.That(deaths, Is.Empty);
                Assert.That(source.Readiness.CaughtUpVolumes, Does.Contain("X"));
                Assert.That(scripted.Starts.Count(start => start.Volume == 'X'), Is.EqualTo(2));
                Assert.That(delivered, Is.True);
                Assert.That(reader.Current.Volume, Is.EqualTo("X"));
            }
        }
        finally
        {
            releaseRecoveringGate.TrySetResult();
            releaseRecoveryScan.TrySetResult();
            if (reader is not null)
            {
                await reader.DisposeAsync();
            }

            await source.DisposeAsync();
            await owner.DisposeAsync();
            await first.DisposeAsync();
        }
    }

    static void AssertRecoveringDuringRefusedStart(IndexVolumeChangeSource source, FileIndex second,
        ScriptedWatchSource scripted, FakeTimeProvider clock, Task arming,
        ConcurrentQueue<(string Drive, string Message)> driveFailures, ConcurrentQueue<string> deaths)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(driveFailures, Is.Empty);
            Assert.That(deaths, Is.Empty);
            Assert.That(arming.IsCompleted, Is.False);
            Assert.That(source.Readiness.TryGet("X", out var recovering), Is.True);
            Assert.That(recovering!.State, Is.EqualTo(VolumeWatchState.CatchingUp));
            Assert.That(source.Readiness.RecentTransitions.Any(transition =>
                transition.Volume == "X" &&
                transition.State == "Recovering" &&
                transition.ObservedAt == clock.GetUtcNow()), Is.True);
            Assert.That(second.Status.Watch.State, Is.EqualTo(WatchState.Recovering));
            Assert.That(scripted.Starts.Count(start => start.Volume == 'X'), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task RefusedStartWithNoRecoveryPending_ExcludesDriveAndReportsRescanNeeded()
    {
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var windows = new ConcurrentDictionary<char, SyntheticJournalWindow>
        {
            ['X'] = Healthy,
            ['Y'] = Healthy
        };
        using var scope = JournalIsolation.OverrideJournalWindow(
            drive => windows.TryGetValue(drive.Letter, out var window) ? window : null);
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var indices = await files.OpenMftIndicesAsync(scripted, 'X', 'Y');
        var owner = PackedIndexFixture.Owner(indices, "X", "Y");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner))
        {
            Clock = new FakeTimeProvider(FixedTime.Offset)
        };
        using var signals = new WatchSignals(source, owner.Indices);
        var driveFailures = new ConcurrentQueue<(string Drive, string Message)>();
        var deaths = new ConcurrentQueue<string>();
        source.DriveFailed += (drive, message) => driveFailures.Enqueue((drive, message));
        source.SourceDied += deaths.Enqueue;

        await indices[0].StartWatchingAsync(cancellation);
        await indices[0].WaitForCatchUpAsync(cancellation);
        windows['X'] = Lost;
        scripted.WatchFor('X').LoseChannel(new IOException("X channel lost"));
        await signals.WhenAsync(() => indices[0].Status.Watch.State == WatchState.Faulted);

        var armResult = await source.ArmAndCatchUpAsync(["X", "Y"], cancellation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.Readiness.TryGet("X", out var excluded), Is.True);
            Assert.That(excluded!.State, Is.EqualTo(VolumeWatchState.Excluded));
            Assert.That(driveFailures, Has.Count.EqualTo(1));
            var failure = driveFailures.Single();
            Assert.That(failure.Drive, Is.EqualTo("X"));
            Assert.That(failure.Message, Does.Contain("X:"));
            Assert.That(failure.Message, Does.Contain("rescan").IgnoreCase);
            Assert.That(failure.Message, Does.Not.Contain("FileIndex.RescanAsync"));
            Assert.That(armResult.Errors["X"], Is.EqualTo(failure.Message));
            Assert.That(source.Readiness.TryGet("Y", out var healthy), Is.True);
            Assert.That(healthy!.State, Is.EqualTo(VolumeWatchState.CaughtUp));
            Assert.That(deaths, Is.Empty);
            Assert.That(scripted.Starts.Count(start => start.Volume == 'X'), Is.EqualTo(1));
        }
    }

    static IEnumerable<TestCaseData> StartFailures =>
    [
        new TestCaseData(new IOException("Recovering"), false).SetArgDisplayNames("no retained loss"),
        new TestCaseData(new InvalidOperationException("Recovering"), true).SetArgDisplayNames("broker control failure"),
        new TestCaseData(new ObjectDisposedException(null, "Recovering"), true).SetArgDisplayNames("broker ended or declined")
    ];

    [TestCaseSource(nameof(StartFailures))]
    public async Task StartFailureClassification_IgnoresExceptionMessageText(Exception startFailure, bool afterRecoveredLoss)
    {
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var windows = new ConcurrentDictionary<char, SyntheticJournalWindow> { ['X'] = Healthy };
        using var scope = JournalIsolation.OverrideJournalWindow(
            drive => windows.GetValueOrDefault(drive.Letter, Healthy));
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var indices = await files.OpenMftIndicesAsync(scripted, 'X', 'Y');
        var owner = PackedIndexFixture.Owner(indices, "X", "Y");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner))
        {
            Clock = new FakeTimeProvider(FixedTime.Offset)
        };
        var driveFailures = new ConcurrentQueue<(string Drive, string Message)>();
        var deaths = new ConcurrentQueue<string>();
        source.DriveFailed += (drive, message) => driveFailures.Enqueue((drive, message));
        source.SourceDied += deaths.Enqueue;
        if (afterRecoveredLoss)
        {
            using var signals = new WatchSignals(null, indices);
            await indices[0].StartWatchingAsync(cancellation);
            await indices[0].WaitForCatchUpAsync(cancellation);
            // The recovery rescan reads a journal that holds its new cursor.
            files.BeforeProduceAsync = (_, _) =>
            {
                windows['X'] = Healthy;
                return Task.CompletedTask;
            };
            windows['X'] = Lost;
            scripted.WatchFor('X').FailVolume(new IOException("X journal moved on"));
            await signals.WhenAsync(() => indices[0].Status.Watch is
            { CheckpointLoss: not null, State: WatchState.CaughtUp });
            await indices[0].StopWatchingAsync(cancellation);
        }

        scripted.StartFailure = drive => drive == 'X' ? startFailure : null;
        var armResult = await source.ArmAndCatchUpAsync(["X", "Y"], cancellation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(indices[0].Status.Watch.CheckpointLoss is not null, Is.EqualTo(afterRecoveredLoss));
            Assert.That(indices[0].Status.Watch.State, Is.EqualTo(WatchState.Faulted));
            Assert.That(source.Readiness.TryGet("X", out var excluded), Is.True);
            Assert.That(excluded!.State, Is.EqualTo(VolumeWatchState.Excluded));
            Assert.That(driveFailures, Has.Count.EqualTo(1));
            var failure = driveFailures.Single();
            Assert.That(failure.Drive, Is.EqualTo("X"));
            Assert.That(failure.Message, Is.EqualTo("Recovering"));
            Assert.That(armResult.Errors["X"], Is.EqualTo("Recovering"));
            Assert.That(source.Readiness.TryGet("Y", out var healthy), Is.True);
            Assert.That(healthy!.State, Is.EqualTo(VolumeWatchState.CaughtUp));
            Assert.That(deaths, Is.Empty);
        }
    }
}
