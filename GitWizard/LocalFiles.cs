namespace GitWizard;

public static partial class LocalFiles
{
    const string GitWizardFolder = ".GitWizard";
    const string RepositoryPathListFileName = "repositories.txt";
    const string LogFolder = "Logs";

    // Reused line separators for splitting the cached repository-path file
    // (CA1861: avoid allocating the array on every call).
    static readonly string[] LineSeparators = ["\r\n", "\n"];

    /// <summary>
    /// The non-empty GITWIZARD_HOME value marking an isolated run, or null. The only reader of the variable.
    /// </summary>
    internal static string? HomeOverride
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("GITWIZARD_HOME");
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }
    public static string GetLocalFilesPath()
    {
        // A non-empty GITWIZARD_HOME env var redirects the data dir. Tests use it to isolate
        // off the real ~/.GitWizard (see TestUtilities.RedirectLocalFilesToTemp); it also makes
        // the config relocatable for any user who wants it elsewhere.
        var overridePath = HomeOverride;
        if (!string.IsNullOrEmpty(overridePath))
        {
            return overridePath;
        }

        var homeFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(homeFolder, GitWizardFolder);
    }

    public static string GetLogFolderPath()
    {
        return Path.Combine(GetLocalFilesPath(), LogFolder);
    }

    public static void EnsureLocalFolderExists()
    {
        var path = GetLocalFilesPath();
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
            LocalEntryCreated?.Invoke();
        }
    }

    /// <summary>
    /// Get the path to the file where cached repository paths are stored.
    /// </summary>
    /// <returns>The path to the file where cached repository paths are stored.</returns>
    public static string GetCachedRepositoryListPath()
    {
        return Path.Combine(GetLocalFilesPath(), RepositoryPathListFileName);
    }
    public static void ClearCache()
    {
        try
        {
            var cachedRepositoryListPath = GetCachedRepositoryListPath();
            if (File.Exists(cachedRepositoryListPath))
            {
                File.Delete(cachedRepositoryListPath);
            }

            var cachedReportPath = GitWizardReport.GetCachedReportPath();
            if (File.Exists(cachedReportPath))
            {
                File.Delete(cachedReportPath);
            }

            GitWizardReport.ResetCachedReport();
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, "Caught exception trying to clear cache");
        }
    }

    /// <summary>
    /// Get the cached list of repository paths
    /// </summary>
    /// <returns>An array containing the cached paths</returns>
    public static Task<string[]?> GetCachedRepositoryPathsAsync(CancellationToken cancellationToken = default) =>
        ReadCachedRepositoryPathsAsync(preserveWindowsNames: false, cancellationToken);

    // Reconciliation compares saved paths with literal filesystem observations.
    internal static Task<string[]?> ReadRepositoryPathsForDiscoveryAsync(CancellationToken cancellationToken) =>
        ReadCachedRepositoryPathsAsync(preserveWindowsNames: OperatingSystem.IsWindows(), cancellationToken);

    static async Task<string[]?> ReadCachedRepositoryPathsAsync(bool preserveWindowsNames, CancellationToken cancellationToken)
    {
        var fileName = GetCachedRepositoryListPath();
        if (!File.Exists(fileName))
        {
            return null;
        }

        var paths = await File.ReadAllTextAsync(fileName, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(paths))
        {
            return null;
        }

        if (!preserveWindowsNames)
        {
            return paths.Split(LineSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        return [.. paths.Split(LineSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => path.EndsWith(' ') && Path.IsPathFullyQualified(path) ? path : path.Trim())
            .Where(path => path.Length > 0)];
    }

    public static async Task SaveCachedRepositoryPathsAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        EnsureLocalFolderExists();
        var path = GetCachedRepositoryListPath();
        var content = string.Join(Environment.NewLine, paths);
        await GitWizardReport.WriteAtomicAsync(path,
            (stream, token) => stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(content), token).AsTask(),
            cancellationToken).ConfigureAwait(false);
        // Atomic replacement publishes a new file entry on every write, so ownership repair applies
        // to overwrites as well as initial creation.
        LocalEntryCreated?.Invoke();
    }

    /// <summary>
    /// Get the total size in bytes of the GitWizard local files folder (~/.GitWizard/).
    /// Returns 0 if the folder does not exist. Includes hidden and system files.
    /// </summary>
    public static long GetLocalFilesSize()
    {
        var path = GetLocalFilesPath();
        if (!Directory.Exists(path))
        {
            return 0;
        }

        return GetDirectorySize(path);
    }

    /// <summary>
    /// Recursively calculate total size of all files in <paramref name="path"/>.
    /// Includes hidden and system files. Skips directories/files that cause access or I/O errors.
    /// </summary>
    static long GetDirectorySize(string path)
    {
        long totalSize = 0;

        try
        {
            var dirInfo = new DirectoryInfo(path);
            foreach (var file in dirInfo.GetFiles())
            {
                totalSize += file.Length;
            }

            foreach (var subDir in dirInfo.GetDirectories())
            {
                totalSize += GetDirectorySize(subDir.FullName);
            }
        }
        catch (UnauthorizedAccessException exception)
        {
            // Directory or file access denied: skip it and continue counting.
            GitWizardLog.Log($"GetDirectorySize: skipping inaccessible path: {exception.Message}", GitWizardLog.LogType.Verbose);
        }
        catch (IOException exception)
        {
            // I/O error reading directory: skip it and continue counting.
            GitWizardLog.Log($"GetDirectorySize: I/O error, skipping: {exception.Message}", GitWizardLog.LogType.Verbose);
        }

        return totalSize;
    }
}
