using GitWizard.Watch;

namespace GitWizard;

public sealed partial class RepositoryChangeFilter
{
    readonly Dictionary<string, HashSet<WatchPath>> _windowsDescendants = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, HashSet<WatchPath>> _posixDescendants = new(StringComparer.Ordinal);

    internal string[] FindDeletedDescendants(VolumeChangeEntry entry)
    {
        if (entry.Kind != VolumeEntryKind.Deleted)
        {
            return [];
        }

        var path = WatchPath.Parse(entry.FullPath);
        var index = path.IsWindows ? _windowsDescendants : _posixDescendants;
        var prefix = path.Comparison.EndsWith('/') ? path.Comparison : path.Comparison + "/";
        return index.TryGetValue(prefix, out var roots) && !IsIgnored(path) && !IsGitDirectoryLockFile(path)
            ? [.. roots.Where(root => !IsIgnored(root) && !IsExcludedTempPath(root)).Select(root => root.Original)]
            : [];
    }

    // Keep strict ancestor prefixes (including the trailing separator) so any delete can
    // look up descendants without needing the deleted row's type or scanning tracked roots.
    void UpdateAncestors(WatchPath root, bool add)
    {
        var index = root.IsWindows ? _windowsDescendants : _posixDescendants;
        var comparison = root.Comparison;
        for (var offset = 0; offset < comparison.Length - 1; offset++)
        {
            if (comparison[offset] != '/')
            {
                continue;
            }

            var prefix = comparison[..(offset + 1)];
            if (add)
            {
                if (!index.TryGetValue(prefix, out var roots))
                {
                    index[prefix] = roots = [];
                }
                roots.Add(root);
            }
            else
            {
                var roots = index[prefix];
                roots.Remove(root);
                if (roots.Count == 0)
                {
                    index.Remove(prefix);
                }
            }
        }
    }
}
