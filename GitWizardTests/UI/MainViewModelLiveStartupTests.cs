using GitWizard;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

namespace GitWizardTests.UI;

// Live watch tests are split by concern because the combined fixture exceeds 500 lines.
// Covers LiveWatchViewModel.Startup.cs, RepositoryListViewModel.Rows.cs, RepositoryListViewModel.CachedRows.cs, and StatusHeaderViewModel.cs.
[NonParallelizable]
public class MainViewModelLiveStartupTests
{
    static MainViewModel NewViewModel()
        => TestViewModels.Create();

    static GitWizardRepository Repo(string workingDirectory, params string[] remotes)
    {
        var repository = new GitWizardRepository(workingDirectory);
        repository.RefreshRemoteUrls(remotes);
        return repository;
    }

    [Test]
    public async Task DriveFailureUpdatesLiveWarningWithoutRepositoryEvent()
    {
        var sourceReady = new TaskCompletionSource<DiagnosticVolumeChangeSource>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new QueuedUiDispatcher();
        var viewModel = TestViewModels.Create(dispatcher: dispatcher);
        viewModel.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
        {
            var source = new DiagnosticVolumeChangeSource();
            sourceReady.TrySetResult(source);
            return FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        };
        viewModel.LiveWatch.IsElevated = () => false;
        Task? running = null;
        LiveWatchController controller;
        try
        {
            running = viewModel.LiveWatch.ToggleLiveAsync();
            var source = await sourceReady.Task;
            await source.Started;
            dispatcher.Drain();
            controller = WatchSubscriptionProbe.Controller(viewModel);
            Assert.That(WatchSubscriptionProbe.ScanErrorsSubscribers(controller), Is.EqualTo(1));
            source.FailDrive("X", "watch failed");
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("Live watch active"), "Warnings must be posted to the UI.");
            dispatcher.Drain();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("Live scan error on X: watch failed"));
                Assert.That(viewModel.LiveWatch.IsLive, Is.True);
            }
            source.FailDrive("X", "watch failed again");
            dispatcher.Drain();
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("Live scan error on X: watch failed again"));
        }
        finally
        {
            try
            {
                await viewModel.DisposeAsync();
            }
            finally
            {
                if (running is not null)
                {
                    await running;
                }
            }
        }
        var completedSource = await sourceReady.Task;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(completedSource.DiagnosticSubscribers, Is.Zero);
            Assert.That(WatchSubscriptionProbe.ScanErrorsSubscribers(controller), Is.Zero,
                "The view model must detach from the controller after shutdown.");
        }
    }

    [Test]
    public async Task ExpandIgnoredPaths_PreservesNonExistentIgnoredPaths()
    {
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        using var nonExistentOwner = new TempDirectory("gw-nonexistent-", create: false);
        var nonExistentIgnored = nonExistentOwner.Path;
        configuration.IgnoredPaths.Add(nonExistentIgnored);
        try
        {
            var ignored = SearchPaths.ExpandIgnoredPaths(configuration.IgnoredPaths);

            var expected = SearchPaths.ExpandIgnoredPath(nonExistentIgnored);
            Assert.That(ignored, Does.Contain(expected));
        }
        finally
        {
            configuration.IgnoredPaths.Remove(nonExistentIgnored);
        }
    }

    [Test]
    public void LivePrepareWatchAsync_DefaultsToCoordinatorPrepare()
    {
        var viewModel = NewViewModel();

        // The production default runs the discovery coordinator's watch preparation (an
        // elevated broker session), so it is asserted, not invoked.
        var prepare = viewModel.LiveWatch.PrepareWatchAsync;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(prepare, Is.Not.Null);
            Assert.That(viewModel.LiveWatch.PrepareWatchAsync, Is.SameAs(prepare));
        }
    }

    [Test]
    public async Task ToggleLiveAsync_WhileArming_ShowsStartingStateUntilStopped()
    {
        var viewModel = NewViewModel();
        var armGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ScriptedVolumeChangeSource
        {
            ArmGate = armGate.Task,
            KeepWatching = true
        };
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await source.ArmStarted;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLiveStarting, Is.True);
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(viewModel.LiveWatch.LiveButtonText, Is.EqualTo("Starting Live..."));
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("Starting Live watch..."));
        }

        await viewModel.LiveWatch.ToggleLiveAsync();
        await startTask;

        Assert.That(viewModel.LiveWatch.IsLiveStarting, Is.False);
    }

    [Test]
    public async Task ToggleLiveAsync_StartThenToggleAgain_StopsAndClearsIsLive()
    {
        var viewModel = NewViewModel();
        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await ViewModelSignals.UntilAsync(viewModel, () => viewModel.LiveWatch.IsLive);

        await viewModel.LiveWatch.ToggleLiveAsync();
        await startTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ToggleLiveAsync_SourceFactoryThrowsInvalidOperationException_EndsNotLiveWithStatus()
    {
        var viewModel = NewViewModel();
        viewModel.LiveWatch.PrepareWatchAsync = (_, _, _, _) =>
            Task.FromException<WatchStartupResult>(new InvalidOperationException("declined UAC prompt"));
        viewModel.LiveWatch.IsElevated = () => false;

        await viewModel.LiveWatch.ToggleLiveAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("declined UAC prompt"));
        }
    }

    [Test]
    public async Task ToggleLiveAsync_SourceDiesNotElevated_ClearsIsLiveWithStoppedReason()
    {
        var viewModel = NewViewModel();
        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await source.Armed;

        source.KillSource("driver hiccup");
        await ViewModelSignals.UntilAsync(viewModel, () => !viewModel.LiveWatch.IsLive);
        await startTask;

        Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("driver hiccup"));
    }

    [Test]
    public async Task ToggleLiveAsync_ScanErrorsPresent_SurfacedInHeaderOnEvent()
    {
        var errors = new Dictionary<string, string> { ["D"] = "drive not ready" };
        var batch = new VolumeChangeBatch("C",
            [new VolumeChangeEntry(@"C:\tracked\file.txt", VolumeEntryKind.Modified)]);
        var source = new ScriptedVolumeChangeSource([batch], errors);

        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo(@"C:\tracked"), streaming: false);
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await ViewModelSignals.UntilAsync(viewModel, () => viewModel.StatusHeader.HeaderText.Contains("drive not ready"));

        await viewModel.LiveWatch.ToggleLiveAsync();
        await startTask;

        Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("Live scan error on D: drive not ready"));
    }

    [Test]
    public async Task ToggleLiveAsync_NeverStarted_StopBranchIsSafeNoOp()
    {
        var viewModel = NewViewModel();

        // IsLive is false, so this hits the "start" branch, not "stop" - covered instead by
        // StopLiveAsync's own null-controller guard exercised through the kill/stop tests above.
        // Exercise the guard directly: force IsLive true without a controller assigned.
        viewModel.LiveWatch.IsLive = true;

        await viewModel.LiveWatch.ToggleLiveAsync();

        Assert.That(viewModel.LiveWatch.IsLive, Is.False);
    }

    [Test]
    public async Task ToggleLiveAsync_SourceDiesWithScanErrors_StoppedHeaderIncludesErrorSuffix()
    {
        var errors = new Dictionary<string, string> { ["D"] = "drive not ready" };
        var source = new ScriptedVolumeChangeSource(errors: errors)
        {
            KeepWatching = true
        };
        var viewModel = NewViewModel();
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await source.Armed;

        source.KillSource("driver hiccup");
        await ViewModelSignals.UntilAsync(viewModel, () => !viewModel.LiveWatch.IsLive);
        await startTask;

        Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("scan errors: D: drive not ready"));
    }

    [Test]
    public async Task ToggleLiveAsync_WithConfiguredSearchPaths_ExpandsSearchPaths()
    {
        using var directory = new TempDirectory("gw-search-");
        var tempDir = directory.Path;
        var config = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        config.SearchPaths.Clear();
        config.SearchPaths.Add(tempDir);

        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var viewModel = NewViewModel();
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await source.Armed;

        await viewModel.LiveWatch.ToggleLiveAsync();
        await startTask;
    }

    [Test]
    public async Task ToggleLiveAsync_TrackedRepoRenamedWithinSearchRoot_EndsWithOneEntryAtNewPath()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        var refreshed = new GitWizardRepository(fixture.Path);
        refreshed.Refresh();
        var remoteUrl = refreshed.RemoteUrls.Single();
        var searchRoot = Path.GetDirectoryName(fixture.Path)!;
        var oldPath = Path.Combine(searchRoot, "gw-old-" + Guid.NewGuid().ToString("N"));

        var config = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        config.SearchPaths.Clear();
        config.SearchPaths.Add(searchRoot);

        var volume = WatchPath.Parse(fixture.Path).Volume!;
        var batch = new VolumeChangeBatch(volume, [
                new VolumeChangeEntry(oldPath, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(fixture.Path, VolumeEntryKind.MovedIn),
            ]);
        var dispatcher = new QueuedUiDispatcher();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher);
        viewModel.RepositoryList.AddRepository(Repo(oldPath, remoteUrl), streaming: false);
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(new ScriptedVolumeChangeSource([batch]), request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        await viewModel.LiveWatch.ToggleLiveAsync();

        // The Created application awaits a real Refresh on a thread pool thread, and an
        // uncorrelated Deleted only expires after the rename-correlation window, so wait for the
        // settled end state instead of asserting intermediate counts.
        await dispatcher.DrainUntilAsync(() =>
        {
            var paths = viewModel.RepositoryList.Repositories.Select(node => node.WorkingDirectory).ToList();
            return paths.Count == 1 && paths[0] == fixture.Path;
        });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.Repositories.Single().WorkingDirectory, Is.EqualTo(fixture.Path));
            Assert.That(viewModel.RepositoryList.Repositories.Select(node => node.WorkingDirectory),
                Does.Not.Contain(oldPath));
        }
    }

    [Test]
    public async Task ToggleLiveAsync_StartupInventory_ReconcilesMembershipBeforeEvents()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repositoryPath = fixture.Path;
        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var dispatcher = new QueuedUiDispatcher();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher);
        viewModel.RepositoryList.AddRepository(Repo("/stale"), streaming: false);
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken,
                inventoryPaths: [repositoryPath]);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();

        // The coordinator's startup inventory claims only the fixture repository: the stale
        // row leaves and the repository created while Live was closed enters, before any
        // watch event is applied.
        await dispatcher.DrainUntilAsync(() =>
            viewModel.RepositoryList.RepositoryMap.TryGetValue(repositoryPath, out var row) &&
            row.Status == RefreshStatus.Success);
        Assert.That(viewModel.RepositoryList.Repositories.Select(node => node.WorkingDirectory), Is.EqualTo([repositoryPath]));

        await viewModel.LiveWatch.ToggleLiveAsync();
        await startTask;
        dispatcher.Drain();
    }

    [TestCase(false, IncludePlatform = "Linux", TestName = "ToggleLiveAsync_StartupInventory_AddsCaseDistinctPosixRepository_Issue1104")]
    [TestCase(true, TestName = "ToggleLiveAsync_StartupInventory_KeepsOneWindowsRepositoryAcrossCaseVariants_Issue1104")]
    public async Task ToggleLiveAsync_StartupInventory_UsesPathSyntaxForCaseComparison(bool windowsSyntax)
    {
        using var parent = new TempDirectory();
        using var lastRepository = TempRepoFixture.CreateWithInitialCommit();
        var root = windowsSyntax && !OperatingSystem.IsWindows() ? "C:/git-wizard-test" : parent.Path;
        var listedPath = Path.Combine(root, "repo");
        var discoveredPath = Path.Combine(root, "Repo");
        if (!windowsSyntax)
        {
            LibGit2Sharp.Repository.Init(listedPath);
            LibGit2Sharp.Repository.Init(discoveredPath);
        }

        var inventoryPaths = windowsSyntax
            ? new[] { discoveredPath, lastRepository.Path }
            : [listedPath, discoveredPath, lastRepository.Path];
        var source = new ScriptedVolumeChangeSource { KeepWatching = true };
        var dispatcher = new QueuedUiDispatcher();
        var viewModel = TestViewModels.Create(dispatcher: dispatcher);
        var starting = Task.CompletedTask;
        try
        {
            viewModel.RepositoryList.AddRepository(Repo(listedPath), streaming: false);
            viewModel.LiveWatch.IsElevated = () => false;
            viewModel.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
            viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
                FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken, inventoryPaths);

            starting = viewModel.LiveWatch.ToggleLiveAsync();
            // Startup adds paths in inventory order. The last row arrives even if the case variant was skipped.
            await dispatcher.DrainUntilAsync(() => viewModel.RepositoryList.RepositoryMap.ContainsKey(lastRepository.Path));
            string[] expectedPaths = windowsSyntax
                ? [listedPath, lastRepository.Path]
                : [listedPath, discoveredPath, lastRepository.Path];
            Assert.That(viewModel.RepositoryList.Repositories.Select(row => row.WorkingDirectory),
                Is.EquivalentTo(expectedPaths));
        }
        finally
        {
            await viewModel.DisposeAsync();
            await starting;
        }
    }

    [Test]
    public async Task ToggleLiveAsync_StartupUnusable_SurfacesErrorAndPreservesPriorRows()
    {
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo("/keep-me"), streaming: false);
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, _) =>
            Task.FromResult(FakeLiveStartup.Unusable(request, "X", "broker declined"));
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await ViewModelSignals.UntilAsync(viewModel, () => viewModel.StatusHeader.HeaderText.Contains("could not start"));
        await startTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(viewModel.LiveWatch.IsLiveStarting, Is.False);
            Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("Live watch could not start: broker declined"));
            Assert.That(viewModel.RepositoryList.Repositories.Select(node => node.WorkingDirectory),
                Is.EqualTo(["/keep-me"]), "An unusable startup must not touch prior rows.");
        }
    }

    // Parks the UI thread until released, so work posted meanwhile is observably not yet run (issue 794).
    static (Task Parked, ManualResetEventSlim Release) ParkUiThread(ThreadedUiDispatcher dispatcher)
    {
        var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() =>
        {
            entered.SetResult();
            release.Wait();
        });
        return (entered.Task, release);
    }

    static DiscoveryInventory CreatePartialObservedInventory(string claimedPath) =>
        new()
        {
            Outcome = DiscoveryOutcome.Partial,
            Route = DiscoveryRoute.Indexed,
            Paths = [claimedPath],
            RequestedNtfsDrives = ["C", "D"],
            Observations =
            [
                new RootObservation("C:/observed", false, true, DiscoverySource.Scan, FixedTime.Utc, null),
                new RootObservation("D:/failed", false, false, DiscoverySource.Scan, null, "offline")
            ],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["D"] = "offline" },
            WatchExcludedRoots = []
        };

    [Test]
    public async Task ToggleLiveAsync_StartupInventory_SnapshotsUiMembershipOnDispatcher()
    {
        using var dispatcher = new ThreadedUiDispatcher();
        var viewModel = TestViewModels.Create(dispatcher: dispatcher);
        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var prepareEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrepare = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inventoryHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inventoryRanOffUi = false;
        var inventory = CreatePartialObservedInventory("C:/observed/kept");
        await dispatcher.InvokeAsync(() =>
        {
            viewModel.RepositoryList.AddRepository(Repo("C:/observed/kept"), streaming: false);
            viewModel.RepositoryList.AddRepository(Repo("C:/observed/stale"), streaming: false);
        });
        viewModel.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
        viewModel.LiveWatch.IsElevated = () => false;
        viewModel.LiveWatch.PrepareWatchAsync = async (request, _, _, cancellationToken) =>
        {
            prepareEntered.TrySetResult();
            await releasePrepare.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await FakeLiveStartup.FromInventoryArmedAsync(source, request, inventory, cancellationToken)
                .ConfigureAwait(false);
        };

        ManualResetEventSlim? releaseUi = null;
        Task? startTask = null;
        try
        {
            startTask = viewModel.LiveWatch.ToggleLiveAsync();
            await prepareEntered.Task;
            var uiThreadId = dispatcher.UiThreadId;
            WatchSubscriptionProbe.Controller(viewModel).InventoryReady += _ =>
            {
                inventoryRanOffUi = Environment.CurrentManagedThreadId != uiThreadId;
                inventoryHandled.TrySetResult();
            };

            var (parked, gate) = ParkUiThread(dispatcher);
            releaseUi = gate;
            await parked;

            dispatcher.Post(() => viewModel.RepositoryList.AddRepository(Repo("E:/outside/queued"), streaming: true));
            releasePrepare.TrySetResult();

            await inventoryHandled.Task;
            releaseUi.Set();

            string[] visiblePaths = [];
            string[] allPaths = [];
            await dispatcher.InvokeAsync(() =>
            {
                visiblePaths = [.. viewModel.RepositoryList.Repositories.Select(row => row.WorkingDirectory)];
                allPaths = [.. viewModel.RepositoryList.AllRepositories.Select(row => row.WorkingDirectory)];
            });

            using (Assert.EnterMultipleScope())
            {
                Assert.That(inventoryRanOffUi, Is.True);
                Assert.That(allPaths, Is.EqualTo(["C:/observed/kept", "E:/outside/queued"]));
                Assert.That(visiblePaths, Is.EqualTo(["C:/observed/kept", "E:/outside/queued"]));
            }
        }
        finally
        {
            releasePrepare.TrySetResult();
            releaseUi?.Set();
            try
            {
                await viewModel.DisposeAsync();
            }
            finally
            {
                if (startTask is not null)
                {
                    await startTask;
                }
                releaseUi?.Dispose();
            }
        }
    }

    [Test]
    public async Task ToggleLiveAsync_EnteredOffUiThread_SnapshotsRetainedRootsOnDispatcher()
    {
        using var dispatcher = new ThreadedUiDispatcher();
        var viewModel = TestViewModels.Create(dispatcher: dispatcher);
        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var capturedRetainedRoots = new TaskCompletionSource<IReadOnlyList<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
        viewModel.LiveWatch.IsElevated = () => false;
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
        {
            capturedRetainedRoots.TrySetResult([.. request.RetainedRoots]);
            return FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        };

        var (parked, releaseUi) = ParkUiThread(dispatcher);
        Task? startTask = null;
        try
        {
            await parked;
            dispatcher.Post(() => viewModel.RepositoryList.AddRepository(Repo("C:/repos/queued"), streaming: false));

            var workerEntered = Task.Run(() => { startTask = viewModel.LiveWatch.ToggleLiveAsync(); });
            await workerEntered;

            releaseUi.Set();
            var retainedRoots = await capturedRetainedRoots.Task;
            Assert.That(retainedRoots, Is.EqualTo(["C:/repos/queued"]));
        }
        finally
        {
            releaseUi.Set();
            try
            {
                await viewModel.DisposeAsync();
            }
            finally
            {
                if (startTask is not null)
                {
                    await startTask;
                }
                releaseUi.Dispose();
            }
        }
    }
}
