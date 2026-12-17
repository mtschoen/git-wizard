using System.Diagnostics.CodeAnalysis;

namespace GitWizard.Watch.Linux;

/// <summary>
/// Decides which filesystem-wide entries can affect the armed roots: an entry at a root, under one,
/// or directly beside one (a root renamed or replaced within its parent). Lookups are hash-set
/// membership over the entry's path components, so an unrelated entry costs its path depth and not
/// the number of armed roots.
/// </summary>
sealed class LinuxWatchHelperRootFilter
{
    readonly HashSet<string> _roots;
    readonly HashSet<string> _rootParents;
    readonly AncestorTrie _posixAncestors = new(StringComparer.Ordinal);
    readonly AncestorTrie _windowsAncestors = new(StringComparer.OrdinalIgnoreCase);

    public LinuxWatchHelperRootFilter(IReadOnlyList<string> roots)
    {
        // The comparer parses each key, so POSIX paths stay case-sensitive and trailing separators
        // never distinguish two spellings of one path.
        _roots = new HashSet<string>(roots, WatchPath.StringComparer);
        _rootParents = new HashSet<string>(roots.Select(Path.GetDirectoryName).OfType<string>(), WatchPath.StringComparer);
        foreach (var rawRoot in roots)
        {
            AddStrictAncestors(WatchPath.Parse(rawRoot));
        }
    }

    public bool IsRelevant(VolumeChangeEntry entry) =>
        IsRelevant(entry.FullPath) || (entry.Kind == VolumeEntryKind.Deleted && IsStrictAncestor(WatchPath.Parse(entry.FullPath)));

    public bool IsRelevant(string fullPath) =>
        IsAtOrUnderRoot(WatchPath.Parse(fullPath)) ||
        (Path.GetDirectoryName(fullPath) is { } directory && _rootParents.Contains(directory));

    void AddStrictAncestors(WatchPath root)
    {
        if (root.IsWindows)
        {
            var isUnc = root.Comparison.StartsWith("//", StringComparison.Ordinal);
            var segments = (isUnc ? root.Comparison[2..] : root.Comparison).Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length <= 1)
            {
                return;
            }

            var node = isUnc ? _windowsAncestors.GetOrAdd("//") : _windowsAncestors;
            foreach (var segment in segments.AsSpan(..^1))
            {
                node = node.GetOrAdd(segment);
                node.IsStrictAncestor = true;
            }

            return;
        }

        if (!root.Comparison.StartsWith('/'))
        {
            return;
        }

        var posixSegments = root.Comparison[1..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (posixSegments.Length == 0)
        {
            return;
        }

        var posixNode = _posixAncestors;
        posixNode.IsStrictAncestor = true;
        foreach (var segment in posixSegments.AsSpan(..^1))
        {
            posixNode = posixNode.GetOrAdd(segment);
            posixNode.IsStrictAncestor = true;
        }
    }

    bool IsStrictAncestor(WatchPath candidate)
    {
        if (candidate.IsWindows)
        {
            var isUnc = candidate.Comparison.StartsWith("//", StringComparison.Ordinal);
            var segments = (isUnc ? candidate.Comparison[2..] : candidate.Comparison).Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                return false;
            }

            var node = _windowsAncestors;
            if (isUnc)
            {
                if (!node.TryGetChild("//", out var uncNode))
                {
                    return false;
                }

                node = uncNode;
            }

            foreach (var segment in segments)
            {
                if (!node.TryGetChild(segment, out var next))
                {
                    return false;
                }

                node = next;
            }

            return node.IsStrictAncestor;
        }

        if (!candidate.Comparison.StartsWith('/'))
        {
            return false;
        }

        var posixNode = _posixAncestors;
        foreach (var segment in candidate.Comparison[1..].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!posixNode.TryGetChild(segment, out var next))
            {
                return false;
            }

            posixNode = next;
        }

        return posixNode.IsStrictAncestor;
    }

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

    // Component trie keeps strict-ancestor storage linear in input bytes rather than quadratic in path depth.
    sealed class AncestorTrie(StringComparer comparer)
    {
        Dictionary<string, AncestorTrie>? _children;

        public bool IsStrictAncestor { get; set; }

        public AncestorTrie GetOrAdd(string segment)
        {
            _children ??= new Dictionary<string, AncestorTrie>(comparer);
            if (!_children.TryGetValue(segment, out var child))
            {
                child = new AncestorTrie(comparer);
                _children[segment] = child;
            }

            return child;
        }

        public bool TryGetChild(string segment, [NotNullWhen(true)] out AncestorTrie? child)
        {
            if (_children is not null && _children.TryGetValue(segment, out child))
            {
                return true;
            }

            child = null;
            return false;
        }
    }
}
