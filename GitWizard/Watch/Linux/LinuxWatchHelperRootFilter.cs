namespace GitWizard.Watch.Linux;

/// <summary>
/// Decides which filesystem-wide entries can affect the armed roots: an entry at a root, under one,
/// or directly beside one (a root renamed or replaced within its parent). The path and root-parent
/// checks are hash-set membership over the entry's path components, so an unrelated entry costs its
/// path depth and not the number of armed roots. A deleted entry is also relevant when it is a strict
/// ancestor of a root; that check is a binary search over the sorted roots, so retained memory stays
/// linear in the roots' bytes however deep they are.
/// </summary>
sealed class LinuxWatchHelperRootFilter
{
    readonly HashSet<string> _roots;
    readonly HashSet<string> _rootParents;
    readonly string[] _sortedPosixRoots;

    public LinuxWatchHelperRootFilter(IReadOnlyList<string> roots)
    {
        // The comparer parses each key, so POSIX paths stay case-sensitive and trailing separators
        // never distinguish two spellings of one path.
        _roots = new HashSet<string>(roots, WatchPath.StringComparer);
        _rootParents = new HashSet<string>(roots.Select(Path.GetDirectoryName).OfType<string>(), WatchPath.StringComparer);
        _sortedPosixRoots =
        [
            .. roots.Select(WatchPath.Parse)
                .Where(root => !root.IsWindows && root.Comparison.StartsWith('/'))
                .Select(root => CollapseSeparators(root.Comparison))
                .Distinct()
                .Order(StringComparer.Ordinal)
        ];
    }

    public bool IsRelevant(VolumeChangeEntry entry) =>
        IsRelevant(entry.FullPath) || (entry.Kind == VolumeEntryKind.Deleted && IsStrictAncestor(WatchPath.Parse(entry.FullPath)));

    public bool IsRelevant(string fullPath) =>
        IsAtOrUnderRoot(WatchPath.Parse(fullPath)) ||
        (Path.GetDirectoryName(fullPath) is { } directory && _rootParents.Contains(directory));

    // Roots that share a directory prefix sort next to each other, so the first root at or after
    // "<candidate>/" is the only one that can start with it. The helper runs on Linux, where every
    // armed root and every reported path is POSIX.
    bool IsStrictAncestor(WatchPath candidate)
    {
        if (candidate.IsWindows || !candidate.Comparison.StartsWith('/'))
        {
            return false;
        }

        var collapsed = CollapseSeparators(candidate.Comparison);
        var prefix = collapsed.EndsWith('/') ? collapsed : collapsed + "/";
        var index = Array.BinarySearch(_sortedPosixRoots, prefix, StringComparer.Ordinal);
        index = index < 0 ? ~index : index + 1;
        return index < _sortedPosixRoots.Length && _sortedPosixRoots[index].StartsWith(prefix, StringComparison.Ordinal);
    }

    // Repeated separators name one component boundary; paths without them are returned unchanged.
    static string CollapseSeparators(string path) =>
        path.Contains("//", StringComparison.Ordinal)
            ? "/" + string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            : path;

    // Walks up by path component, never by string prefix, so /x/Repos2 is not under /x/Repos.
    bool IsAtOrUnderRoot(WatchPath path)
    {
        // A backslash is a separator only in Windows syntax; in a POSIX path it is part of a name.
        var candidate = path.Original;
        while (true)
        {
            if (_roots.Contains(candidate))
            {
                return true;
            }

            if (!TryGetParent(candidate, path.IsWindows, out var parent))
            {
                return false;
            }

            candidate = parent;
        }
    }

    static bool TryGetParent(string candidate, bool isWindows, out string parent)
    {
        var separator = isWindows ? candidate.LastIndexOfAny(['/', '\\']) : candidate.LastIndexOf('/');
        if (separator < 0)
        {
            parent = string.Empty;
            return false;
        }

        // A leading separator or a drive root keeps its separator: "/" and "C:\" are directories.
        var keepsSeparator = separator == 0 || (isWindows && separator == 2 && candidate[1] == ':');
        var parentLength = keepsSeparator ? separator + 1 : separator;
        if (parentLength == candidate.Length)
        {
            parent = string.Empty;
            return false;
        }

        parent = candidate[..parentLength];
        return true;
    }
}
