using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[NonParallelizable]
public class GitWizardReportRepositoryPathsTests
{
    [Test]
    public void GetRepositoryPaths_Enumerable_ReturnsAllKeys()
    {
        var report = new GitWizardReport();
        report.Repositories["/a"] = new GitWizardRepository("/a");
        report.Repositories["/b"] = new GitWizardRepository("/b");
        var keys = report.GetRepositoryPaths().ToList();
        Assert.That(keys, Is.EqualTo(["/a", "/b"]));
    }

    [Test]
    public async Task GetRepositoryPaths_WithEmptySearchPaths_DoesNotThrow()
    {
        var report = new GitWizardReport();
        var paths = new SortedSet<string>(StringComparer.Ordinal);

        // noMft: true skips MFT discovery so the test pops no UAC on Windows; with empty search
        // paths the recursive fallback is a no-op, so the assertion is unchanged.
        await report.GetRepositoryPathsAsync(paths, null,
            new GitWizardReportOptions { NoMft = true, AllowRepositoryList = false }, retainDiscoveryIndex: false);

        Assert.That(paths, Is.Empty);
    }

    [Test]
    public void GetRepositoryPaths_ExcludesNonRepositoryPaths()
    {
        // Verifies the CLI's implicit cache-pruning contract: GetRepositoryPaths() only
        // returns keys from the Repositories dictionary (which excludes DeletedPaths and
        // NonRepositoryPaths that were pruned during Refresh).  The CLI calls this when
        // saving repositories.txt back to disk, so stale entries never get persisted.
        using var validRepo = TempRepoFixture.CreateWithInitialCommit();
        using var nonRepo = new TempDirectory("not-a-repo-");
        var nonRepoPath = nonRepo.Path;

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { validRepo.Path, nonRepoPath };
        report.Refresh(paths);

        using (Assert.EnterMultipleScope())
        {
            // NonRepositoryPaths tracks the stale entry and Repositories excludes it.
            Assert.That(report.NonRepositoryPaths, Is.Not.Empty);
            Assert.That(report.Repositories.ContainsKey(nonRepoPath), Is.False);
        }

        // The CLI's implicit pruning contract: GetRepositoryPaths() only yields
        // healthy repo paths, so the stale entry is excluded from the list that
        // gets saved back to repositories.txt.
        var savedPaths = report.GetRepositoryPaths().ToList();
        Assert.That(savedPaths, Does.Not.Contain(nonRepoPath));
        Assert.That(savedPaths, Does.Contain(validRepo.Path));
    }

    [Test]
    public void GetRepositoryPaths_ExcludesDeletedPaths()
    {
        // Verifies that deleted (transient) paths are excluded from GetRepositoryPaths
        // just like non-repository paths, so they don't get written back to
        // repositories.txt either.  Deleted paths are transient (unmounted drive) but
        // the CLI doesn't save them to cache because they were removed from Repositories
        // before GetRepositoryPaths was called.
        using var tempRepo = TempRepoFixture.CreateWithInitialCommit();
        var deletedPath = tempRepo.Path;

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { deletedPath };
        report.Refresh(paths);

        Assert.That(report.Repositories.ContainsKey(deletedPath), Is.True,
            "Precondition: intact repo should be in Repositories.");

        // Delete the repo directory to simulate transient unmount.
        tempRepo.DeleteNow();

        // Refresh again with the deleted path.
        report.Repositories.Clear();
        report.Refresh(paths);

        using (Assert.EnterMultipleScope())
        {
            // Deleted path is in DeletedPaths and NOT in Repositories.
            Assert.That(report.DeletedPaths, Does.Contain(deletedPath));
            Assert.That(report.Repositories.ContainsKey(deletedPath), Is.False);
        }

        // GetRepositoryPaths yields only healthy repos (none in this case).
        var savedPaths = report.GetRepositoryPaths().ToList();
        Assert.That(savedPaths, Does.Not.Contain(deletedPath));
    }

    [Test]
    public void GetRepositoryPaths_MixedHealthyAndStale_YieldsOnlyHealthy()
    {
        // End-to-end: valid repo + non-repo directory + deleted directory => only the valid
        // repo appears in GetRepositoryPaths, matching the CLI's save-back-to-cache behavior.
        using var validRepo = TempRepoFixture.CreateWithInitialCommit();
        using var nonRepo = new TempDirectory("not-a-repo-");
        var nonRepoPath = nonRepo.Path;
        using var deleted = new TempDirectory("deleted-", create: false);
        var deletedPath = deleted.Path;

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { validRepo.Path, nonRepoPath, deletedPath };
        report.Refresh(paths);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Repositories.ContainsKey(validRepo.Path), Is.True);
            Assert.That(report.NonRepositoryPaths, Does.Contain(nonRepoPath));
            Assert.That(report.DeletedPaths, Does.Contain(deletedPath));
        }

        // GetRepositoryPaths yields only healthy repos.
        var savedPaths = report.GetRepositoryPaths().ToList();
        Assert.That(savedPaths, Has.Count.EqualTo(1));
        Assert.That(savedPaths[0], Is.EqualTo(validRepo.Path));
    }

    [Test]
    public void DeletedPaths_InitializedAsEmptySet()
    {
        var report = new GitWizardReport();
        Assert.That(report.DeletedPaths, Is.Not.Null);
        Assert.That(report.DeletedPaths, Is.Empty);
    }
}
