using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// <see cref="BranchInventoryReport"/> tiered merge detection, remote-first base resolution,
/// stash listing and the <c>--local-only</c> filter.
/// </summary>
[Category("Slow")]
[TestFixture]
public class BranchInventoryLocalOnlyTests
{
    [Test]
    public void StaleLocalMain_ComparesAgainstOriginMainContainingTheSquash()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.AddOrigin();
        scenario.NewBranch("feature");
        scenario.Commit("a.txt", "a", "a");
        scenario.Commit("b.txt", "b", "b");
        scenario.Checkout("main");
        scenario.SquashMerge("feature");
        scenario.Git("push", "-q", "origin", "main");
        scenario.Git("reset", "-q", "--hard", "HEAD~1");

        var report = BranchInventoryReport.Scan([scenario.Path]);

        var repository = report.Repositories.Single();
        var feature = repository.Branches.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.SchemaVersion, Is.EqualTo("1.1"));
            Assert.That(repository.DefaultBranch, Is.EqualTo("origin/main"));
            Assert.That(feature.Name, Is.EqualTo("feature"));
            Assert.That(feature.MergedBy, Is.EqualTo(MergedBy.Squash));
            Assert.That(feature.IsMerged, Is.True);
        }
    }

    [TestCase("exact")]
    [TestCase("pr439-windows-case-variants")]
    public void LinkedWorktreePath_IsScannedOnceWithItsMainCheckout(string mode)
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.AddOrigin();
        scenario.NewBranch("local-work");
        scenario.Commit("local.txt", "local", "local work");
        scenario.Checkout("main");
        scenario.NewBranch("in-worktree");
        scenario.Checkout("main");
        scenario.Write("wip.txt", "wip");
        scenario.Git("stash", "push", "-u", "-q", "-m", "wip");
        var worktreePath = scenario.AddWorktree("in-worktree");
        var paths = mode == "pr439-windows-case-variants" && OperatingSystem.IsWindows()
            ? new[] { scenario.Path.ToLowerInvariant(), scenario.Path.ToUpperInvariant(), worktreePath.ToUpperInvariant() }
            : new[] { scenario.Path, worktreePath };

        var report = BranchInventoryReport.Scan(paths, localOnly: true);

        var repository = report.Repositories.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.Path, Is.EqualTo(paths[0]));
            Assert.That(repository.Branches.Select(branch => branch.Name), Is.EqualTo(["local-work"]));
            Assert.That(repository.Stashes, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void LocalOnly_KeepsLocalCounterpartOfRemoteBaseWhenItHasUnpushedCommits()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.AddOrigin();
        scenario.Commit("unpushed.txt", "unpushed", "unpushed work on main");

        var localOnly = BranchInventoryReport.Scan([scenario.Path], localOnly: true).Repositories.Single();

        var main = localOnly.Branches.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(localOnly.DefaultBranch, Is.EqualTo("origin/main"));
            Assert.That(main.Name, Is.EqualTo("main"));
            Assert.That(main.UniqueCommitCount, Is.EqualTo(1));
            Assert.That(main.IsMerged, Is.False);
        }
    }

    [TestCase(false, false, "origin/a-first", TestName = "Scan_MainCheckout_PreservesTrackingForEveryBranch")]
    [TestCase(true, false, "origin/a-first", TestName = "Scan_LinkedWorktree_PreservesTrackingForEveryBranch")]
    [TestCase(true, true, null, TestName = "Scan_LinkedWorktree_HonorsConditionalRemoteOverrides")]
    public void Scan_PreservesTrackingForEveryBranch(bool linkedWorktree, bool conditionalInclude, string? firstUpstream)
    {
        using var scenario = GitScenarioRepo.Create();
        var origin = scenario.AddOrigin();
        scenario.Git("remote", "add", "upstream", origin);
        scenario.NewBranch("a-first");
        scenario.Commit("first.txt", "published", "first published commit");
        scenario.Git("push", "-q", "-u", "origin", "a-first");
        scenario.Commit("first.txt", "local", "first local commit");
        scenario.Checkout("main");
        scenario.NewBranch("z-last");
        scenario.Commit("last.txt", "published", "last published commit");
        scenario.Git("push", "-q", "-u", "upstream", "z-last");
        scenario.Commit("last.txt", "local", "last local commit");
        scenario.Checkout("main");
        scenario.Write("base.txt", "stashed change");
        scenario.Git("stash", "push", "-q", "-m", "after branches");
        var worktreePath = scenario.AddWorktree("a-first");
        var path = linkedWorktree ? worktreePath : scenario.Path;
        if (conditionalInclude)
        {
            var commonDirectory = Path.Combine(scenario.Path, ".git");
            var worktreeGitDirectory = Path.Combine(commonDirectory, "worktrees", Path.GetFileName(worktreePath))
                .Replace('\\', '/');
            var includeFile = "branch-inventory.config";
            File.WriteAllText(Path.Combine(commonDirectory, includeFile),
                "[branch \"a-first\"]\n\tremote = https://example.invalid/team/repository.git\n" +
                "[branch \"z-last\"]\n\tremote = upstream\n");
            scenario.Git("config", "branch.z-last.remote", "missing-remote");
            scenario.Git("config", "--add", $"includeIf.gitdir:{worktreeGitDirectory}.path", includeFile);
        }

        var repository = BranchInventoryReport.Scan([path]).Repositories.Single();

        Assert.That(repository.Error, Is.Null);
        var first = repository.Branches.Single(branch => branch.Name == "a-first");
        var last = repository.Branches.Single(branch => branch.Name == "z-last");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.Path, Is.EqualTo(path));
            Assert.That(repository.DefaultBranch, Is.EqualTo("origin/main"));
            Assert.That(repository.Branches.Select(branch => branch.Name), Is.EqualTo(["a-first", "z-last"]));
            Assert.That(first.HasUpstream, Is.EqualTo(firstUpstream != null));
            Assert.That(first.UpstreamBranch, Is.EqualTo(firstUpstream));
            Assert.That(first.AheadOfUpstream, Is.EqualTo(firstUpstream == null ? 0 : 1));
            Assert.That(last.HasUpstream, Is.True);
            Assert.That(last.UpstreamBranch, Is.EqualTo("upstream/z-last"));
            Assert.That(last.AheadOfUpstream, Is.EqualTo(1));
            Assert.That(repository.Branches.Select(branch => branch.BehindUpstream), Is.EqualTo([0, 0]));
            Assert.That(repository.Branches.Select(branch => branch.UniqueCommitCount), Is.EqualTo([1, 1]));
            Assert.That(repository.Stashes.Single().Message, Does.Contain("after branches"));
        }
    }

    [TestCase(false, "includeIf.onbranch:main.path", "extra.config", "[user]\n\tname = Other\n", null,
        TestName = "Scan_ConditionalInclude_WithoutBranchRemotes_TreatsBranchesAsUntracked")]
    [TestCase(true, "includeIf.onbranch:main.path", "valueless.config", "[branch \"feature\"]\n\tremote\n", null,
        TestName = "Scan_ConditionalInclude_WithValuelessBranchRemote_ClearsTracking")]
    [TestCase(true, "includeIf.hasconfig:remote.*.url:**.path", "broken.config", "[broken\n",
        "Could not read branch remotes from effective Git configuration.",
        TestName = "Scan_ConditionalInclude_WithMalformedIncludedConfig_ReportsError")]
    public void Scan_ConditionalInclude_HandlesEffectiveBranchRemoteEdgeCases(
        bool pushFeatureToOrigin,
        string includeCondition,
        string includeFile,
        string includeContent,
        string? expectedError)
    {
        using var scenario = GitScenarioRepo.Create();
        if (pushFeatureToOrigin)
        {
            scenario.AddOrigin();
        }

        scenario.NewBranch("feature");
        scenario.Commit("feature.txt", "published", "feature commit");
        if (pushFeatureToOrigin)
        {
            scenario.Git("push", "-q", "-u", "origin", "feature");
            scenario.Commit("feature.txt", "local", "local feature commit");
        }

        scenario.Checkout("main");
        File.WriteAllText(Path.Combine(scenario.Path, ".git", includeFile), includeContent);
        scenario.Git("config", "--add", includeCondition, includeFile);

        var repository = BranchInventoryReport.Scan([scenario.Path]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.Error, Is.EqualTo(expectedError));
            if (expectedError != null)
            {
                Assert.That(repository.Branches, Is.Empty);
            }
            else
            {
                var feature = repository.Branches.Single();
                Assert.That(feature.Name, Is.EqualTo("feature"));
                Assert.That(feature.HasUpstream, Is.False);
                Assert.That(feature.UpstreamBranch, Is.Null);
                Assert.That(feature.AheadOfUpstream, Is.Zero);
            }
        }
    }

    [Test]
    public void LocalOnly_KeepsUnpushedUnmergedBranchAndDropsMergedOrPushedOnes()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.AddOrigin();
        scenario.NewBranch("local-work");
        scenario.Commit("local.txt", "local", "local work");
        scenario.Checkout("main");
        scenario.NewBranch("pushed-work");
        scenario.Commit("pushed.txt", "pushed", "pushed work");
        scenario.Git("push", "-q", "-u", "origin", "pushed-work");
        scenario.Checkout("main");
        scenario.NewBranch("squashed");
        scenario.Commit("squashed.txt", "squashed", "squashed work");
        scenario.Checkout("main");
        scenario.SquashMerge("squashed");
        scenario.Git("push", "-q", "origin", "main");

        var full = BranchInventoryReport.Scan([scenario.Path]).Repositories.Single().Branches;
        var localOnly = BranchInventoryReport.Scan([scenario.Path], localOnly: true).Repositories.Single().Branches;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(full.Select(branch => branch.Name), Is.EquivalentTo(["local-work", "pushed-work", "squashed"]));
            Assert.That(full.Single(branch => branch.Name == "pushed-work").UniqueCommitCount, Is.Zero);
            Assert.That(full.Single(branch => branch.Name == "squashed").UniqueCommitCount, Is.EqualTo(1));
            Assert.That(localOnly.Select(branch => branch.Name), Is.EqualTo(["local-work"]));
            Assert.That(localOnly.Single().MergedBy, Is.Null);
        }
    }

    [Test]
    public void LocalOnly_KeepsOnlyUnmergedStashes()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Write("base.txt", "landed edit");
        scenario.Git("stash", "push", "-q", "-m", "landed");
        scenario.Write("base.txt", "unlanded edit");
        scenario.Git("stash", "push", "-q", "-m", "unlanded");
        scenario.Commit("base.txt", "landed edit", "land the first stash");

        var full = BranchInventoryReport.Scan([scenario.Path]).Repositories.Single().Stashes;
        var localOnly = BranchInventoryReport.Scan([scenario.Path], localOnly: true).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(full.Select(stash => stash.IsMerged), Is.EqualTo([false, true]));
            Assert.That(localOnly.Branches, Is.Empty);
            Assert.That(localOnly.Stashes.Single().Message, Does.Contain("unlanded"));
        }
    }

    [Test]
    public void LocalOnly_OmitsRepositoryWithNothingLeft()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("feature");
        scenario.Commit("a.txt", "a", "a");
        scenario.Checkout("main");
        scenario.SquashMerge("feature");

        Assert.That(BranchInventoryReport.Scan([scenario.Path], localOnly: true).Repositories, Is.Empty);
    }
}
