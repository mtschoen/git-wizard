using GitWizard;

namespace GitWizardTests;

// Local-only (unpushed) commit detection and counting by Refresh.
[NonParallelizable]
public class GitWizardRepositoryRefreshLocalCommitTests
{
    [Test]
    public void Refresh_CountsLocalCommitsOnUntrackedBranch()
    {
        // Regression: LocalOnlyCommits used to be a bare bool. Consumers need
        // an actual count so they can show "3 unpushed" instead of "yes/no".
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");
        fixture.AppendCommit("third.txt");

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.LocalOnlyCommits, Is.True);
            Assert.That(repository.LocalCommitCount, Is.EqualTo(3));
        }
    }

    [Test]
    public void Refresh_DoesNotCountPushedHistoryOnUntrackedBranch()
    {
        // Regression (phantom unpushed): an untracked local branch used to have
        // its ENTIRE history counted as unpushed - including commits already on a
        // remote - and the per-branch sum could exceed the repo's total commit
        // count. Here mainline (3 commits) is fully pushed and one extra commit
        // sits on an untracked feature branch, so exactly 1 commit is unpushed.
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");
        fixture.AppendCommit("third.txt");
        fixture.AddOriginRemoteAndPush();
        fixture.CommitOnNewBranch("feature/x", "feature.txt");

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.LocalCommitCount, Is.EqualTo(1));
            Assert.That(repository.LocalOnlyCommits, Is.True);
        }
    }

    [Test]
    public void Refresh_NoRemote_AllCommitsAreLocal()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.LocalOnlyCommits, Is.True);
            Assert.That(repo.LocalCommitCount, Is.EqualTo(2));
        }
    }

    [Test]
    public void Refresh_AllPushed_NoLocalOnlyCommits()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.LocalOnlyCommits, Is.False);
            Assert.That(repo.LocalCommitCount, Is.Zero);
        }
    }

    [Test]
    public void Refresh_SomePushedSomeLocal_CountsOnlyLocal()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        fixture.AppendCommit("local-only.txt");

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.LocalOnlyCommits, Is.True);
            Assert.That(repo.LocalCommitCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Refresh_ComputeLocalCommitCount_True_PopulatesLocalCommitCount()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");
        fixture.AppendCommit("third.txt");

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(computeLocalCommitCount: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.LocalCommitCount, Is.EqualTo(3));
            Assert.That(repo.LocalOnlyCommits, Is.True);
        }
    }

    [Test]
    public void Refresh_ComputeLocalCommitCount_SkipsBranchIteration()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(computeLocalCommitCount: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.LocalCommitCount, Is.Zero);
            Assert.That(repo.LocalOnlyCommits, Is.False);
        }
    }

    [Test]
    public void Refresh_ComputeLocalCommitCount_Default_ComputesCount()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(); // default computeLocalCommitCount=true

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.LocalCommitCount, Is.EqualTo(2));
            Assert.That(repo.LocalOnlyCommits, Is.True);
        }
    }
}
