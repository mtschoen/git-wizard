using System.Text.Json.Serialization;
using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    /// <summary>
    /// The default branch of the remote ("origin", else the first remote), by its short name, as the
    /// remote-tracking refs have it. Null when there is no such branch, so nothing is proven.
    /// </summary>
    [JsonInclude] public string? RemoteDefaultBranch { get; private set; }

    /// <summary>True when HEAD contains the tip of <see cref="RemoteDefaultBranch"/>.</summary>
    [JsonInclude] public bool ContainsRemoteDefaultBranch { get; private set; }

    /// <summary>True when the HEAD commit is reachable from a remote-tracking ref, so it has been pushed.</summary>
    [JsonInclude] public bool IsHeadOnRemote { get; private set; }

    /// <summary>
    /// True when this checkout is safe to publish from, which every part has to prove:
    /// no pending changes; HEAD contains the remote default branch tip and is on a remote-tracking
    /// ref; HEAD is detached or on the branch named like the remote default; not behind its upstream;
    /// every submodule healthy, with its checked-out commit on a remote-tracking ref, recursively;
    /// and no <see cref="RefreshError"/> here or in a submodule. The answer is as current as the
    /// remote-tracking refs, see <see cref="LastFetchTime"/>.
    /// Purely derived from other already-serialized fields (not its own stored/private-set
    /// field), so it is correct for a report deserialized from the cache and for one
    /// refreshed in-process.
    /// </summary>
    public bool IsPublishReady =>
        !HasPendingChanges && BehindRemoteCount == 0 &&
        ContainsRemoteDefaultBranch && (IsDetachedHead || CurrentBranch == RemoteDefaultBranch) &&
        IsSubmodulePublishReady();

    internal void RefreshPublishReadiness(Repository repository)
    {
        RemoteDefaultBranch = null;
        ContainsRemoteDefaultBranch = false;
        IsHeadOnRemote = false;

        try
        {
            if (repository.Head.Tip is not { } head)
            {
                return;
            }

            IsHeadOnRemote = IsOnRemoteTrackingRef(repository, head);

            var remotes = repository.Network.Remotes;
            var remoteName = remotes.FirstOrDefault(remote => remote.Name == "origin")?.Name
                ?? remotes.FirstOrDefault()?.Name;
            if (remoteName == null || BaseBranchResolver.ResolveRemoteDefault(repository, remoteName) is not { } defaultBranch)
            {
                return;
            }

            RemoteDefaultBranch = defaultBranch.FriendlyName[(remoteName.Length + 1)..];
            var mergeBase = repository.ObjectDatabase.FindMergeBase(head, defaultBranch.Tip);
            ContainsRemoteDefaultBranch = mergeBase?.Id == defaultBranch.Tip.Id;
        }
        catch (Exception exception)
        {
            LogRepositoryException(exception, $"Exception checking publish readiness for {WorkingDirectory}");
        }
    }

    static bool IsOnRemoteTrackingRef(Repository repository, Commit commit)
    {
        var remoteTips = repository.Branches
            .Where(branch => branch.IsRemote)
            .Select(branch => branch.Tip)
            .Where(tip => tip != null)
            .ToList();
        if (remoteTips.Count == 0)
        {
            return false;
        }

        // The usual case is a tip itself, which needs no history walk.
        return remoteTips.Exists(tip => tip.Id == commit.Id) ||
            !repository.Commits.QueryBy(new CommitFilter
            {
                IncludeReachableFrom = commit,
                ExcludeReachableFrom = remoteTips,
            }).Any();
    }

    bool IsSubmodulePublishReady()
    {
        if (RefreshError != null || !IsHeadOnRemote ||
            SubmoduleHealth.Values.Any(health => health.Status != SubmoduleHealthStatus.Healthy))
        {
            return false;
        }

        if (Submodules == null)
        {
            return true;
        }

        foreach (var sub in Submodules.Values)
        {
            if (sub?.IsSubmodulePublishReady() == false)
            {
                return false;
            }
        }

        return true;
    }
}
