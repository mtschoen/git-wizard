using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    /// <summary>
    /// Compare the gitlink commit against the default branch of the submodule's remote ("origin",
    /// else the first remote) as its remote-tracking refs have it, wherever the submodule's local
    /// branches sit. Records <see cref="SubmoduleHealthStatus.StaleUpstream"/> when that branch has
    /// commits the gitlink does not, and <see cref="SubmoduleHealthStatus.UpstreamUnknown"/> when
    /// there is no such branch to compare against, or the comparison cannot be made: an unmade
    /// comparison is never healthy. Nothing is fetched.
    /// </summary>
    internal static void CheckStaleUpstream(Repository repository, string path, ObjectId indexCommit, SubmoduleHealthInfo info,
        Func<Branch, bool>? isOnRemote = null)
    {
        try
        {
            var submodulePath = Path.Combine(repository.Info.WorkingDirectory, path);

            var submoduleRepo = Repository.IsValid(submodulePath)
                ? new Repository(submodulePath)
                : null;

            try
            {
                if (submoduleRepo == null)
                {
                    MarkUpstreamUnknown(info, $"'{path}' cannot be opened as a repository, so whether the superproject-recorded pointer ({Shorten(indexCommit.Sha)}) is stale is unknown");
                    return;
                }

                var remotes = submoduleRepo.Network.Remotes;
                var remoteName = remotes.FirstOrDefault(remote => remote.Name == "origin")?.Name
                    ?? remotes.FirstOrDefault()?.Name;
                var defaultBranch = remoteName != null
                    ? BaseBranchResolver.ResolveRemoteDefault(submoduleRepo, remoteName, isOnRemote)
                    : null;
                var gitLinkSha = indexCommit.Sha;
                if (defaultBranch?.Tip is not { } tip)
                {
                    MarkUpstreamUnknown(info,
                        $"'{path}' has no remote default branch to compare against, so whether the superproject-recorded pointer ({Shorten(gitLinkSha)}) is stale is unknown");
                    return;
                }

                // Look up the gitlink commit in the submodule's own database.
                var submoduleDb = submoduleRepo.ObjectDatabase;
                var gitLinkInSubmodule = submoduleRepo.Lookup<Commit>(indexCommit.Sha);
                if (gitLinkInSubmodule == null)
                {
                    MarkUpstreamUnknown(info,
                        $"'{path}' does not have the superproject-recorded commit ({Shorten(gitLinkSha)}), so whether that pointer is stale is unknown");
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
                    $"'{path}' is behind upstream by {info.BehindUpstreamCount} commit(s) - the superproject-recorded pointer ({Shorten(gitLinkSha)}) is stale relative to the submodule's default branch {defaultBranch.FriendlyName} ({Shorten(tip.Sha)})");
            }
            finally
            {
                submoduleRepo?.Dispose();
            }
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Exception computing behind-upstream divergence for submodule '{path}' in {repository.Info.WorkingDirectory}");
            MarkUpstreamUnknown(info,
                $"'{path}' could not be compared with its remote default branch ({exception.Message}), so whether the superproject-recorded pointer is stale is unknown");
        }
    }

    static void MarkUpstreamUnknown(SubmoduleHealthInfo info, string issue)
    {
        info.Status = SubmoduleHealthStatus.UpstreamUnknown;
        info.Issues.Add(issue);
    }
}
