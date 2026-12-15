using GitWizard;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// Ahead, behind and merged classification of the actionable branch view relative to the default branch.
/// </summary>
public class GitWizardRepositoryBranchDivergenceCountTests
{
    [Test]
    public void Refresh_DetectsUnmergedBranch()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("feature/ahead", "ahead.txt");

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        Assert.That(repository.Branches, Is.Not.Null);
        var feature = repository.Branches!.SingleOrDefault(b => b.Name == "feature/ahead");
        Assert.That(feature, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(feature!.IsMerged, Is.False);
            Assert.That(feature.AheadOfDefault, Is.GreaterThan(0));
            Assert.That(feature.MergedInto, Is.Null);
        }
    }

    [Test]
    public void Refresh_DetectsMergedButBehindBranchAsSafeToDelete()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();

        using (var repo = new Repository(fixture.Path))
        {
            repo.Branches.Add("old/merged", repo.Head.Tip);
        }

        fixture.AppendCommit("advance.txt");

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        Assert.That(repository.Branches, Is.Not.Null);
        var merged = repository.Branches!.SingleOrDefault(b => b.Name == "old/merged");
        Assert.That(merged, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged!.IsMerged, Is.True);
            Assert.That(merged.AheadOfDefault, Is.Zero);
            Assert.That(merged.BehindDefault, Is.GreaterThan(0));
            Assert.That(merged.MergedInto, Is.AnyOf("main", "master"));
        }
    }

    [Test]
    public void Refresh_MultipleBranches_BothAheadAndBehind()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("diverged", "diverged.txt");
        fixture.AppendCommit("advance.txt");

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(allBranches: true);

        Assert.That(repo.Branches, Is.Not.Null);
        var diverged = repo.Branches!.FirstOrDefault(b => b.Name == "diverged");
        Assert.That(diverged, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(diverged!.AheadOfDefault, Is.GreaterThan(0));
            Assert.That(diverged.BehindDefault, Is.GreaterThan(0));
            Assert.That(diverged.IsMerged, Is.False);
        }
    }

    [Test]
    public void Refresh_BranchAheadOfDefault_ShowsAheadCount()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("feature-x", "feature-x.txt");
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh(allBranches: true);

        Assert.That(repo.Branches, Is.Not.Null);
        var feature = repo.Branches!.FirstOrDefault(b => b.Name == "feature-x");
        Assert.That(feature, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(feature!.AheadOfDefault, Is.GreaterThan(0));
            Assert.That(feature.IsMerged, Is.False);
        }
    }

    [Test]
    public void Refresh_BranchMergedIntoDefault_ShowsAsMerged()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("to-merge", "merge-me.txt");
        fixture.MergeBranchNoFastForward("to-merge");
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh(allBranches: true);

        Assert.That(repo.Branches, Is.Not.Null);
        var merged = repo.Branches!.FirstOrDefault(b => b.Name == "to-merge");
        Assert.That(merged, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged!.IsMerged, Is.True);
            Assert.That(merged.MergedInto, Is.Not.Null.And.Not.Empty);
            Assert.That(merged.AheadOfDefault, Is.Zero);
        }
    }

    [Test]
    public void Refresh_MultipleBranches_CountsDivergenceCorrectly()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("one-ahead", "one.txt");
        fixture.CommitOnNewBranch("two-ahead", "two-a.txt");
        using (var libRepo = new Repository(fixture.Path))
        {
            var branch = libRepo.Branches["two-ahead"];
            Commands.Checkout(libRepo, branch);
        }
        fixture.AppendCommit("two-b.txt");
        using (var libRepo = new Repository(fixture.Path))
        {
            var defaultBranch = libRepo.Branches["main"] ?? libRepo.Branches["master"];
            Commands.Checkout(libRepo, defaultBranch!);
        }

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(allBranches: true);

        Assert.That(repo.Branches, Is.Not.Null);
        var oneAhead = repo.Branches!.FirstOrDefault(b => b.Name == "one-ahead");
        var twoAhead = repo.Branches!.FirstOrDefault(b => b.Name == "two-ahead");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(oneAhead, Is.Not.Null);
            Assert.That(oneAhead!.AheadOfDefault, Is.EqualTo(1));
            Assert.That(twoAhead, Is.Not.Null);
            Assert.That(twoAhead!.AheadOfDefault, Is.EqualTo(2));
        }
    }

    [Test]
    public void Refresh_BranchBehindDefault_ShowsBehindCount()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddBranchAtHead("stale-branch");
        fixture.AppendCommit("advance.txt");

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(allBranches: true);

        Assert.That(repo.Branches, Is.Not.Null);
        var stale = repo.Branches!.FirstOrDefault(b => b.Name == "stale-branch");
        Assert.That(stale, Is.Not.Null);
        Assert.That(stale!.BehindDefault, Is.GreaterThan(0));
    }
}
