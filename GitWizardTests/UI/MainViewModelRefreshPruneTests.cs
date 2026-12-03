using GitWizard;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

namespace GitWizardTests;

// Refresh tests are split by concern because the combined fixture exceeds 500 lines.
// Covers RepositoryListViewModel.CachedRows.cs (PruneStalePrePopulatedRepos, RemoveRepositoryPathFromUi).
[NonParallelizable]
public class MainViewModelRefreshPruneTests
{
    [SetUp]
    public void SetUp() => GitWizardLog.SilentMode = true;

    static MainViewModel CreateViewModel() => TestViewModels.Create();

    static GitWizardRepository Repo(string workingDirectory) => new(workingDirectory);


    [Test]
    public void RemoveRepositoryPathFromUi_ExistingPath_RemovesFromRepositories()
    {
        var vm = CreateViewModel();
        vm.RepositoryList.AddRepository(Repo("C:/repos/alpha"), streaming: false);
        vm.RepositoryList.AddRepository(Repo("C:/repos/beta"), streaming: false);

        vm.RepositoryList.RemoveRepositoryPathFromUi("C:/repos/alpha");

        Assert.That(vm.RepositoryList.Repositories.Select(node => node.WorkingDirectory), Is.EquivalentTo(["C:/repos/beta"]));
    }

    [Test]
    public void RemoveRepositoryPathFromUi_UnknownPath_NoOp()
    {
        var vm = CreateViewModel();
        vm.RepositoryList.AddRepository(Repo("C:/repos/alpha"), streaming: false);

        Assert.DoesNotThrow(() => vm.RepositoryList.RemoveRepositoryPathFromUi("C:/repos/does-not-exist"));
        Assert.That(vm.RepositoryList.Repositories, Has.Count.EqualTo(1));
    }

    [Test]
    public void PruneStalePrePopulatedRepos_RemovesFreshReplacementFromGroupedView()
    {
        using var sandbox = new LocalFilesSandbox();
        var report = new GitWizardReport();
        report.Repositories["C:/repos/alpha"] = new GitWizardRepository("C:/repos/alpha");
        report.Save(Path.Combine(GitWizardApi.GetLocalFilesPath(), "report.json"));

        var viewModel = CreateViewModel();
        viewModel.RepositoryList.ToggleGroupMode(GroupMode.Drive);
        viewModel.RepositoryList.PrePopulateFromReport(["C:/repos/alpha"], report);
        viewModel.RepositoryList.AddRepository(new GitWizardRepository("C:/repos/alpha"), streaming: false);
        var groupHeader = viewModel.RepositoryList.Repositories.Single(candidate => candidate.IsGroupHeader);

        viewModel.RepositoryList.PruneStalePrePopulatedRepos([], []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.RepositoryMap, Is.Empty);
            Assert.That(viewModel.RepositoryList.AllRepositories, Is.Empty);
            Assert.That(viewModel.RepositoryList.Repositories, Is.Empty);
            Assert.That(groupHeader.Children, Is.Empty,
                "Grouped views must not retain a fresh replacement for a rejected path.");
        }
    }

    [Test]
    public void RemoveRepositoryPathFromUi_RemoteUrlGroups_KeepsQualifyingGroupAndDiscardsPendingEntry()
    {
        const string sharedRemote = "https://github.com/org/shared.git";
        const string pendingRemote = "https://github.com/org/pending.git";
        var viewModel = CreateViewModel();
        viewModel.RepositoryList.ToggleGroupMode(GroupMode.RemoteUrl);

        GitWizardRepository RemoteRepo(string path, string remoteUrl)
        {
            var repository = new GitWizardRepository(path);
            repository.RefreshRemoteUrls([remoteUrl]);
            return repository;
        }

        viewModel.RepositoryList.AddRepository(RemoteRepo("/repos/shared-1", sharedRemote), streaming: false);
        viewModel.RepositoryList.AddRepository(RemoteRepo("/repos/shared-2", sharedRemote), streaming: false);
        viewModel.RepositoryList.AddRepository(RemoteRepo("/repos/shared-3", sharedRemote), streaming: false);
        viewModel.RepositoryList.AddRepository(RemoteRepo("/repos/pending-1", pendingRemote), streaming: false);

        var sharedHeader = viewModel.RepositoryList.Repositories.Single(node => node.IsGroupHeader);
        viewModel.RepositoryList.ToggleGroupExpand(sharedHeader);

        viewModel.RepositoryList.RemoveRepositoryPathFromUi("/repos/shared-2");
        viewModel.RepositoryList.RemoveRepositoryPathFromUi("/repos/pending-1");
        var headerTextAfterRemoval = viewModel.StatusHeader.HeaderText;
        viewModel.RepositoryList.AddRepository(RemoteRepo("/repos/pending-2", pendingRemote), streaming: false);

        string[] expectedVisiblePaths = [string.Empty, "/repos/shared-1", "/repos/shared-3"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headerTextAfterRemoval, Is.EqualTo("2 repositories in 1 groups"));
            Assert.That(sharedHeader.DisplayText, Does.Contain("(2)"));
            Assert.That(viewModel.RepositoryList.Repositories.Select(node => node.IsGroupHeader ? string.Empty : node.WorkingDirectory),
                Is.EqualTo(expectedVisiblePaths));
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("3 repositories in 1 groups"));
        }
    }

    [Test]
    public void RenamedPrePopulatedRepo_ReplacesOldPathWithNewPath()
    {
        using var sandbox = new LocalFilesSandbox();
        var report = new GitWizardReport();
        report.Repositories["/repos/old-alpha"] = new GitWizardRepository("/repos/old-alpha");
        report.Save(Path.Combine(GitWizardApi.GetLocalFilesPath(), "report.json"));

        var viewModel = CreateViewModel();
        viewModel.RepositoryList.PrePopulateFromReport(["/repos/old-alpha"], report);
        viewModel.RepositoryList.AddRepository(new GitWizardRepository("/repos/alpha"), streaming: false);

        viewModel.RepositoryList.PruneStalePrePopulatedRepos(
            ["/repos/old-alpha", "/repos/alpha"],
            ["/repos/old-alpha"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey("/repos/old-alpha"), Is.False);
            Assert.That(viewModel.RepositoryList.AllRepositories.Select(node => node.WorkingDirectory),
                Is.EqualTo(["/repos/alpha"]));
            Assert.That(viewModel.RepositoryList.Repositories.Select(node => node.WorkingDirectory),
                Is.EqualTo(["/repos/alpha"]));
        }

    }

    [Test]
    public void DeletedPrePopulatedRepo_DisappearsAfterRefresh()
    {
        using var sandbox = new LocalFilesSandbox();
        // Simulates a full RefreshAsync cycle where the cached report has two repos
        // but the fresh scan only discovers one (the other was deleted).
        // RefreshAsync clears AllRepositories / RepositoryMap before pre-populating,
        // so only fresh-scan repos survive.
        var report = new GitWizardReport();
        report.Repositories["/repos/alpha"] = new GitWizardRepository("/repos/alpha");
        report.Repositories["/repos/beta"] = new GitWizardRepository("/repos/beta");
        report.Save(Path.Combine(GitWizardApi.GetLocalFilesPath(), "report.json"));

        var vm = CreateViewModel();

        // Simulate RefreshAsync: clear backing collections, pre-populate from cache.
        vm.RepositoryList.ClearRepositories();
        vm.RepositoryList.PrePopulateFromReport(["/repos/alpha", "/repos/beta"], report);
        Assert.That(vm.RepositoryList.AllRepositories, Has.Count.EqualTo(2),
            "Pre-condition: two repos pre-populated.");

        // RepositoryCreated is raised before refresh validation, so both paths can
        // receive fresh nodes even though beta is subsequently classified as deleted.
        var freshAlpha = new GitWizardRepository("/repos/alpha");
        vm.RepositoryList.AddRepository(freshAlpha, streaming: false);
        vm.RepositoryList.AddRepository(new GitWizardRepository("/repos/beta"), streaming: false);

        // beta is stale: its path is no longer in the validated fresh scan.
        // Pruning must remove the replacement node, not only the cached node identity.
        var freshPaths = new HashSet<string> { "/repos/alpha" };
        vm.RepositoryList.PruneStalePrePopulatedRepos(freshPaths, []);

        Assert.That(vm.RepositoryList.RepositoryMap.ContainsKey("/repos/beta"), Is.False,
            "A deleted pre-populated repo must be removed from RepositoryMap.");
        var remainingRepositories = vm.RepositoryList.Repositories;
        Assert.That(remainingRepositories, Has.Count.EqualTo(1),
            "A deleted pre-populated repo must be pruned from the visible collection.");
        Assert.That(remainingRepositories[0].WorkingDirectory, Is.EqualTo("/repos/alpha"),
            "The visible collection must only contain the fresh repo.");

    }
}
