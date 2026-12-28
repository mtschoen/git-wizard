using System.Runtime.InteropServices;
using GitWizard.Discovery;

namespace GitWizard;

public static partial class SearchPaths
{
    /// <summary>
    /// Expand a search path, resolving environment variables and ~.
    /// </summary>
    public static string? ExpandSearchPath(string rootPath) =>
        ExpandSearchPath(rootPath, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// Expands a search path against an explicit home directory, so a test can resolve ~ below a
    /// directory it owns instead of the real user profile.
    /// </summary>
    internal static string? ExpandSearchPath(string rootPath, string homeDirectory) =>
        ValidateSearchDirectory(ExpandHomeAndEnvironment(rootPath, homeDirectory));

    internal static string? ExpandDiscoveryRoot(string path, bool retained,
        out (string Path, string Reason, bool ExactRoot)? skip)
    {
        var expanded = PrettyPrintPath(path);
        skip = null;
        if (string.IsNullOrWhiteSpace(expanded))
        {
            return null;
        }
        if (OperatingSystem.IsWindows())
        {
            var extended = IsExtendedWindowsPath(expanded);
            var spelling = extended ? expanded : ResolveWindowsNavigation(expanded);
            if (CandidateAdmissionPolicy.FindTrailingPeriodFolder(spelling) is { } dottedFolder &&
                (extended || retained || LiteralDirectoryMayExist(dottedFolder, out _)))
            {
                skip = (dottedFolder, CandidateAdmissionPolicy.TrailingPeriodReason, false);
                return null;
            }
            if (!extended && spelling.EndsWith(' '))
            {
                if (LiteralDirectoryMayExist(spelling, out var literal))
                {
                    var reason = retained
                        ? "Skipped: retained folder ends in a space and cannot safely be matched to a repository."
                        : @"Skipped: search root ends in a space; use the extended path (\\?\) to scan it without aliasing a sibling.";
                    if (retained && RepositoryCandidateProbe.ExistsAny(RepositoryCandidateProbe.Exists, literal))
                    {
                        reason = CandidateAdmissionPolicy.TrailingSpaceReason;
                    }
                    skip = (spelling, reason, retained);
                    return null;
                }

                if (retained)
                {
                    // The literal directory is absent: treat the suffix as saved-list padding.
                    return ResolveOnDiskPath(spelling.TrimEnd());
                }
            }
        }

        return retained ? ResolveOnDiskPath(expanded) : ValidateSearchDirectory(expanded);
    }

    /// <summary>
    /// Resolves a saved repository-list entry for ordinary cached refresh. On Windows,
    /// returns <see langword="null"/> when a trailing-space path's literal directory exists
    /// or cannot be ruled out, so callers preserve the entry without probing a sibling.
    /// </summary>
    public static string? ResolveCachedRefreshPath(string savedPath)
    {
        if (!OperatingSystem.IsWindows() || !savedPath.EndsWith(' '))
        {
            return savedPath.Trim();
        }

        var spelling = IsExtendedWindowsPath(savedPath) ? savedPath : ResolveWindowsNavigation(savedPath);
        return LiteralDirectoryMayExist(spelling, out _) ? null : savedPath.Trim();
    }

    static bool IsExtendedWindowsPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
        path.StartsWith(@"\??\", StringComparison.Ordinal);

    // Only test existence here. Normal Windows validation can trim the leaf.
    static bool LiteralDirectoryMayExist(string spelling, out string literalPath)
    {
        spelling = spelling.Replace('/', '\\');
        if (IsExtendedWindowsPath(spelling))
        {
            literalPath = spelling;
        }
        else if (spelling.StartsWith(@"\\", StringComparison.Ordinal))
        {
            literalPath = @"\\?\UNC\" + spelling[2..];
        }
        else
        {
            literalPath = @"\\?\" + spelling;
        }
        try
        {
            return (File.GetAttributes(literalPath) & FileAttributes.Directory) != 0;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    // GetFullPath also trims significant characters. Use it only to anchor a relative
    // path, then remove navigation components without changing the surviving names.
    static string ResolveWindowsNavigation(string path)
    {
        var root = Path.GetPathRoot(path) ?? string.Empty;
        var anchor = Path.IsPathFullyQualified(path) ? root : Path.GetFullPath(root.Length == 0 ? "." : root);
        var components = new List<string>();
        foreach (var component in path[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (component == "..")
            {
                if (components.Count > 0)
                {
                    components.RemoveAt(components.Count - 1);
                }
                else
                {
                    anchor = Path.GetDirectoryName(anchor) ?? anchor;
                }
            }
            else if (component != ".")
            {
                components.Add(component);
            }
        }

        return Path.Join(anchor, string.Join('\\', components));
    }

    static string? ValidateSearchDirectory(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return null;
        }

        var candidate = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? rootPath
            : ResolveOnDiskPath(rootPath);
        if (!Directory.Exists(candidate))
        {
            return null;
        }

        return RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? ResolveOnDiskPath(candidate)
            : candidate;
    }

    /// <summary>
    /// Expand environment variables and ~ in a path for display purposes only.
    /// Unlike ExpandSearchPath, this does NOT validate that the directory exists.
    /// </summary>
    public static string PrettyPrintPath(string path) =>
        ExpandHomeAndEnvironment(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// Expands environment variables, then a leading bare <c>~</c> or <c>~/</c> / <c>~\</c> prefix
    /// to <paramref name="homeDirectory"/>. Shared by every path expander; each keeps only its own tail.
    /// </summary>
    static string ExpandHomeAndEnvironment(string path, string homeDirectory)
    {
        path = Environment.ExpandEnvironmentVariables(path);

        if (path == "~")
        {
            return homeDirectory;
        }

        if (!path.StartsWith("~/", StringComparison.Ordinal) && !path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return path;
        }

        var suffix = path[2..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return suffix.Length == 0
            ? homeDirectory
            : Path.Join(homeDirectory, suffix);
    }

    internal static StringComparison PathComparison =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    internal static StringComparer PathComparer =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    internal static string NormalizePath(string path)
    {
        var fullPath = Path.GetFullPath(path);

        // Trim trailing separators, but preserve drive root paths (e.g. "C:\")
        // because "C:" without a trailing slash is a relative path on Windows.
        var root = Path.GetPathRoot(fullPath);
        if (fullPath.Length > 1 && fullPath != root)
        {
            fullPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? fullPath.ToLowerInvariant()
            : fullPath;
    }

    internal static bool IsDriveRoot(string normalizedPath)
    {
        // e.g. "c:" on Windows or "/" on Unix
        var root = Path.GetPathRoot(normalizedPath);
        return root != null && string.Equals(
            normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            PathComparison);
    }

    /// <summary>
    /// Expand an ignored path, resolving environment variables and ~.
    /// Unlike <see cref="ExpandSearchPath"/>, this does not validate that the directory exists.
    /// </summary>
    public static string? ExpandIgnoredPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return ResolveOnDiskPath(
            ExpandHomeAndEnvironment(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
    }

    /// <summary>
    /// Expand a collection of ignored paths, resolving environment variables and ~.
    /// </summary>
    public static List<string> ExpandIgnoredPaths(IEnumerable<string> ignoredPaths)
    {
        return [.. ignoredPaths
            .Select(ExpandIgnoredPath)
            .Where(path => !string.IsNullOrEmpty(path))
            .Cast<string>()];
    }
}
