using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    const FileStatus StagedSubmoduleChanges = FileStatus.NewInIndex | FileStatus.ModifiedInIndex |
        FileStatus.DeletedFromIndex | FileStatus.RenamedInIndex;

    /// <summary>
    /// The parent status excludes submodule working trees, so a modified submodule is derived from
    /// the child's own refresh instead. Each submodule that has pending changes of its own, or whose
    /// checked-out commit differs from the recorded gitlink, counts as one modified entry on the
    /// parent, the way Git reports a submodule with new commits or modified content, unless the
    /// submodule's <c>ignore</c> setting hides that kind of change. An uninitialized or missing
    /// submodule contributes no working-tree changes. Must run after the parent's own status step.
    /// Cached children only contribute when their pending changes were read this pass.
    /// </summary>
    void AddModifiedSubmodulesToPendingChanges(Repository repository, HashSet<string> refreshedKeys)
    {
        var dirtyChildren = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (Submodules != null)
        {
            lock (Submodules)
            {
                foreach (var (key, child) in Submodules)
                {
                    if (refreshedKeys.Contains(key) && child is { HasPendingChanges: true })
                    {
                        dirtyChildren[key] = child.HasTrackedPendingChanges;
                    }
                }
            }
        }

        var workingDirectory = WorkingDirectory ?? string.Empty;
        var wrongRefKeys = SubmoduleHealth
            .Where(entry => entry.Value.Status == SubmoduleHealthStatus.WrongRef)
            .Select(entry => SubmoduleKey(workingDirectory, entry.Key))
            .Where(refreshedKeys.Contains)
            .ToHashSet(StringComparer.Ordinal);
        var candidateKeys = dirtyChildren.Keys.Concat(wrongRefKeys).ToHashSet(StringComparer.Ordinal);
        if (candidateKeys.Count == 0)
        {
            return;
        }

        var ignoreByKey = SubmoduleIgnoreResolver.Resolve(repository, workingDirectory, candidateKeys);
        var modifiedCount = candidateKeys.Count(key =>
        {
            var ignore = ignoreByKey.GetValueOrDefault(key, SubmoduleIgnore.None);
            return ignore switch
            {
                SubmoduleIgnore.All => false,
                SubmoduleIgnore.Dirty => wrongRefKeys.Contains(key),
                SubmoduleIgnore.Untracked => wrongRefKeys.Contains(key) || dirtyChildren.GetValueOrDefault(key),
                _ => true,
            };
        });
        if (modifiedCount == 0)
        {
            return;
        }

        NumberOfPendingChanges = (HasPendingChanges ? NumberOfPendingChanges : 0) + modifiedCount;
        HasPendingChanges = true;
        HasTrackedPendingChanges = true;
    }

    /// <summary>
    /// Excluding submodules also hides staged gitlink changes. Restore those by direct lookups at
    /// declared paths, without enumerating the index or asking children for working-tree status.
    /// </summary>
    void AddStagedSubmoduleChangesToPendingChanges(Repository repository,
        Func<string, bool> isUntrackedPlaceholder, Func<string, bool> hasStagedEntry,
        SplitRepositoryIndex? splitIndex = null)
    {
        var head = repository.Head.Tip;
        foreach (var path in ParseGitmodules(WorkingDirectory ?? string.Empty).Values.Distinct(StringComparer.Ordinal))
        {
            var (splitPath, splitCommit) = splitIndex?.GetGitlink(path) ?? default;
            if (splitPath != null && splitCommit == null)
            {
                HasPendingChanges = true;
                HasTrackedPendingChanges = true;
                continue;
            }

            var headEntry = head?[splitPath ?? path];
            var indexEntry = splitIndex == null ? repository.Index[path] : null;
            var headCommit = headEntry?.Mode == Mode.GitLink ? headEntry.Target.Id : null;
            var indexCommit = indexEntry?.Mode == Mode.GitLink ? indexEntry.Id : splitCommit;
            if (Equals(headCommit, indexCommit))
            {
                continue;
            }

            // Once its gitlink is removed, an initialized child appears as an untracked directory.
            // Its own refresh supplies any child changes, so this placeholder adds no separate change.
            if (indexCommit == null && isUntrackedPlaceholder(path))
            {
                NumberOfPendingChanges--;
            }

            // libgit2 can still expose a staged entry; CLI status with submodules ignored hides it.
            // Do not count a staged change already present in the source's status groups twice.
            if (hasStagedEntry(path))
            {
                continue;
            }

            NumberOfPendingChanges++;
            HasPendingChanges = true;
            HasTrackedPendingChanges = true;
        }
    }
}
