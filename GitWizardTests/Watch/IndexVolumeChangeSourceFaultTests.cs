using System.Collections.Concurrent;
using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Watch;

/// <summary>
/// How each <see cref="WatchFaultKind" /> reaches the source: a drive MFTLib recovers stays usable
/// and quiet, every other fault excludes its drive, and only an empty usable set is source death.
/// </summary>
[TestFixture]
public class IndexVolumeChangeSourceFaultTests
{

    [TestCase("drive")]
    [TestCase("apply")]
    public async Task RecoverableFault_KeepsTheDriveQuietlyAndReturnsItToCaughtUp(string kind)
    {
        await using var harness = await FaultHarness.StartAsync('X', 'Y');
        harness.Inject(kind, 'X');

        await harness.Scripted.WaitForStartAsync(new VolumeKey('X'), 2, TestContext.CurrentContext.CancellationToken);
        await harness.WhenAsync(() => harness.ReadinessOf('X') == VolumeWatchState.CaughtUp &&
                                   harness.StatusOf('X').Watch.State == WatchState.CaughtUp);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Scripted.Starts.Count(start => start.Volume == 'X'), Is.EqualTo(2));
            Assert.That(harness.Failures, Is.Empty);
            Assert.That(harness.Deaths, Is.Empty);
            Assert.That(harness.States('X'), Does.Contain(VolumeWatchState.CatchingUp),
                "A recovering drive reads as catching up until its recovered watch catches up.");
        }

        Assert.That(await harness.ReadAsync(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Current.Volume, Is.EqualTo("X"));
            Assert.That(harness.Current.Entries, Is.EqualTo([
                new VolumeChangeEntry(@"X:\repo\.git", VolumeEntryKind.Modified)
            ]), "The recovered drive's surviving repository is refreshed.");
        }

        await harness.Scripted.WatchFor('X').PublishBatchAsync([PackedIndexFixture.Entry(60, 6, "after-recovery", SyntheticJournalReason.FileCreate)], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1003), TestContext.CurrentContext.CancellationToken);
        Assert.That(await harness.ReadAsync(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Current.Volume, Is.EqualTo("X"));
            Assert.That(harness.Current.Entries.Single().FullPath, Is.EqualTo(@"X:\repo\after-recovery"));
        }
    }

    [Test]
    public async Task LastUsableDriveRecovering_IsNotSourceDeath()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await FaultHarness.StartAsync(['X'],
            token => release.Task.WaitAsync(token));
        harness.Scripted.WatchFor('X').FailVolume(new IOException("X failed"));

        await harness.WhenAsync(() => harness.StatusOf('X').Watch.State == WatchState.Recovering &&
                                   harness.ReadinessOf('X') == VolumeWatchState.CatchingUp);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Deaths, Is.Empty);
            Assert.That(harness.Failures, Is.Empty);
            Assert.That(harness.PendingRead.IsCompleted, Is.False, "The reader stays open while the drive recovers.");
        }

        release.SetResult();
        await harness.WhenAsync(() => harness.ReadinessOf('X') == VolumeWatchState.CaughtUp);
        await harness.Scripted.WatchFor('X').PublishBatchAsync([PackedIndexFixture.Entry(60, 6, "recovered", SyntheticJournalReason.FileCreate)], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1003), TestContext.CurrentContext.CancellationToken);
        var recovered = await harness.ReadAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovered, Is.True);
            Assert.That(harness.Deaths, Is.Empty);
        }
    }

    [TestCase("channel", "channel lost")]
    [TestCase("ended", "ended without being stopped")]
    public async Task ChannelFault_ExcludesTheDrive_AndTheLastExclusionIsSourceDeath(string kind, string message)
    {
        await using var harness = await FaultHarness.StartAsync('X', 'Y');
        harness.Inject(kind, 'X');

        await harness.WhenAsync(() => harness.Failures.Length == 1 &&
                                   harness.ReadinessOf('X') == VolumeWatchState.Excluded);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Failures.Single().Drive, Is.EqualTo("X"));
            Assert.That(harness.Failures.Single().Message, Does.Contain(message));
            Assert.That(harness.Deaths, Is.Empty);
            Assert.That(harness.Scripted.Starts.Count(start => start.Volume == 'X'), Is.EqualTo(1),
                "A lost channel is not recovered automatically.");
        }

        await harness.Scripted.WatchFor('Y').PublishBatchAsync([PackedIndexFixture.Entry(50, 6, "survivor", SyntheticJournalReason.FileCreate)], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
        var survivor = await harness.ReadAsync();
        Assert.That(survivor, Is.True);
        var current = harness.Current;
        Assert.That(current.Volume, Is.EqualTo("Y"));

        harness.Inject(kind, 'Y');
        var terminal = await harness.ReadAsync();
        Assert.That(terminal, Is.False);
        var deaths = harness.Deaths;
        Assert.That(deaths, Has.Length.EqualTo(1));
        Assert.That(deaths.Single(), Does.Contain(message));
    }

    [Test]
    public async Task FailedRecovery_ExcludesTheDrive_AndIsSourceDeathForTheLastDrive()
    {
        await using var harness = await FaultHarness.StartAsync('X');
        harness.Scripted.StartFailure = _ => new IOException("restart refused");
        harness.Scripted.WatchFor('X').FailVolume(new IOException("X failed"));

        Assert.That(await harness.ReadAsync(), Is.False);
        await harness.WhenAsync(() => harness.ReadinessOf('X') == VolumeWatchState.Excluded);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Failures.Single().Drive, Is.EqualTo("X"));
            Assert.That(harness.Deaths, Has.Length.EqualTo(1));
            Assert.That(harness.StatusOf('X').Watch.FailureMessage, Is.Not.Null);
        }
    }

    [Test]
    public async Task RescanRestartFault_ExcludesTheDrive()
    {
        await using var harness = await FaultHarness.StartAsync('X', 'Y');
        harness.Scripted.StartFailure = drive => drive == 'X' ? new IOException("restart refused") : null;

        await harness.Owner.IndexFor(new VolumeKey('X'))!.RescanAsync(CancellationToken.None);

        await harness.WhenAsync(() => harness.Failures.Length == 1 &&
                                   harness.ReadinessOf('X') == VolumeWatchState.Excluded);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Failures.Single().Drive, Is.EqualTo("X"));
            Assert.That(harness.Deaths, Is.Empty);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task LostCatchUpDuringRecovery_KeepsTheDriveUntilMftLibStopsRetrying(bool recovers)
    {
        await using var harness = await FaultHarness.StartAsync('X', 'Y');
        var lossPending = 1;
        harness.Files.CatchUpLoss = _ => !recovers || Interlocked.Exchange(ref lossPending, 0) == 1
            ? SyntheticCheckpointLoss.WithJournalPositions(SyntheticNotifications.CreateJournalCheckpointLoss('X', JournalCheckpointLossCause.CheckpointTrimmed, JournalCheckpointLossDetection.ScanCatchUp, new UsnJournalSettings { MaximumSize = 1024, AllocationDelta = 64 }), 1000, 2000, 3000)
            : null;
        harness.Scripted.WatchFor('X').FailVolume(new IOException("X failed"));

        if (recovers)
        {
            await harness.WhenAsync(() => harness.ReadinessOf('X') == VolumeWatchState.CaughtUp &&
                                       harness.StatusOf('X').Watch.State == WatchState.CaughtUp);
            Assert.That(harness.Failures, Is.Empty);
        }
        else
        {
            await harness.WhenAsync(() => harness.Failures.Length >= 1 &&
                                       harness.ReadinessOf('X') == VolumeWatchState.Excluded);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(harness.Failures.Select(failure => failure.Drive), Is.All.EqualTo("X"));
                Assert.That(harness.Failures[0].Message, Does.Contain("cannot be watched"));
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.StatusOf('X').Watch.IsRecoveryStopped, Is.EqualTo(!recovers));
            Assert.That(harness.Deaths, Is.Empty);
        }
    }

    [Test]
    public async Task SubscriberFault_ReachesTheReaderAsAnError()
    {
        await using var harness = await FaultHarness.StartAsync('X', 'Y');
        harness.Owner.IndexFor(new VolumeKey('X'))!.Changed += _ => throw new InvalidOperationException("subscriber failed");
        await harness.Scripted.WatchFor('X').PublishBatchAsync([PackedIndexFixture.Entry(50, 6, "changed", SyntheticJournalReason.FileCreate)], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);

        Assert.That(await harness.ReadAsync(), Is.True);
        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.ReadAsync());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.Message, Is.EqualTo("subscriber failed"));
            Assert.That(harness.Deaths, Is.Empty);
            Assert.That(harness.Failures, Is.Empty);
        }
    }

    [Test]
    public async Task CapacityWarningSubscriberFault_ReachesTheReaderAsAnError()
    {
        await using var harness = await FaultHarness.StartAsync('X', 'Y');
        harness.Source.CapacityWarningsChanged += () => throw new InvalidOperationException("capacity subscriber failed");
        await harness.Scripted.WatchFor('X').PublishBatchAsync([
            PackedIndexFixture.Entry(60, 6, "before", SyntheticJournalReason.FileCreate),
            PackedIndexFixture.Entry((ulong)uint.MaxValue + 1, 6, "huge", SyntheticJournalReason.FileCreate)
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1003), TestContext.CurrentContext.CancellationToken);

        Assert.That(await harness.ReadAsync(), Is.True);
        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.ReadAsync());
        Assert.That(exception!.Message, Is.EqualTo("capacity subscriber failed"));
    }

    [Test]
    public async Task TerminalFaultSubscriberFailures_ReachTheReaderWithoutSuppressingDeath()
    {
        await using var harness = await FaultHarness.StartAsync('X');
        var deathObserved = false;
        harness.Source.DriveFailed += (_, _) => throw new InvalidOperationException("drive subscriber failed");
        harness.Source.SourceDied += _ =>
        {
            deathObserved = true;
            throw new InvalidOperationException("death subscriber failed");
        };
        harness.Inject("channel", 'X');

        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.ReadAsync());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.Message, Is.EqualTo("drive subscriber failed"));
            Assert.That(deathObserved, Is.True);
        }
    }

    [Test]
    public async Task WatchStateWarningSubscriberFault_ExcludesTheDrive()
    {
        await using var harness = await FaultHarness.StartAsync('X', 'Y');
        var status = harness.StatusOf('X');
        var loss = FakeJournalSettingsSource.TrimmedLoss('X', 1024, 4096,
            detectedDuring: JournalCheckpointLossDetection.LiveWatch);
        var faulted = status with { VolumeSerial = 12345u, Watch = status.Watch with { CheckpointLoss = loss } };
        harness.Source.ProcessFaultedDrive(faulted, harness.Owner, new GitWizardConfiguration());
        harness.Source.JournalWarningDetected += _ => throw new InvalidOperationException("warning subscriber failed");

        harness.Source.ApplyWatchState(SyntheticNotifications.CreateWatchStateChange('X',
            faulted.Watch with { State = WatchState.Recovering, StateVersion = faulted.Watch.StateVersion + 10 }, null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.ReadinessOf('X'), Is.EqualTo(VolumeWatchState.Excluded));
            Assert.That(harness.ReadinessOf('Y'), Is.EqualTo(VolumeWatchState.CaughtUp));
        }
    }

    [TestCase(WatchFaultKind.Volume, false, true)]
    [TestCase(WatchFaultKind.Apply, false, true)]
    [TestCase(WatchFaultKind.CatchUpLost, false, true)]
    [TestCase(WatchFaultKind.CatchUpLost, true, false)]
    [TestCase(WatchFaultKind.Channel, false, false)]
    [TestCase(WatchFaultKind.Recovery, false, false)]
    [TestCase(WatchFaultKind.RescanRestart, false, false)]
    public void OnlyFaultsMftLibRecoversKeepTheDrive(WatchFaultKind kind, bool recoveryStopped, bool recovering)
    {
        Exception exception = kind == WatchFaultKind.CatchUpLost
            ? SyntheticNotifications.CreateJournalCatchUpLostException(recoveryStopped, "lost")
            : new IOException("failed");

        Assert.That(SyntheticNotifications.CreateWatchFault(kind, 'X', exception).IsRecovering,
            Is.EqualTo(recovering));
    }

    [Test]
    public async Task StopDuringRecovery_EndsTheObservation()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = await FaultHarness.StartAsync(['X'],
            token => release.Task.WaitAsync(token));
        try
        {
            harness.Scripted.WatchFor('X').FailVolume(new IOException("X failed"));
            await harness.WhenAsync(() => harness.StatusOf('X').Watch.State == WatchState.Recovering);
        }
        finally
        {
            await harness.DisposeAsync().AsTask();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Owner.IsDisposed, Is.True);
            Assert.That(harness.Deaths, Is.Empty);
        }
    }

    [Test]
    public async Task CancellationAfterRescanProduction_PreservesSnapshotAndWatch()
    {
        await using var harness = await FaultHarness.StartAsync('X');
        var originalWatch = harness.Scripted.WatchFor('X');
        harness.Files.AddMarker("after-cancellation");
        using var cancellation = new CancellationTokenSource();
        Action cancel = cancellation.Cancel;
        harness.Files.CatchUpLoss = _ =>
        {
            cancel();
            return null;
        };
        var cancellationToken = cancellation.Token;
        try
        {
            var rescan = harness.Owner.IndexFor(new VolumeKey('X'))!.RescanAsync(cancellationToken);
            Assert.That(async () => await rescan.WaitAsync(TestContext.CurrentContext.CancellationToken),
                Throws.InstanceOf<OperationCanceledException>());
        }
        finally
        {
            harness.Files.CatchUpLoss = null;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Owner.IndexSet.Search(new SearchQuery(".git", NameMatchMode.Exact), TestContext.CurrentContext.CancellationToken)
                    .Select(entry => entry.Parent!.Value.Name), Is.EqualTo(["repo"]));
            Assert.That(harness.Scripted.WatchFor('X'), Is.SameAs(originalWatch));
            Assert.That(harness.ReadinessOf('X'), Is.EqualTo(VolumeWatchState.CaughtUp));
            Assert.That(harness.Failures, Is.Empty);
            Assert.That(harness.Deaths, Is.Empty);
        }

        await harness.Owner.IndexFor(new VolumeKey('X'))!.RescanAsync(CancellationToken.None).WaitAsync(TestContext.CurrentContext.CancellationToken);
        await harness.WhenAsync(() => harness.ReadinessOf('X') == VolumeWatchState.CaughtUp);
        Assert.That(harness.Owner.IndexSet.Search(new SearchQuery(".git", NameMatchMode.Exact), TestContext.CurrentContext.CancellationToken)
            .Select(entry => entry.Parent!.Value.Name), Is.EquivalentTo(["repo", "after-cancellation"]));
    }

    [Test]
    public async Task SettledCatchUpCallbackFailure_IsContainedAndDriveStillCatchesUp()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner))
        {
            StartupCatchUpSettledForTest = _ => throw new IOException("settled callback failed")
        };

        var result = await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(source.Readiness.CaughtUpVolumes, Is.EqualTo(["X"]));
        }
    }

    [Test]
    public async Task StartupFailure_ExcludesOnlyTheFailedDriveAndPreservesItsQueryableSnapshot()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource
        {
            CatchUpOnStart = true,
            StartFailure = drive => drive == 'X' ? new IOException("start refused") : null
        };
        var indices = await files.OpenMftIndicesAsync(scripted, 'X', 'Y');
        var owner = PackedIndexFixture.Owner(indices, "X", "Y");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        var failures = new ConcurrentQueue<(string Drive, string Message)>();
        source.DriveFailed += (drive, message) => failures.Enqueue((drive, message));

        var result = await source.ArmAndCatchUpAsync(["X", "Y"], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Errors["X"], Does.Contain("start refused"));
            Assert.That(result.Errors.ContainsKey("Y"), Is.False);
            Assert.That(failures.Any(failure => failure.Drive == "X" && failure.Message.Contains("start refused")), Is.True);
        }

        var foundFailed = source.Readiness.TryGet("X", out var failed);
        Assert.That(foundFailed, Is.True);
        var failedState = failed!.State;
        Assert.That(failedState, Is.EqualTo(VolumeWatchState.Excluded));
        var foundHealthy = source.Readiness.TryGet("Y", out var healthy);
        Assert.That(foundHealthy, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(healthy!.State, Is.EqualTo(VolumeWatchState.CaughtUp));
            Assert.That(indices.Select(index => index.Status.State), Is.All.EqualTo(RootState.Ready));
            Assert.That(owner.IndexSet.Search(new SearchQuery(".git", NameMatchMode.Exact)).ToArray(), Has.Length.EqualTo(2));
        }
    }

    [Test]
    public async Task StartupWaitOnARecoveringDrive_FollowsItInsteadOfExcludingIt()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource();
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        var failures = new List<string>();
        source.DriveFailed += (drive, _) => failures.Add(drive);

        var arming = source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        await scripted.WaitForStartAsync('X', 1, CancellationToken.None);
        scripted.WatchFor('X').FailVolume(new IOException("X failed during catch-up"));
        await scripted.WaitForStartAsync('X', 2, CancellationToken.None);
        await scripted.WatchFor('X').PublishCaughtUpAsync(TestContext.CurrentContext.CancellationToken);

        var result = await arming;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(failures, Is.Empty);
        }

        var foundStatus = source.Readiness.TryGet("X", out var status);
        Assert.That(foundStatus, Is.True);
        var caughtUp = status!.State;
        Assert.That(caughtUp, Is.EqualTo(VolumeWatchState.CaughtUp));
    }

    internal sealed class FaultHarness : IAsyncDisposable
    {
        readonly CancellationTokenSource _cancellation = new();
        readonly List<VolumeReadinessSnapshot> _snapshots = [];
        IAsyncEnumerator<VolumeChangeBatch>? _reader;

        FaultHarness(PackedIndexFixture files, ScriptedWatchSource scripted, MftIndexSession owner,
            IndexVolumeChangeSource source)
        {
            Files = files;
            Scripted = scripted;
            Owner = owner;
            Source = source;
            source.SourceDied += reason =>
            {
                lock (_deaths)
                {
                    _deaths.Add(reason);
                }
            };
            source.DriveFailed += (drive, message) =>
            {
                lock (_failures)
                {
                    _failures.Add((drive, message));
                }
            };
            source.ReadinessChanged += snapshot =>
            {
                lock (_snapshots)
                {
                    _snapshots.Add(snapshot);
                }
            };
            _signals = new WatchSignals(source, owner.Indices);
        }

        readonly WatchSignals _signals;

        public Task WhenAsync(Func<bool> condition) => _signals.WhenAsync(condition);

        public ScriptedWatchSource Scripted { get; }
        public PackedIndexFixture Files { get; }
        public MftIndexSession Owner { get; }
        public IndexVolumeChangeSource Source { get; }
        readonly List<string> _deaths = [];
        readonly List<(string Drive, string Message)> _failures = [];

        public string[] Deaths
        {
            get
            {
                lock (_deaths)
                {
                    return [.. _deaths];
                }
            }
        }

        public (string Drive, string Message)[] Failures
        {
            get
            {
                lock (_failures)
                {
                    return [.. _failures];
                }
            }
        }
        /// <summary>The read the harness issued at start; later reads are issued by <see cref="ReadAsync" />.</summary>
        public Task<bool> PendingRead { get; private set; } = Task.FromResult(false);
        bool _pendingReadConsumed;
        public VolumeChangeBatch Current => _reader!.Current;

        public static Task<FaultHarness> StartAsync(params char[] drives) => StartAsync(drives, null);

        /// <summary>Opens, arms and starts reading a source over a scripted MFT index.</summary>
        /// <param name="drives">The drives to open and watch.</param>
        /// <param name="beforeRescan">Awaited before every production after the open: the recoveries' rescans.</param>
        /// <param name="beforeArm">Awaited with the opened indices before the source arms.</param>
        public static async Task<FaultHarness> StartAsync(char[] drives, Func<CancellationToken, Task>? beforeRescan,
            Func<IReadOnlyList<FileIndex>, Task>? beforeArm = null)
        {
            var files = new PackedIndexFixture();
            files.AddMarker("repo");
            var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
            var names = drives.Select(drive => drive.ToString()).ToArray();
            var index = await files.OpenMftIndicesAsync(scripted, drives);
            if (beforeRescan is not null)
            {
                files.BeforeProduceAsync = (_, token) => beforeRescan(token);
            }

            if (beforeArm is not null)
            {
                await beforeArm(index);
            }

            var owner = PackedIndexFixture.Owner(index, names);
            var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
            var harness = new FaultHarness(files, scripted, owner, source);
            await source.ArmAndCatchUpAsync(names, CancellationToken.None);
            harness._reader = source.WatchAsync(harness._cancellation.Token).GetAsyncEnumerator(harness._cancellation.Token);
            harness.PendingRead = harness._reader.MoveNextAsync().AsTask();
            return harness;
        }

        public void Inject(string kind, char drive)
        {
            switch (kind)
            {
                case "drive":
                    Scripted.WatchFor(drive).FailVolume(new IOException($"{drive} failed"));
                    break;
                case "apply":
                    Scripted.WatchFor(drive).FailApply(new IOException($"{drive} apply failed"));
                    break;
                case "channel":
                    Scripted.WatchFor(drive).LoseChannel(new IOException($"{drive} channel lost"));
                    break;
                default:
                    Scripted.WatchFor(drive).End();
                    break;
            }
        }

        public Task<bool> ReadAsync()
        {
            // Current stays valid until the next read is issued, so each read starts here.
            if (_pendingReadConsumed)
            {
                PendingRead = _reader!.MoveNextAsync().AsTask();
            }

            _pendingReadConsumed = true;
            return PendingRead.WaitAsync(TestContext.CurrentContext.CancellationToken);
        }

        public RootStatus StatusOf(char drive) => Owner.Indices.Select(owned => owned.Status).Single(status => status.Root == new VolumeKey(drive));

        public VolumeWatchState? ReadinessOf(char drive) =>
            Source.Readiness.TryGet(drive.ToString(), out var status) ? status.State : null;

        public VolumeWatchState[] States(char drive)
        {
            lock (_snapshots)
            {
                return [.. _snapshots.Select(snapshot => snapshot.TryGet(drive.ToString(), out var status)
                        ? status.State
                        : (VolumeWatchState?)null)
                    .OfType<VolumeWatchState>()];
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Source.DisposeAsync();
                if (_reader is not null)
                {
                    await _cancellation.CancelAsync();
                    try
                    {
                        await PendingRead.WaitAsync(TestContext.CurrentContext.CancellationToken);
                    }
                    catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException)
                    {
                        // The reader ends with the source; how it ends is each test's own assertion.
                    }
                }
            }
            finally
            {
                _signals.Dispose();
                _cancellation.Dispose();
                Files.Dispose();
            }
        }
    }
}
