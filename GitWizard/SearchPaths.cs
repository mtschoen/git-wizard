using System.Runtime.InteropServices;

namespace GitWizard;

public static partial class SearchPaths
{
    /// <summary>
    /// Expand environment variables and ~ in a path for display purposes only.
    /// It does not check that the directory exists.
    /// </summary>
    public static string PrettyPrintPath(string path) =>
        ExpandHomeAndEnvironment(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// Expands environment variables, then a leading bare <c>~</c> or <c>~/</c> / <c>~\</c> prefix
    /// to <paramref name="homeDirectory"/>. Shared by every path expander; each keeps only its own tail.
    /// </summary>
    internal static string ExpandHomeAndEnvironment(string path, string homeDirectory)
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
    /// Expand an ignored path, resolving environment variables and ~. It is only compared with other
    /// paths, never opened, so it does not pass through <see cref="PathAdmission"/>.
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
