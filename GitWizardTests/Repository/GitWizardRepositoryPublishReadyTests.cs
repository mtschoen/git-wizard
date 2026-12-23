using GitWizard;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// Publish-ready needs proof: the remote default branch is known, HEAD contains its tip, and HEAD
/// and every submodule pointer are reachable from a remote-tracking ref (git-wizard#1232).
/// </summary>
[Category("Slow")]
public class GitWizardRepositoryPublishReadyTests
{
    const string SubmodulePath = "external/lib";

    static TempRepoFixture PushedRepository()
    {
        var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        return fixture;
    }

    static GitWizardRepository Refresh(string path, bool computeLocalCommitCount = true)
    {
        var repository = new GitWizardRepository(path);
        repository.Refresh(computeLocalCommitCount: computeLocalCommitCount);
        Assert.That(repository.RefreshError, Is.Null, "precondition: every check ran");
        return repository;
    }

    static void Git(string path, params string[] arguments) =>
        TempRepoFixture.RunGit(path, ["-c", "user.email=test@example.com", "-c", "user.name=Test", .. arguments]);

    /// <summary>Make "trunk" the remote's default branch, with no main, master or develop anywhere.</summary>
    static void RenameDefaultToTrunk(string path)
    {
        string original;
        using (var repository = new Repository(path))
        {
            original = repository.Head.FriendlyName;
        }

        Git(path, "branch", "-m", "trunk");
        Git(path, "push", "-q", "-u", "origin", "trunk");
        Git(path, "update-ref", "-d", $"refs/remotes/origin/{original}");
        Git(path, "remote", "set-head", "origin", "trunk");
    }

    [Test]
    public void TrunkDefault_PushedAndClean_IsReady()
    {
        using var fixture = PushedRepository();
        RenameDefaultToTrunk(fixture.Path);

        Assert.That(Refresh(fixture.Path).IsPublishReady, Is.True);
    }

    [Test]
    public void TrunkDefault_FeatureBranchWithAnUnpushedCommit_IsNotReady()
    {
        using var fixture = PushedRepository();
        RenameDefaultToTrunk(fixture.Path);
        Git(fixture.Path, "switch", "-q", "-c", "feature");
        fixture.AppendCommit("never-pushed.txt");

        Assert.That(Refresh(fixture.Path).IsPublishReady, Is.False);
    }

    [Test]
    public void FeatureBranchWithNoUpstreamAtTheDefaultTip_IsNotReady()
    {
        using var fixture = PushedRepository();
        RenameDefaultToTrunk(fixture.Path);
        Git(fixture.Path, "switch", "-q", "-c", "feature");

        Assert.That(Refresh(fixture.Path).IsPublishReady, Is.False);
    }

    [Test]
    public void DefaultBranchWithNoUpstreamBehindTheRemoteDefault_IsNotReady()
    {
        using var fixture = PushedRepository();
        fixture.AdvanceOriginIndependently("upstream.txt");
        Git(fixture.Path, "fetch", "-q", "origin");
        using (var repository = new Repository(fixture.Path))
        {
            repository.Branches.Update(repository.Head, update => update.TrackedBranch = null);
        }

        Assert.That(Refresh(fixture.Path).IsPublishReady, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void UnpushedCommitOnTheDefaultBranch_IsNotReady(bool computeLocalCommitCount)
    {
        using var fixture = PushedRepository();
        fixture.AppendCommit("never-pushed.txt");

        Assert.That(Refresh(fixture.Path, computeLocalCommitCount).IsPublishReady, Is.False);
    }

    [Test]
    public void SubmodulePointerAtAnUnpushedCommit_IsNotReady()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var submoduleDirectory = fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 0);
        fixture.AddOriginRemoteAndPush();
        fixture.AdvanceSubmoduleCommit(SubmodulePath);
        Git(fixture.Path, "add", SubmodulePath);
        Git(fixture.Path, "commit", "-q", "-m", "bump");
        Git(fixture.Path, "push", "-q");

        var repository = Refresh(fixture.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(submoduleDirectory, Does.Exist);
            Assert.That(repository.HasPendingChanges, Is.False, "precondition: the pointer is committed");
            Assert.That(repository.SubmoduleHealth, Is.Empty, "precondition: the pointer is not stale");
            Assert.That(repository.IsPublishReady, Is.False);
        }
    }

    [Test]
    public void DetachedHeadAtThePushedDefaultTip_IsReady()
    {
        using var fixture = PushedRepository();
        fixture.DetachHead();

        Assert.That(Refresh(fixture.Path).IsPublishReady, Is.True);
    }

    [Test]
    public void DetachedHeadWithAnUnpushedCommit_IsNotReady()
    {
        using var fixture = PushedRepository();
        fixture.DetachHead();
        fixture.AppendCommit("never-pushed.txt");

        Assert.That(Refresh(fixture.Path).IsPublishReady, Is.False);
    }

    [Test]
    public void DetachedHeadBehindTheRemoteDefault_IsNotReady()
    {
        using var fixture = PushedRepository();
        fixture.AdvanceOriginIndependently("upstream.txt");
        Git(fixture.Path, "fetch", "-q", "origin");
        fixture.DetachHead();

        Assert.That(Refresh(fixture.Path).IsPublishReady, Is.False);
    }

    [Test]
    public void NoRemote_IsNotReady()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();

        Assert.That(Refresh(fixture.Path).IsPublishReady, Is.False);
    }

    [Test]
    public void LinkedWorktreeDetachedAtThePushedDefaultTip_IsReady()
    {
        using var fixture = PushedRepository();
        var worktree = fixture.AddWorktree("side");
        Git(worktree, "-c", "advice.detachedHead=false", "switch", "-q", "--detach");

        Assert.That(Refresh(worktree).IsPublishReady, Is.True);
    }
}
