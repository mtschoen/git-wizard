using GitWizard;
using GitWizardTests.TestSupport;
using MFTLibTestExtensions;

namespace GitWizardTests;

/// <summary>
/// Discovery progress must reach the search-path total: every recursive root crawled reports its
/// completed count, so the progress bar ends at 100 percent and hides. <see cref="RepeatAttribute"/>
/// rather than a timing assertion keeps the check free of wall-clock behavior.
/// </summary>
[NonParallelizable]
public class GitWizardReportDiscoveryProgressTests
{
    // NoMft skips MFT discovery (which would pop UAC on Windows) and the repository list is not consulted.
    static GitWizardReportOptions NoMftWithoutRepositoryList => new() { NoMft = true, AllowRepositoryList = false };

    readonly List<string> _searchPaths = [];
    readonly List<TempDirectory> _searchDirectories = [];

    [OneTimeSetUp]
    public void CreateSearchPaths()
    {
        for (var index = 0; index < 40; index++)
        {
            var directory = new TempDirectory("gw-progress-");
            _searchDirectories.Add(directory);
            _searchPaths.Add(directory.Path);
        }
    }

    [OneTimeTearDown]
    public void DeleteSearchPaths()
    {
        foreach (var directory in _searchDirectories)
        {
            directory.Dispose();
        }
    }

    [Category("Slow")]
    [Test]
    [Repeat(50)]
    public async Task GetRepositoryPaths_ParallelProgress_ReachesTotal()
    {
        var configuration = new GitWizardConfiguration { SearchPaths = [.. _searchPaths] };
        var report = new GitWizardReport(configuration);
        using var cache = new MemoryCacheDirectory(new FrozenCacheClock());
        var coordinator = new RepositoryDiscoveryCoordinator(RepositoryDiscoveryDependencies.CreateDefault(cache.Apply));
        var handler = new RecordingUpdateHandler();
        var discoveredPaths = new SortedSet<string>(StringComparer.Ordinal);

        // noMft: true skips MFT discovery (which would pop UAC on Windows), so this always runs
        // the recursive-root crawl that reports discovery progress.
        await report.GetRepositoryPathsAsync(discoveredPaths, handler,
            new GitWizardReportOptions { DiscoveryCoordinator = coordinator, AllowRepositoryList = false, NoMft = true },
            retainDiscoveryIndex: false);

        Assert.That(handler.ProgressCounts.Max(), Is.EqualTo(_searchPaths.Count));
    }

    [Test]
    public async Task ReportGetRepositoryPaths_NoMft_FallsBackToDirectoryScan()
    {
        using var rootDir = new TempDirectory("gw-report-scan-");
        var root = rootDir.Path;
        Directory.CreateDirectory(Path.Combine(root, "myrepo", ".git"));

        var report = new GitWizardReport
        {
            SearchPaths = { root },
            IgnoredPaths = []
        };
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        await report.GetRepositoryPathsAsync(paths, null, NoMftWithoutRepositoryList, retainDiscoveryIndex: false);
        Assert.That(paths, Has.Count.EqualTo(1));
        Assert.That(paths.Single(), Does.Contain("myrepo").IgnoreCase);
    }

    [Test]
    public void ReportGetRepositoryPaths_WithThrowingProgressHandler_DoesNotCrash()
    {
        using var rootDir = new TempDirectory("gw-throw-prog-");
        var root = rootDir.Path;
        Directory.CreateDirectory(Path.Combine(root, "repo", ".git"));

        var report = new GitWizardReport
        {
            SearchPaths = { root },
            IgnoredPaths = []
        };
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        var handler = new RecordingUpdateHandler
        {
            StartingProgress = (_, _) => throw new InvalidOperationException("boom"),
            UpdatingProgress = _ => throw new InvalidOperationException("boom")
        };
        Assert.DoesNotThrowAsync(() => report.GetRepositoryPathsAsync(paths, handler, NoMftWithoutRepositoryList, retainDiscoveryIndex: false));
    }

    [Test]
    public async Task ReportGetRepositoryPaths_MultipleSearchPaths_MergesResults()
    {
        using var dir1 = new TempDirectory("gw-multi1-");
        using var dir2 = new TempDirectory("gw-multi2-");
        var root1 = dir1.Path;
        var root2 = dir2.Path;
        Directory.CreateDirectory(Path.Combine(root1, "repoA", ".git"));
        Directory.CreateDirectory(Path.Combine(root2, "repoB", ".git"));

        var report = new GitWizardReport
        {
            SearchPaths = { root1, root2 },
            IgnoredPaths = []
        };
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        await report.GetRepositoryPathsAsync(paths, null, NoMftWithoutRepositoryList, retainDiscoveryIndex: false);
        Assert.That(paths, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task GetRepositoryPaths_EmptyOrNonExistentSearchPath_FindsNothing()
    {
        var report = new GitWizardReport();
        report.SearchPaths.Add("/nonexistent/search/path");
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        await report.GetRepositoryPathsAsync(paths, null, NoMftWithoutRepositoryList, retainDiscoveryIndex: false);
        Assert.That(paths, Is.Empty);
    }
}
