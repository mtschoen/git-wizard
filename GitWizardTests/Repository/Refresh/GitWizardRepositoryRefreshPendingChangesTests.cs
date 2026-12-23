using GitWizard;
using LibGit2Sharp;

namespace GitWizardTests;

// Pending-change detection and counting by Refresh.
[NonParallelizable]
public class GitWizardRepositoryRefreshPendingChangesTests
{
    [Test]
    public void Refresh_CountsUntrackedFilesInPendingChanges()
    {
        // Regression: a repo whose only changes are untracked files used to
        // report HasPendingChanges=true with NumberOfPendingChanges=0. Both
        // must agree so callers never see "dirty but zero changes".
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        File.WriteAllText(Path.Combine(fixture.Path, "untracked.txt"), "new");

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.HasPendingChanges, Is.True);
            Assert.That(repository.NumberOfPendingChanges, Is.GreaterThan(0));
        }
    }

    [Test]
    public void Refresh_CountsUnstagedDeletionInPendingChanges()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        File.Delete(Path.Combine(fixture.Path, "README.md"));

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.HasPendingChanges, Is.True);
            Assert.That(repository.NumberOfPendingChanges, Is.EqualTo(1));
        }
    }

    [Test]
    public void Refresh_CountsStagedDeletionInPendingChanges()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var readmePath = Path.Combine(fixture.Path, "README.md");
        File.Delete(readmePath);
        using (var gitRepository = new Repository(fixture.Path))
        {
            Commands.Stage(gitRepository, "README.md");
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.HasPendingChanges, Is.True);
            Assert.That(repository.NumberOfPendingChanges, Is.EqualTo(1));
        }
    }

    [Test]
    public void Refresh_CleanWorkingTree_HasPendingChangesFalse()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.HasPendingChanges, Is.False);
            Assert.That(repo.NumberOfPendingChanges, Is.Zero);
        }
    }

    [Test]
    public void Refresh_ModifiedFile_DetectsModifiedStatus()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        File.WriteAllText(Path.Combine(fixture.Path, "README.md"), "modified content");

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.HasPendingChanges, Is.True);
            Assert.That(repo.NumberOfPendingChanges, Is.GreaterThan(0));
        }
    }

    [Test]
    public void Refresh_StagedChanges_CountsAsPending()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var filePath = Path.Combine(fixture.Path, "staged.txt");
        File.WriteAllText(filePath, "staged content");
        using (var libRepo = new Repository(fixture.Path))
        {
            Commands.Stage(libRepo, "staged.txt");
        }

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.HasPendingChanges, Is.True);
            Assert.That(repo.NumberOfPendingChanges, Is.GreaterThan(0));
        }
    }

    [Test]
    public void Refresh_RenamedFile_DetectsPending()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var original = Path.Combine(fixture.Path, "README.md");
        var renamed = Path.Combine(fixture.Path, "RENAMED.md");
        File.Move(original, renamed);
        using (var libRepo = new Repository(fixture.Path))
        {
            Commands.Stage(libRepo, "README.md");
            Commands.Stage(libRepo, "RENAMED.md");
        }

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        Assert.That(repo.HasPendingChanges, Is.True);
    }

    [Test]
    public void Refresh_MultipleUntracked_CountsAll()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        for (var i = 0; i < 5; i++)
        {
            File.WriteAllText(Path.Combine(fixture.Path, $"untracked{i}.txt"), $"content{i}");
        }

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.HasPendingChanges, Is.True);
            Assert.That(repo.NumberOfPendingChanges, Is.GreaterThanOrEqualTo(5));
        }
    }
}
