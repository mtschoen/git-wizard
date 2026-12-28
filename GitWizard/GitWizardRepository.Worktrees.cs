using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    void RefreshWorktrees(IUpdateHandler? updateHandler, Repository repository, CancellationToken cancellationToken)
    {
        var worktrees = repository.Worktrees;
        RemoveUnlistedWorktrees(repository);
        if (!worktrees.Any())
        {
            return;
        }

        Worktrees ??= new SortedDictionary<string, GitWizardRepository?>(StringComparer.Ordinal);
        foreach (var worktree in worktrees)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (worktree == null)
                {
                    GitWizardLog.Log($"Worktree is null in {repository}");
                    continue;
                }

                var workingDirectory = LinkedWorkingDirectory(worktree);
                if (workingDirectory == null)
                {
                    GitWizardLog.Log($"Worktree {worktree.Name} has no registered path in {WorkingDirectory}");
                    continue;
                }

                // The form discovery gives top-level paths, so both entries of a worktree share one key.
                var path = SearchPaths.ResolveOnDiskPath(workingDirectory);

                bool hasExisting;
                GitWizardRepository? worktreeRepository;
                lock (Worktrees)
                {
                    hasExisting = Worktrees.TryGetValue(path, out worktreeRepository);
                }

                if (!hasExisting)
                {
                    if (Repository.IsValid(path))
                    {
                        worktreeRepository = new GitWizardRepository(path) { IsWorktree = true };
                        lock (Worktrees)
                        {
                            Worktrees[path] = worktreeRepository;
                        }

                        try
                        {
                            updateHandler?.OnWorktreeCreated(worktreeRepository);
                        }
                        catch (Exception exception)
                        {
                            GitWizardLog.LogException(exception,
                                "Exception thrown by Refresh OnWorktreeCreated callback.");
                        }
                    }
                    else
                    {
                        GitWizardLog.LogException(new InvalidOperationException("Worktree in unknown state"), $"Unknown worktree state for {path}");
                    }
                }

                _ = worktreeRepository?.RefreshWithOutcome(updateHandler, _fetchSession != null,
                    sizeContext: new GitWizardRepositoryRefreshContext(null, cancellationToken, _fetchSession));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                GitWizardLog.LogException(exception,
                    $"Exception updating worktrees for {WorkingDirectory}");
            }
        }
    }

    // libgit2 on Windows reports ".\" for a registration written with backslashes, which would resolve
    // against the process's current directory. The registration file itself still names the worktree.
    internal static string? LinkedWorkingDirectory(Worktree worktree)
    {
        using var repository = worktree.WorktreeRepository;
        var info = repository.Info;
        return Path.IsPathFullyQualified(info.WorkingDirectory)
            ? info.WorkingDirectory
            : RegisteredWorktreePath(info.Path);
    }

    void RemoveUnlistedWorktrees(Repository repository)
    {
        if (Worktrees == null)
        {
            return;
        }

        HashSet<string> listedKeys;
        try
        {
            // The gitdir files are git's own listing. LibGit2Sharp yields null for a prunable worktree,
            // which git still lists, so its enumeration cannot tell that one from a removed one.
            var commonDirectory = SharedGitDirectories.ResolveCommonDirectory(repository).Path;
            listedKeys = Pruner.LinkedGitDirectories(commonDirectory)
                .Select(RegisteredWorktreePath)
                .OfType<string>()
                .Select(SearchPaths.ResolveOnDiskPath)
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            GitWizardLog.LogException(exception, $"Exception listing worktrees for {WorkingDirectory}");
            return;
        }

        lock (Worktrees)
        {
            foreach (var key in Worktrees.Keys.Where(key => !listedKeys.Contains(key)).ToArray())
            {
                Worktrees.Remove(key);
            }
        }
    }

    static string? RegisteredWorktreePath(string gitDirectory)
    {
        var marker = Pruner.ReadStateFile(Path.Combine(gitDirectory, "gitdir"));
        return string.IsNullOrEmpty(marker) ? null : Path.GetDirectoryName(Path.GetFullPath(marker, gitDirectory));
    }
}
