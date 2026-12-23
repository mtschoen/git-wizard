using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>Where a behind-upstream submodule's own default branch sits.</summary>
enum LocalDefaultBranch
{
    AtPointer = 0,
    OlderThanPointer = 1,
    Missing = 2,
}

/// <summary>Submodule scenarios for <see cref="TempRepoFixture"/>.</summary>
sealed partial class TempRepoFixture
{
    /// <summary>
    /// Commit a <c>.gitmodules</c> entry pointing at <paramref name="path"/> WITHOUT
    /// adding a matching gitlink to the index. The superproject then declares a
    /// submodule that has no index entry - modelling the "declared in .gitmodules
    /// but missing from the index" health issue (e.g. a submodule removed with a
    /// plain <c>rm -r</c> instead of <c>git submodule deinit</c>).
    /// </summary>
    public void AddOrphanedGitmodulesEntry(string name, string path)
    {
        var gitmodulesPath = System.IO.Path.Combine(Path, ".gitmodules");
        WriteText(gitmodulesPath,
            $"[submodule \"{name}\"]\n\tpath = {path}\n\turl = https://example.com/{name}.git\n");
        using var repository = new Repository(Path);
        Commands.Stage(repository, ".gitmodules");
        repository.Commit($"declare submodule {name}", Author, Author);
    }

    /// <summary>
    /// Add a real, checked-out submodule at <paramref name="path"/> (cloned from a
    /// throwaway upstream repo) and commit the gitlink. Returns the absolute path to
    /// the submodule's working directory.
    /// </summary>
    public string AddInitializedSubmodule(string path)
    {
        var upstream = CreateUpstreamRepo();
        // LibGit2Sharp does not expose submodule add; Git creates the real gitlink and checkout.
        RunGit(Path, "-c", "protocol.file.allow=always", "-c", "user.email=test@example.com",
            "-c", "user.name=Test", "submodule", "add", upstream, path);
        using (var repository = new Repository(Path))
        {
            repository.Commit($"add submodule {path}", Author, Author);
        }

        return System.IO.Path.Combine(Path, path);
    }

    /// <summary>
    /// Add a submodule then deinitialize it, leaving the gitlink in the index and the
    /// entry in .gitmodules but no working-tree checkout - the state of a superproject
    /// cloned without <c>--recursive</c>.
    /// </summary>
    public void AddUninitializedSubmodule(string path)
    {
        AddInitializedSubmodule(path);
        DeinitializeSubmodule(path);
    }

    /// <summary>
    /// Deinitialize an existing submodule checkout, leaving the gitlink in the index
    /// and the entry in <c>.gitmodules</c> without a working-tree checkout.
    /// </summary>
    public void DeinitializeSubmodule(string path) =>
        RunGit(Path, "submodule", "deinit", "-f", path);

    /// <summary>
    /// Add a submodule, then advance the submodule's own HEAD with a fresh commit
    /// WITHOUT updating the superproject's gitlink - so the checked-out commit no
    /// longer matches the ref the superproject records.
    /// </summary>
    public void AddSubmoduleAtWrongRef(string path)
    {
        AddInitializedSubmodule(path);
        AdvanceSubmoduleCommit(path);
    }

    /// <summary>
    /// Advance an existing submodule's own HEAD with a fresh commit without updating
    /// the superproject's gitlink.
    /// </summary>
    public void AdvanceSubmoduleCommit(string path)
    {
        var submoduleDirectory = System.IO.Path.Combine(Path, path);
        WriteText(System.IO.Path.Combine(submoduleDirectory, "drift.txt"), Guid.NewGuid().ToString());
        StageAndCommit(submoduleDirectory, "drift.txt", "drift");
    }

    /// <summary>
    /// Add a submodule whose recorded gitlink is <paramref name="commitsBehind"/> commits behind
    /// the default branch of its real upstream repository, as the fetched remote-tracking refs have
    /// it, with the checkout detached at the gitlink (git-wizard#80, #1228). The extra commits are
    /// made in the upstream and fetched; none exist only in the submodule.
    /// <paramref name="localDefaultBranch"/> chooses where the submodule's own default branch sits.
    /// <paramref name="remoteName"/> other than "origin" renames the clone's remote. Returns the
    /// submodule's working directory.
    /// </summary>
    public string AddSubmoduleBehindUpstream(string path, int commitsBehind = 3, string remoteName = "origin",
        LocalDefaultBranch localDefaultBranch = LocalDefaultBranch.AtPointer)
    {
        var upstream = CreateUpstreamRepo();
        var submoduleDirectory = System.IO.Path.Combine(Path, path);
        RunGit(Path, "-c", "protocol.file.allow=always", "clone", upstream, submoduleDirectory);
        if (remoteName != "origin")
        {
            RunGit(submoduleDirectory, "remote", "rename", "origin", remoteName);
        }

        // The default branch name tracks init.defaultBranch ("main" or "master").
        string defaultBranchName;
        using (var upstreamRepository = new Repository(upstream))
        {
            defaultBranchName = upstreamRepository.Head.FriendlyName;
        }

        // Matches what 'git submodule add' would write.
        var name = System.IO.Path.GetFileName(path);
        WriteText(System.IO.Path.Combine(Path, ".gitmodules"),
            $"[submodule \"{name}\"]\n\tpath = {path}\n\turl = {upstream}\n");
        StageAndCommit(Path, ".gitmodules", $"add .gitmodules for {path}");

        if (localDefaultBranch == LocalDefaultBranch.OlderThanPointer)
        {
            // The pointer moves past the clone's local default branch, as 'git submodule update' leaves it.
            AdvanceUpstream(upstream, "pointer", 1);
            RunGit(submoduleDirectory, "fetch", "-q", remoteName);
        }

        string pointerSha;
        using (var upstreamRepository = new Repository(upstream))
        {
            pointerSha = upstreamRepository.Head.Tip!.Sha;
        }

        RunGit(submoduleDirectory, "-c", "advice.detachedHead=false", "checkout", "--detach", pointerSha);
        if (localDefaultBranch == LocalDefaultBranch.Missing)
        {
            RunGit(submoduleDirectory, "branch", "-q", "-D", defaultBranchName);
        }

        RunGit(Path, "update-index", "--add", "--cacheinfo", $"160000,{pointerSha},{path}");
        using (var repository = new Repository(Path))
        {
            repository.Commit($"add submodule {path}", Author, Author);
        }

        AdvanceUpstream(upstream, "upstream", commitsBehind);
        RunGit(submoduleDirectory, "fetch", "-q", remoteName);
        return submoduleDirectory;
    }

    static void AdvanceUpstream(string upstream, string prefix, int commits)
    {
        for (var index = 0; index < commits; index++)
        {
            var fileName = $"{prefix}-{index}.txt";
            WriteText(System.IO.Path.Combine(upstream, fileName), Guid.NewGuid().ToString());
            StageAndCommit(upstream, fileName, $"{prefix} commit {index}");
        }
    }

    /// <summary>
    /// Stage a gitlink at <paramref name="path"/> (pointing at the current HEAD) and
    /// commit it WITHOUT a matching .gitmodules entry - an index that records a
    /// submodule the .gitmodules file knows nothing about.
    /// </summary>
    public void AddGitlinkWithoutGitmodules(string path)
    {
        string sha;
        using (var repository = new Repository(Path))
        {
            sha = repository.Head.Tip!.Sha;
        }

        RunGit(Path, "update-index", "--add", "--cacheinfo", $"160000,{sha},{path}");
        using var parent = new Repository(Path);
        parent.Commit($"orphan gitlink {path}", Author, Author);
    }
}
