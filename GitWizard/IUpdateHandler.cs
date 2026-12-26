using GitWizard.Discovery;

namespace GitWizard;

public interface IUpdateHandler
{
    void SendUpdateMessage(string? message);
    void OnRepositoryCreated(GitWizardRepository gitWizardRepository);
    void StartProgress(string description, int total);
    void UpdateProgress(int count);

    /// <summary>
    /// Starts the progress of a discovery that walks directories. <see cref="ReportDiscoveryProgress" /> follows
    /// while a root is read, and <see cref="UpdateProgress" /> after each finished root.
    /// </summary>
    void StartDiscoveryWalk(string description, int rootCount) => StartProgress(description, rootCount);

    /// <summary>
    /// Receives running totals after every directory a discovery walk reads, on the walking thread. Implementations
    /// must return quickly and limit how often they display a sample.
    /// </summary>
    void ReportDiscoveryProgress(DiscoveryProgress progress)
    {
    }

    void OnSubmoduleCreated(GitWizardRepository parent, GitWizardRepository submodule);
    void OnWorktreeCreated(GitWizardRepository worktree);
    void OnUninitializedSubmoduleCreated(GitWizardRepository parent, string submodulePath);
    void OnRepositoryRefreshCompleted(GitWizardRepository gitWizardRepository);
}
