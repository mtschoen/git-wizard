using System.Text.Json.Nodes;

namespace GitWizard;

// Carries the worktree maps of a stored report into the entries a run with SkipWorktrees replaces.
public partial class GitWizardReport
{
    /// <summary>Set by a refresh that left linked worktrees alone; decides what a save over the cache keeps.</summary>
    bool _skippedWorktrees;

    static void KeepStoredWorktreesOfEach(JsonNode? stored, JsonNode? refreshed)
    {
        if (stored is not JsonObject storedEntries || refreshed is not JsonObject refreshedEntries)
        {
            return;
        }

        foreach (var (path, entry) in refreshedEntries)
        {
            KeepStoredWorktrees(storedEntries[path], entry);
        }
    }

    // Submodules can have linked worktrees too, so the same applies at every depth.
    static void KeepStoredWorktrees(JsonNode? stored, JsonNode? refreshed)
    {
        if (stored is not JsonObject storedEntry || refreshed is not JsonObject refreshedEntry)
        {
            return;
        }

        if (storedEntry[nameof(GitWizardRepository.Worktrees)] is { } worktrees)
        {
            refreshedEntry[nameof(GitWizardRepository.Worktrees)] = worktrees.DeepClone();
        }

        KeepStoredWorktreesOfEach(storedEntry[nameof(GitWizardRepository.Submodules)],
            refreshedEntry[nameof(GitWizardRepository.Submodules)]);
    }
}
