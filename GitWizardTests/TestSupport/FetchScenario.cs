using LibGit2Sharp;

namespace GitWizardTests.TestSupport;

/// <summary>
/// A superproject with its own origin and one initialized submodule, <c>lib</c>, which in turn can
/// hold a nested submodule. Remotes are bare local repositories. Advancing a remote leaves every
/// checkout untouched, so only a fetch inside that checkout can see the new commit.
/// </summary>
sealed class FetchScenario : IDisposable
{
    readonly TempDirectory _directory = new("gw-fetch-");
    int _commitCount;

    public string Superproject => Path.Combine(_directory.Path, "super");
    public string Submodule => Path.Combine(Superproject, "lib");
    public string NestedSubmodule => Path.Combine(Submodule, "inner");

    FetchScenario() { }

    public static FetchScenario Create(bool nested = false)
    {
        var scenario = new FetchScenario();
        try
        {
            scenario.Build(nested);
            return scenario;
        }
        catch
        {
            scenario.Dispose();
            throw;
        }
    }

    void Build(bool nested)
    {
        CreateRemoteWithSeed("lib");
        if (nested)
        {
            CreateRemoteWithSeed("inner");
            var librarySeed = SeedPath("lib");
            Git(librarySeed, "submodule", "add", RemoteUrl("inner"), "inner");
            Commit(librarySeed, "pin inner");
            Git(librarySeed, "push", "-q", "origin", "HEAD:main");
        }

        CreateRemoteWithSeed("super");
        Git(_directory.Path, "clone", "-q", RemoteUrl("super"), Superproject);
        Git(Superproject, "submodule", "add", RemoteUrl("lib"), "lib");
        Git(Superproject, "submodule", "update", "--init", "--recursive");
        Commit(Superproject, "pin lib");
        Git(Superproject, "push", "-q", "origin", "HEAD:main");
    }

    /// <summary>Push one new commit to the named remote ("super", "lib" or "inner") from its seed clone.</summary>
    public void Advance(string remoteName)
    {
        var seed = SeedPath(remoteName);
        Git(seed, "pull", "-q", "origin", "main");
        Commit(seed, $"advance {_commitCount++}");
        Git(seed, "push", "-q", "origin", "HEAD:main");
    }

    /// <summary>
    /// Advance lib and pin the superproject to the new tip with the submodule detached there, which
    /// leaves the submodule's local main older than the pointer. Everything is pushed.
    /// </summary>
    public void PinSubmoduleToRemoteTip()
    {
        Advance("lib");
        Git(Submodule, "fetch", "-q");
        Git(Submodule, "checkout", "-q", "--detach", "origin/main");
        Git(Superproject, "add", "lib");
        Commit(Superproject, "move the lib pointer");
        Git(Superproject, "push", "-q", "origin", "HEAD:main");
    }

    /// <summary>Delete the named remote, so every later fetch from it fails.</summary>
    public void RemoveRemote(string remoteName) => TempDirectory.DeleteTree(RemotePath(remoteName));

    /// <summary>Add a linked worktree of the superproject with its submodules initialized.</summary>
    public string AddWorktreeWithSubmodules()
    {
        var worktree = Path.Combine(_directory.Path, "worktree");
        Git(Superproject, "worktree", "add", "-q", "-b", "feature", worktree);
        Git(worktree, "submodule", "update", "--init", "--recursive");
        return worktree;
    }

    /// <summary>Push one commit on a new "feature" branch, then leave HEAD detached on it with no local branch.</summary>
    public static void PushFeatureAndDetach(string checkout)
    {
        Git(checkout, "checkout", "-q", "-b", "feature");
        Commit(checkout, "feature work");
        Git(checkout, "push", "-q", "origin", "feature");
        Git(checkout, "checkout", "-q", "--detach");
        Git(checkout, "branch", "-q", "-D", "feature");
    }

    /// <summary>Delete a branch in the named remote, as a forge does; no clone is told.</summary>
    public void DeleteRemoteBranch(string remoteName, string branch) =>
        Git(RemotePath(remoteName), "branch", "-q", "-D", branch);

    /// <summary>Rename the named remote's default branch, as a forge does.</summary>
    public void RenameRemoteDefault(string remoteName, string from, string to) =>
        Git(RemotePath(remoteName), "branch", "-q", "-m", from, to);

    public static bool HasRef(string checkout, string canonicalName)
    {
        using var repository = new Repository(checkout);
        return repository.Refs[canonicalName] != null;
    }

    string RemotePath(string name) => Path.Combine(_directory.Path, $"remote-{name}.git");

    string RemoteUrl(string name) => RemotePath(name).Replace('\\', '/');

    string SeedPath(string name) => Path.Combine(_directory.Path, $"seed-{name}");

    void CreateRemoteWithSeed(string name)
    {
        Git(_directory.Path, "init", "-q", "--bare", "-b", "main", RemotePath(name));
        Git(_directory.Path, "init", "-q", "-b", "main", SeedPath(name));
        Git(SeedPath(name), "remote", "add", "origin", RemoteUrl(name));
        Commit(SeedPath(name), "initial");
        Git(SeedPath(name), "push", "-q", "origin", "HEAD:main");
    }

    static void Commit(string repositoryPath, string message) =>
        Git(repositoryPath, "commit", "-q", "--allow-empty", "-m", message);

    static void Git(string workingDirectory, params string[] arguments) =>
        TempRepoFixture.RunGit(workingDirectory,
        [
            "-c", "protocol.file.allow=always", "-c", "user.email=test@example.com", "-c", "user.name=Test",
            "-c", "commit.gpgsign=false", .. arguments
        ]);

    public void Dispose() => _directory.Dispose();
}
