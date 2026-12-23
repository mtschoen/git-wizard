using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

namespace GitWizardTests;

// Sort modes and search text over the repository list.
// Covers RepositoryListViewModel.cs and RepositorySortOrder.cs.
public class MainViewModelSortAndSearchTests : MainViewModelGroupingFixture
{
    [Test]
    public void SortByRemoteUrl_OrdersByNormalizedRemoteWithNoRemoteLast()
    {
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo("/z", "https://github.com/u/zebra"), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo("/a", "https://github.com/u/apple"), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo("/n"), streaming: false); // no remote -> sorts to the end

        viewModel.RepositoryList.SetSortMode(SortMode.RemoteUrl);

        var directories = viewModel.RepositoryList.Repositories.Select(n => n.WorkingDirectory).ToList();
        Assert.That(directories, Is.EqualTo(["/a", "/z", "/n"]));
    }

    [Test]
    public void SortBySizeOnDisk_OrdersByDescendingSize()
    {
        var viewModel = NewViewModel();
        var small = Repo("/small");
        var large = Repo("/large");
        small.SizeOnDisk = 100;
        large.SizeOnDisk = 10000;
        viewModel.RepositoryList.AddRepository(small, streaming: false);
        viewModel.RepositoryList.AddRepository(large, streaming: false);

        viewModel.RepositoryList.SetSortMode(SortMode.SizeOnDisk);

        var dirs = viewModel.RepositoryList.Repositories.Select(n => n.WorkingDirectory).ToList();
        Assert.That(dirs[0], Is.EqualTo("/large"));
    }

    [Test]
    public void SortByRecentlyUsed_OrdersByDescendingLastCommitDate()
    {
        var viewModel = NewViewModel();
        var old = Repo("/old");
        var recent = Repo("/recent");
        old.LastCommitDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        recent.LastCommitDate = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        viewModel.RepositoryList.AddRepository(old, streaming: false);
        viewModel.RepositoryList.AddRepository(recent, streaming: false);

        viewModel.RepositoryList.SetSortMode(SortMode.RecentlyUsed);

        var dirs = viewModel.RepositoryList.Repositories.Select(n => n.WorkingDirectory).ToList();
        Assert.That(dirs[0], Is.EqualTo("/recent"));
    }

    [Test]
    public void SortByWorkingDirectory_DefaultSort()
    {
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo("/z"), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo("/a"), streaming: false);

        viewModel.RepositoryList.SetSortMode(SortMode.WorkingDirectory);

        var dirs = viewModel.RepositoryList.Repositories.Select(n => n.WorkingDirectory).ToList();
        Assert.That(dirs, Is.EqualTo(["/a", "/z"]));
    }

    [Test]
    public void SearchText_FiltersByWorkingDirectorySubstring()
    {
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo("/projects/alpha-service"), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo("/projects/beta-tool"), streaming: false);

        viewModel.RepositoryList.SetSearchText("ALPHA");

        var directories = viewModel.RepositoryList.Repositories.Select(n => n.WorkingDirectory).ToList();
        Assert.That(directories, Is.EqualTo(["/projects/alpha-service"]));
    }

    [Test]
    public void SearchText_EmptyString_ShowsAll()
    {
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo("/alpha"), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo("/beta"), streaming: false);

        viewModel.RepositoryList.SetSearchText("");

        Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(2));
    }

    [Test]
    public void SearchText_NoMatch_ShowsEmpty()
    {
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo("/alpha"), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo("/beta"), streaming: false);

        viewModel.RepositoryList.SetSearchText("NONEXISTENT");

        Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(0));
    }

    [Test]
    public void SearchText_PartialMatch_FiltersCorrectly()
    {
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo("/projects/alpha-service"), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo("/projects/beta-tool"), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo("/projects/alpha-ui"), streaming: false);

        viewModel.RepositoryList.SetSearchText("alpha");

        Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(2));
    }

    [Test]
    public void SearchText_CombinedWithGrouping_FiltersGroupedRepos()
    {
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo(@"C:\alpha\r1"), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo(@"C:\beta\r2"), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo(@"C:\alpha\r3"), streaming: false);

        viewModel.RepositoryList.SetSearchText("alpha");
        viewModel.RepositoryList.ToggleGroupMode(GroupMode.Drive);

        var headers = viewModel.RepositoryList.Repositories.Where(n => n.IsGroupHeader).ToList();
        if (headers.Count > 0)
        {
            var totalChildren = headers.Sum(h => h.Children.Count);
            Assert.That(totalChildren, Is.EqualTo(2));
        }
        else
        {
            Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(2));
        }
    }
}
