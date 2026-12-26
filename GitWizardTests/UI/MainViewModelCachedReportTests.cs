using System.Text.Json;
using GitWizard;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;
using GitWizardUI.ViewModels.Services;

namespace GitWizardTests;

// Covers desktop report.json persistence and pre-population across RefreshCoordinator.cs.
[Category("Slow")]
[NonParallelizable]
public class MainViewModelCachedReportTests
{
    string? _originalNoMft;

    [SetUp]
    public void SetUp()
    {
        _originalNoMft = Environment.GetEnvironmentVariable("GITWIZARD_NO_MFT");
        Environment.SetEnvironmentVariable("GITWIZARD_NO_MFT", "1");
    }

    [TearDown]
    public void TearDown() => Environment.SetEnvironmentVariable("GITWIZARD_NO_MFT", _originalNoMft);

    [Test]
    public async Task RefreshAsync_CompleteDiscovery_SavesCachedReportAndPrePopulatesNextViewModel()
    {
        using var sandbox = new LocalFilesSandbox();
        using var repoFixture = TempRepoFixture.CreateWithInitialCommit();
        var repoPath = repoFixture.Path;
        await ConfigureSearchRootAsync(Path.GetDirectoryName(repoPath)!, includeTemp: true);

        var reportPath = GitWizardReport.GetCachedReportPath();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(LocalFiles.GetCachedRepositoryListPath()), Is.False);
            Assert.That(File.Exists(reportPath), Is.False);
        }

        await using var vm1 = TestViewModels.Create();
        await vm1.Refresh.RefreshAsync();

        Assert.That(File.Exists(reportPath), Is.True, "Complete desktop refresh must write report.json.");
        var saved = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(reportPath));
        Assert.That(saved, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved!.SchemaVersion, Is.EqualTo(GitWizardReport.CurrentSchemaVersion));
            Assert.That(saved.Repositories.ContainsKey(repoPath), Is.True);
        }

        var dispatcher = new CapturingPrePopulateDispatcher();
        await using var vm2 = TestViewModels.Create(dispatcher: dispatcher);
        dispatcher.Attach(vm2);
        await vm2.Refresh.RefreshAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dispatcher.RefreshingDuringPrePopulate, Is.True,
                "Snapshot must be captured while the second view model is still refreshing.");
            Assert.That(dispatcher.PrePopulatedRows, Is.Not.Null);
            Assert.That(dispatcher.PrePopulatedRows!.Select(row => row.Path), Does.Contain(repoPath));
            Assert.That(vm2.Refresh.IsRefreshing, Is.False);
        }
    }

    [Test]
    public async Task RefreshAsync_OrdinaryRefreshWithCachedPaths_UpdatesCachedReportAndPrePopulatesUpdatedState()
    {
        using var sandbox = new LocalFilesSandbox();
        using var repoFixture = TempRepoFixture.CreateWithInitialCommit();
        var repoPath = repoFixture.Path;
        await ConfigureSearchRootAsync(Path.GetDirectoryName(repoPath)!, includeTemp: true);

        await using var vm1 = TestViewModels.Create();
        await vm1.Refresh.RefreshAsync();

        await File.WriteAllTextAsync(Path.Combine(repoPath, "uncommitted.txt"), "dirty");
        await vm1.Refresh.RefreshAsync();

        var reportPath = GitWizardReport.GetCachedReportPath();
        var saved = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(reportPath));
        Assert.That(saved, Is.Not.Null);
        Assert.That(saved!.Repositories[repoPath].HasPendingChanges, Is.True,
            "Ordinary refresh must update report.json with fresh repository state.");

        var dispatcher = new CapturingPrePopulateDispatcher();
        await using var vm2 = TestViewModels.Create(dispatcher: dispatcher);
        dispatcher.Attach(vm2);
        await vm2.Refresh.RefreshAsync();

        Assert.That(dispatcher.PrePopulatedRows, Is.Not.Null);
        Assert.That(dispatcher.PrePopulatedRows!,
            Has.One.Matches<(string Path, bool HasPendingChanges)>(
                row => row.Path == repoPath && row.HasPendingChanges));
    }

    [TestCase(DiscoveryOutcome.Partial, true)]
    [TestCase(DiscoveryOutcome.Partial, false)]
    [TestCase(DiscoveryOutcome.Unusable, true)]
    [TestCase(DiscoveryOutcome.Unusable, false)]
    public async Task HardRefreshAsync_IncompleteDiscovery_LeavesCachedReportUntouched(
        DiscoveryOutcome outcome, bool seedExistingReport)
    {
        using var sandbox = new LocalFilesSandbox();
        using var repoFixture = TempRepoFixture.CreateWithInitialCommit();
        var repoPath = repoFixture.Path;
        var firstRoot = Path.GetDirectoryName(repoPath)!;
        var secondRoot = Directory.CreateDirectory(Path.Combine(sandbox.Path, "unreadable")).FullName;
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        configuration.SearchPaths.Clear();
        configuration.SearchPaths.Add(firstRoot);
        configuration.SearchPaths.Add(secondRoot);
        configuration.IncludeTempDirectories = true;

        var reportPath = GitWizardReport.GetCachedReportPath();
        byte[]? originalBytes = null;
        if (seedExistingReport)
        {
            var seeded = new GitWizardReport();
            seeded.Repositories["/seeded/repo"] = new GitWizardRepository("/seeded/repo");
            await seeded.SaveAsync(reportPath);
            originalBytes = await File.ReadAllBytesAsync(reportPath);
        }

        var coordinator = CreateFakeCoordinator(root =>
        {
            if (outcome == DiscoveryOutcome.Partial && SearchPaths.PathComparer.Equals(root, firstRoot))
            {
                return new RecursiveDiscovery([repoPath], [], new Dictionary<string, string>());
            }

            return new RecursiveDiscovery([], [root], new Dictionary<string, string> { [root] = "access denied" });
        });

        await using var vm = TestViewModels.Create();
        vm.Refresh.DiscoveryCoordinator = coordinator;
        await vm.Refresh.HardRefreshAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.StatusHeader.HeaderText, Does.Contain("discovery incomplete").IgnoreCase);
            if (seedExistingReport)
            {
                Assert.That(File.Exists(reportPath), Is.True);
                Assert.That(await File.ReadAllBytesAsync(reportPath), Is.EqualTo(originalBytes));
            }
            else
            {
                Assert.That(File.Exists(reportPath), Is.False);
            }
        }
    }

    [Test]
    public async Task HardRefreshAsync_CompleteEmptyDiscovery_ReplacesExistingCachedReportWithEmptyReport()
    {
        using var sandbox = new LocalFilesSandbox();
        var emptyRoot = Directory.CreateDirectory(Path.Combine(sandbox.Path, "empty")).FullName;
        await ConfigureSearchRootAsync(emptyRoot, includeTemp: false);

        var reportPath = GitWizardReport.GetCachedReportPath();
        var seeded = new GitWizardReport();
        seeded.Repositories["/stale/repo"] = new GitWizardRepository("/stale/repo");
        await seeded.SaveAsync(reportPath);

        var coordinator = CreateFakeCoordinator(_ =>
            new RecursiveDiscovery([], [], new Dictionary<string, string>()));

        await using var vm = TestViewModels.Create();
        vm.Refresh.DiscoveryCoordinator = coordinator;
        await vm.Refresh.HardRefreshAsync();

        Assert.That(File.Exists(reportPath), Is.True);
        var saved = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(reportPath));
        Assert.That(saved, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved!.SchemaVersion, Is.EqualTo(GitWizardReport.CurrentSchemaVersion));
            Assert.That(saved.Repositories, Is.Empty);
        }
    }

    [Test]
    public async Task RefreshAsync_CachedReportWriteFailure_ResetsStateAndAllowsRecovery()
    {
        using var sandbox = new LocalFilesSandbox();
        using var repoFixture = TempRepoFixture.CreateWithInitialCommit();
        await ConfigureSearchRootAsync(Path.GetDirectoryName(repoFixture.Path)!, includeTemp: true);

        var reportPath = GitWizardReport.GetCachedReportPath();
        Directory.CreateDirectory(reportPath);

        await using var vm = TestViewModels.Create();
        var refresh = vm.Refresh;
        try
        {
            Assert.That(async () => await refresh.RefreshAsync(),
                Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
        }
        finally
        {
            Directory.Delete(reportPath);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refresh.IsRefreshing, Is.False);
            Assert.That(refresh.IsScanning, Is.False);
            Assert.That(refresh.IsProgressVisible, Is.False);
            Assert.That(refresh.CanRefresh, Is.True);
            Assert.That(vm.StatusHeader.HeaderText, Does.StartWith("Refresh failed:"));
            Assert.That(vm.ErrorLog.Entries, Has.One.With.Message.Contains("report.json"));
        }

        await refresh.RefreshAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refresh.IsRefreshing, Is.False);
            Assert.That(File.Exists(reportPath), Is.True);
            Assert.That(vm.RepositoryList.AllRepositories, Has.Count.EqualTo(1));
        }
    }

    static async Task ConfigureSearchRootAsync(string searchRoot, bool includeTemp)
    {
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        configuration.SearchPaths.Clear();
        configuration.SearchPaths.Add(searchRoot);
        configuration.IncludeTempDirectories = includeTemp;
    }

    static RepositoryDiscoveryCoordinator CreateFakeCoordinator(Func<string, RecursiveDiscovery> crawlRoot) =>
        new(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = (_, root, _) => Task.FromResult(crawlRoot(root)),
            OpenIndexAsync = (_, _, _, _) => throw new AssertionException("Recursive roots must not open an index."),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

    sealed class CapturingPrePopulateDispatcher : IUiDispatcher
    {
        MainViewModel? _viewModel;
        bool _captured;

        public bool IsOnUiThread => true;

        public bool RefreshingDuringPrePopulate { get; private set; }

        public IReadOnlyList<(string Path, bool HasPendingChanges)>? PrePopulatedRows { get; private set; }

        public void Attach(MainViewModel viewModel) => _viewModel = viewModel;

        public void Post(Action action, string callbackName = "") => action();

        public Task InvokeAsync(Action action, string callbackName = "")
        {
            action();
            if (!_captured && string.Equals(callbackName, "RefreshCoreAsync", StringComparison.Ordinal))
            {
                _captured = true;
                RefreshingDuringPrePopulate = _viewModel!.Refresh.IsRefreshing;
                PrePopulatedRows = _viewModel.RepositoryList.Repositories
                    .Select(node => (node.WorkingDirectory, node.Repository.HasPendingChanges))
                    .ToList();
            }

            return Task.CompletedTask;
        }

        public Task InvokeAsync(Func<Task> action, string callbackName = "") => action();
    }
}
