using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

// Quoted values, conditional includes, malformed merge refs and bare repositories, split from
// GitWizardRepositoryInvalidUpstreamTests to keep each fixture under 500 lines.
// NonParallelizable because GitWizardLog.LogMethod is global static state.
[NonParallelizable]
public class GitWizardRepositoryUpstreamConfigTests : UpstreamDiagnosticsFixture
{
    [Test]
    public void Refresh_BranchWithQuotedWhitespaceRemoteValue_IsReportedAsUntrackedWithOneDiagnostic()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush(); // "origin" becomes a real, configured remote.
        fixture.CommitOnNewBranch("padded-remote", "padded-remote.txt");

        // git config discards unquoted leading/trailing whitespace, so a value git reports back
        // with surrounding whitespace was quoted in the file (remote = " origin ") and that
        // whitespace is significant: it does NOT name the configured "origin" remote.
        SetUpstreamRemote(fixture.Path, "padded-remote", " origin ");

        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh(allBranches: true);

        var branch = repo.Branches?.FirstOrDefault(b => b.Name == "padded-remote");
        Assert.That(branch, Is.Not.Null,
            "A branch whose effective remote is whitespace-padded must stay in the branch list.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(branch!.HasUpstream, Is.False,
                "' origin ' does not name the configured 'origin' remote; trimming it away would wrongly match.");
            Assert.That(DiagnosticsFor("padded-remote"), Is.EqualTo(1),
                "Exactly one diagnostic names the branch and its offending (untrimmed) config value.");
            Assert.That(ExceptionRecordsFor("padded-remote"), Is.Zero,
                "The whitespace-padded remote must not be mistaken for the configured remote and rethrown.");
        }
        Assert.That(
            _loggedMessages.Any(m => m.Contains("' origin '", StringComparison.Ordinal)),
            Is.True, "The diagnostic names the offending value verbatim, whitespace included.");
    }

    [Test]
    public void Refresh_ConditionalIncludeOverridesValidRemoteToUrl_IsReportedAsUntrackedWithOneDiagnostic()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush(); // "origin" becomes a real, configured remote.
        fixture.CommitOnNewBranch("cond-url", "cond-url.txt");

        // Base config: a remote name that IS configured, so the standalone read passes the
        // guard and lets execution reach TrackedBranch.
        SetUpstreamRemote(fixture.Path, "cond-url", "origin");

        var includeDirectory = fixture.Path + "-include";
        try
        {
            var includeFile = WriteIncludeFile(includeDirectory, "override.gitconfig",
                "[branch \"cond-url\"]\n\tremote = https://example.invalid/owner/repo.git\n");
            AddConditionalInclude(fixture.Path, GitDirectory(fixture.Path), includeFile);

            var repo = new GitWizardRepository(fixture.Path);
            repo.Refresh(allBranches: true);

            var branch = repo.Branches?.FirstOrDefault(b => b.Name == "cond-url");
            Assert.That(branch, Is.Not.Null,
                "The branch whose effective upstream is a URL must stay in the branch list.");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(branch!.HasUpstream, Is.False,
                    "Native resolution evaluates the conditional include, sees the URL, and reports no upstream.");
                Assert.That(DiagnosticsFor("cond-url"), Is.EqualTo(1),
                    "Exactly one diagnostic is logged for the unresolved upstream.");
                Assert.That(ExceptionRecordsFor("cond-url"), Is.Zero,
                    "The conditional-include override must not surface as an exception record.");
            }
            Assert.That(
                _loggedMessages.Any(m => m.Contains("https://example.invalid/owner/repo.git", StringComparison.Ordinal)),
                Is.True,
                "The diagnostic must name the effective (conditionally-included) offending value, not a placeholder.");
        }
        finally
        {
            TempDirectory.DeleteTree(includeDirectory);
        }
    }

    [Test]
    public void Refresh_BranchWithValidRemoteAndMalformedMergeRef_SurfacesThroughExistingExceptionDiagnostics()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush(); // "origin" becomes a real, configured remote.
        fixture.CommitOnNewBranch("bad-merge", "bad-merge.txt");
        SetUpstreamRemote(fixture.Path, "bad-merge", "origin");

        // Override the merge ref alone with a malformed value. TrackedBranch still throws
        // InvalidSpecificationException (git rejects the constructed reference name), but the
        // effective branch.bad-merge.remote read via git names a real, configured remote, so
        // this is NOT the invalid-remote condition.
        using (var repository = new Repository(fixture.Path))
        {
            repository.Config.Set("branch.bad-merge.merge", "refs/heads/bad..ref");
        }

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(allBranches: true);

        var branch = repo.Branches?.FirstOrDefault(b => b.Name == "bad-merge");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(branch, Is.Null,
                "CollectBranches drops a branch whose resolution throws, the same as any other branch-collection exception.");
            Assert.That(DiagnosticsFor("bad-merge"), Is.Zero,
                "A malformed merge ref with a valid, configured remote is not the invalid-remote condition and must not log that diagnostic.");
            Assert.That(ExceptionRecordsFor("bad-merge"), Is.EqualTo(1),
                "The malformed ref must surface through CollectBranches' existing exception logging instead of being misreported as a bad remote.");
        }
    }

    [Test]
    public void Refresh_LocalToLocalBranchWithMalformedMergeRef_SurfacesThroughExistingExceptionDiagnostics()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("bad-merge-local", "bad-merge-local.txt");
        SetUpstreamRemote(fixture.Path, "bad-merge-local", ".");

        // Override the merge ref alone with a malformed value. remote = "." is local-to-local
        // tracking, not a remote name, so the effective-remote read must not treat this as the
        // invalid-remote condition either.
        using (var repository = new Repository(fixture.Path))
        {
            repository.Config.Set("branch.bad-merge-local.merge", "refs/heads/bad..ref");
        }

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(allBranches: true);

        var branch = repo.Branches?.FirstOrDefault(b => b.Name == "bad-merge-local");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(branch, Is.Null,
                "CollectBranches drops a branch whose resolution throws, the same as any other branch-collection exception.");
            Assert.That(DiagnosticsFor("bad-merge-local"), Is.Zero,
                "remote = \".\" is local-to-local tracking, not the invalid-remote condition, and must not log that diagnostic.");
            Assert.That(ExceptionRecordsFor("bad-merge-local"), Is.EqualTo(1),
                "The malformed ref must surface through CollectBranches' existing exception logging instead of being misreported as a bad remote.");
        }
    }

    [Test]
    public void Refresh_ConditionalIncludeOverridesStaleRemoteToValid_ReportsUpstreamAndDivergence()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("cond-valid", "cond-valid.txt");
        CheckoutBranch(fixture.Path, "cond-valid");
        fixture.AddOriginRemoteAndPush(); // sets normal tracking to origin/cond-valid.

        // Overwrite the base config with a stale remote name; the standalone read sees only
        // this and would report the branch as unresolved.
        SetUpstreamRemote(fixture.Path, "cond-valid", "no-such-remote");

        var includeDirectory = fixture.Path + "-include";
        try
        {
            // The conditional include restores the real, working remote. Only native
            // resolution (repository context) evaluates it.
            var includeFile = WriteIncludeFile(includeDirectory, "override.gitconfig",
                "[branch \"cond-valid\"]\n\tremote = origin\n");
            AddConditionalInclude(fixture.Path, GitDirectory(fixture.Path), includeFile);

            fixture.AppendCommit("unpushed.txt"); // ahead of the real upstream by one commit.

            var repo = new GitWizardRepository(fixture.Path);
            repo.Refresh(allBranches: true);

            var branch = repo.Branches?.FirstOrDefault(b => b.Name == "cond-valid");
            Assert.That(branch, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(branch!.HasUpstream, Is.True,
                    "Native resolution evaluates the conditional include and resolves the real remote.");
                Assert.That(repo.AheadOfRemoteCount, Is.GreaterThan(0),
                    "The checked-out branch is ahead of its real (conditionally-included) upstream.");
                Assert.That(DiagnosticsFor("cond-valid"), Is.Zero,
                    "A resolvable upstream must not log the unresolved-upstream diagnostic.");
            }
        }
        finally
        {
            TempDirectory.DeleteTree(includeDirectory);
        }
    }

    [Test]
    public void Refresh_BareRepositoryBranchWithUrlValuedRemote_IsReportedAsUntrackedWithOneDiagnostic()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("url-remote", "url-remote.txt");
        using var bareDirectory = new TempDirectory("gw-bare-", create: false);
        TempRepoFixture.RunGit(fixture.Path, "clone", "--bare", "--quiet", fixture.Path, bareDirectory.Path);
        SetUpstreamRemote(bareDirectory.Path, "url-remote", "https://example.invalid/owner/repo.git");
        var repo = new GitWizardRepository(bareDirectory.Path);

        repo.Refresh(allBranches: true);

        var branch = repo.Branches?.FirstOrDefault(b => b.Name == "url-remote");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(branch, Is.Not.Null);
            Assert.That(branch!.HasUpstream, Is.False);
            Assert.That(DiagnosticsFor("url-remote"), Is.EqualTo(1));
        }
    }
}
