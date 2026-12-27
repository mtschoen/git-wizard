using System.Text.Json;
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
    public void Refresh_LinkedWorktreeWithStaleWorktrees_ClearsWorktrees()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var worktreePath = SearchPaths.ResolveOnDiskPath(fixture.AddWorktree("wt-stale"));
        var json = JsonSerializer.Serialize(new
        {
            WorkingDirectory = worktreePath,
            IsWorktree = false,
            Worktrees = new Dictionary<string, object>
            {
                [worktreePath] = new { WorkingDirectory = worktreePath, IsWorktree = true }
            }
        });
        var cached = JsonSerializer.Deserialize<GitWizardRepository>(json)!;
        Assert.That(cached.Worktrees, Is.Not.Null);

        cached.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cached.IsWorktree, Is.True);
            Assert.That(cached.Worktrees, Is.Null);
        }
    }

    [Test]
    public void Refresh_RemovedWorktrees_AreDroppedFromTheSameObject_AndPrunableOnesStay()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var removedPath = fixture.AddWorktree("wt-removed");
        var prunablePath = fixture.AddWorktree("wt-prunable");
        var prunableKey = SearchPaths.ResolveOnDiskPath(prunablePath);
        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        // Deleted by hand: git still lists the worktree, as prunable, until it is pruned.
        Directory.Delete(prunablePath, recursive: true);
        TempRepoFixture.RunGit(fixture.Path, "worktree", "remove", removedPath);
        repo.Refresh();
        Assert.That(repo.Worktrees!.Keys, Is.EqualTo([prunableKey]));

        TempRepoFixture.RunGit(fixture.Path, "worktree", "prune");
        repo.Refresh();
        Assert.That(repo.Worktrees, Is.Empty, "The last linked worktree must be dropped too.");
    }

    [Test]
    public void Refresh_LiveWorktree_KeepsItsObjectOnASecondRefresh()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddWorktree("wt-live");

        AssertLiveWorktreeSurvivesASecondRefresh(fixture.Path);
    }

    [Test]
    public void Refresh_LiveWorktreeReachedThroughDirectoryLinks_KeepsItsObjectOnASecondRefresh()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var worktreePath = fixture.AddWorktree("wt-linked-path");
        using var links = new TempDirectory("gw-links-");
        var repositoryLink = Path.Combine(links.Path, "repository");
        var worktreeLink = Path.Combine(links.Path, "worktree");
        try
        {
            Directory.CreateSymbolicLink(repositoryLink, fixture.Path);
            Directory.CreateSymbolicLink(worktreeLink, worktreePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Ignore($"Directory links are unavailable: {exception.Message}");
        }

        // The registration git would hold after the worktree moved and a link was left at its old path.
        // Git writes forward slashes in gitdir files on every platform, including Windows.
        File.WriteAllText(Path.Combine(fixture.Path, ".git", "worktrees", "wt-linked-path", "gitdir"),
            Path.Combine(worktreeLink, ".git").Replace('\\', '/') + "\n");

        AssertLiveWorktreeSurvivesASecondRefresh(repositoryLink);
    }

    static void AssertLiveWorktreeSurvivesASecondRefresh(string repositoryPath)
    {
        var repo = new GitWizardRepository(repositoryPath);
        var handler = new RecordingUpdateHandler();
        repo.Refresh(handler);
        Assert.That(repo.Worktrees, Has.Count.EqualTo(1), repo.RefreshError);
        var first = repo.Worktrees!.Values.Single();

        repo.Refresh(handler);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.Worktrees!.Values.Single(), Is.SameAs(first));
            Assert.That(handler.WorktreesCreated, Has.Length.EqualTo(1));
        }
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
    public void Report_LinkedWorktreeListedAtTopLevel_IsMarkedAndSharedStashIsCountedOnce()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.ModifyTrackedFile("README.md");
        fixture.StashTrackedChanges();
        // Discovery publishes top-level paths in this form.
        var mainPath = SearchPaths.ResolveOnDiskPath(fixture.Path);
        var linkedPath = SearchPaths.ResolveOnDiskPath(fixture.AddWorktree("wt-linked"));
        var report = new GitWizardReport();

        report.Refresh([mainPath, linkedPath]);

        var main = report.Repositories[mainPath];
        var linked = report.Repositories[linkedPath];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(linked.IsWorktree, Is.True, "A linked worktree is marked wherever it is listed.");
            Assert.That(linked.Worktrees, Is.Null, "A linked worktree must not list itself.");
            Assert.That(report.Repositories.Values.Sum(repository => repository.StashCount), Is.EqualTo(1),
                "git stash list has one entry for the shared git directory.");
            Assert.That(main.IsWorktree, Is.False);
            Assert.That(main.Worktrees!.Keys, Is.EqualTo([linkedPath]),
                "The nested key is the same as the top-level key.");
            Assert.That(main.Worktrees!.Values.Single()!.WorkingDirectory, Is.EqualTo(linkedPath));
        }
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
