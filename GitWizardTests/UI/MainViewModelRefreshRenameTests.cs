using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

// Covers the rename correlation in RefreshCoordinator.cs: only a repository whose directory is gone
// may be reported as renamed and removed from the list (issue 1236).
[Category("Slow")]
[NonParallelizable]
public class MainViewModelRefreshRenameTests
{
    const string SharedRemote = "https://example.com/org/renamed-app.git";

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
    public async Task RefreshAsync_FailedCheckBesideAnotherCloneOfItsRemote_KeepsBoth()
    {
        using var sandbox = new LocalFilesSandbox();
        using var failedClone = CreateCloneWithFailedCheck();
        using var healthyClone = CreateClone();
        await SeedCachedPathsAsync(failedClone.Path, healthyClone.Path);

        await using var viewModel = TestViewModels.Create();
        await viewModel.Refresh.RefreshAsync();

        var cachedPaths = await LocalFiles.GetCachedRepositoryPathsAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.StatusHeader.HeaderText, Does.Not.Contain("renamed"));
            Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey(failedClone.Path), Is.True);
            Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey(healthyClone.Path), Is.True);
            Assert.That(cachedPaths, Is.EquivalentTo([failedClone.Path, healthyClone.Path]));
        }
    }

    [Test]
    public async Task RefreshAsync_FailedRepositoryMovedAwayDuringTheScan_IsReportedRenamed()
    {
        using var sandbox = new LocalFilesSandbox();
        using var movedClone = CreateCloneWithFailedCheck();
        using var healthyClone = CreateClone();
        await SeedCachedPathsAsync(movedClone.Path, healthyClone.Path);

        // The coordinator reads the clock a second time after the scan and before it looks for renames.
        var destination = Path.Combine(sandbox.Path, "moved-clone");
        var originalPath = movedClone.Path;
        var clock = new ActionOnSecondTimestampTimeProvider(() => Directory.Move(originalPath, destination));
        await using var viewModel = TestViewModels.Create(timeProvider: clock);
        await viewModel.Refresh.RefreshAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("1 renamed"));
            Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey(movedClone.Path), Is.False);
            Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey(healthyClone.Path), Is.True);
        }
    }

    static TempRepoFixture CreateClone()
    {
        var fixture = TempRepoFixture.CreateWithInitialCommit();
        TempRepoFixture.RunGit(fixture.Path, "remote", "add", "origin", SharedRemote);
        return fixture;
    }

    // Deleting the parent commit object leaves a repository that opens but fails one of its checks.
    static TempRepoFixture CreateCloneWithFailedCheck()
    {
        var fixture = CreateClone();
        string parentSha;
        using (var repository = new LibGit2Sharp.Repository(fixture.Path))
        {
            parentSha = repository.Head.Tip.Sha;
        }

        fixture.AppendCommit("second.txt");
        var objectPath = Path.Combine(fixture.Path, ".git", "objects", parentSha[..2], parentSha[2..]);
        File.SetAttributes(objectPath, FileAttributes.Normal);
        File.Delete(objectPath);
        return fixture;
    }

    static async Task SeedCachedPathsAsync(params string[] paths)
    {
        await LocalFiles.SaveCachedRepositoryPathsAsync(paths);
        await new GitWizardReport().SaveAsync(GitWizardReport.GetCachedReportPath());
    }

    sealed class ActionOnSecondTimestampTimeProvider(Action action) : TimeProvider
    {
        int _timestampReads;

        public override long GetTimestamp()
        {
            if (Interlocked.Increment(ref _timestampReads) == 2)
            {
                action();
            }

            return base.GetTimestamp();
        }
    }
}
