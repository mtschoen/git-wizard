using GitWizard;

namespace GitWizardTests;

/// <summary>
/// Separate from <see cref="GitWizardRepositoryWorktreesTests"/> because it changes the process current directory.
/// </summary>
[NonParallelizable]
[Platform("Win")]
[Category("OsSpecific")]
public class GitWizardRepositoryWorktreesCurrentDirectoryTests
{
    string _previousCurrentDirectory = null!;

    [SetUp]
    public void SetUp() => _previousCurrentDirectory = Directory.GetCurrentDirectory();

    [TearDown]
    public void TearDown() => Directory.SetCurrentDirectory(_previousCurrentDirectory);

    [Test]
    public void Refresh_BackslashGitDirectoryRegistration_ListsTheWorktreeAndNotTheCurrentDirectory()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        // A repository, so that a path resolved against the current directory passes as a worktree.
        using var unrelated = TempRepoFixture.CreateWithInitialCommit();
        var worktreePath = AddWorktreeRegisteredWithBackslashes(fixture);
        Directory.SetCurrentDirectory(unrelated.Path);
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh();

        Assert.That(repo.Worktrees?.Keys, Is.EqualTo([SearchPaths.ResolveOnDiskPath(worktreePath)]),
            repo.RefreshError);
    }

    [Test]
    public void ExpandAllClonePaths_BackslashGitDirectoryRegistration_ListsTheWorktreeAndNotTheCurrentDirectory()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var unrelated = TempRepoFixture.CreateWithInitialCommit();
        var worktreePath = AddWorktreeRegisteredWithBackslashes(fixture);
        Directory.SetCurrentDirectory(unrelated.Path);

        var clones = RepositoryInventory.ExpandAllClonePaths([fixture.Path]);

        Assert.That(clones, Is.EquivalentTo(
            new[] { fixture.Path, worktreePath }.Select(SearchPaths.ResolveOnDiskPath)));
    }

    // Git writes forward slashes in this file; a hand edit or another tool may write native separators.
    static string AddWorktreeRegisteredWithBackslashes(TempRepoFixture fixture)
    {
        var worktreePath = fixture.AddWorktree("wt-backslash");
        File.WriteAllText(Path.Combine(fixture.Path, ".git", "worktrees", "wt-backslash", "gitdir"),
            Path.Combine(worktreePath, ".git").Replace('/', '\\') + "\n");
        return worktreePath;
    }
}
