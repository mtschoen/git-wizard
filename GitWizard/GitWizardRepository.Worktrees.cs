using System.Runtime.InteropServices;
using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    void RefreshWorktrees(IUpdateHandler? updateHandler, Repository repository, CancellationToken cancellationToken)
    {
        var worktrees = repository.Worktrees;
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

                var path = worktree.WorktreeRepository.Info.WorkingDirectory;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    path = path.ToLowerInvariant();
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
                    sizeContext: new GitWizardRepositoryRefreshContext(null, cancellationToken, _fetchSession));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                GitWizardLog.LogException(exception,
                    $"Exception updating worktrees for {WorkingDirectory}");
            }
        }
    }
}
