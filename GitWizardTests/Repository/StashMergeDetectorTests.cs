using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[Category("Slow")]
[TestFixture]
public class StashMergeDetectorTests
{
    static List<StashInventoryInfo> Inventory(GitScenarioRepo scenario)
    {
        using var repository = new Repository(scenario.Path);
        return StashMergeDetector.Inventory(repository, repository.Branches["main"].Tip);
    }

    [Test]
    public void StashFullyInBase_IsMergedByContent()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Write("base.txt", "stashed edit");
        scenario.Git("stash", "push", "-q", "-m", "edit base");
        scenario.Commit("base.txt", "stashed edit", "land the edit");

        var stashes = Inventory(scenario);

        Assert.That(stashes, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stashes[0].MergedBy, Is.EqualTo(MergedBy.Content));
            Assert.That(stashes[0].IsMerged, Is.True);
            Assert.That(stashes[0].Index, Is.Zero);
            Assert.That(stashes[0].Message, Does.Contain("edit base"));
            Assert.That(stashes[0].Sha, Is.EqualTo(scenario.Sha("stash@{0}")));
        }
    }

    [TestCase("two-files-one-landed")]
    [TestCase("pr439-executable-bit-only")]
    public void StashPartiallyInBase_IsNotMerged(string mode)
    {
        using var scenario = GitScenarioRepo.Create();
        if (mode == "pr439-executable-bit-only")
        {
            scenario.Git("update-index", "--chmod=+x", "base.txt");
            scenario.Git("stash", "push", "-q", "-m", "chmod only");
        }
        else
        {
            scenario.Commit("other.txt", "other", "add other");
            scenario.Write("base.txt", "stashed edit");
            scenario.Write("other.txt", "stashed other edit");
            scenario.Git("stash", "push", "-q", "-m", "two edits");
            scenario.Commit("base.txt", "stashed edit", "land only one edit");
        }

        var stashes = Inventory(scenario);

        Assert.That(stashes.Single().MergedBy, Is.Null);
    }

    [Test]
    public void StashedIndexDifferingFromWorktree_IsNotMergedWhenOnlyWorktreeLanded()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Write("base.txt", "staged version");
        scenario.Git("add", "base.txt");
        scenario.Write("base.txt", "worktree version");
        scenario.Git("stash", "push", "-q");
        scenario.Commit("base.txt", "worktree version", "land worktree version");

        Assert.That(Inventory(scenario).Single().MergedBy, Is.Null);
    }

    [Test]
    public void StashWithUntrackedFiles_IsMergedOnlyWhenUntrackedFilesAreInBase()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Write("nested/new.txt", "untracked");
        scenario.Git("stash", "push", "-q", "-u", "-m", "untracked");

        Assert.That(Inventory(scenario).Single().MergedBy, Is.Null);

        scenario.Commit("nested/new.txt", "untracked", "land the untracked file");

        Assert.That(Inventory(scenario).Single().MergedBy, Is.EqualTo(MergedBy.Content));
    }

    [Test]
    public void NoBase_ReportsEveryStashUnmerged()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Write("base.txt", "edit");
        scenario.Git("stash", "push", "-q");

        using var repository = new Repository(scenario.Path);
        Assert.That(StashMergeDetector.Inventory(repository, null).Single().IsMerged, Is.False);
    }

    [Test]
    public void StashWhoseObjectIsMissing_IsReportedUnreadableAndOthersAreStillInventoried()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Write("base.txt", "older edit");
        scenario.Git("stash", "push", "-q", "-m", "older");
        scenario.Write("base.txt", "newer edit");
        scenario.Git("stash", "push", "-q", "-m", "newer");
        var newerSha = scenario.Sha("stash@{0}");
        scenario.RemoveLooseObject(newerSha);

        var stashes = Inventory(scenario);

        Assert.That(stashes, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stashes[0].IsUnreadable, Is.True);
            Assert.That(stashes[0].IsMerged, Is.False);
            Assert.That(stashes[0].MergedBy, Is.Null);
            Assert.That(stashes[0].Index, Is.Zero);
            Assert.That(stashes[1].IsUnreadable, Is.False);
            Assert.That(stashes[1].Message, Does.Contain("older"));
        }
    }

    [TestCase("stash@{0}^2")]
    [TestCase("stash@{0}^3")]
    public void StashWhoseParentCommitIsMissing_IsReportedUnreadableAndHealthySiblingRemainsMerged(string missingParentRevision)
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Commit("older.txt", "before", "seed older");
        scenario.Write("older.txt", "after");
        scenario.Git("stash", "push", "-q", "-m", "older");
        scenario.Commit("older.txt", "after", "land older");

        scenario.Commit("newer-tracked.txt", "before", "seed newer");
        scenario.Write("newer-tracked.txt", "after");
        scenario.Write("newer-untracked.txt", "untracked");
        scenario.Git("stash", "push", "-q", "-u", "-m", "newer");
        scenario.Commit("newer-tracked.txt", "after", "land newer tracked");
        scenario.Commit("newer-untracked.txt", "untracked", "land newer untracked");

        var newerSha = scenario.Sha("stash@{0}");
        var olderSha = scenario.Sha("stash@{1}");
        scenario.RemoveLooseObject(scenario.Sha(missingParentRevision));

        var stashes = Inventory(scenario);

        Assert.That(stashes, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stashes[0].Index, Is.Zero);
            Assert.That(stashes[0].Sha, Is.EqualTo(newerSha));
            Assert.That(stashes[0].Message, Does.Contain("newer"));
            Assert.That(stashes[0].IsUnreadable, Is.True);
            Assert.That(stashes[0].IsMerged, Is.False);
            Assert.That(stashes[0].MergedBy, Is.Null);
            Assert.That(stashes[1].Index, Is.EqualTo(1));
            Assert.That(stashes[1].Sha, Is.EqualTo(olderSha));
            Assert.That(stashes[1].Message, Does.Contain("older"));
            Assert.That(stashes[1].IsUnreadable, Is.False);
            Assert.That(stashes[1].IsMerged, Is.True);
            Assert.That(stashes[1].MergedBy, Is.EqualTo(MergedBy.Content));
        }
    }
}
