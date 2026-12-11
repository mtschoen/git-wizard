using System.Diagnostics;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// Throwaway git repository in a temp directory. Disposing deletes it. Used
/// by tests that need to control pending-changes and unpushed-commit state
/// without depending on the running checkout.
/// </summary>
sealed class TempRepoFixture : IDisposable
{
    readonly TempDirectory _directory;

    public string Path => _directory.Path;

    static readonly Signature Author = new("Test", "test@example.com", FixedTime.Offset);

    // Temp directories (upstream submodule sources) created alongside this fixture
    // that must also be deleted on dispose.
    readonly List<TempDirectory> _extraCleanupDirs = [];
    bool _disposed;

    TempRepoFixture(TempDirectory directory)
    {
        _directory = directory;
    }

    /// <summary>
    /// Copy this repository's working tree and <c>.git</c> directory into a fresh
    /// <see cref="TempDirectory"/> without invoking <c>git</c>. Intended for per-class
    /// templates (including initialized submodules with relative <c>.git</c> and
    /// <c>core.worktree</c> links) whose read-only upstream directories remain owned by
    /// the template until it is disposed. Copies must not push to or mutate those
    /// upstreams, and this helper is not for linked worktrees or bare origin remotes
    /// with absolute back-references.
    /// </summary>
    public TempRepoFixture Copy()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var destination = new TempDirectory();
        try
        {
            CopyTree(Path, destination.Path);
            return new TempRepoFixture(destination);
        }
        catch
        {
            destination.Dispose();
            throw;
        }
    }

    static void CopyTree(string sourceRoot, string destinationRoot)
    {
        if ((File.GetAttributes(sourceRoot) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                $"Cannot copy reparse point '{sourceRoot}' while cloning template repository.");
        }

        var pending = new Stack<(string Source, string Destination)>();
        pending.Push((sourceRoot, destinationRoot));
        while (pending.Count > 0)
        {
            var (sourceDirectory, destinationDirectory) = pending.Pop();
            Directory.CreateDirectory(destinationDirectory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(
                sourceDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException(
                        $"Cannot copy reparse point '{entry}' while cloning template repository.");
                }

                var targetPath = System.IO.Path.Combine(
                    destinationDirectory, System.IO.Path.GetFileName(entry));
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push((entry, targetPath));
                }
                else
                {
                    File.Copy(entry, targetPath);
                }
            }
        }
    }

    static void WriteText(string path, string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        using var handle = File.OpenHandle(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        RandomAccess.Write(handle, bytes, 0);
    }

    /// <summary>
    /// Create a throwaway repository with a single initial commit (a staged README.md).
    /// </summary>
    /// <param name="commitTime">
    /// Optional author/committer timestamp for the initial commit. Pass a past value to model a
    /// stale repository (e.g. <c>DateTimeOffset.Now.AddDays(-60)</c>) without poking the
    /// computed <c>DaysSinceLastCommit</c> via reflection. Defaults to "now".
    /// </param>
    public static TempRepoFixture CreateWithInitialCommit(DateTimeOffset? commitTime = null)
    {
        var directory = new TempDirectory();
        try
        {
            var path = directory.Path;
            Repository.Init(path);

            var signature = commitTime is { } when
                ? new Signature("Test", "test@example.com", when)
                : Author;

            using (var repository = new Repository(path))
            {
                var readmePath = System.IO.Path.Combine(path, "README.md");
                WriteText(readmePath, "initial");
                Commands.Stage(repository, "README.md");
                repository.Commit("initial", signature, signature);
            }

            return new TempRepoFixture(directory);
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    public void AppendCommit(string fileName)
    {
        var filePath = System.IO.Path.Combine(Path, fileName);
        WriteText(filePath, Guid.NewGuid().ToString());
        using var repository = new Repository(Path);
        Commands.Stage(repository, fileName);
        repository.Commit($"add {fileName}", Author, Author);
    }

    /// <summary>
    /// Create <paramref name="branchName"/> off the current HEAD, add one
    /// commit on it, then switch back to the original branch - leaving the new
    /// branch one commit ahead of (and unmerged into) the default.
    /// </summary>
    public void CommitOnNewBranch(string branchName, string fileName)
    {
        using var repository = new Repository(Path);
        var originalBranch = repository.Head.FriendlyName;
        var branch = repository.Branches.Add(branchName, repository.Head.Tip);
        Commands.Checkout(repository, branch);

        var filePath = System.IO.Path.Combine(Path, fileName);
        WriteText(filePath, Guid.NewGuid().ToString());
        Commands.Stage(repository, fileName);
        repository.Commit($"add {fileName}", Author, Author);

        Commands.Checkout(repository, repository.Branches[originalBranch]);
    }

    /// <summary>
    /// Create a bare "origin" remote and push the current branch to it, setting
    /// upstream tracking. After this the pushed commits live on
    /// <c>refs/remotes/origin/&lt;branch&gt;</c> and are no longer local-only -
    /// modelling the realistic case where mainline history is already on a remote.
    /// </summary>
    public void AddOriginRemoteAndPush()
    {
        var upstream = new TempDirectory("gw-origin-");
        _extraCleanupDirs.Add(upstream);
        Repository.Init(upstream.Path, isBare: true);

        using var repository = new Repository(Path);
        var branch = repository.Head;
        using var origin = repository.Network.Remotes.Add("origin", upstream.Path.Replace('\\', '/'));
        var remoteName = origin.Name;
        repository.Network.Push(origin, branch.CanonicalName, branch.CanonicalName);
        repository.Branches.Update(branch,
            update => update.Remote = remoteName,
            update => update.UpstreamBranch = branch.CanonicalName);

        using var bareRepository = new Repository(upstream.Path);
        bareRepository.Refs.UpdateTarget("HEAD", branch.CanonicalName);
    }

    /// <summary>
    /// Create a local tag at HEAD.
    /// </summary>
    public void AddTag(string tagName)
    {
        using var repository = new Repository(Path);
        repository.ApplyTag(tagName);
    }

    /// <summary>
    /// Create a local tag at HEAD and push it to origin.
    /// </summary>
    public void AddTagAndPush(string tagName)
    {
        using var repository = new Repository(Path);
        var tag = repository.ApplyTag(tagName);
        repository.Network.Push(repository.Network.Remotes["origin"], tag.CanonicalName, tag.CanonicalName);
    }

    /// <summary>
    /// Create an annotated local tag at HEAD and push it to origin.
    /// </summary>
    public void AddAnnotatedTagAndPush(string tagName, string message)
    {
        using var repository = new Repository(Path);
        var tag = repository.ApplyTag(tagName, Author, message);
        repository.Network.Push(repository.Network.Remotes["origin"], tag.CanonicalName, tag.CanonicalName);
    }

    /// <summary>
    /// Advance the "origin" remote's tracked branch independently of this repository: clone the
    /// bare origin created by <see cref="AddOriginRemoteAndPush"/> into a scratch working copy, add
    /// a commit there, and push it back. This repository's own HEAD and remote-tracking ref are
    /// left untouched - a fetch is required to observe the new commit - modelling another
    /// contributor pushing to the remote while this checkout sits still (the UniMerge-flub
    /// scenario git-wizard#78 is meant to catch).
    /// </summary>
    public void AdvanceOriginIndependently(string fileName)
    {
        string originUrl;
        using (var repository = new Repository(Path))
        {
            originUrl = repository.Network.Remotes["origin"].Url;
        }

        var scratch = new TempDirectory("gw-scratch-", create: false);
        _extraCleanupDirs.Add(scratch);
        Repository.Clone(originUrl, scratch.Path);

        WriteText(System.IO.Path.Combine(scratch.Path, fileName), Guid.NewGuid().ToString());
        StageAndCommit(scratch.Path, fileName, $"add {fileName}");
        using var clone = new Repository(scratch.Path);
        var branch = clone.Head.CanonicalName;
        clone.Network.Push(clone.Network.Remotes["origin"], branch, branch);
    }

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
    /// Add a submodule where the superproject's gitlink pointer is pinned behind the
    /// submodule's default branch by <paramref name="commitsBehind"/> commits - modelling
    /// the UniMerge-flub scenario where the submodule was updated in isolation but the
    /// superproject pointer was never advanced (git-wizard#80). <paramref name="remoteName"/>
    /// defaults to "origin"; passing a different name renames the clone's remote after
    /// checkout, exercising the "fall back to the first remote" branch in
    /// <c>CheckStaleUpstream</c> for submodules whose remote isn't named "origin".
    /// </summary>
    public void AddSubmoduleBehindUpstream(string path, int commitsBehind = 3, string remoteName = "origin")
    {
        var upstream = CreateUpstreamRepo();
        var submoduleDir = System.IO.Path.Combine(Path, path);

        // Clone the upstream so we have a working copy with origin/main.
        RunGit(Path, "-c", "protocol.file.allow=always", "clone", upstream, submoduleDir);

        if (remoteName != "origin")
        {
            RunGit(submoduleDir, "remote", "rename", "origin", remoteName);
        }

        // Create .gitmodules entry (matches what 'git submodule add' would do).
        var name = System.IO.Path.GetFileName(path);
        var gitmodulesPath = System.IO.Path.Combine(Path, ".gitmodules");
        WriteText(gitmodulesPath,
            $"[submodule \"{name}\"]\n\tpath = {path}\n\turl = {upstream}\n");
        StageAndCommit(Path, ".gitmodules", $"add .gitmodules for {path}");

        // Pin the superproject's gitlink at the initial commit (the "stale" pointer).
        // First detach HEAD at the initial commit so workdirCommit == gitlink.
        // Capture the clone's default branch name too - it tracks whatever
        // init.defaultBranch produced ("main" or "master"), not a fixed literal.
        string initialSha;
        string defaultBranchName;
        using (var upstreamRepo = new Repository(upstream))
        {
            initialSha = upstreamRepo.Head.Tip!.Sha;
            defaultBranchName = upstreamRepo.Head.FriendlyName;
        }
        RunGit(submoduleDir, "-c", "advice.detachedHead=false", "checkout", "--detach", initialSha);

        RunGit(Path, "update-index", "--add", "--cacheinfo",
            $"160000,{initialSha},{path}");
        using (var repository = new Repository(Path))
        {
            repository.Commit($"add submodule {path} (pinned at initial)", Author, Author);
        }

        // Advance the submodule's default branch beyond the gitlink.
        RunGit(submoduleDir, "checkout", defaultBranchName);
        for (var i = 0; i < commitsBehind; i++)
        {
            WriteText(System.IO.Path.Combine(submoduleDir, $"upstream-{i}.txt"), Guid.NewGuid().ToString());
            StageAndCommit(submoduleDir, $"upstream-{i}.txt", $"upstream commit {i}");
        }

        // Detach HEAD back at the gitlink commit so workdirCommit == indexCommit.
        // In the real UniMerge scenario the submodule is always on detached HEAD.
        RunGit(submoduleDir, "-c", "advice.detachedHead=false", "checkout", "--detach", initialSha);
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

    /// <summary>
    /// Detach HEAD at <paramref name="reference"/> (default current HEAD), modelling a repository
    /// checked out at a specific commit rather than on a branch. Advice output is suppressed so the
    /// detach doesn't write to stderr.
    /// </summary>
    public void DetachHead(string reference = "HEAD")
        => RunGit(Path, "-c", "advice.detachedHead=false", "checkout", "--detach", reference);

    /// <summary>
    /// Create <paramref name="name"/> at the current HEAD WITHOUT adding any commit, leaving it at
    /// exactly the default branch's tip - a "boring" branch the actionable view drops but the full
    /// inventory keeps.
    /// </summary>
    public void AddBranchAtHead(string name) => RunGit(Path, "branch", name);

    /// <summary>
    /// Merge <paramref name="name"/> into the current branch with an explicit merge commit
    /// (<c>--no-ff</c>), leaving the merged branch fully contained in - but no longer at the tip of -
    /// the default branch. The branch then reads as merged/downstream.
    /// </summary>
    public void MergeBranchNoFastForward(string name)
        => RunGit(Path, "-c", "user.email=test@example.com", "-c", "user.name=Test",
            "merge", "--no-ff", "-m", $"merge {name}", name);

    /// <summary>
    /// Stage an untracked file so the working tree reports pending changes on the next refresh.
    /// </summary>
    public void AddUntrackedFile(string fileName)
        => WriteText(System.IO.Path.Combine(Path, fileName), Guid.NewGuid().ToString());

    /// <summary>
    /// Replace a committed file's contents without staging the change.
    /// </summary>
    public void ModifyTrackedFile(string fileName)
        => WriteText(System.IO.Path.Combine(Path, fileName), Guid.NewGuid().ToString());

    /// <summary>
    /// Create and stage a new file without committing it.
    /// </summary>
    public void AddStagedFile(string fileName)
    {
        AddUntrackedFile(fileName);
        RunGit(Path, "add", fileName);
    }

    /// <summary>
    /// Stash the current tracked-tree changes.
    /// </summary>
    public void StashTrackedChanges()
        => RunGit(Path, "-c", "user.email=test@example.com", "-c", "user.name=Test",
            "stash", "push", "-m", "test stash");

    /// <summary>
    /// Add a linked worktree (on a fresh branch <paramref name="branchName"/>) in a sibling temp
    /// directory and return its absolute path. The directory is cleaned up on dispose.
    /// </summary>
    public string AddWorktree(string branchName)
    {
        var worktree = new TempDirectory("gw-wt-", create: false);
        _extraCleanupDirs.Add(worktree);
        using var repository = new Repository(Path);
        repository.Worktrees.Add(branchName, worktree.Path, isLocked: false);
        return worktree.Path;
    }

    static void StageAndCommit(string repositoryPath, string fileName, string message)
    {
        using var repository = new Repository(repositoryPath);
        Commands.Stage(repository, fileName);
        repository.Commit(message, Author, Author);
    }

    string CreateUpstreamRepo()
    {
        var upstream = new TempDirectory("gw-upstream-");
        _extraCleanupDirs.Add(upstream);
        Repository.Init(upstream.Path);
        using (var repository = new Repository(upstream.Path))
        {
            WriteText(System.IO.Path.Combine(upstream.Path, "lib.txt"), "lib");
            Commands.Stage(repository, "lib.txt");
            repository.Commit("init upstream", Author, Author);
        }

        // git wants forward slashes in the submodule URL, even on Windows.
        return upstream.Path.Replace('\\', '/');
    }

    internal static void RunGit(string workingDirectory, params string[] arguments) =>
        RunProcess("git", workingDirectory, arguments);

    /// <summary>
    /// Remove inherited <c>GIT_CONFIG_COUNT</c>, <c>GIT_CONFIG_KEY_&lt;n&gt;</c>,
    /// <c>GIT_CONFIG_VALUE_&lt;n&gt;</c> and <c>GIT_CONFIG_PARAMETERS</c> so a worker-level
    /// override such as <c>remote.origin.pushurl</c> cannot redirect fixture git processes.
    /// </summary>
    internal static void ScrubGitConfigOverrides(ProcessStartInfo startInfo)
    {
        var inherited = startInfo.Environment.Keys
            .Where(name => name is "GIT_CONFIG_COUNT" or "GIT_CONFIG_PARAMETERS"
                           || name.StartsWith("GIT_CONFIG_KEY_", StringComparison.OrdinalIgnoreCase)
                           || name.StartsWith("GIT_CONFIG_VALUE_", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var name in inherited)
        {
            startInfo.Environment.Remove(name);
        }
    }

    internal static void RunProcess(string fileName, string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        ScrubGitConfigOverrides(startInfo);

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException($"Failed to start {fileName}");
        var standardErrorBuilder = new System.Text.StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                standardErrorBuilder.AppendLine(e.Data);
            }
        };
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        ChildProcessWaits.WaitForExit(process, TestContext.CurrentContext.CancellationToken);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"{fileName} {string.Join(' ', arguments)} failed (exit {process.ExitCode}): {standardErrorBuilder}");
        }
    }

    /// <summary>
    /// Delete the repository directory immediately - e.g. to simulate an external deletion
    /// mid-test. Idempotent with <see cref="Dispose"/>, which still runs at scope end.
    /// </summary>
    public void DeleteNow()
    {
        try
        {
            TempDirectory.DeleteTree(Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; ignore if the OS is still holding locks.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _directory.Dispose();
        foreach (var directory in _extraCleanupDirs)
        {
            directory.Dispose();
        }
    }
}
