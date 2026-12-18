using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    /// <summary>
    /// Resolve the default branch from the submodule repository itself (not the parent) and
    /// compare its tip - falling back to the remote-tracking branch if the checkout is detached
    /// at the gitlink - against the gitlink commit, recording <see cref="SubmoduleHealthStatus.StaleUpstream"/>
    /// when the submodule's upstream has moved on without the superproject's pointer.
    /// </summary>
    static void CheckStaleUpstream(Repository repository, string path, ObjectId indexCommit, SubmoduleHealthInfo info)
    {
        try
        {
            var submodulePath = Path.Combine(repository.Info.WorkingDirectory, path);

            var submoduleRepo = Repository.IsValid(submodulePath)
                ? new Repository(submodulePath)
                : null;

            try
            {
                var defaultBranch = submoduleRepo != null ? ResolveDefaultBranch(submoduleRepo) : null;
                var tip = defaultBranch?.Tip;
                var gitLinkSha = indexCommit.Sha;

                // If the default branch tip is the same as the gitlink (detached at gitlink),
                // try the remote-tracking branch instead, since the remote may have advanced.
                if (tip != null && tip.Sha == gitLinkSha)
                {
                    var defaultBranchName = defaultBranch?.FriendlyName ?? "main";
                    // Prefer "origin", fall back to the first available remote (null if there is none).
                    var remoteName = submoduleRepo?.Network.Remotes.FirstOrDefault(r => r.Name == "origin")?.Name
                        ?? submoduleRepo?.Network.Remotes.FirstOrDefault()?.Name;
                    var remoteBranch = remoteName != null ? submoduleRepo?.Branches[$"{remoteName}/{defaultBranchName}"] : null;
                    tip = remoteBranch?.Tip;
                }

                if (tip == null || submoduleRepo == null)
                {
                    return;
                }

                // Look up the gitlink commit in the submodule's own database.
                var submoduleDb = submoduleRepo.ObjectDatabase;
                var gitLinkInSubmodule = submoduleRepo.Lookup<Commit>(indexCommit.Sha);
                if (gitLinkInSubmodule == null)
                {
                    return;
                }

                var divergence = submoduleDb.CalculateHistoryDivergence(gitLinkInSubmodule, tip);
                info.BehindUpstreamCount = divergence.BehindBy ?? 0;
                if (info.BehindUpstreamCount <= 0)
                {
                    return;
                }

                info.Status = SubmoduleHealthStatus.StaleUpstream;
                info.Issues.Add(
                    $"'{path}' is behind upstream by {info.BehindUpstreamCount} commit(s) - the superproject-recorded pointer ({Shorten(gitLinkSha)}) is stale relative to the submodule's default branch ({Shorten(tip.Sha)})");
            }
            finally
            {
                submoduleRepo?.Dispose();
            }
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Exception computing behind-upstream divergence for submodule '{path}' in {repository.Info.WorkingDirectory}");
        }
    }
}
