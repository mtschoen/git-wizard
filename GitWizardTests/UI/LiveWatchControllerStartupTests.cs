using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.UI;

// Startup, event forwarding, scan errors and progress, split from LiveWatchControllerTests to keep each
// fixture under 500 lines.
[TestFixture]
public class LiveWatchControllerStartupTests : LiveWatchControllerFixture
{
    [Test]
    public async Task Start_AfterStopOrCancellation_DoesNotCreateSource()
    {
        var creations = 0;
        var controller = NewController(
            () => { creations++; return new ScriptedVolumeChangeSource(); },
            [], [], _ => { }, _ => { }, () => true);

        await controller.StopAsync();
        using var stoppedCancellation = new CancellationTokenSource();
        await controller.StartAsync(stoppedCancellation.Token);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var otherController = NewController(
            () => { creations++; return new ScriptedVolumeChangeSource(); },
            [], [], _ => { }, _ => { }, () => true);
        await otherController.StartAsync(cancelled.Token);

        Assert.That(creations, Is.Zero);
    }

    [Test]
    public async Task Start_NullSourceStartup_ReportsUnavailable()
    {
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Watch, false, false, []);
        var controller = new LiveWatchController(
            (_, _) => Task.FromResult(FakeLiveStartup.Unusable(request, "X", "not watchable")),
            _ => { }, _ => { }, () => true);
        DiscoveryInventory? unavailable = null;
        controller.StartupUnavailable += inventory => unavailable = inventory;

        await controller.StartAsync(CancellationToken.None);

        Assert.That(unavailable, Is.Not.Null);
        Assert.That(unavailable!.Errors, Does.ContainKey("X").WithValue("not watchable"));
    }

    [Test]
    public async Task Start_NullSourceStartupStoppedBeforeReturn_DoesNotReportUnavailable()
    {
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Watch, false, false, []);
        var startupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStartup = new TaskCompletionSource<WatchStartupResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new LiveWatchController(async (_, _) =>
        {
            startupEntered.TrySetResult();
            return await releaseStartup.Task;
        }, _ => { }, _ => { }, () => true);
        DiscoveryInventory? unavailable = null;
        controller.StartupUnavailable += inventory => unavailable = inventory;

        var running = controller.StartAsync(CancellationToken.None);
        await startupEntered.Task;
        await controller.StopAsync();
        releaseStartup.SetResult(FakeLiveStartup.Unusable(request, "X", "not watchable"));
        await running;

        Assert.That(unavailable, Is.Null);
    }

    [Test]
    public async Task Stop_DuringStartupAcquisition_DisposesTheAbandonedStartup()
    {
        var source = new ScriptedVolumeChangeSource { KeepWatching = true };
        var startupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStartup = new TaskCompletionSource<WatchStartupResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        WatchStartupResult? preparedStartup = null;
        var controller = new LiveWatchController(async (_, cancellationToken) =>
        {
            preparedStartup = await FakeLiveStartup.FromSourceArmedAsync(source,
                new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Watch, false, false, []), cancellationToken);
            startupEntered.TrySetResult();
            return await releaseStartup.Task;
        }, _ => { }, _ => { }, () => true);
        using var cancellation = new CancellationTokenSource();
        var running = controller.StartAsync(cancellation.Token);
        await startupEntered.Task;

        await controller.StopAsync();
        releaseStartup.SetResult(preparedStartup!);
        await running;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.DisposeCount, Is.EqualTo(1));
            Assert.That(source.WatchStarted.IsCompleted, Is.False);
        }
    }

    [Test]
    public async Task Start_ForwardsEventsInOrder()
    {
        // The search root must exist: startup scope expansion drops search roots that do not.
        using var temporaryRoot = new TempDirectory("live-order-");
        var searchRoot = temporaryRoot.Path;
        var trackedRoot = Path.Combine(searchRoot, "a");
        var newRepository = Path.Combine(searchRoot, "newrepo");
        var volume = WatchPath.Parse(searchRoot).Volume!;
        var source = new ScriptedVolumeChangeSource(
            [
                new VolumeChangeBatch(volume, [new VolumeChangeEntry(Path.Combine(trackedRoot, "one.txt"), VolumeEntryKind.Modified)]),
                new VolumeChangeBatch(volume, [new VolumeChangeEntry(Path.Combine(newRepository, ".git"), VolumeEntryKind.Created)]),
            ]);

        var events = new AwaitableLog<RepositoryChangeEvent>();
        var controller = NewController(
            () => source,
            trackedRoots: [trackedRoot],
            searchRoots: [searchRoot],
            onEvent: events.Add,
            onStopped: _ => { },
            isElevated: () => false);

        using var cts = new CancellationTokenSource();
        var startTask = controller.StartAsync(cts.Token);

        await events.WhenAsync(observedEvent => observedEvent.RepoRoot == newRepository);
        await controller.StopAsync();
        await startTask;

        var observed = events.ToList();
        Assert.That(observed, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(observed[0], Is.EqualTo(new RepositoryChangeEvent(trackedRoot, RepositoryChangeKind.Changed)));
            Assert.That(observed[1], Is.EqualTo(new RepositoryChangeEvent(newRepository, RepositoryChangeKind.Created)));
        }
    }

    [Test]
    public void ScanErrors_BeforeStart_IsEmpty()
    {
        var controller = NewController(
            () => new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true },
            trackedRoots: [],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: _ => { },
            isElevated: () => false);

        Assert.That(controller.ScanErrors, Is.Empty);
    }

    [Test]
    public async Task ScanErrors_ReadsThroughToUnderlyingService()
    {
        var errors = new Dictionary<string, string> { ["D"] = "drive not ready" };
        var source = new ScriptedVolumeChangeSource([], errors);

        var controller = NewController(
            () => source,
            trackedRoots: [],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: _ => { },
            isElevated: () => false);

        var errorsPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.ScanErrorsChanged += () =>
        {
            if (controller.ScanErrors.Count > 0)
            {
                errorsPublished.TrySetResult();
            }
        };

        using var cts = new CancellationTokenSource();
        var startTask = controller.StartAsync(cts.Token);

        await errorsPublished.Task;
        await controller.StopAsync();
        await startTask;

        Assert.That(controller.ScanErrors, Does.ContainKey("D").WithValue("drive not ready"));
    }

    [Test]
    public async Task Start_WhenNoDrivesWatchable_CallsOnStopped()
    {
        using var files = new PackedIndexFixture();
        await using var failedIndex = await FileIndex.OpenAsync(files.WithCache(SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = (RootKey)new VolumeKey('X'),
            CacheMode = CacheMode.Disabled,
            MftSource = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => throw new IOException("cannot scan X")))
        }, 1, volume: new VolumeKey('X'), volumeRootDirectory: files.TreePath)), CancellationToken.None);
        var owner = new MftIndexSession([failedIndex], null, ["X"], new Dictionary<string, string>());
        var stoppedReasons = new List<string>();
        var controller = NewController(
            () => new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner)),
            trackedRoots: [@"X:\repo"],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: stoppedReasons.Add,
            isElevated: () => false);

        using var cts = new CancellationTokenSource();
        await controller.StartAsync(cts.Token);

        Assert.That(stoppedReasons, Has.Count.EqualTo(1));
        Assert.That(stoppedReasons[0], Is.EqualTo("No requested drives could be watched."));
    }

    [Test]
    public async Task Start_ForwardsScanProgressFromSource()
    {
        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var samples = new AwaitableLog<VolumeScanProgress>();
        var controller = NewController(
            () => source,
            trackedRoots: [@"C:\repo"],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: _ => { },
            isElevated: () => false);
        controller.ScanProgress += samples.Add;

        using var cts = new CancellationTokenSource();
        var startTask = controller.StartAsync(cts.Token);
        await source.Armed;
        var sample = new VolumeScanProgress("C", 1, 1, 600_000u, 1_200_000u);
        source.ReportScanProgress(sample);
        await samples.WhenAsync(_ => true);
        await controller.StopAsync();
        await startTask;

        Assert.That(samples.ToList(), Is.EqualTo([sample]));
    }



    [Test]
    public async Task Start_TempCreatedEvent_DroppedByDefault()
    {
        var repositoryPath = Path.Combine(TempDirectory.SystemTempPath, "gw-controller", "repo");
        var source = new ScriptedVolumeChangeSource(
            [ new VolumeChangeBatch(WatchPath.Parse(repositoryPath).Volume!,
                [new VolumeChangeEntry(Path.Combine(repositoryPath, ".git"), VolumeEntryKind.Created)]) ]);

        var events = new List<RepositoryChangeEvent>();
        var controller = NewController(
            () => source,
            trackedRoots: [],
            searchRoots: [Path.GetPathRoot(repositoryPath)!],
            onEvent: events.Add,
            onStopped: _ => { },
            isElevated: () => false);

        using var cts = new CancellationTokenSource();
        await controller.StartAsync(cts.Token);

        Assert.That(events, Is.Empty);
    }

    [Test]
    public async Task Start_TempCreatedEvent_ForwardedWhenIncluded()
    {
        var repositoryPath = Path.Combine(TempDirectory.SystemTempPath, "gw-controller", "repo");
        var source = new ScriptedVolumeChangeSource(
            [ new VolumeChangeBatch(WatchPath.Parse(repositoryPath).Volume!,
                [new VolumeChangeEntry(Path.Combine(repositoryPath, ".git"), VolumeEntryKind.Created)]) ]);

        var events = new List<RepositoryChangeEvent>();
        var controller = NewController(
            () => source,
            trackedRoots: [],
            searchRoots: [Path.GetPathRoot(repositoryPath)!],
            onEvent: events.Add,
            onStopped: _ => { },
            isElevated: () => false,
            includeTempDirectories: true);

        using var cts = new CancellationTokenSource();
        await controller.StartAsync(cts.Token);

        Assert.That(events, Is.EqualTo([
            new RepositoryChangeEvent(repositoryPath, RepositoryChangeKind.Created),
        ]));
    }

    [Test]
    public async Task Start_IgnoredPathCreatedEvent_DroppedEvenWhenIncludeTempDirectoriesTrue()
    {
        var ignoredTempSubtree = Path.Combine(TempDirectory.SystemTempPath, "gw-controller", "ignored");
        var source = new ScriptedVolumeChangeSource(
            [ new VolumeChangeBatch(WatchPath.Parse(ignoredTempSubtree).Volume!,
                [new VolumeChangeEntry(Path.Combine(ignoredTempSubtree, "repo", ".git"), VolumeEntryKind.Created)]) ]);

        var events = new List<RepositoryChangeEvent>();
        var controller = NewController(
            () => source,
            trackedRoots: [],
            searchRoots: [Path.GetPathRoot(ignoredTempSubtree)!],
            onEvent: events.Add,
            onStopped: _ => { },
            isElevated: () => false,
            ignoredPaths: [ignoredTempSubtree],
            includeTempDirectories: true);

        using var cts = new CancellationTokenSource();
        await controller.StartAsync(cts.Token);

        Assert.That(events, Is.Empty);
    }

    [Test]
    public async Task Start_ForwardsIgnoredRootsToService()
    {
        using var temporaryRoot = new TempDirectory("live-ignored-");
        var searchRoot = temporaryRoot.Path;
        var ignoredRoot = Path.Combine(searchRoot, "ignored");
        var ignoredRepo = Path.Combine(ignoredRoot, "repo");
        var visibleRepo = Path.Combine(searchRoot, "visible-repo");
        Directory.CreateDirectory(Path.Combine(ignoredRepo, ".git"));
        Directory.CreateDirectory(Path.Combine(visibleRepo, ".git"));
        var volume = WatchPath.Parse(searchRoot).Volume!;
        var source = new ScriptedVolumeChangeSource([
            new VolumeChangeBatch(volume,
            [
                new VolumeChangeEntry(ignoredRepo, VolumeEntryKind.MovedIn),
                new VolumeChangeEntry(visibleRepo, VolumeEntryKind.MovedIn),
            ])
        ]);
        var events = new List<RepositoryChangeEvent>();
        var controller = NewController(
            () => source,
            trackedRoots: [],
            searchRoots: [searchRoot],
            onEvent: events.Add,
            onStopped: _ => { },
            isElevated: () => false,
            ignoredPaths: [ignoredRoot]);

        using var cts = new CancellationTokenSource();
        await controller.StartAsync(cts.Token);

        Assert.That(events, Is.EqualTo([
            new RepositoryChangeEvent(visibleRepo, RepositoryChangeKind.Created),
        ]));
    }

    [Test]
    public async Task HangingSourcePublishesArmCompletion()
    {
        await using var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var armed = source.Armed;
        Assert.That(armed.IsCompleted, Is.False);
        await source.ArmAndCatchUpAsync([], CancellationToken.None);
        Assert.That(armed.IsCompletedSuccessfully, Is.True);
        await armed;
        Assert.That(source.IsArmed, Is.True);
    }

    [Test]
    public async Task ForwardsReadyOncePerRunAndDetaches()
    {
        var source = new ReadinessVolumeChangeSource();
        var controller = NewController(() => source, [@"X:\repo"], [], _ => { }, _ => { }, () => false);
        var ready = new AwaitableLog<WatchReadiness>();
        var snapshots = new List<VolumeReadinessSnapshot>();
        controller.Ready += ready.Add;
        controller.VolumeReadinessChanged += snapshots.Add;
        using var cancellation = new CancellationTokenSource();
        var running = controller.StartAsync(cancellation.Token);
        RepositoryWatchService service;
        try
        {
            await source.Started.WaitAsync(cancellation.Token);
            service = WatchSubscriptionProbe.Service(controller);
            source.SetVolume(VolumeWatchStatus.CatchingUp("X", VolumeBlockOrigin.Cold));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ready.ToList(), Is.Empty);
                Assert.That(controller.Readiness, Is.Null);
            }
            source.SetVolume(VolumeWatchStatus.CaughtUp("X", VolumeBlockOrigin.Cold));
            await ready.WhenAsync(_ => true);
            var readySnapshot = ready.ToList();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(readySnapshot, Has.Count.EqualTo(1));
                Assert.That(controller.Readiness, Is.SameAs(readySnapshot[0]));
                Assert.That(snapshots[^1].CaughtUpVolumes, Is.EqualTo(["X"]));
            }
        }
        finally
        {
            try { await controller.StopAsync(); } finally { await running; }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.ReadinessSubscribers, Is.Zero, "The service must detach from the source.");
            Assert.That(WatchSubscriptionProbe.ReadySubscribers(service), Is.Zero, "The controller must detach from the service.");
        }
    }

    [Test]
    public async Task ForwardsStartupProgressFromTheStartupFactory()
    {
        var source = new ReadinessVolumeChangeSource();
        source.SetVolume(VolumeWatchStatus.CaughtUp("C", VolumeBlockOrigin.Warm));
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Watch, false, false, [@"C:\repo"]);
        var phases = new List<WatchStartupPhase>();
        var controller = new LiveWatchController(
            async (progress, ct) =>
            {
                progress.Report(new WatchStartupProgress(WatchStartupPhase.Opening));
                progress.Report(new WatchStartupProgress(WatchStartupPhase.CatchingUp, null, source.Readiness));
                return await FakeLiveStartup.FromSourceArmedAsync(source, request, ct);
            },
            _ => { }, _ => { }, () => false);
        controller.StartupProgress += report => phases.Add(report.Phase);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Ready += _ => ready.TrySetResult();
        using var cancellation = new CancellationTokenSource();
        var running = controller.StartAsync(cancellation.Token);
        await ready.Task;
        await controller.StopAsync();
        await running;
        Assert.That(phases, Is.EqualTo([WatchStartupPhase.Opening, WatchStartupPhase.CatchingUp]));
    }
}


// A source whose WatchAsync hangs until cancelled or killed, and that records whether it was
// armed/disposed - used to deterministically observe LiveWatchController's respawn/stop wiring
// without racing a scripted batch against a kill signal.
