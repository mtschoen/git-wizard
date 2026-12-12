using GitWizard;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// Detached-HEAD branch matching for GitWizardRepository.Refresh: which local branch a detached HEAD resolves to, and when the match is cleared.
/// </summary>
public class GitWizardRepositoryDetachedHeadTests
{
    [Test]
    public void Refresh_DetachedHeadOnUniqueCommit_LeavesMatchingBranchNull()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");
        fixture.DetachHead("HEAD~1");
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.IsDetachedHead, Is.True);
            Assert.That(repo.MatchingBranchName, Is.Null,
                "No local branch points at this commit, so no match must be recorded.");
        }
    }

    [Test]
    public void Refresh_FindsMatchingBranchWhenDetachedAtLocalBranchTip()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");

        string defaultBranchName;
        using (var repo = new Repository(fixture.Path))
        {
            defaultBranchName = repo.Head.FriendlyName;
            var tip = repo.Head.Tip!;
            Commands.Checkout(repo, tip.Sha);
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.IsDetachedHead, Is.True);
            Assert.That(repository.MatchingBranchName, Is.EqualTo(defaultBranchName));
        }
    }

    [Test]
    public void Refresh_MatchingBranchNameIsNullWhenNotDetached()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.IsDetachedHead, Is.False);
            Assert.That(repository.MatchingBranchName, Is.Null.Or.Empty);
        }
    }

    [Test]
    public void Refresh_MatchingBranchNameIsNullWhenNoLocalBranchAtTip()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");

        using (var repo = new Repository(fixture.Path))
        {
            var defaultBranchName = repo.Head.FriendlyName;
            var tip = repo.Head.Tip!;
            Commands.Checkout(repo, tip.Sha);
            repo.Branches.Remove(defaultBranchName);
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.IsDetachedHead, Is.True);
            Assert.That(repository.MatchingBranchName, Is.Null.Or.Empty);
        }
    }

    [Test]
    public void Refresh_ClearsMatchingBranchNameWhenDetachedHeadMovesToUnmatchedCommit()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");

        string defaultBranchName;
        string firstCommitSha;
        using (var repo = new Repository(fixture.Path))
        {
            defaultBranchName = repo.Head.FriendlyName;
            firstCommitSha = repo.Head.Tip!.Parents.First().Sha;
            Commands.Checkout(repo, repo.Head.Tip!.Sha);
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();
        Assert.That(repository.MatchingBranchName, Is.EqualTo(defaultBranchName));

        using (var repo = new Repository(fixture.Path))
        {
            Commands.Checkout(repo, firstCommitSha);
        }

        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.IsDetachedHead, Is.True);
            Assert.That(repository.MatchingBranchName, Is.Null);
        }
    }

    [Test]
    public void Refresh_DetachedHead_NoDefaultBranch_DefaultBranchNull()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using (var libRepo = new Repository(fixture.Path))
        {
            var defaultName = libRepo.Head.FriendlyName;
            var tip = libRepo.Head.Tip!;
            Commands.Checkout(libRepo, tip.Sha);
            libRepo.Branches.Remove(defaultName);
        }

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.IsDetachedHead, Is.True);
            Assert.That(repo.DefaultBranch, Is.Null);
        }
    }

    [Test]
    public void Refresh_DetachedAtFeatureBranch_FindsMatchingBranch()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("my-feature", "feature-file.txt");

        using (var libRepo = new Repository(fixture.Path))
        {
            var featureTip = libRepo.Branches["my-feature"].Tip;
            Commands.Checkout(libRepo, featureTip);
        }

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.IsDetachedHead, Is.True);
            Assert.That(repo.MatchingBranchName, Is.EqualTo("my-feature"));
        }
    }
}
