using System.Collections.Concurrent;
using GitWizard;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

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

    [TestCase(true)]
    [TestCase(false)]
    public async Task HardRefreshAsync_PostsOneDiscoveryErrorPerFailedRootOnlyWhenIncomplete(bool failRoots)
    {
        using var sandbox = new LocalFilesSandbox();
        var firstRoot = Directory.CreateDirectory(Path.Combine(sandbox.Path, "first")).FullName;
        var secondRoot = Directory.CreateDirectory(Path.Combine(sandbox.Path, "second")).FullName;
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        configuration.SearchPaths.Clear();
        configuration.SearchPaths.Add(firstRoot);
        configuration.SearchPaths.Add(secondRoot);
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = (_, root, _) => Task.FromResult(failRoots
                ? new RecursiveDiscovery([], [root], new Dictionary<string, string> { [root] = "cause for " + Path.GetFileName(root) })
                : new RecursiveDiscovery([], [], new Dictionary<string, string>())),
            OpenIndexAsync = (_, _, _, _) => throw new AssertionException("Recursive roots must not open an index."),
            ReadListAsync = GitWizardApi.GetCachedRepositoryPathsAsync,
            WriteListAsync = GitWizardApi.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });
        var vm = CreateViewModel();
        vm.Refresh.DiscoveryCoordinator = coordinator;

        await vm.Refresh.HardRefreshAsync();

        var causes = vm.ErrorLog.Entries.Select(entry => entry.Message)
            .Where(message => message.StartsWith("Discovery error on ", StringComparison.Ordinal)).ToArray();
        if (failRoots)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(causes, Has.Length.EqualTo(2));
                Assert.That(causes, Has.One.Contain("cause for first").And.Contain(firstRoot));
                Assert.That(causes, Has.One.Contain("cause for second").And.Contain(secondRoot));
            }
        }
        else
        {
            Assert.That(causes, Is.Empty);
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
}
