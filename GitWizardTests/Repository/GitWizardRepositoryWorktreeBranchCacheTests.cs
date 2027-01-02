using System.Text.Json;
using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[NonParallelizable]
public class GitWizardRepositoryWorktreeBranchCacheTests
{
    [Test]
    public void Refresh_LinkedWorktreesShareBranchPassAcrossColdWarmAndMovedTipRefreshes()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var git = new Repository(fixture.Path);
        var checkoutBranch = git.Head.FriendlyName;
        fixture.AddOriginRemoteAndPush();
        fixture.CommitOnNewBranch("merged", "merged.txt");
        fixture.CommitOnNewBranch("topic", "topic.txt");
        var author = new Signature("Test", "test@example.com", FixedTime.Offset);
        git.Merge(git.Branches["merged"], author);
        git.Refs.UpdateTarget(git.Refs[$"refs/remotes/origin/{checkoutBranch}"], git.Head.Tip.Id);
        fixture.AppendCommit("main.txt");
        var dirtyPath = fixture.AddWorktree("dirty");
        foreach (var number in Enumerable.Range(1, 3))
        {
            fixture.AddWorktree($"linked-{number}");
        }

        foreach (var number in Enumerable.Range(1, 8))
        {
            git.CreateBranch($"duplicate-{number}", git.Branches["topic"].Tip);
        }

        File.WriteAllText(Path.Combine(dirtyPath, "README.md"), "dirty checkout");
        var repository = new GitWizardRepository(fixture.Path);

        repository.Refresh(allBranches: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.BranchDivergenceComputationsForTesting, Is.EqualTo(3));
            Assert.That(repository.Worktrees, Has.Count.EqualTo(4));
        }
        AssertSharedBranches(repository);
        var dirty = repository.Worktrees!.Values.Single(row => row!.CurrentBranch == "dirty")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dirty.HasPendingChanges, Is.True);
            Assert.That(repository.HasPendingChanges, Is.False);
            Assert.That(dirty.Branches!.First(), Is.Not.SameAs(repository.Branches!.First()));
            Assert.That(dirty.Branches!.Single(branch => branch.Name == "topic").BehindDefault, Is.EqualTo(2));
            Assert.That(dirty.Branches!.Single(branch => branch.Name == "merged").IsMerged, Is.True);
        }

        repository.Refresh(allBranches: true);

        Assert.That(repository.BranchDivergenceComputationsForTesting, Is.Zero);
        AssertSharedBranches(repository);

        Commands.Checkout(git, "topic");
        fixture.AppendCommit("topic-next.txt");
        Commands.Checkout(git, checkoutBranch);
        repository.Refresh(allBranches: true);

        Assert.That(repository.BranchDivergenceComputationsForTesting, Is.EqualTo(1));
        AssertSharedBranches(repository);
        Assert.That(repository.Branches!.Single(branch => branch.Name == "topic").AheadOfDefault, Is.EqualTo(2));
    }

    [Test]
    public async Task GenerateReport_TopLevelWorktreesShareAndRetainPersistedDivergence()
    {
        using var sandbox = new LocalFilesSandbox();
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("topic", "topic.txt");
        var mainPath = SearchPaths.ResolveOnDiskPath(fixture.Path);
        var linkedPath = SearchPaths.ResolveOnDiskPath(fixture.AddWorktree("first"));
        var otherPath = SearchPaths.ResolveOnDiskPath(fixture.AddWorktree("second"));
        string[] paths = [mainPath, linkedPath, otherPath];
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        await using var cold = await GitWizardReport.GenerateReportAsync(configuration, paths);
        Assert.That(cold.Repositories.Values.Sum(row => row.BranchDivergenceComputationsForTesting), Is.EqualTo(2));
        AssertSharedBranches(cold.Repositories[mainPath]);
        Assert.That(cold.Repositories.Values.Select(row => row.BranchDivergenceCache!.Count), Is.All.EqualTo(2));
        await cold.SaveAsync(GitWizardReport.GetCachedReportPath());

        await using var warm = await GitWizardReport.GenerateReportAsync(configuration, paths);
        Assert.That(warm.Repositories.Values.Select(row => row.BranchDivergenceComputationsForTesting), Is.All.Zero);
        AssertSharedBranches(warm.Repositories[mainPath]);
        await warm.SaveAsync(GitWizardReport.GetCachedReportPath());

        await using var linkedOnly = await GitWizardReport.GenerateReportAsync(configuration, [linkedPath]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(linkedOnly.Repositories[linkedPath].BranchDivergenceComputationsForTesting, Is.Zero);
            Assert.That(SnapshotBranches(linkedOnly.Repositories[linkedPath]), Is.EqualTo(SnapshotBranches(cold.Repositories[mainPath])));
        }
    }

    [Test]
    public async Task Cli_ExplicitPathsAndCustomSavePath_PublishSameBranchesOnWarmRun()
    {
        using var sandbox = new LocalFilesSandbox();
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var output = new TempDirectory();
        fixture.CommitOnNewBranch("topic", "topic.txt");
        fixture.AddWorktree("linked");
        var mainPath = SearchPaths.ResolveOnDiskPath(fixture.Path);
        var customPath = Path.Combine(output.Path, "custom.json");
        var arguments = CliParser.Parse(["--paths", mainPath, "--save-path", customPath, "--silent"]);
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        await Program.RunDefaultReportCoreAsync(arguments, configuration, stdout: TextWriter.Null, stderr: TextWriter.Null);
        var cold = await ReadSavedRowAsync();
        await using var warm = await GitWizardReport.GenerateReportAsync(configuration, [mainPath]);
        Assert.That(warm.Repositories[mainPath].BranchDivergenceComputationsForTesting, Is.Zero);
        AssertSharedBranches(warm.Repositories[mainPath]);
        await Program.RunDefaultReportCoreAsync(arguments, configuration, stdout: TextWriter.Null, stderr: TextWriter.Null);
        var savedWarm = await ReadSavedRowAsync();

        Assert.That(SnapshotBranches(savedWarm), Is.EqualTo(SnapshotBranches(cold)));
        AssertSharedBranches(savedWarm);

        async Task<GitWizardRepository> ReadSavedRowAsync()
        {
            await using var report = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(customPath))!;
            return report.Repositories[mainPath];
        }
    }

    [Test]
    public void Refresh_DetachedWorktreeCountsItsOwnUnpushedCommit()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        var detachedPath = fixture.AddWorktree("detached");
        fixture.AddWorktree("attached");
        using (var detached = new Repository(detachedPath))
        {
            Commands.Checkout(detached, detached.Head.Tip);
            var author = new Signature("Test", "test@example.com", FixedTime.Offset);
            detached.Commit("detached commit", author, author, new CommitOptions { AllowEmptyCommit = true });
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh(allBranches: true);

        var detachedRow = repository.Worktrees!.Values.Single(row => row!.IsDetachedHead)!;
        var attachedRow = repository.Worktrees!.Values.Single(row => row!.CurrentBranch == "attached")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(detachedRow.LocalCommitCount, Is.EqualTo(1));
            Assert.That(detachedRow.LocalOnlyCommits, Is.True);
            Assert.That(attachedRow.LocalCommitCount, Is.Zero);
            Assert.That(repository.LocalCommitCount, Is.Zero);
            Assert.That(detachedRow.BranchDivergenceComputationsForTesting, Is.Zero);
        }
    }

    [Test]
    public void Refresh_WorktreeUsingHeadFallbackKeepsItsOwnComparisonBranch()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using (var git = new Repository(fixture.Path))
        {
            git.Branches.Rename(git.Head, "trunk");
        }

        fixture.CommitOnNewBranch("ahead", "ahead.txt");
        fixture.AddWorktree("topic");
        fixture.AppendCommit("trunk.txt");
        var repository = new GitWizardRepository(fixture.Path);

        repository.Refresh(allBranches: true);

        var worktree = repository.Worktrees!.Values.Single()!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.DefaultBranch, Is.EqualTo("trunk"));
            Assert.That(worktree.DefaultBranch, Is.EqualTo("topic"));
            Assert.That(worktree.Branches!.Single(branch => branch.Name == "ahead").BehindDefault, Is.Zero);
            Assert.That(repository.Branches!.Single(branch => branch.Name == "ahead").BehindDefault, Is.EqualTo(1));
        }
    }

    [Test]
    public void Refresh_ConditionalUpstreamConfigKeepsCheckoutSpecificBranchTracking()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var configuration = new TempDirectory();
        fixture.AddOriginRemoteAndPush();
        fixture.CommitOnNewBranch("topic", "topic.txt");
        fixture.AddWorktree("a-plain");
        var worktreePath = fixture.AddWorktree("z-configured");
        var includePath = Path.Combine(configuration.Path, "topic.config");
        using (var main = new Repository(fixture.Path))
        using (var worktree = new Repository(worktreePath))
        {
            File.WriteAllText(includePath,
                $"[branch \"topic\"]\n\tremote = origin\n\tmerge = {main.Head.CanonicalName}\n");
            var gitDirectory = worktree.Info.Path.Replace('\\', '/').TrimEnd('/');
            main.Config.Set($"includeIf.gitdir:{gitDirectory}.path", includePath.Replace('\\', '/'));
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh(allBranches: true);

        var linked = repository.Worktrees!.Values.Single(row => row!.CurrentBranch == "z-configured")!;
        var plain = repository.Worktrees!.Values.Single(row => row!.CurrentBranch == "a-plain")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.Branches!.Single(branch => branch.Name == "topic").HasUpstream, Is.False);
            Assert.That(plain.Branches!.Single(branch => branch.Name == "topic").HasUpstream, Is.False);
            Assert.That(linked.Branches!.Single(branch => branch.Name == "topic").HasUpstream, Is.True);
        }
    }

    [Test]
    public void Refresh_ShallowWorktreesShareWithinEachRunWithoutPersistingDivergence()
    {
        using var origin = GitScenarioRepo.Create();
        origin.Commit("next.txt", "next", "advance main");
        using var shallow = new TempDirectory(create: false);
        using var linked = new TempDirectory(create: false);
        var originUri = $"file://{origin.Path.Replace('\\', '/')}";
        TempRepoFixture.RunGit(origin.Path, "clone", "-q", "--depth=1", originUri, shallow.Path);
        using (var git = new Repository(shallow.Path))
        {
            git.Worktrees.Add("linked", linked.Path, isLocked: false);
        }

        var repository = new GitWizardRepository(shallow.Path);
        for (var refresh = 0; refresh < 2; refresh++)
        {
            repository.Refresh(allBranches: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(repository.BranchDivergenceComputationsForTesting, Is.EqualTo(1));
                Assert.That(repository.BranchDivergenceCache, Is.Null);
            }

            AssertSharedBranches(repository);
        }

        var linkedOnly = new GitWizardRepository(linked.Path);
        linkedOnly.Refresh(allBranches: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(linkedOnly.BranchDivergenceComputationsForTesting, Is.EqualTo(1));
            Assert.That(linkedOnly.BranchDivergenceCache, Is.Null);
            Assert.That(SnapshotBranches(linkedOnly), Is.EqualTo(SnapshotBranches(repository)));
        }
    }

    static void AssertSharedBranches(GitWizardRepository repository)
    {
        var branches = SnapshotBranches(repository);
        Assert.That(repository.Worktrees, Is.Not.Empty);
        foreach (var worktree in repository.Worktrees!.Values.OfType<GitWizardRepository>())
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(worktree.BranchDivergenceComputationsForTesting, Is.Zero);
                Assert.That(worktree.BranchDivergenceCache, Is.Null);
                Assert.That(worktree.DefaultBranch, Is.EqualTo(repository.DefaultBranch));
                Assert.That(SnapshotBranches(worktree), Is.EqualTo(branches));
                Assert.That(worktree.LocalCommitCount, Is.EqualTo(repository.LocalCommitCount));
                Assert.That(worktree.LocalOnlyCommits, Is.EqualTo(repository.LocalOnlyCommits));
                Assert.That(worktree.LocalOnlyBranchCount, Is.EqualTo(repository.LocalOnlyBranchCount));
                Assert.That(worktree.OldestLocalOnlyBranchDate, Is.EqualTo(repository.OldestLocalOnlyBranchDate));
            }
        }
    }

    static string SnapshotBranches(GitWizardRepository repository) => JsonSerializer.Serialize(repository.Branches);
}
