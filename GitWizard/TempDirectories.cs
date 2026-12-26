
namespace GitWizard;

/// <summary>
/// The default temp-directory exclusion shared by discovery and Live. Unless
/// <see cref="GitWizardConfiguration.IncludeTempDirectories"/> is set, a path that is, or sits
/// under, a temp directory is not treated as a repository root: every profile's
/// <c>AppData\Local\Temp</c> on Windows (any <c>&lt;drive&gt;:\Users\&lt;name&gt;\AppData\Local\Temp</c>),
/// the process's own %TEMP%/%TMP%, and <c>/tmp</c> plus $TMPDIR when set. <see cref="IsTempPath(string)"/>
/// stays syntactic and I/O-free, while process temp-root capture and concrete expansion resolve
/// symbolic links outside Windows so linked roots (such as macOS <c>$TMPDIR</c> and <c>/tmp</c>)
/// match resolved candidates.
/// </summary>
static class TempDirectories
{
    static readonly string[] TempEnvironmentVariables = ["TEMP", "TMP", "TMPDIR"];

    // Captured once: environment variables do not change during a process run, and recursive
    // discovery calls IsTempPath once per directory on the volume.
    static readonly WatchPath[] ProcessTempRoots = CaptureProcessTempRoots();

    /// <summary>
    /// Replaces the temporary-directory decision for every caller, so a test can place a temporary
    /// directory inside a tree that is not itself temporary. Tests using it are non-parallelizable.
    /// </summary>
    internal static Func<string, bool>? IsTempPathOverride { get; set; }

    public static bool IsTempPath(string path)
    {
        if (IsTempPathOverride is { } decide)
        {
            return decide(path);
        }

        return IsTempPath(path, ProcessTempRoots);
    }

    internal static bool IsTempPath(string path, IReadOnlyList<WatchPath> processTempRoots)
    {
        var parsed = WatchPath.Parse(path);
        if (IsWindowsProfileTempPath(parsed))
        {
            return true;
        }

        foreach (var root in processTempRoots)
        {
            if (parsed.IsUnderOrEqual(root))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The existing directories under <paramref name="searchRoot" />'s volume that
    /// <see cref="IsTempPath(string)" /> treats as temporary, as concrete paths a directory walk can prune:
    /// every profile's <c>AppData\Local\Temp</c> on a Windows drive, and the process's temp roots.
    /// </summary>
    public static IReadOnlyList<string> ExpandConcretePaths(string searchRoot)
    {
        var candidates = ExpandTempRootPaths(
            ReadTempEnvironmentVariables(),
            OperatingSystem.IsWindows() ? null : SearchPaths.ResolveOnDiskPath).ToList();

        var parsedRoot = WatchPath.Parse(searchRoot);
        if (parsedRoot.IsWindows && parsedRoot.Volume is { Length: 1 } volume)
        {
            candidates.AddRange(EnumerateProfileTempDirectories($"{volume}:{Path.DirectorySeparatorChar}"));
        }

        return (string[])[.. candidates
            .Where(candidate => Path.IsPathFullyQualified(candidate) && Directory.Exists(candidate) && IsTempPath(candidate))
            .Distinct(WatchPath.StringComparer)];
    }

    internal static IEnumerable<string> ExpandTempRootPaths(
        IEnumerable<string> environmentValues,
        Func<string, string>? resolvePath)
    {
        foreach (var raw in environmentValues.Append("/tmp"))
        {
            if (string.IsNullOrEmpty(raw))
            {
                continue;
            }

            yield return raw;
            if (resolvePath is not null && raw.StartsWith('/'))
            {
                yield return resolvePath(raw);
            }
        }
    }

    internal static WatchPath[] BuildTempRoots(
        IEnumerable<string> environmentValues,
        Func<string, string?>? readLinkTarget)
    {
        Func<string, string>? resolvePath = readLinkTarget is null
            ? null
            : path => SearchPaths.ResolveSymbolicLinks(path, readLinkTarget);
        return [.. ExpandTempRootPaths(environmentValues, resolvePath)
            .Select(WatchPath.Parse)
            .Distinct()];
    }

    static string[] EnumerateProfileTempDirectories(string driveRoot)
    {
        try
        {
            return [.. Directory.EnumerateDirectories(Path.Combine(driveRoot, "Users")).Select(profile => Path.Combine(profile, "AppData", "Local", "Temp"))];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // Syntactic match for <drive>:\Users\<name>\AppData\Local\Temp (or anywhere under it), for
    // any drive letter and any profile name, so scratch repositories under other accounts'
    // profiles (CI runners, service accounts) are covered without enumerating the filesystem.
    // WatchPath.Comparison renders a Windows path with '/' separators, so a plain split yields
    // the segments.
    static bool IsWindowsProfileTempPath(WatchPath path)
    {
        if (!path.IsWindows)
        {
            return false;
        }

        var segments = path.Comparison.Split('/');
        return segments.Length >= 6
            && segments[0].Length == 2
            && segments[0][1] == ':'
            && char.IsAsciiLetter(segments[0][0])
            && segments[1].Equals("users", StringComparison.OrdinalIgnoreCase)
            && segments[2].Length > 0
            && segments[3].Equals("appdata", StringComparison.OrdinalIgnoreCase)
            && segments[4].Equals("local", StringComparison.OrdinalIgnoreCase)
            && segments[5].Equals("temp", StringComparison.OrdinalIgnoreCase);
    }

    static IEnumerable<string> ReadTempEnvironmentVariables() => TempEnvironmentVariables
        .Select(Environment.GetEnvironmentVariable)
        .OfType<string>()
        .Where(value => value.Length > 0);

    // Both syntaxes are captured unconditionally: WatchPath.IsUnderOrEqual never matches across
    // the Windows/POSIX syntax boundary, so a Windows host's temporary-directory root simply never matches a
    // POSIX path and /tmp never matches a Windows path.
    static WatchPath[] CaptureProcessTempRoots() =>
        [.. ExpandTempRootPaths(
                ReadTempEnvironmentVariables(),
                OperatingSystem.IsWindows() ? null : SearchPaths.ResolveOnDiskPath)
            .Select(WatchPath.Parse)
            .Distinct()];
}
