using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// <see cref="Pruner"/> keeps the branches that a stopped rebase or a running bisect will return to,
/// although <c>git worktree list</c> calls such a worktree detached.
/// </summary>
[Category("Slow")]
[TestFixture]
public class PrunerOperationInProgressTests
{
    /// <summary>
    /// <c>first</c> and <c>topic</c> (stacked on it) are both merged: <c>main</c> holds their commits
    /// and one more. <c>topic</c> is checked out.
    /// </summary>
    static GitScenarioRepo CreateWithMergedStack()
    {
        var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("first");
        scenario.Commit("first.txt", "first", "first");
        scenario.NewBranch("topic");
        scenario.Commit("second.txt", "second", "second");
        scenario.Commit("third.txt", "third", "third");
        scenario.Checkout("main");
        scenario.Git("merge", "-q", "--ff-only", "topic");
        scenario.Commit("main.txt", "main", "after topic");
        scenario.Checkout("topic");
        return scenario;
    }

    static void AssertKept(GitScenarioRepo scenario, PruneReport report, string branch)
    {
        var candidate = PrunerTests.Find(report, branch);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(candidate.Action, Is.EqualTo(PruneCandidate.Skipped), branch);
            Assert.That(candidate.SkipReason, Is.EqualTo(PruneSkipReasons.CheckedOutInWorktree), branch);
            Assert.That(scenario.HasBranch(branch), Is.True, branch);
        }
    }

    static PruneReport Apply(GitScenarioRepo scenario) =>
        Pruner.Run([scenario.Path], new PruneOptions(Stashes: false, Apply: true), TextWriter.Null);

    [TestCase(false)]
    [TestCase(true)]
    public void Apply_Bisect_KeepsTheBisectedBranch(bool linkedWorktree)
    {
        using var scenario = CreateWithMergedStack();
        var bisectPath = scenario.Path;
        if (linkedWorktree)
        {
            scenario.Checkout("main");
            bisectPath = scenario.AddWorktree("topic");
        }

        TempRepoFixture.RunGit(bisectPath, "bisect", "start", "HEAD", "HEAD~3");

        var report = Apply(scenario);

        AssertKept(scenario, report, "topic");
    }

    [Test]
    public void Apply_StoppedRebaseWithUpdateRefs_KeepsEveryBranchItWillMove()
    {
        using var scenario = CreateWithMergedStack();
        Assert.Throws<InvalidOperationException>(() =>
            scenario.Git("rebase", "--no-ff", "--update-refs", "--exec", "false", "HEAD~3"));

        var report = Apply(scenario);

        using (Assert.EnterMultipleScope())
        {
            AssertKept(scenario, report, "topic");
            AssertKept(scenario, report, "first");
        }
    }

    [Test]
    public void Apply_StoppedApplyBackendRebase_KeepsTheRebasedBranch()
    {
        using var scenario = CreateWithMergedStack();
        scenario.Git("checkout", "-q", "-b", "conflicting", "HEAD~3");
        scenario.Commit("first.txt", "conflicting", "conflicting");
        Assert.Throws<InvalidOperationException>(() => scenario.Git("rebase", "--apply", "conflicting", "topic"));

        var report = Apply(scenario);

        AssertKept(scenario, report, "topic");
    }

    [TestCase("rebase-merge/head-name", null)]
    [TestCase("rebase-merge/head-name", "")]
    [TestCase("rebase-apply/head-name", "topic")]
    [TestCase("rebase-merge/update-refs", "refs/heads/first\n")]
    [TestCase("BISECT_START", "")]
    public void Apply_UnreadableOrUnrecognizedState_DeletesNoBranch(string stateFile, string? content)
    {
        using var scenario = CreateWithMergedStack();
        scenario.Checkout("main");
        var statePath = Path.Combine(scenario.Path, ".git", stateFile);
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        if (content == null)
        {
            // A directory where the file belongs fails to read on every platform.
            Directory.CreateDirectory(statePath);
        }
        else
        {
            File.WriteAllText(statePath, content);
        }

        var report = Apply(scenario);

        var candidate = PrunerTests.Find(report, "first");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(candidate.Action, Is.EqualTo(PruneCandidate.Skipped));
            Assert.That(candidate.SkipReason, Is.EqualTo(PruneSkipReasons.WorktreeListFailed));
            Assert.That(scenario.HasBranch("first"), Is.True);
            Assert.That(scenario.HasBranch("topic"), Is.True);
        }
    }

    [Test]
    public void Apply_RebaseOfDetachedHead_StillDeletesMergedBranches()
    {
        using var scenario = CreateWithMergedStack();
        scenario.Git("checkout", "-q", "--detach");
        Assert.Throws<InvalidOperationException>(() =>
            scenario.Git("rebase", "--no-ff", "--exec", "false", "HEAD~3"));

        var report = Apply(scenario);

        Assert.That(PrunerTests.Find(report, "topic").Action, Is.EqualTo(PruneCandidate.Deleted));
    }
}
