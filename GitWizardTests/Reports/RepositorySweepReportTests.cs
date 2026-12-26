using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

public class RepositorySweepReportTests
{
    [Test]
    public void Scan_CleanPushedRepository_HasNoFindings()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();

        var report = RepositorySweepReport.Scan([fixture.Path]);

        var item = report.Repositories.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.SchemaVersion, Is.EqualTo("1.0"));
            Assert.That(item.Path, Is.EqualTo(fixture.Path));
            Assert.That(item.DirtyTrackedFiles, Is.Empty);
            Assert.That(item.UnpushedBranches, Is.Empty);
            Assert.That(item.DetachedHeadCommitCount, Is.Zero);
            Assert.That(item.StashCount, Is.Zero);
            Assert.That(item.Error, Is.Null);
        }
    }

    [TestCase(0, TestName = "Scan_DetachedHeadOnPushedCommit_ReportsNoDetachedCommits_Issue1282")]
    [TestCase(2, TestName = "Scan_DetachedHeadCommits_AreReported_Issue1282")]
    public void Scan_DetachedHead_CountsCommitsAbsentFromEveryRemote(int detachedCommits)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        fixture.DetachHead();
        for (var index = 0; index < detachedCommits; index++)
        {
            fixture.AppendCommit($"detached-{index}.txt");
        }

        var item = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.DetachedHeadCommitCount, Is.EqualTo(detachedCommits));
            Assert.That(item.UnpushedBranches, Is.Empty);
            Assert.That(item.Error, Is.Null);
        }
    }

    [Test]
    public void Scan_BareRepository_ReportsBranchesAndStashes_Issue1290()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        fixture.CommitOnNewBranch("feature/local", "feature.txt");
        fixture.ModifyTrackedFile("README.md");
        fixture.StashTrackedChanges();
        using (var repository = new Repository(fixture.Path))
        {
            repository.Config.Set("core.bare", true);
        }

        var barePath = Path.Combine(fixture.Path, ".git");
        var item = RepositorySweepReport.Scan([barePath]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Error, Is.Null);
            Assert.That(item.DirtyTrackedFiles, Is.Empty);
            Assert.That(item.UnpushedBranches.Select(branch => (branch.Name, branch.CommitCount)),
                Is.EqualTo([("feature/local", 1)]));
            Assert.That(item.DetachedHeadCommitCount, Is.Zero);
            Assert.That(item.StashCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Scan_DirtyRepository_IncludesTrackedAndStagedButNotUntrackedFiles()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.ModifyTrackedFile("README.md");
        fixture.AddUntrackedFile("scratch.txt");
        fixture.AddStagedFile("added.txt");

        var item = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();

        Assert.That(item.DirtyTrackedFiles, Is.EqualTo(["README.md", "added.txt"]));
    }

    [Test]
    [Category("Slow")]
    public void Scan_SplitIndexReportsDirtyTrackedFiles_Issue1178()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var child = fixture.AddInitializedSubmodule("external/dep");
        fixture.AppendCommit("M  original.txt");
        TempRepoFixture.RunGit(fixture.Path, "mv", "--", "M  original.txt", "renamed.txt");
        fixture.ModifyTrackedFile("README.md");
        fixture.AddStagedFile("added.txt");
        fixture.AddUntrackedFile("scratch.txt");
        File.WriteAllText(Path.Combine(child, "lib.txt"), "dirty submodule");
        TempRepoFixture.RunGit(fixture.Path, "update-index", "--split-index");

        var item = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Error, Is.Null);
            Assert.That(item.DirtyTrackedFiles, Is.EqualTo(["README.md", "added.txt", "external/dep", "renamed.txt"]));
        }
    }

    [Test]
    public void Scan_LocalBranches_CountsOnlyCommitsAbsentFromEveryRemote()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        fixture.AddBranchAtHead("remote-known");
        fixture.CommitOnNewBranch("feature/local", "feature.txt");
        fixture.AppendCommit("main-local.txt");
        using var repository = new Repository(fixture.Path);
        var defaultBranchName = repository.Head.FriendlyName;

        var item = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.UnpushedBranches.Select(branch => branch.Name),
                    Is.EqualTo(new[] { "feature/local", defaultBranchName }.Order(StringComparer.Ordinal)));
            Assert.That(item.UnpushedBranches, Has.All.Property(nameof(UnpushedBranchInfo.CommitCount)).EqualTo(1));
        }
        Assert.That(item.UnpushedBranches.Select(branch => branch.Name), Does.Not.Contain("remote-known"));
    }

    [Category("Slow")]
    [TestCase(false, TestName = "Scan_LinkedWorktreeHonorsSharedSubmoduleIgnore_Issue1221")]
    [TestCase(true, TestName = "Scan_LinkedWorktreePreservesUpstreamWhenGitmodulesDeclaresIgnore_Issue1221")]
    public void Scan_LinkedWorktreeUsesSharedSubmoduleIgnoreAndPreservesUpstream(bool declareInGitmodules)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddInitializedSubmodule("dep");
        fixture.AddOriginRemoteAndPush();
        string defaultBranchName;
        using (var repository = new Repository(fixture.Path))
        {
            defaultBranchName = repository.Head.FriendlyName;
        }

        const string branchName = "sweep-worktree";
        fixture.CommitOnNewBranch(branchName, "local.txt");
        TempRepoFixture.RunGit(fixture.Path, "config", "submodule.dep.ignore", "all");

        using var worktree = new TempDirectory("gw-sweep-worktree-", create: false);
        TempRepoFixture.RunGit(fixture.Path, "worktree", "add", worktree.Path, branchName);
        TempRepoFixture.RunGit(worktree.Path, "-c", "protocol.file.allow=always", "submodule", "update", "--init");
        if (declareInGitmodules)
        {
            TempRepoFixture.RunGit(worktree.Path, "config", "-f", ".gitmodules", "submodule.dep.ignore", "none");
        }

        File.WriteAllText(Path.Combine(worktree.Path, "dep", "lib.txt"), "dirty submodule");
        File.WriteAllText(Path.Combine(worktree.Path, "README.md"), "dirty worktree");

        string? upstream = null;
        var item = RepositorySweepReport.ScanRepository(worktree.Path, path => new Repository(path), repository =>
        {
            upstream = repository.Branches[defaultBranchName].TrackedBranch?.FriendlyName;
            return GitCli.RunStatus(repository, "--no-optional-locks", "status", "--porcelain=v1", "-z",
                "--untracked-files=no");
        });

        using (Assert.EnterMultipleScope())
        {
            string[] expectedDirtyFiles = declareInGitmodules ? [".gitmodules", "README.md"] : ["README.md"];
            Assert.That(item.Error, Is.Null);
            Assert.That(item.DirtyTrackedFiles, Is.EqualTo(expectedDirtyFiles));
            Assert.That(upstream, Is.EqualTo($"origin/{defaultBranchName}"));
            Assert.That(item.UnpushedBranches.Select(branch => (branch.Name, branch.CommitCount)),
                Is.EqualTo([(branchName, 1)]));
        }
    }

    [Category("Slow")]
    [TestCase("submodule.dep.ignore", "all", false, TestName = "SplitIndexMatchesOrdinaryWithSubmoduleIgnore_Issue1184")]
    [TestCase("diff.ignoreSubmodules", "all", false, TestName = "SplitIndexMatchesOrdinaryWithDiffIgnoreAll_Issue1184")]
    [TestCase("diff.ignoreSubmodules", "dirty", false, TestName = "SplitIndexMatchesOrdinaryWithDiffIgnoreDirty_Issue1184")]
    [TestCase("diff.ignoreSubmodules", "untracked", true, TestName = "SplitIndexMatchesOrdinaryWithDiffIgnoreUntracked_Issue1184")]
    public void SplitIndexMatchesOrdinaryInventorySweepAndRefresh(string ignoreKey, string ignoreValue, bool reportsDirtyChild)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var child = fixture.AddInitializedSubmodule("dep");
        fixture.ModifyTrackedFile("README.md");
        File.WriteAllText(Path.Combine(child, "lib.txt"), "dirty submodule");
        TempRepoFixture.RunGit(fixture.Path, "config", ignoreKey, ignoreValue);

        var ordinaryInventory = RepositoryInventory.ExpandAllClonePaths([fixture.Path]);
        var ordinarySweep = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();
        var ordinaryRefresh = new GitWizardRepository(fixture.Path);
        ordinaryRefresh.Refresh();
        TempRepoFixture.RunGit(fixture.Path, "update-index", "--split-index");
        var splitInventory = RepositoryInventory.ExpandAllClonePaths([fixture.Path]);
        var splitSweep = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();
        var splitRefresh = new GitWizardRepository(fixture.Path);
        splitRefresh.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ordinaryInventory, Is.EquivalentTo([
                SearchPaths.ResolveOnDiskPath(fixture.Path), SearchPaths.ResolveOnDiskPath(child)
            ]));
            Assert.That(splitInventory, Is.EqualTo(ordinaryInventory));
            Assert.That(ordinarySweep.Error, Is.Null);
            Assert.That(splitSweep.Error, Is.Null);
            string[] expectedDirtyFiles = reportsDirtyChild ? ["README.md", "dep"] : ["README.md"];
            Assert.That(ordinarySweep.DirtyTrackedFiles, Is.EqualTo(expectedDirtyFiles));
            Assert.That(splitSweep.DirtyTrackedFiles, Is.EqualTo(ordinarySweep.DirtyTrackedFiles));
            Assert.That(splitSweep.UnpushedBranches.Select(branch => (branch.Name, branch.CommitCount)),
                Is.EqualTo(ordinarySweep.UnpushedBranches.Select(branch => (branch.Name, branch.CommitCount))));
            Assert.That(splitSweep.StashCount, Is.EqualTo(ordinarySweep.StashCount));
            Assert.That(ordinaryRefresh.RefreshError, Is.Null);
            Assert.That(splitRefresh.RefreshError, Is.Null);
            Assert.That(ordinaryRefresh.NumberOfPendingChanges, Is.EqualTo(reportsDirtyChild ? 2 : 1));
            Assert.That(splitRefresh.NumberOfPendingChanges, Is.EqualTo(ordinaryRefresh.NumberOfPendingChanges));
            Assert.That(splitRefresh.HasPendingChanges, Is.EqualTo(ordinaryRefresh.HasPendingChanges));
            Assert.That(splitRefresh.Submodules?.Keys, Is.EqualTo(ordinaryRefresh.Submodules?.Keys));
            Assert.That(splitRefresh.SubmoduleHealth.Select(pair => (pair.Key, pair.Value.Status)),
                Is.EqualTo(ordinaryRefresh.SubmoduleHealth.Select(pair => (pair.Key, pair.Value.Status))));
        }
    }

    [Test]
    [Category("Slow")]
    public void SplitIndexSweepHonorsGitmodulesIgnoreAll_Issue1189()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var child = fixture.AddInitializedSubmodule("dep");
        TempRepoFixture.RunGit(fixture.Path, "config", "-f", ".gitmodules", "submodule.dep.ignore", "all");
        TempRepoFixture.RunGit(fixture.Path, "add", ".gitmodules");
        TempRepoFixture.RunGit(fixture.Path, "-c", "user.email=test@example.com", "-c", "user.name=Test",
            "commit", "-m", "declare ignore in .gitmodules");

        AssertSplitSweepMatchesOrdinaryWithDirtyChild(fixture, child, expectChildReported: false);
    }

    [Test]
    [Category("Slow")]
    public void SplitIndexSweepHonorsSubmoduleIgnoreNoneOverDiffIgnoreAll_Issue1189()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var child = fixture.AddInitializedSubmodule("dep");
        TempRepoFixture.RunGit(fixture.Path, "config", "diff.ignoreSubmodules", "all");
        TempRepoFixture.RunGit(fixture.Path, "config", "submodule.dep.ignore", "none");

        AssertSplitSweepMatchesOrdinaryWithDirtyChild(fixture, child, expectChildReported: true);
    }

    [Test]
    [Category("Slow")]
    public void SweepMatchesGitStatusAcrossSubmoduleIgnoreSettings_Issue1189(
        [Values("unset", "all", "none")] string diffIgnore,
        [Values("unset", "all", "none")] string configIgnore,
        [Values("unset", "all")] string gitmodulesIgnore,
        [Values(false, true)] bool splitIndex)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var child = fixture.AddInitializedSubmodule("dep");
        if (gitmodulesIgnore != "unset")
        {
            TempRepoFixture.RunGit(fixture.Path, "config", "-f", ".gitmodules", "submodule.dep.ignore", gitmodulesIgnore);
            TempRepoFixture.RunGit(fixture.Path, "add", ".gitmodules");
            TempRepoFixture.RunGit(fixture.Path, "-c", "user.email=test@example.com", "-c", "user.name=Test",
                "commit", "-m", "declare ignore in .gitmodules");
        }

        if (diffIgnore != "unset")
        {
            TempRepoFixture.RunGit(fixture.Path, "config", "diff.ignoreSubmodules", diffIgnore);
        }

        if (configIgnore != "unset")
        {
            TempRepoFixture.RunGit(fixture.Path, "config", "submodule.dep.ignore", configIgnore);
        }

        File.WriteAllText(Path.Combine(child, "lib.txt"), "dirty submodule");
        if (splitIndex)
        {
            TempRepoFixture.RunGit(fixture.Path, "update-index", "--split-index");
        }

        string[] expected;
        using (var repository = new Repository(fixture.Path))
        {
            var gitStatus = GitCli.RunStatus(repository, "--no-optional-locks", "status", "--porcelain=v1", "-z",
                "--untracked-files=no");
            Assert.That(gitStatus.Succeeded, Is.True);
            expected = [.. gitStatus.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(record => record[3..])
                .Order(StringComparer.Ordinal)];
        }

        var item = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Error, Is.Null);
            Assert.That(item.DirtyTrackedFiles, Is.EqualTo(expected));
        }
    }

    [TestCase(false, 0, TestName = "ScanRepository_SubmoduleWithoutIgnoreSetting_StaysOnLibGit2_Issue1189")]
    [TestCase(true, 1, TestName = "ScanRepository_SubmoduleIgnoreSetting_AsksGit_Issue1189")]
    public void ScanRepository_RoutesToGitOnlyWhenSubmoduleIgnoreIsDeclared(bool declareIgnore, int expectedGitCalls)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddInitializedSubmodule("dep");
        if (declareIgnore)
        {
            TempRepoFixture.RunGit(fixture.Path, "config", "submodule.dep.ignore", "dirty");
        }

        var gitCalls = 0;
        var item = RepositorySweepReport.ScanRepository(fixture.Path, path => new Repository(path), _ =>
        {
            gitCalls++;
            return new GitCliResult(true, string.Empty);
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Error, Is.Null);
            Assert.That(gitCalls, Is.EqualTo(expectedGitCalls));
        }
    }

    static void AssertSplitSweepMatchesOrdinaryWithDirtyChild(TempRepoFixture fixture, string child,
        bool expectChildReported)
    {
        File.WriteAllText(Path.Combine(child, "lib.txt"), "dirty submodule");

        var ordinarySweep = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();
        TempRepoFixture.RunGit(fixture.Path, "update-index", "--split-index");
        var splitSweep = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ordinarySweep.Error, Is.Null);
            Assert.That(splitSweep.Error, Is.Null);
            Assert.That(ordinarySweep.DirtyTrackedFiles, Is.EqualTo(expectChildReported ? ["dep"] : Array.Empty<string>()));
            Assert.That(splitSweep.DirtyTrackedFiles, Is.EqualTo(ordinarySweep.DirtyTrackedFiles));
        }
    }

    [TestCase("unmodeled\0 M later.txt\0", TestName = "ScanRepository_RejectsUnmodeledFirstRecord_Issue1184")]
    [TestCase(" M first.txt\0unmodeled\0 M later.txt\0", TestName = "ScanRepository_RejectsPartialStatus_Issue1184")]
    public void ScanRepository_RejectsIncompleteSplitStatus(string output)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        TempRepoFixture.RunGit(fixture.Path, "update-index", "--split-index");

        var item = RepositorySweepReport.ScanRepository(fixture.Path, path => new Repository(path),
            _ => new GitCliResult(true, output));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.DirtyTrackedFiles, Is.Empty);
            Assert.That(item.Error, Is.Not.Null.And.Contains("status"));
        }
    }

    [Test]
    public void Scan_RepositoryWithStash_ReportsStashCount()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.ModifyTrackedFile("README.md");
        fixture.StashTrackedChanges();

        var item = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.DirtyTrackedFiles, Is.Empty);
            Assert.That(item.StashCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Scan_MultiplePaths_SortsRecordsAndIsolatesInvalidRepositoryError()
    {
        using var first = TempRepoFixture.CreateWithInitialCommit();
        using var second = TempRepoFixture.CreateWithInitialCommit();
        using var invalidDir = new TempDirectory("gw-missing-", create: false);
        var invalid = invalidDir.Path;
        var paths = new[] { second.Path, invalid, first.Path };

        var report = RepositorySweepReport.Scan(paths);

        Assert.That(report.Repositories.Select(item => item.Path),
            Is.EqualTo(paths.Order(StringComparer.Ordinal)));
        var invalidItem = report.Repositories.Single(item => item.Path == invalid);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalidItem.Error, Is.Not.Empty);
            Assert.That(invalidItem.DirtyTrackedFiles, Is.Empty);
            Assert.That(invalidItem.UnpushedBranches, Is.Empty);
            Assert.That(invalidItem.DetachedHeadCommitCount, Is.Zero);
            Assert.That(invalidItem.StashCount, Is.Zero);
        }
    }

    [TestCase(
        "repository path 'fixture/.git' is not owned by current user",
        "ownership-blocked: needs safe.directory",
        TestName = "ScanRepository_OwnershipBlocked_ReportsStableError_Issue781")]
    [TestCase(
        "Path 'fixture' doesn't point at a valid Git repository or workdir.",
        "Path 'fixture' doesn't point at a valid Git repository or workdir.",
        TestName = "ScanRepository_BrokenCheckout_PreservesDiagnostic")]
    public void ScanRepository_OpenFailure_ClassifiesOwnershipError(string diagnostic, string expectedError)
    {
        var item = RepositorySweepReport.ScanRepository(
            "fixture",
            _ => throw new LibGit2SharpException(diagnostic));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Path, Is.EqualTo("fixture"));
            Assert.That(item.Error, Is.EqualTo(expectedError));
            Assert.That(item.DirtyTrackedFiles, Is.Empty);
            Assert.That(item.UnpushedBranches, Is.Empty);
            Assert.That(item.StashCount, Is.Zero);
        }
    }
}
