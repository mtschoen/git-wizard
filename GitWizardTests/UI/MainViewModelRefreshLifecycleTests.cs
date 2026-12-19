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
    string? _originalNoMft;

    [SetUp]
    public void SetUp()
    {
        _originalLogMethod = GitWizardLog.LogMethod;
        _originalTypedLogMethod = GitWizardLog.TypedLogMethod;
        _originalSilentMode = GitWizardLog.SilentMode;
        _originalNoMft = Environment.GetEnvironmentVariable("GITWIZARD_NO_MFT");
        Environment.SetEnvironmentVariable("GITWIZARD_NO_MFT", "1");
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.LogMethod = _originalLogMethod;
        GitWizardLog.TypedLogMethod = _originalTypedLogMethod;
        GitWizardLog.SilentMode = _originalSilentMode;
        Environment.SetEnvironmentVariable("GITWIZARD_NO_MFT", _originalNoMft);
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
        var cachedRepo = SearchPaths.NormalizePath(Path.Combine(searchRoot, "cached-repo"));
        await LocalFiles.SaveCachedRepositoryPathsAsync([cachedRepo]);
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        configuration.SearchPaths.Add(searchRoot);

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = (_, root, _) => Task.FromResult(new RecursiveDiscovery(
                [], [root], new Dictionary<string, string> { [root] = "access denied" })),
            OpenIndexAsync = (_, _, _, _) => throw new AssertionException("Recursive roots must not open an index."),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var vm = CreateViewModel();
        vm.Refresh.DiscoveryCoordinator = coordinator;

        await vm.Refresh.HardRefreshAsync();

        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();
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
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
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
            await LocalFiles.SaveCachedRepositoryPathsAsync([SearchPaths.NormalizePath(Path.Combine(searchRoot, "cached-repo"))]);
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
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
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
    public async Task RefreshAsync_CacheReadFailure_ResetsStateAndAllowsRecovery()
    {
        using var sandbox = new LocalFilesSandbox();
        using var repoFixture = TempRepoFixture.CreateWithInitialCommit();
        var listPath = LocalFiles.GetCachedRepositoryListPath();
        await LocalFiles.SaveCachedRepositoryPathsAsync([repoFixture.Path]);
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        configuration.SearchPaths.Clear();
        configuration.SearchPaths.Add(Path.GetDirectoryName(repoFixture.Path)!);
        configuration.IncludeTempDirectories = true;

        var vm = CreateViewModel();
        var prepareWatchCalls = 0;
        vm.LiveWatch.PrepareWatchAsync = (request, _, _, _) =>
        {
            prepareWatchCalls++;
            return Task.FromResult(FakeLiveStartup.Unusable(request, "T:", "test sentinel"));
        };

        try
        {
            await using (new FileStream(listPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.That(async () => await vm.Refresh.RefreshAsync(), Throws.InstanceOf<IOException>());
            }

            vm.RepositoryList.ApplyFilterAndGrouping();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(vm.Refresh.IsRefreshing, Is.False);
                Assert.That(vm.Refresh.IsScanning, Is.False);
                Assert.That(vm.Refresh.IsProgressVisible, Is.False);
                Assert.That(vm.Refresh.CanRefresh, Is.True);
                Assert.That(vm.LiveWatch.CanToggleLive, Is.True);
                Assert.That(vm.StatusHeader.HeaderText, Does.StartWith("Refresh failed:"));
                Assert.That(vm.ErrorLog.Entries, Has.One.With.Message.Contains("repositories.txt"));
            }

            await vm.Refresh.RefreshAsync();
            await vm.LiveWatch.ToggleLiveAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(vm.RepositoryList.AllRepositories, Has.Count.EqualTo(1));
                Assert.That(prepareWatchCalls, Is.EqualTo(1));
            }
        }
        finally
        {
            await vm.DisposeAsync();
        }
    }

    [Test]
    public async Task HardRefreshAsync_CacheWriteFailure_ResetsStateAndAllowsRecovery()
    {
        using var sandbox = new LocalFilesSandbox();
        using var repoFixture = TempRepoFixture.CreateWithInitialCommit();
        var listPath = LocalFiles.GetCachedRepositoryListPath();
        await LocalFiles.SaveCachedRepositoryPathsAsync([repoFixture.Path]);
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        configuration.SearchPaths.Clear();
        configuration.SearchPaths.Add(Path.GetDirectoryName(repoFixture.Path)!);
        configuration.IncludeTempDirectories = true;

        var vm = CreateViewModel();
        var prepareWatchCalls = 0;
        vm.LiveWatch.PrepareWatchAsync = (request, _, _, _) =>
        {
            prepareWatchCalls++;
            return Task.FromResult(FakeLiveStartup.Unusable(request, "T:", "test sentinel"));
        };

        try
        {
            // A directory in the list file's place makes the atomic replace fail on every platform and
            // for every user; a read-only attribute would not stop a rename on Linux.
            File.Delete(listPath);
            Directory.CreateDirectory(listPath);
            try
            {
                Assert.That(async () => await vm.Refresh.HardRefreshAsync(),
                    Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
            }
            finally
            {
                Directory.Delete(listPath);
            }

            vm.RepositoryList.ApplyFilterAndGrouping();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(vm.Refresh.IsRefreshing, Is.False);
                Assert.That(vm.Refresh.IsScanning, Is.False);
                Assert.That(vm.Refresh.IsProgressVisible, Is.False);
                Assert.That(vm.Refresh.CanRefresh, Is.True);
                Assert.That(vm.LiveWatch.CanToggleLive, Is.True);
                Assert.That(vm.StatusHeader.HeaderText, Does.StartWith("Refresh failed:"));
                Assert.That(vm.ErrorLog.Entries, Has.One.With.Message.Contains("repositories.txt"));
            }

            await vm.Refresh.RefreshAsync();
            await vm.LiveWatch.ToggleLiveAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(vm.RepositoryList.AllRepositories, Has.Count.EqualTo(1));
                Assert.That(prepareWatchCalls, Is.EqualTo(1));
            }
        }
        finally
        {
            await vm.DisposeAsync();
        }
    }

    [Test]
    public async Task RefreshAsync_CompletionMessage_CountsDeletedAndStalePaths()
    {
        using var sandbox = new LocalFilesSandbox();
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        var deletedPath = Path.Combine(sandbox.Path, "deleted-repository");
        var stalePath = Directory.CreateDirectory(Path.Combine(sandbox.Path, "not-a-repository")).FullName;
        await LocalFiles.SaveCachedRepositoryPathsAsync([deletedPath, stalePath, fixture.Path]);
        var cachedReport = new GitWizardReport();
        await cachedReport.SaveAsync(GitWizardReport.GetCachedReportPath());
        var viewModel = CreateViewModel();
        try
        {
            await viewModel.Refresh.RefreshAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("1 deleted"));
                Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("1 stale"));
                Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey(fixture.Path), Is.True);
            }
        }
        finally
        {
            await viewModel.DisposeAsync();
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

    [Test]
    public async Task RefreshAsync_RenamedAndUnmatchedErroredRepos_ReportsRenamedCount()
    {
        using var sandbox = new LocalFilesSandbox();
        using var oldRepo = TempRepoFixture.CreateWithInitialCommit();
        using var newRepo = TempRepoFixture.CreateWithInitialCommit();
        using var unmatchedErroredRepo = TempRepoFixture.CreateWithInitialCommit();

        const string sharedRemote = "https://example.com/org/renamed-app.git";
        TempRepoFixture.RunGit(oldRepo.Path, "remote", "add", "origin", sharedRemote);
        TempRepoFixture.RunGit(newRepo.Path, "remote", "add", "origin", sharedRemote);
        TempRepoFixture.RunGit(unmatchedErroredRepo.Path, "remote", "add", "origin", "https://example.com/org/other-app.git");

        CorruptParentCommitObject(oldRepo);
        CorruptParentCommitObject(unmatchedErroredRepo);

        await LocalFiles.SaveCachedRepositoryPathsAsync([oldRepo.Path, newRepo.Path, unmatchedErroredRepo.Path]);
        await new GitWizardReport().SaveAsync(GitWizardReport.GetCachedReportPath());

        var viewModel = CreateViewModel();
        try
        {
            await viewModel.Refresh.RefreshAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("1 renamed"));
                Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey(oldRepo.Path), Is.False);
                Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey(newRepo.Path), Is.True);
            }
        }
        finally
        {
            await viewModel.DisposeAsync();
        }
    }

    static void CorruptParentCommitObject(TempRepoFixture fixture)
    {
        string parentSha;
        using (var repository = new LibGit2Sharp.Repository(fixture.Path))
        {
            parentSha = repository.Head.Tip.Sha;
        }

        fixture.AppendCommit("second.txt");
        var objectPath = Path.Combine(fixture.Path, ".git", "objects", parentSha[..2], parentSha[2..]);
        File.SetAttributes(objectPath, FileAttributes.Normal);
        File.Delete(objectPath);
    }

    sealed class StoppingOnPollTimeProvider : TimeProvider
    {
        public Action? OnPollTimer { get; set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromMilliseconds(150))
            {
                OnPollTimer?.Invoke();
            }

            return new NoOpTimer();
        }

        sealed class NoOpTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task RefreshAsync_DisposedWhileUiCommandsPending_AbandonsBeforeCompletion()
    {
        using var sandbox = new LocalFilesSandbox();
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        await LocalFiles.SaveCachedRepositoryPathsAsync([fixture.Path]);
        await new GitWizardReport().SaveAsync(GitWizardReport.GetCachedReportPath());

        var timeProvider = new StoppingOnPollTimeProvider();
        await using var viewModel = TestViewModels.Create(timeProvider: timeProvider);
        var refresh = viewModel.Refresh;
        timeProvider.OnPollTimer = refresh.StopUIDrain;
        try
        {
            await refresh.RefreshAsync();

            Assert.That(refresh.IsRefreshing, Is.True);
        }
        finally
        {
            timeProvider.OnPollTimer = null;
        }
    }
}
