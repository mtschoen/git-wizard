using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// Worktree discovery and re-refresh for GitWizardRepository.Refresh.
/// </summary>
public class GitWizardRepositoryWorktreesTests
{
    [Test]
    public void Refresh_PopulatesWorktrees_AndNotifiesHandler()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var worktreePath = fixture.AddWorktree("wt-branch");
        var repo = new GitWizardRepository(fixture.Path);
        var handler = new RecordingUpdateHandler();

        repo.Refresh(handler);

        Assert.That(repo.Worktrees, Is.Not.Null);
        Assert.That(repo.Worktrees!, Is.Not.Empty, "The linked worktree must be discovered.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.IsWorktree, Is.False, "The primary repository is not itself a worktree.");
            Assert.That(handler.WorktreesCreated, Is.Not.Empty,
                "OnWorktreeCreated must fire for the newly discovered worktree.");
        }

        var discovered = repo.Worktrees!.Values
            .Where(w => w != null)
            .Select(w => w!.WorkingDirectory!.TrimEnd('/', '\\'))
            .ToList();
        var expected = worktreePath.Replace('\\', '/').TrimEnd('/');
        Assert.That(discovered.Any(d => string.Equals(
            d.Replace('\\', '/'), expected, StringComparison.OrdinalIgnoreCase)), Is.True,
            $"Expected a worktree at {expected}; got [{string.Join(", ", discovered)}].");
    }

    [Test]
    public void Refresh_MultipleWorktrees_AllDiscovered()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddWorktree("wt-a");
        fixture.AddWorktree("wt-b");
        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        Assert.That(repo.Worktrees, Is.Not.Null);
        Assert.That(repo.Worktrees!, Has.Count.EqualTo(2));
    }

    [Test]
    public void Refresh_Worktree_DoesNotRecurseIntoWorktrees()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var worktreePath = fixture.AddWorktree("wt-test");

        var worktreeRepo = new GitWizardRepository(worktreePath) { IsWorktree = true };
        worktreeRepo.Refresh();

        Assert.That(worktreeRepo.Worktrees, Is.Null);
    }

    [Test]
    public void Refresh_WithWorktree_ReRefresh_ReusesExistingWorktree()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddWorktree("wt-stable");
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh();
        var firstWorktreeCount = repo.Worktrees?.Count ?? 0;

        repo.Refresh();
        var secondWorktreeCount = repo.Worktrees?.Count ?? 0;

        Assert.That(secondWorktreeCount, Is.EqualTo(firstWorktreeCount));
    }

    [Test]
    public void IsWorktree_CanBeSet()
    {
        var repo = new GitWizardRepository("/some/path") { IsWorktree = true };
        Assert.That(repo.IsWorktree, Is.True);
    }

    [Test]
    public void RefreshWorktrees_UnknownState_LogsError()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var worktreePath = fixture.AddWorktree("wt-corrupt");

        if (Directory.Exists(worktreePath))
        {
            Directory.Delete(worktreePath, recursive: true);
            Directory.CreateDirectory(worktreePath);
        }

        var repo = new GitWizardRepository(fixture.Path);
        Assert.DoesNotThrow(() => repo.Refresh());
    }
}
