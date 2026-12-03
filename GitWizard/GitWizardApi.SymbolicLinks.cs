namespace GitWizard;

public static partial class GitWizardApi
{
    const int MaximumSymbolicLinkHops = 40;

    /// <summary>
    /// Resolves every symbolic link in the POSIX <paramref name="path"/>, anchoring a relative path to
    /// <paramref name="currentDirectory"/> without collapsing <c>..</c> first so parent traversals after
    /// a link resolve against the link target. <paramref name="readLinkTarget"/> returns a path's raw
    /// link target, or null when the path is not a symbolic link. A path whose links loop or exceed the
    /// hop limit keeps its unresolved form.
    /// </summary>
    internal static string ResolveSymbolicLinks(
        string path,
        Func<string, string?> readLinkTarget,
        string currentDirectory = "/")
    {
        var absolute = path.StartsWith('/') ? path : $"{currentDirectory}/{path}";
        var pending = new Stack<string>(SplitComponents(absolute).Reverse());
        var resolved = new List<string>();
        var hops = 0;
        while (pending.Count > 0)
        {
            var component = pending.Pop();
            if (component == ".")
            {
                continue;
            }

            if (component == "..")
            {
                if (resolved.Count > 0)
                {
                    resolved.RemoveAt(resolved.Count - 1);
                }

                continue;
            }

            resolved.Add(component);
            var target = readLinkTarget(JoinComponents(resolved));
            if (target is null)
            {
                continue;
            }

            if (++hops > MaximumSymbolicLinkHops)
            {
                return JoinComponents(SplitComponents(absolute));
            }

            resolved.RemoveAt(resolved.Count - 1);
            if (target.StartsWith('/'))
            {
                resolved.Clear();
            }

            foreach (var targetComponent in SplitComponents(target).Reverse())
            {
                pending.Push(targetComponent);
            }
        }

        return JoinComponents(resolved);
    }

    static string[] SplitComponents(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    static string JoinComponents(IEnumerable<string> components) => "/" + string.Join('/', components);

    static string? ReadLinkTarget(string path)
    {
        try
        {
            return new DirectoryInfo(path).LinkTarget;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
