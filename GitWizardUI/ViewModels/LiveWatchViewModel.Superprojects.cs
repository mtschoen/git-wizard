using GitWizard;

namespace GitWizardUI.ViewModels;

// A watched change is credited to the innermost tracked root only, but git calls every
// superproject above a modified submodule modified too.
public sealed partial class LiveWatchViewModel
{
    async Task ApplyLiveChangedUpThroughSuperprojectsAsync(string repoRoot)
    {
        var current = repoRoot;
        while (current is not null)
        {
            await ApplyLiveChangedAsync(current).ConfigureAwait(false);
            current = await FindSuperprojectAsync(current).ConfigureAwait(false);
        }
    }

    // Answered from the submodules each listed repository's last refresh read, so a nested
    // repository that is not a submodule leaves the one around it alone.
    async Task<string?> FindSuperprojectAsync(string repoRoot)
    {
        string? superproject = null;
        await _ui.InvokeAsync(() =>
        {
            if (IsLive || IsLiveStarting)
            {
                superproject = _repositoryList.RepositoryMap
                    .FirstOrDefault(entry => HasSubmoduleAt(entry.Value.Repository, repoRoot)).Key;
            }
        }).ConfigureAwait(false);
        return superproject;
    }

    static bool HasSubmoduleAt(GitWizardRepository repository, string path)
    {
        var submodules = repository.Submodules;
        if (submodules is null)
        {
            return false;
        }

        lock (submodules)
        {
            return submodules.Keys.Any(key => WatchPath.StringComparer.Equals(key, path));
        }
    }
}
