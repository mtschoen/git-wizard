using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// Regression tests for git-wizard#185: a branch whose <c>branch.&lt;name&gt;.remote</c> is a URL
/// (git's "fetch from this URL" form) or a stale remote name must be reported as untracked
/// instead of throwing inside LibGit2Sharp's TrackedBranch resolution, with exactly one
/// diagnostic per (common repository, branch, value) across all worktree paths.
/// NonParallelizable because GitWizardLog.LogMethod is global static state.
/// </summary>
[NonParallelizable]
// Upstream tests exercise invalid upstream tracking diagnostics and remote integration.
public class GitWizardRepositoryInvalidUpstreamTests : UpstreamDiagnosticsFixture
{
    [Test]
    public void Refresh_BranchWithUrlValuedRemote_IsReportedAsUntrackedWithOneDiagnostic()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("url-remote", "url-remote.txt");
        SetUpstreamRemote(fixture.Path, "url-remote", "https://example.invalid/owner/repo.git");
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh(allBranches: true);

        var branch = repo.Branches?.FirstOrDefault(b => b.Name == "url-remote");
        Assert.That(branch, Is.Not.Null,
            "A branch with a URL-valued remote must stay in the branch list.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(branch!.HasUpstream, Is.False,
                "A URL-valued remote names no configured remote, so the branch is untracked.");
            Assert.That(branch.AheadOfDefault, Is.EqualTo(1),
                "Default-branch divergence is independent of upstream resolution.");
            Assert.That(DiagnosticsFor("url-remote"), Is.EqualTo(1),
                "Exactly one diagnostic names the branch and its offending config value.");
            Assert.That(ExceptionRecordsFor("url-remote"), Is.Zero,
                "The misconfigured upstream must not surface as an exception record.");
        }
        Assert.That(
            _loggedMessages.Any(m => m.Contains("https://example.invalid/owner/repo.git", StringComparison.Ordinal)),
            Is.True, "The diagnostic names the offending config value.");
    }

    [TestCase("GIT_DIR")]
    [TestCase("GIT_CONFIG_COUNT")]
    public void Refresh_UrlValuedRemote_IgnoresRepositoryEnvironmentInheritedFromTheLauncher(string variable)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var decoy = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("env-remote", "env-remote.txt");
        SetUpstreamRemote(fixture.Path, "env-remote", "https://example.invalid/owner/repo.git");
        const string decoyRemote = "https://decoy.invalid/other/repo.git";
        SetUpstreamRemote(decoy.Path, "env-remote", decoyRemote);
        var inherited = variable == "GIT_DIR"
            ? new Dictionary<string, string> { ["GIT_DIR"] = Path.Combine(decoy.Path, ".git") }
            : new Dictionary<string, string>
            {
                ["GIT_CONFIG_COUNT"] = "1",
                ["GIT_CONFIG_KEY_0"] = "branch.env-remote.remote",
                ["GIT_CONFIG_VALUE_0"] = decoyRemote
            };
        var previous = inherited.Keys.ToDictionary(name => name, name => Environment.GetEnvironmentVariable(name));
        var repo = new GitWizardRepository(fixture.Path);

        try
        {
            foreach (var (name, value) in inherited)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            repo.Refresh(allBranches: true);
        }
        finally
        {
            foreach (var (name, value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.Branches?.FirstOrDefault(b => b.Name == "env-remote")?.HasUpstream, Is.False);
            Assert.That(DiagnosticsFor("env-remote"), Is.EqualTo(1));
            Assert.That(_loggedMessages.Any(m => m.Contains("https://example.invalid/owner/repo.git", StringComparison.Ordinal)),
                Is.True, "The diagnostic names the target repository's value.");
            Assert.That(_loggedMessages.Any(m => m.Contains(decoyRemote, StringComparison.Ordinal)),
                Is.False, "The inherited environment must not redirect the lookup.");
            Assert.That(ExceptionRecordsFor("env-remote"), Is.Zero);
        }
    }

    [Test]
    public void Refresh_BranchWithRemoteValueLargerThanPipeBuffer_IsReportedAsUntrackedWithOneDiagnostic()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("large-remote", "large-remote.txt");

        // Large enough to exceed a pipe's default buffer capacity (git-wizard#197 round-6
        // review, reviewer repro: a 131,096-char value stalled 5,002 ms before this fix).
        // Reading stdout only after the process exits lets git block on the write once the
        // value outgrows the pipe, which then trips the timeout below and drops the branch
        // instead of reporting it as untracked.
        const string prefix = "https://example.invalid/";
        var largeRemoteValue = prefix + new string('a', 131_096 - prefix.Length);
        SetUpstreamRemoteDirectlyInConfigFile(fixture.Path, "large-remote", largeRemoteValue);

        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh(allBranches: true);

        var branch = repo.Branches?.FirstOrDefault(b => b.Name == "large-remote");
        Assert.That(branch, Is.Not.Null,
            "A branch whose effective remote value is larger than a pipe buffer must stay in the branch list.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(branch!.HasUpstream, Is.False,
                "The oversized value names no configured remote, so the branch is untracked.");
            Assert.That(DiagnosticsFor("large-remote"), Is.EqualTo(1),
                "Exactly one diagnostic names the branch and its offending config value.");
            Assert.That(ExceptionRecordsFor("large-remote"), Is.Zero,
                "An oversized remote value must not time out and surface as an exception record.");
        }
        Assert.That(
            _loggedMessages.Any(m => m.Contains(largeRemoteValue, StringComparison.Ordinal)),
            Is.True, "The diagnostic names the offending value in full.");
    }

    [Test]
    public void Refresh_BranchWithStaleRemoteName_IsReportedAsUntrackedWithOneDiagnostic()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("stale-remote", "stale-remote.txt");
        SetUpstreamRemote(fixture.Path, "stale-remote", "no-such-remote");
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh(allBranches: true);

        var branch = repo.Branches?.FirstOrDefault(b => b.Name == "stale-remote");
        Assert.That(branch, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(branch!.HasUpstream, Is.False,
                "A remote name that is not configured means no upstream.");
            Assert.That(branch.AheadOfDefault, Is.EqualTo(1));
            Assert.That(DiagnosticsFor("stale-remote"), Is.EqualTo(1),
                "A stale remote name gets the same single diagnostic as a URL value.");
            Assert.That(ExceptionRecordsFor("stale-remote"), Is.Zero);
        }
        Assert.That(
            _loggedMessages.Any(m => m.Contains("no-such-remote", StringComparison.Ordinal)),
            Is.True, "The diagnostic names the offending config value.");
    }

    [Test]
    public void Refresh_UrlValuedRemote_LogsOncePerRepositoryAcrossWorktreePaths()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("url-remote", "url-remote.txt");
        SetUpstreamRemote(fixture.Path, "url-remote", "https://example.invalid/owner/repo.git");
        var worktreePath = fixture.AddWorktree("wt-url-remote");

        var report = new GitWizardReport();
        report.Refresh([fixture.Path, worktreePath], fetchRemotes: false, deepRefresh: false, allBranches: true, computeLocalCommitCount: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DiagnosticsFor("url-remote"), Is.EqualTo(1),
                    "All worktrees share one config; the diagnostic is logged once per repository.");
            Assert.That(ExceptionRecordsFor("url-remote"), Is.Zero);
        }
    }

    [Test]
    public void Refresh_HeadBranchWithUrlValuedRemote_RemoteDivergenceStaysZeroWithOneDiagnostic()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("url-remote", "url-remote.txt");
        SetUpstreamRemote(fixture.Path, "url-remote", "https://example.invalid/owner/repo.git");
        CheckoutBranch(fixture.Path, "url-remote");
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh(allBranches: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.AheadOfRemoteCount, Is.Zero,
                "No resolvable upstream means the existing no-upstream 0/0 representation.");
            Assert.That(repo.BehindRemoteCount, Is.Zero);
            Assert.That(DiagnosticsFor("url-remote"), Is.EqualTo(1),
                "CollectBranches and RefreshRemoteDivergence dedupe onto one diagnostic.");
            Assert.That(
                _loggedMessages.Any(m => m.Contains("Exception computing remote divergence", StringComparison.Ordinal)),
                Is.False, "RefreshRemoteDivergence must not fall into its exception path.");
        }
    }

    [Test]
    public void Refresh_RepositoryWithUrlValuedRemoteBranch_NormallyTrackedBranchStillReportsDivergence()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        fixture.CommitOnNewBranch("url-remote", "url-remote.txt");
        SetUpstreamRemote(fixture.Path, "url-remote", "https://example.invalid/owner/repo.git");
        fixture.AppendCommit("unpushed.txt");
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh(allBranches: true);

        var defaultName = repo.DefaultBranch;
        var defaultBranch = repo.Branches?.FirstOrDefault(b => b.Name == defaultName);
        var urlBranch = repo.Branches?.FirstOrDefault(b => b.Name == "url-remote");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.AheadOfRemoteCount, Is.GreaterThan(0),
                "The checked-out default branch is ahead of its real upstream.");
            Assert.That(defaultBranch, Is.Not.Null);
            Assert.That(defaultBranch!.HasUpstream, Is.True,
                "A normally tracked branch still resolves its upstream.");
            Assert.That(urlBranch, Is.Not.Null);
            Assert.That(urlBranch!.HasUpstream, Is.False);
            Assert.That(DiagnosticsFor("url-remote"), Is.EqualTo(1));
        }
    }

    [Test]
    public void Refresh_LinkedWorktreeWithValidTracking_StillReportsUpstreamThroughFullRefresh()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();

        // create a new branch and check it out
        using (var repo = new Repository(fixture.Path))
        {
            var newBranch = repo.Branches.Add("wt-branch", repo.Head.Tip);
            Commands.Checkout(repo, newBranch);
        }

        fixture.AppendCommit("wt.txt");
        fixture.AddOriginRemoteAndPush(); // pushes current branch (wt-branch) to origin/wt-branch

        // Checkout main in the main repo so worktree can check out wt-branch
        using (var repo = new Repository(fixture.Path))
        {
            Commands.Checkout(repo, repo.Branches["master"] ?? repo.Branches["main"]);
        }

        using var worktree = new TempDirectory("gw-wt-valid-", create: false);
        var worktreePath = worktree.Path;
        TempRepoFixture.RunGit(fixture.Path, "worktree", "add", worktreePath, "wt-branch");

        // The explicit identity matters on CI hosts with no global git identity, where
        // the commit would otherwise fail and leave nothing ahead of the upstream.
        TempRepoFixture.RunGit(worktreePath, "-c", "user.email=test@example.com", "-c", "user.name=Test",
            "commit", "--allow-empty", "-m", "unpushed commit");

        var worktreeRepo = new GitWizardRepository(worktreePath) { IsWorktree = true };
        worktreeRepo.Refresh(allBranches: true);

        var branch = worktreeRepo.Branches?.FirstOrDefault(b => b.Name == "wt-branch");
        Assert.That(branch, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(branch!.HasUpstream, Is.True, "Valid tracking in a linked worktree should report HasUpstream = true");
            Assert.That(worktreeRepo.AheadOfRemoteCount, Is.GreaterThan(0), "Should report ahead count for linked worktree");
        }
    }

    [Test]
    public void Refresh_BranchWithUrlValuedRemote_SecondRefreshLogsWarningAgain()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("url-remote", "url-remote.txt");
        SetUpstreamRemote(fixture.Path, "url-remote", "https://example.invalid/owner/repo.git");
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh(allBranches: true);
        Assert.That(DiagnosticsFor("url-remote"), Is.EqualTo(1));

        repo.Refresh(allBranches: true);
        Assert.That(DiagnosticsFor("url-remote"), Is.EqualTo(2), "Second refresh should log the warning again");
    }

    [Test]
    public void Refresh_RepoNamedWorktrees_KeyedCorrectlyAndSharesKeyWithLinkedWorktree()
    {
        // A unique parent per run, with the repository ITSELF (not a subdirectory of it) named
        // "worktrees" - the case the old path-suffix heuristic could mistake for a linked
        // worktree.
        using var uniqueParent = new TempDirectory();
        var tempRoot = Path.Combine(uniqueParent.Path, "worktrees");
        Directory.CreateDirectory(tempRoot);
        Repository.Init(tempRoot);
        using (var repo = new Repository(tempRoot))
        {
            File.WriteAllText(Path.Combine(tempRoot, "README.md"), "initial");
            Commands.Stage(repo, "README.md");
            repo.Commit("initial", new Signature("Test", "t@t.com", FixedTime.Offset), new Signature("Test", "t@t.com", FixedTime.Offset));
            repo.Branches.Add("url-remote", repo.Head.Tip);
            Commands.Checkout(repo, repo.Branches["url-remote"]);
            File.WriteAllText(Path.Combine(tempRoot, "url-remote.txt"), "test");
            Commands.Stage(repo, "url-remote.txt");
            repo.Commit("add url-remote.txt", new Signature("Test", "t@t.com", FixedTime.Offset), new Signature("Test", "t@t.com", FixedTime.Offset));
            Commands.Checkout(repo, repo.Branches["master"] ?? repo.Branches["main"]);
        }
        SetUpstreamRemote(tempRoot, "url-remote", "https://example.invalid/owner/repo.git");

        using var worktree = new TempDirectory("gw-wt-", create: false);
        var worktreePath = worktree.Path;
        TempRepoFixture.RunGit(tempRoot, "worktree", "add", worktreePath, "-b", "wt-url-remote");

        var report = new GitWizardReport();
        report.Refresh([tempRoot, worktreePath], allBranches: true);

        Assert.That(DiagnosticsFor("url-remote"), Is.EqualTo(1),
            "Main and linked paths of one repo should share a key even if the repo is in a directory named 'worktrees'");
    }
}
