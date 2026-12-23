using System.Text.Json;
using GitWizard;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

namespace GitWizardTests;

/// <summary>
/// The group keys a repository row files under and the rename correlation the refresh uses to
/// recognise a moved clone, for the shapes the grouping tests in <c>MainViewModelGroupingTests</c> do not reach.
/// </summary>
[TestFixture]
public class RepositoryGroupKeysTests
{
    static RepositoryNodeViewModel Node(string workingDirectory, params string[] remoteUrls)
    {
        var repository = new GitWizardRepository(workingDirectory);
        repository.RefreshRemoteUrls(remoteUrls);
        return new RepositoryNodeViewModel(repository);
    }

    [Test]
    public void GetGroupKeys_DriveModeWithoutAWorkingDirectory_FilesUnderUnknown()
    {
        Assert.That(RepositoryGroupKeys.GetGroupKeys(Node(string.Empty), GroupMode.Drive), Is.EqualTo(["(unknown)"]));
    }

    [Test]
    public void GetGroupKeys_NoGrouping_FilesUnderUnknown()
    {
        Assert.That(RepositoryGroupKeys.GetGroupKeys(Node("C:/repos/a"), GroupMode.None), Is.EqualTo(["(unknown)"]));
    }

    [Test]
    public void GetGroupKeys_RemoteModeWithoutRemotes_FilesUnderNoRemote()
    {
        Assert.That(RepositoryGroupKeys.GetGroupKeys(Node("C:/repos/a"), GroupMode.RemoteUrl), Is.EqualTo(["(no remote)"]));
    }

    [Test]
    public void GetGroupKeys_RemoteModeWithSeveralRemotes_FilesUnderEachDistinctNormalizedUrl()
    {
        var keys = RepositoryGroupKeys.GetGroupKeys(
            Node("C:/repos/a", "https://github.com/user/repo.git", "git@github.com:User/Repo", "https://gitea.example/user/repo"),
            GroupMode.RemoteUrl);

        Assert.That(keys, Is.EqualTo(["github.com/user/repo", "gitea.example/user/repo"]));
    }

    [Test]
    public void NormalizeRemoteUrl_ScpStyleUrlWithoutAPath_IsOnlyLowerCased()
    {
        Assert.That(RepositoryGroupKeys.NormalizeRemoteUrl("git@Host"), Is.EqualTo("git@host"));
    }

    [Test]
    public void FindRenamedRepo_ReturnsTheOtherCloneSharingARemote()
    {
        var errored = new GitWizardRepository("C:/old/name");
        errored.RefreshRemoteUrls([RemoteUrlDisplay.InvalidRemoteUrl, "https://github.com/user/repo.git"]);
        var healthy = new Dictionary<string, GitWizardRepository>
        {
            ["C:/old/name"] = errored,
            ["C:/other/unrelated"] = Node("C:/other/unrelated", "https://github.com/user/different").Repository,
            ["C:/new/name"] = Node("C:/new/name", "git@github.com:user/repo").Repository
        };

        Assert.That(RepositoryGroupKeys.FindRenamedRepo(errored, "C:/old/name", healthy), Is.EqualTo("C:/new/name"));
    }

    [Test]
    public void FindRenamedRepo_WithoutARemoteOrAMatch_ReturnsNull()
    {
        var withoutRemote = new GitWizardRepository("C:/old/name");
        var withRemote = new GitWizardRepository("C:/old/name");
        withRemote.RefreshRemoteUrls(["https://github.com/user/repo"]);
        var healthy = new Dictionary<string, GitWizardRepository>
        {
            ["C:/other"] = Node("C:/other", "https://github.com/user/different").Repository
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(RepositoryGroupKeys.FindRenamedRepo(withoutRemote, "C:/old/name", healthy), Is.Null);
            Assert.That(RepositoryGroupKeys.FindRenamedRepo(withRemote, "C:/old/name", healthy), Is.Null);
        }
    }

    [Test]
    public void FindRenamedRepo_TwoInvalidRemotes_ReturnsNull_Issue642()
    {
        var errored = Node("C:/old/name", "https://user:one@host-a:invalid/x").Repository;
        var healthy = new Dictionary<string, GitWizardRepository>
        {
            ["C:/new/name"] = Node("C:/new/name", "https://user:two@host-b:invalid/y").Repository
        };

        Assert.That(RepositoryGroupKeys.FindRenamedRepo(errored, "C:/old/name", healthy), Is.Null);
    }

    [TestCase("bob", "/~/../shared/repo.git", null)]
    [TestCase("Alice", "/~/../shared/repo.git", null)]
    [TestCase("alice", "/~/../shared/repo.git", "new")]
    [TestCase("alice", "/shared/repo.git", null)]
    public void FindRenamedRepo_SshRequiresSameAccountAndPath(string newAccount, string remotePath, string? expectedPath)
    {
        var oldRepository = Node("old", "ssh://alice:first@host/~/../shared/repo.git").Repository;
        var candidate = Node("new", $"ssh://{newAccount}:second@host{remotePath}").Repository;
        var healthy = new Dictionary<string, GitWizardRepository> { ["new"] = candidate };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(candidate.RemoteUrls, Is.EqualTo(oldRepository.RemoteUrls));
            Assert.That(JsonSerializer.Serialize(oldRepository), Does.Not.Contain("alice").And.Not.Contain("first")
                .And.Not.Contain(nameof(GitWizardRepository.RenameRemotes)));
            Assert.That(RepositoryGroupKeys.FindRenamedRepo(oldRepository, "old", healthy), Is.EqualTo(expectedPath));
        }
    }

    [Test]
    public void FindRenamedRepo_WhileTheOldDirectoryStillExists_ReturnsNull_Issue1236()
    {
        using var first = CreateClone();
        using var second = CreateClone();

        Assert.That(FindRenamed(first.Path, second.Path), Is.Null);
    }

    [Test]
    public void FindRenamedRepo_CaseOnlyRename_MatchesOnlyTheSpellingOnDisk_Issue1236()
    {
        using var clone = CreateClone();
        using var sibling = CreateClone();
        var currentPath = clone.Path;
        var staleSpelling = Path.Combine(Path.GetDirectoryName(currentPath)!, Path.GetFileName(currentPath).ToUpperInvariant());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FindRenamed(staleSpelling, currentPath), Is.EqualTo(currentPath));
            Assert.That(FindRenamed(currentPath, staleSpelling), Is.Null);
            // An old spelling that still resolves must not pair with a different clone.
            Assert.That(FindRenamed(staleSpelling, sibling.Path),
                Is.EqualTo(OperatingSystem.IsLinux() ? sibling.Path : null));
        }
    }

    [Test]
    public void FindRenamedRepo_AfterTheDirectoryMoves_ReturnsTheNewPath()
    {
        using var parent = new TempDirectory("gw-renamed-");
        using var clone = CreateClone();
        var oldPath = clone.Path;
        var newPath = Path.Combine(parent.Path, "new-name");
        Directory.Move(oldPath, newPath);

        Assert.That(FindRenamed(oldPath, newPath), Is.EqualTo(newPath));
    }

    [Test]
    public void FindRenamedRepo_AfterAWorktreeMoves_ReturnsAPathOnlyForTheVacatedDirectory()
    {
        using var parent = new TempDirectory("gw-renamed-");
        using var clone = CreateClone();
        var oldPath = clone.AddWorktree("feature");
        var newPath = Path.Combine(parent.Path, "moved-worktree");
        TempRepoFixture.RunGit(clone.Path, "worktree", "move", oldPath, newPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FindRenamed(oldPath, newPath), Is.EqualTo(newPath));
            Assert.That(FindRenamed(clone.Path, newPath), Is.Null);
        }
    }

    const string SharedRemote = "https://github.com/user/repo.git";

    static TempRepoFixture CreateClone()
    {
        var fixture = TempRepoFixture.CreateWithInitialCommit();
        TempRepoFixture.RunGit(fixture.Path, "remote", "add", "origin", SharedRemote);
        return fixture;
    }

    static string? FindRenamed(string erroredPath, string healthyPath) =>
        RepositoryGroupKeys.FindRenamedRepo(Node(erroredPath, SharedRemote).Repository, erroredPath,
            new Dictionary<string, GitWizardRepository> { [healthyPath] = Node(healthyPath, SharedRemote).Repository });
}
