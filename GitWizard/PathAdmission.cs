using System.Collections.Concurrent;

namespace GitWizard;

/// <summary>
/// The only place that decides whether a path may be listed, probed or opened. Every route a repository
/// path or search root enters by calls <see cref="Evaluate"/> or <see cref="Require"/> with the spelling
/// it received, before trimming or normalizing it. The individual checks are private, so a route cannot
/// apply one of them on its own.
/// </summary>
static class PathAdmission
{
    const string GitDirectoryName = ".git";

    // Discovery, the saved list and Live meet the same folder repeatedly; one warning per folder is enough.
    static readonly ConcurrentDictionary<string, bool> LoggedRefusals = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Admits or refuses <paramref name="rawPath"/>. A route that handles many paths skips a refused one;
    /// a folder name Windows cannot address is logged here, once per path. Refusals that follow from
    /// configured scope and exclusions are not logged, because they are the ordinary result of a scan.
    /// </summary>
    public static PathAdmissionResult Evaluate(string? rawPath, PathAdmissionContext context)
    {
        var result = Decide(rawPath, context);
        if (result.Refusal == PathRefusal.UnsupportedWindowsName && LoggedRefusals.TryAdd(result.Path, true))
        {
            var message = $"Skipped: {result.Reason}";
            if (GitWizardLog.SilentMode && GitWizardLog.TypedLogMethod == null)
            {
                // The inventory commands run silent; a skipped path still has to be said.
                GitWizardLog.LogMethod(message);
            }
            else
            {
                GitWizardLog.Log(message, GitWizardLog.LogType.Warning);
            }
        }

        return result;
    }

    /// <summary>
    /// The throwing form of <see cref="Evaluate"/>, for a path the user typed: a refusal fails the command
    /// with the reason instead of being skipped.
    /// </summary>
    /// <exception cref="PathRefusedException">The path is refused.</exception>
    public static string Require(string? rawPath, PathAdmissionContext context)
    {
        var result = Decide(rawPath, context);
        return result.AdmittedPath ?? throw new PathRefusedException(result.Reason);
    }

    static PathAdmissionResult Decide(string? rawPath, PathAdmissionContext context)
    {
        var path = context.ExpandsVariables && !string.IsNullOrWhiteSpace(rawPath)
            ? SearchPaths.ExpandHomeAndEnvironment(rawPath, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            : rawPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return PathAdmissionResult.Refused(path ?? string.Empty, PathRefusal.Blank);
        }

        // Leading padding belongs to no folder name; trailing padding could, so it is judged before it is trimmed.
        path = context.TrimsPadding ? path.TrimStart() : path;
        if (context.ParentDirectory is { } parentDirectory)
        {
            if (!StaysBelowParent(path))
            {
                return PathAdmissionResult.Refused(path, PathRefusal.OutsideParent);
            }

            path = Path.Combine(parentDirectory, path);
        }

        if (FindRefusal(path, context) is { } refusal)
        {
            return PathAdmissionResult.Refused(path, refusal);
        }

        return Resolve(context.TrimsPadding ? path.TrimEnd() : path, context);
    }

    static PathRefusal? FindRefusal(string path, PathAdmissionContext context)
    {
        var candidate = WatchPath.Parse(path);
        if (context.Scope is not { } scope)
        {
            return context.ExcludesGitDirectories && IsInsideGitDirectory(candidate)
                ? PathRefusal.InsideGitDirectory
                : FindNameRefusal(path, context);
        }

        if (scope.IgnoredRoots.Any(candidate.IsUnderOrEqual))
        {
            return PathRefusal.Ignored;
        }

        if (context.ExcludesGitDirectories && IsInsideGitDirectory(candidate))
        {
            return PathRefusal.InsideGitDirectory;
        }

        if (FindContainingSearchRoot(candidate, scope) is not { } searchRoot)
        {
            // An exact retained root outside every search root has no enclosing root to restrict it.
            return context.IsRetained || scope.RetainedRoots.Any(candidate.IsEqualTo)
                ? FindNameRefusal(path, context)
                : PathRefusal.OutsideScope;
        }

        // A search root inside a temporary directory opts that subtree back in.
        if (!scope.IncludeTempDirectories && !TempDirectories.IsTempPath(searchRoot.Original) &&
            TempDirectories.IsTempPath(candidate.Original))
        {
            return PathRefusal.Temporary;
        }

        // The name is checked before the hidden rule, which can read attributes from disk.
        return FindNameRefusal(path, context) ??
               (scope.SkipHiddenDirectories && IsHiddenBelow(searchRoot, candidate, context) ? PathRefusal.Hidden : null);
    }

    // Windows path calls drop a trailing period or space from every folder name, so the path would open
    // the sibling without it. "." and ".." are navigation, not names.
    static PathRefusal? FindNameRefusal(string path, PathAdmissionContext context) =>
        context.AppliesWindowsNameRules &&
        path.Split('\\', '/').Any(name =>
            name.EndsWith(' ') || (name.EndsWith('.') && name is not ("." or "..")))
            ? PathRefusal.UnsupportedWindowsName
            : null;

    // A longer containing root restricts a candidate no more than a shorter one: it is temporary whenever
    // the shorter one is, and fewer directories lie between it and the candidate.
    static WatchPath? FindContainingSearchRoot(WatchPath candidate, PathAdmissionScope scope)
    {
        foreach (var searchRoot in scope.LongestFirstSearchRoots)
        {
            if (candidate.IsUnderOrEqual(searchRoot))
            {
                return searchRoot;
            }
        }

        return null;
    }

    static bool IsInsideGitDirectory(WatchPath candidate) =>
        candidate.Comparison.Contains(GitDirectoryName, StringComparison.OrdinalIgnoreCase) &&
        candidate.Comparison.Split('/').Any(segment =>
            string.Equals(segment, GitDirectoryName, StringComparison.OrdinalIgnoreCase));

    // Hidden directories are judged between the search root and the candidate, the candidate included.
    static bool IsHiddenBelow(WatchPath searchRoot, WatchPath candidate, PathAdmissionContext context)
    {
        if (candidate.Comparison.Length <= searchRoot.Comparison.Length)
        {
            return false;
        }

        var directories = candidate.Comparison[searchRoot.Comparison.Length..]
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (directories.Any(directory => directory.StartsWith('.')))
        {
            return true;
        }

        return context.HasHiddenAttributeWithin?.Invoke(candidate, directories.Length) == true;
    }

    /// <summary>
    /// Reads <see cref="PathAdmissionContext.HasHiddenAttributeWithin"/> from disk, for a route without an index.
    /// The Hidden attribute exists only for a Windows path on Windows.
    /// </summary>
    internal static bool HasHiddenAttributeOnDisk(WatchPath candidate, int depth)
    {
        if (!candidate.IsWindows || !OperatingSystem.IsWindows())
        {
            return false;
        }

        var directory = candidate.Original;
        for (var level = 0; level < depth && !string.IsNullOrEmpty(directory); level++)
        {
            try
            {
                if (File.GetAttributes(directory).HasFlag(FileAttributes.Hidden))
                {
                    return true;
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // An unreadable ancestor carries no observable Hidden attribute.
            }

            directory = Path.GetDirectoryName(directory);
        }

        return false;
    }

    // A submodule is declared relative to its parent's working tree and cannot name a path outside it.
    static bool StaysBelowParent(string path) =>
        !Path.IsPathRooted(path) &&
        !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(segment => segment is "." or "..");

    static PathAdmissionResult Resolve(string path, PathAdmissionContext context)
    {
        if (!context.ResolvesOnDisk)
        {
            return PathAdmissionResult.Admitted(path);
        }

        // Outside Windows a link resolves first, so ".." after it leaves the link's target. On Windows a
        // path that does not exist is refused before it is resolved.
        var directory = OperatingSystem.IsWindows() ? path : SearchPaths.ResolveOnDiskPath(path);
        if (context.RequiresDirectory && !Directory.Exists(directory))
        {
            return PathAdmissionResult.Refused(path, PathRefusal.NotADirectory);
        }

        return PathAdmissionResult.Admitted(OperatingSystem.IsWindows() ? SearchPaths.ResolveOnDiskPath(path) : directory);
    }
}
