using System.Collections.Concurrent;
using GitWizard;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;
using MFTLib.Index;

namespace GitWizardTests;

// Refresh tests are split by concern because the combined fixture exceeds 500 lines.
// Covers RefreshCoordinator.cs (RefreshAsync, HardRefreshAsync) and StatusHeaderViewModel.cs.
[Category("Slow")]
[NonParallelizable]
public class MainViewModelRefreshLifecycleTests
{
    Action<string?> _originalLogMethod = null!;
    Action<string?, GitWizardLog.LogType>? _originalTypedLogMethod;
    bool _originalSilentMode;

    [SetUp]
    public void SetUp()
    {
        _originalLogMethod = GitWizardLog.LogMethod;
        _originalTypedLogMethod = GitWizardLog.TypedLogMethod;
        _originalSilentMode = GitWizardLog.SilentMode;
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.LogMethod = _originalLogMethod;
        GitWizardLog.TypedLogMethod = _originalTypedLogMethod;
        GitWizardLog.SilentMode = _originalSilentMode;
    }

    static MainViewModel CreateViewModel() => TestViewModels.Create();


    [Test]
    public async Task HardRefreshAsync_ReturnsImmediately_WhenAlreadyRefreshing()
    {
        var vm = CreateViewModel();
        vm.Refresh.IsRefreshing = true;

        // HardRefreshAsync must return without side effects.
        await vm.Refresh.HardRefreshAsync();

        Assert.That(vm.Refresh.IsRefreshing, Is.True,
            "HardRefreshAsync must be a no-op when already refreshing.");
    }

    [Test]
    public async Task HardRefreshAsync_UnusableDiscovery_PreservesCachedList()
    {
        using var sandbox = new LocalFilesSandbox();
        var home = sandbox.Path;
        var searchRoot = Directory.CreateDirectory(Path.Combine(home, "search")).FullName;
        var cachedRepo = GitWizardApi.NormalizePath(Path.Combine(searchRoot, "cached-repo"));
        await GitWizardApi.SaveCachedRepositoryPathsAsync([cachedRepo]);
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        configuration.SearchPaths.Add(searchRoot);

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = (_, root, _) => Task.FromResult(new RecursiveDiscovery(
                [], [root], new Dictionary<string, string> { [root] = "access denied" })),
            OpenIndexAsync = (_, _, _, _) => throw new AssertionException("Recursive roots must not open an index."),
            ReadListAsync = GitWizardApi.GetCachedRepositoryPathsAsync,
            WriteListAsync = GitWizardApi.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var vm = CreateViewModel();
        vm.Refresh.DiscoveryCoordinator = coordinator;

        await vm.Refresh.HardRefreshAsync();

        var cached = await GitWizardApi.GetCachedRepositoryPathsAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.Refresh.IsRefreshing, Is.False);
            Assert.That(cached, Is.Not.Null, "An unusable rebuild must preserve the cached list.");
            Assert.That(cached, Does.Contain(cachedRepo).IgnoreCase);
            Assert.That(vm.StatusHeader.HeaderText, Does.Contain("discovery incomplete").IgnoreCase,
                "The incomplete outcome must be visible, not silently swallowed.");
        }
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    public async Task HardRefreshAsync_AfterDisposalBegins_AbandonsBeforeDiscovery(bool seedCachedList, bool seedCachedReport)
    {
        using var sandbox = new LocalFilesSandbox();
        var searchRoot = Directory.CreateDirectory(Path.Combine(sandbox.Path, "search")).FullName;
        if (seedCachedList)
        {
            await GitWizardApi.SaveCachedRepositoryPathsAsync([GitWizardApi.NormalizePath(Path.Combine(searchRoot, "cached-repo"))]);
        }

        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        configuration.SearchPaths.Add(searchRoot);

        if (seedCachedReport)
        {
            await new GitWizardReport(configuration).SaveAsync(GitWizardReport.GetCachedReportPath(),
                TestContext.CurrentContext.CancellationToken);
        }

        var errors = new ConcurrentQueue<string?>();
        GitWizardLog.TypedLogMethod = (message, type) =>
        {
            if (type == GitWizardLog.LogType.Error)
            {
                errors.Enqueue(message);
            }
        };

        var crawled = false;
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = (_, root, _) =>
            {
                crawled = true;
                return Task.FromResult(new RecursiveDiscovery([], [root], new Dictionary<string, string>()));
            },
            OpenIndexAsync = (_, _, _, _) => throw new AssertionException("A refresh that disposal cancelled must not open an index."),
            ReadListAsync = GitWizardApi.GetCachedRepositoryPathsAsync,
            WriteListAsync = GitWizardApi.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var vm = CreateViewModel();
        vm.Refresh.DiscoveryCoordinator = coordinator;
        vm.Refresh.StopUIDrain();

        Assert.That(async () => await vm.Refresh.HardRefreshAsync(), Throws.Nothing,
            "Disposal cancelling the cached reads abandons the refresh instead of faulting it.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(crawled, Is.False, "A refresh that disposal cancelled must not discover.");
            Assert.That(vm.Refresh.IsRefreshing, Is.True, "An abandoned refresh never reaches CompleteRefresh.");
            Assert.That(errors, Is.Empty, "Disposal cancelling a cached read must not be logged as an error.");
        }
    }

    [Test]
    public async Task RefreshAsync_ReturnsImmediately_WhenAlreadyRefreshing()
    {
        var vm = CreateViewModel();
        vm.Refresh.IsRefreshing = true;

        // Should return immediately, not start a second refresh.
        Func<bool, bool, Task> refresh = vm.Refresh.RefreshAsync;
        await refresh(false, false);

        Assert.That(vm.Refresh.IsRefreshing, Is.True,
            "RefreshAsync must be a no-op when already refreshing.");
    }

    [TestCase(CachedBlockDeletionOutcome.Deleted)]
    [TestCase(CachedBlockDeletionOutcome.InUse)]
    [TestCase(CachedBlockDeletionOutcome.Failed)]
    public async Task RefreshAsync_CachedPaths_ReclaimsOnlyLegacyBlocks(CachedBlockDeletionOutcome outcome)
    {
        using var sandbox = new LocalFilesSandbox();
        using var cache = new IndexCacheFixture(sandbox.Path);
        cache.SeedLegacyAndUnknownLayout();
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var repositoryPath = GitWizardApi.NormalizePath(repository.Path);
        await GitWizardApi.SaveCachedRepositoryPathsAsync([repositoryPath]);
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        configuration.SearchPaths.Clear();
        configuration.SearchPaths.Add(repository.Path);
        configuration.IncludeTempDirectories = true;
        var messages = new ConcurrentQueue<string>();
        GitWizardLog.TypedLogMethod = null;
        GitWizardLog.LogMethod = message => messages.Enqueue(message ?? string.Empty);
        GitWizardLog.SilentMode = false;
        await using var legacyLock = cache.ApplyLegacyOutcome(outcome);
        try
        {
            var dispatcher = new QueuedUiDispatcher();
            await using var viewModel = TestViewModels.Create(dispatcher);
            viewModel.Refresh.DiscoveryCoordinator = IndexCacheFixture.CreateCachedOnlyCoordinator();

            var refreshTask = viewModel.Refresh.RefreshAsync();
            await AsyncCondition.WaitUntilAsync(() =>
            {
                dispatcher.Drain();
                return refreshTask.IsCompleted;
            }, TestTimeouts.HangGuard, "refresh completion");
            await refreshTask;
            dispatcher.Drain();

            cache.AssertAfterAutomaticMaintenance(outcome, string.Join(Environment.NewLine, messages));
            var errorLogText = string.Join(Environment.NewLine, viewModel.ErrorLog.Entries.Select(entry => entry.Message));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(viewModel.Refresh.IsRefreshing, Is.False);
                Assert.That(viewModel.RepositoryList.AllRepositories.Select(row => row.WorkingDirectory),
                    Does.Contain(repositoryPath).IgnoreCase);
                if (OperatingSystem.IsWindows() && outcome != CachedBlockDeletionOutcome.Deleted)
                {
                    Assert.That(viewModel.ErrorLog.Count, Is.EqualTo(1));
                    Assert.That(errorLogText, Does.Contain("Legacy index cache cleanup incomplete")
                        .And.Contain(outcome.ToString())
                        .And.Contain(cache.LegacyPath));
                    if (outcome == CachedBlockDeletionOutcome.Failed)
                    {
                        Assert.That(errorLogText, Does.Contain("Failed - "));
                    }
                }
                else
                {
                    Assert.That(viewModel.ErrorLog.Entries, Is.Empty);
                }
            }
        }
        finally
        {
            cache.RestoreLegacyAttributes();
        }
    }
}
