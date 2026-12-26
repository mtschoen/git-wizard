using GitWizard;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

namespace GitWizardTests.UI;

// How the startup inventory reconciles repository rows, and on which thread.
// Covers LiveWatchViewModel.Startup.cs and RepositoryListViewModel.Rows.cs.
[NonParallelizable]
public class MainViewModelLiveStartupInventoryTests : MainViewModelLiveStartupFixture
{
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
    [Category("OsSpecific")]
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
