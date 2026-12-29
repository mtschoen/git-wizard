using System.Runtime.InteropServices;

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
    internal static string? ExpandSearchPath(string rootPath, string homeDirectory)
    {
        rootPath = ExpandHomeAndEnvironment(rootPath, homeDirectory);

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
