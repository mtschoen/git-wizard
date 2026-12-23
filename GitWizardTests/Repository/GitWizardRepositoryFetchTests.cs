using GitWizard;
using GitWizardTests.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests;

/// <summary>
/// Fetching reaches initialized submodules, records failures on the affected entry and dates each
/// entry from git's own fetch record.
/// </summary>
[Category("Slow")]
public class GitWizardRepositoryFetchTests
{
    static GitWizardRepository Submodule(GitWizardRepository parent, string path) =>
        parent.Submodules![GitWizardRepository.SubmoduleKey(parent.WorkingDirectory!, path)]!;

    [Test]
    public void Refresh_WithFetch_FindsSubmoduleBehind_WhenOnlyItsRemoteAdvanced()
    {
        using var scenario = FetchScenario.Create();
        scenario.Advance("lib");
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh(fetchRemotes: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.BehindRemoteCount, Is.Zero);
            Assert.That(Submodule(repository, "lib").BehindRemoteCount, Is.EqualTo(1));
            Assert.That(repository.RefreshError, Is.Null);
        }
    }

    [Test]
    public void Refresh_WithFetch_ReachesNestedSubmodules()
    {
        using var scenario = FetchScenario.Create(nested: true);
        scenario.Advance("inner");
        // The nested checkout starts detached at its pointer, so compare its remote-tracking ref.
        TempRepoFixture.RunGit(scenario.NestedSubmodule, "checkout", "-q", "main");
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh(fetchRemotes: true);

        Assert.That(Submodule(Submodule(repository, "lib"), "inner").BehindRemoteCount, Is.EqualTo(1));
    }

    [Test]
    public void Refresh_WithUnreachableSubmoduleRemote_RecordsTheFailureOnTheSubmodule()
    {
        using var scenario = FetchScenario.Create();
        scenario.RemoveRemote("lib");
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh(fetchRemotes: true);

        var library = Submodule(repository, "lib");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.RefreshError, Does.StartWith("Fetch failed: "));
            Assert.That(library.LastFetchTime, Is.Null);
            Assert.That(library.HasStatusError, Is.False);
            Assert.That(repository.RefreshError, Is.Null);
        }
    }

    [Test]
    public void Refresh_WithUnreachableRemote_RecordsTheFailureAndKeepsItUntilAFetchSucceeds()
    {
        using var scenario = FetchScenario.Create();
        TempRepoFixture.RunGit(scenario.Superproject, "remote", "add", "broken", "missing.git");
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh(fetchRemotes: true);
        var afterFetch = repository.RefreshError;
        repository.Refresh();
        var afterPlainRefresh = repository.RefreshError;
        TempRepoFixture.RunGit(scenario.Superproject, "remote", "remove", "broken");
        repository.Refresh(fetchRemotes: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterFetch, Does.StartWith("Fetch failed: "));
            Assert.That(afterPlainRefresh, Is.EqualTo(afterFetch));
            Assert.That(repository.RefreshError, Is.Null);
        }
    }

    [Test]
    public void Refresh_DirtySubmoduleWhoseFetchFails_StillCountsAsAParentChange()
    {
        using var scenario = FetchScenario.Create();
        scenario.RemoveRemote("lib");
        File.WriteAllText(Path.Combine(scenario.Submodule, "pending.txt"), "pending");
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh(fetchRemotes: true);

        Assert.That(repository.NumberOfPendingChanges, Is.EqualTo(1));
    }

    [Test]
    public void Refresh_WithFetch_ReachesLinkedWorktreeSubmodules()
    {
        using var scenario = FetchScenario.Create();
        var worktreePath = scenario.AddWorktreeWithSubmodules();
        TempRepoFixture.RunGit(Path.Combine(worktreePath, "lib"), "checkout", "-q", "main");
        scenario.Advance("lib");
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh(fetchRemotes: true);

        var worktree = repository.Worktrees!.Values.Single()!;
        Assert.That(Submodule(worktree, "lib").BehindRemoteCount, Is.EqualTo(1));
    }

    [Test]
    public void Refresh_WithoutFetch_DatesTheEntryFromGitsFetchRecord()
    {
        using var scenario = FetchScenario.Create();
        TempRepoFixture.RunGit(scenario.Superproject, "fetch", "-q", "origin");
        var fetchedAt = FixedTime.Offset.AddDays(-40);
        File.SetLastWriteTimeUtc(Path.Combine(scenario.Superproject, ".git", "FETCH_HEAD"), fetchedAt.UtcDateTime);
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh();

        Assert.That(repository.LastFetchTime, Is.EqualTo(fetchedAt));
    }

    [Test]
    public void Refresh_AfterGitTruncatedTheFetchRecord_LeavesTheFetchTimeUnknown()
    {
        using var scenario = FetchScenario.Create();
        scenario.RemoveRemote("super");
        var repository = new GitWizardRepository(scenario.Superproject);
        repository.Refresh(fetchRemotes: true);
        var cliRunWithoutFetch = new GitWizardRepository(scenario.Superproject);

        cliRunWithoutFetch.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(scenario.Superproject, ".git", "FETCH_HEAD")), Is.True);
            Assert.That(cliRunWithoutFetch.LastFetchTime, Is.Null);
        }
    }

    [Test]
    public void Refresh_LinkedWorktree_IsDatedByAFetchRunInTheMainCheckout()
    {
        using var scenario = FetchScenario.Create();
        var worktreePath = scenario.AddWorktreeWithSubmodules();
        var clock = new FakeTimeProvider(FixedTime.Offset);
        TempRepoFixture.RunGit(scenario.Superproject, "fetch", "-q", "origin");
        File.SetLastWriteTimeUtc(Path.Combine(scenario.Superproject, ".git", "FETCH_HEAD"), clock.GetUtcNow().UtcDateTime);
        var worktree = new GitWizardRepository(worktreePath) { RefreshClock = clock };

        worktree.Refresh();

        Assert.That(worktree.LastFetchTime, Is.EqualTo(clock.GetUtcNow()));
    }
}
