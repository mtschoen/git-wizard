namespace GitWizard;

public partial class GitWizardRepository
{
    /// <summary>
    /// True when this checkout is safe to publish from: no pending changes, not behind its
    /// upstream remote, currently on the default branch, and all initialized submodules are
    /// healthy and up-to-date. A submodule with any health issue
    /// (Uninitialized, WrongRef, StaleUpstream, UpstreamUnknown, ...) or pending changes makes this false;
    /// submodules of submodules are recursed. A <see cref="RefreshError"/> on this checkout or on
    /// one of those submodules also makes this false: a check that failed proves nothing.
    /// Purely derived from other already-serialized fields (not its own stored/private-set
    /// field), so it is correct for a report deserialized from the cache and for one
    /// refreshed in-process.
    /// </summary>
    public bool IsPublishReady =>
        !HasPendingChanges && BehindRemoteCount == 0 &&
        !string.IsNullOrEmpty(CurrentBranch) && CurrentBranch == DefaultBranch &&
        IsSubmodulePublishReady();

    bool IsSubmodulePublishReady()
    {
        if (RefreshError != null ||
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
