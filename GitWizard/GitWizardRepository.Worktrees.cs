using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    void RefreshWorktrees(IUpdateHandler? updateHandler, Repository repository, bool allBranches,
        bool computeLocalCommitCount, CommonRepositoryRefreshCache? sharedBranches, CancellationToken cancellationToken)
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

                var workingDirectory = LinkedWorkingDirectory(repository, worktree);
                if (workingDirectory == null)
                {
                    GitWizardLog.Log($"Worktree {worktree.Name} has no registered path in {WorkingDirectory}");
                    continue;
                }

                // The form discovery gives top-level paths, so both entries of a worktree share one key.
                if (PathAdmission.Evaluate(workingDirectory, PathAdmissionContext.RegisteredWorktree).AdmittedPath is not { } path)
                {
                    continue;
                }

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
                    allBranches: allBranches, computeLocalCommitCount: computeLocalCommitCount,
                    sizeContext: new GitWizardRepositoryRefreshContext(null, cancellationToken, _fetchSession,
                        SharedBranches: sharedBranches, IsNestedWorktreeRefresh: true));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                GitWizardLog.LogException(exception,
                    $"Exception updating worktrees for {WorkingDirectory}");
            }
        }
    }

    // Read from the registration file, so the path can be judged before the worktree is opened. libgit2 would
    // have to open it first, and on Windows reports ".\" for a registration written with backslashes.
    internal static string? LinkedWorkingDirectory(Repository repository, Worktree worktree) =>
        RegisteredWorktreePath(Path.Combine(
            SharedGitDirectories.ResolveCommonDirectory(repository).Path, "worktrees", worktree.Name));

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
                .Select(path => PathAdmission.Evaluate(path, PathAdmissionContext.RegisteredWorktree).AdmittedPath)
                .OfType<string>()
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
        // Combined but not normalized: GetFullPath would drop the trailing period or space PathAdmission looks for.
        return string.IsNullOrEmpty(marker) ? null : Path.GetDirectoryName(Path.Combine(gitDirectory, marker));
    }
}
