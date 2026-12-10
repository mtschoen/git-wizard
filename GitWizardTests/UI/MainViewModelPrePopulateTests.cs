using GitWizard;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

namespace GitWizardTests;

// Refresh tests are split by concern because the combined fixture exceeds 500 lines.
// Covers RepositoryListViewModel.CachedRows.cs (PrePopulateFromReport).
[NonParallelizable]
public class MainViewModelPrePopulateTests
{
    static MainViewModel CreateViewModel() => TestViewModels.Create();


    [Test]
    public async Task PrePopulateFromReport_AddsCachedReposToUi_WhenNoFilterOrGroup()
    {
        using var sandbox = new LocalFilesSandbox();
        // Create a cached report with two repos.
        var report = new GitWizardReport();
        report.Repositories["/repos/alpha"] = new GitWizardRepository("/repos/alpha");
        report.Repositories["/repos/beta"] = new GitWizardRepository("/repos/beta");
        await report.SaveAsync(Path.Combine(GitWizardApi.GetLocalFilesPath(), "report.json"));

        // Also write the cached repo paths.
        await GitWizardApi.SaveCachedRepositoryPathsAsync(["/repos/alpha", "/repos/beta"]);

        var vm = CreateViewModel();

        // Pre-populate from the cached report.
        vm.RepositoryList.PrePopulateFromReport(["/repos/alpha", "/repos/beta"], report);

        using (Assert.EnterMultipleScope())
        {
            // Both repos should appear in the UI immediately.
            Assert.That(vm.RepositoryList.Repositories, Has.Count.EqualTo(2),
                "Pre-population should add cached repos to Repositories.");
            Assert.That(vm.RepositoryList.AllRepositories, Has.Count.EqualTo(2),
                "Pre-population should add cached repos to AllRepositories.");
        }

    }

    [Test]
    public async Task PrePopulateFromReport_SkipsReposNotInPathList()
    {
        using var sandbox = new LocalFilesSandbox();
        var report = new GitWizardReport();
        report.Repositories["/repos/alpha"] = new GitWizardRepository("/repos/alpha");
        report.Repositories["/repos/beta"] = new GitWizardRepository("/repos/beta");
        await report.SaveAsync(Path.Combine(GitWizardApi.GetLocalFilesPath(), "report.json"));

        // Only path "/repos/alpha" is in the repositoryPaths list.
        var vm = CreateViewModel();
        vm.RepositoryList.PrePopulateFromReport(["/repos/alpha"], report);

        Assert.That(vm.RepositoryList.Repositories, Has.Count.EqualTo(1),
            "Only repos in the path list should be pre-populated.");
        Assert.That(vm.RepositoryList.Repositories[0].WorkingDirectory, Is.EqualTo("/repos/alpha"));

    }

    [Test]
    public void PrePopulateFromReport_NoOp_WhenNoCachedReport()
    {
        using var sandbox = new LocalFilesSandbox();
        // No cached report exists.
        var vm = CreateViewModel();
        vm.RepositoryList.PrePopulateFromReport(["/repos/alpha"], null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.RepositoryList.Repositories, Is.Empty,
                    "Pre-population should be a no-op when no cached report exists.");
            Assert.That(vm.RepositoryList.AllRepositories, Is.Empty);
        }

    }

    [Test]
    public void PrePopulateFromReport_NoOp_WhenRepositoryPathsIsNull()
    {
        using var sandbox = new LocalFilesSandbox();
        var vm = CreateViewModel();
        vm.RepositoryList.PrePopulateFromReport(null, null);

        Assert.That(vm.RepositoryList.Repositories, Is.Empty,
            "Pre-population should be a no-op when repositoryPaths is null.");

    }

    [Test]
    public async Task PrePopulateFromReport_GroupedViewHonorsActiveFilter()
    {
        using var sandbox = new LocalFilesSandbox();
        var report = new GitWizardReport();
        report.Repositories["C:/repos/alpha"] = new GitWizardRepository("C:/repos/alpha");
        await report.SaveAsync(Path.Combine(GitWizardApi.GetLocalFilesPath(), "report.json"));

        var viewModel = CreateViewModel();
        viewModel.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        viewModel.RepositoryList.ToggleGroupMode(GroupMode.Drive);

        viewModel.RepositoryList.PrePopulateFromReport(["C:/repos/alpha"], report);

        Assert.That(viewModel.RepositoryList.Repositories, Is.Empty,
            "Grouped pre-population must not expose repositories excluded by the active filter.");

    }

    [Test]
    public async Task PrePopulateFromReport_EmptyNextCycle_DoesNotSuppressRediscoveredRepository()
    {
        using var sandbox = new LocalFilesSandbox();
        var report = new GitWizardReport();
        report.Repositories["/repos/alpha"] = new GitWizardRepository("/repos/alpha");
        await report.SaveAsync(Path.Combine(GitWizardApi.GetLocalFilesPath(), "report.json"));

        var viewModel = CreateViewModel();
        viewModel.RepositoryList.PrePopulateFromReport(["/repos/alpha"], report);
        Assert.That(viewModel.RepositoryList.RepositoryMap, Does.ContainKey("/repos/alpha"));

        viewModel.RepositoryList.ClearRepositories();
        viewModel.RepositoryList.PrePopulateFromReport([], report);
        viewModel.RepositoryList.AddRepository(new GitWizardRepository("/repos/alpha"), streaming: false);

        Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(1),
            "A path cached in an earlier cycle must not suppress a fresh row.");

    }
}
