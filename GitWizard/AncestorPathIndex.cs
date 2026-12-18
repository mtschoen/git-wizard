namespace GitWizard;

/// <summary>
/// Finds every stored path that lies strictly under a given directory without scanning them all:
/// each path is indexed under every ancestor prefix, per path syntax (Windows folds case, POSIX does
/// not), so a lookup costs one dictionary probe rather than the number of stored paths.
/// </summary>
sealed class AncestorPathIndex
{
    static readonly IReadOnlyCollection<string> None = [];

    readonly Dictionary<string, HashSet<string>> _windows = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, HashSet<string>> _posix = new(StringComparer.Ordinal);

    public void Add(WatchPath path, string value)
    {
        var index = IndexFor(path);
        foreach (var prefix in AncestorPrefixes(path))
        {
            if (!index.TryGetValue(prefix, out var values))
            {
                index[prefix] = values = new HashSet<string>(WatchPath.StringComparer);
            }

            values.Add(value);
        }
    }

    public void Remove(WatchPath path, string value)
    {
        var index = IndexFor(path);
        foreach (var prefix in AncestorPrefixes(path))
        {
            if (index.TryGetValue(prefix, out var values) && values.Remove(value) && values.Count == 0)
            {
                index.Remove(prefix);
            }
        }
    }

    public IReadOnlyCollection<string> Descendants(WatchPath directory)
    {
        var prefix = directory.Comparison.EndsWith('/') ? directory.Comparison : directory.Comparison + "/";
        return IndexFor(directory).TryGetValue(prefix, out var values) ? values : None;
    }

    public void Clear()
    {
        _windows.Clear();
        _posix.Clear();
    }

    Dictionary<string, HashSet<string>> IndexFor(WatchPath path) => path.IsWindows ? _windows : _posix;

    static IEnumerable<string> AncestorPrefixes(WatchPath path)
    {
        var comparison = path.Comparison;
        for (var offset = 0; offset < comparison.Length - 1; offset++)
        {
            if (comparison[offset] == '/')
            {
                yield return comparison[..(offset + 1)];
            }
        }
    }
}
