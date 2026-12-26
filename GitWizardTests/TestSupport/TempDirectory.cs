using GitWizard;

namespace GitWizardTests.TestSupport;

/// <summary>
/// Owned scratch directory. Every instance lives under one per-process run root inside the system temp
/// folder. Assembly teardown retries cleanup of the whole root, including undisposed fixtures.
/// An interrupted run leaves its root behind; a later run deletes it once <see cref="TestRunOwnership"/>
/// shows that its process is gone.
/// </summary>
sealed class TempDirectory : IDisposable
{
    internal const string RunRootPrefix = "gw-run-";
    internal const int WindowsMaxTempRootLength = 100;
    static readonly Lazy<string> RunRootPath = new(CreateRunRoot);
    static int _nextDirectoryNumber;
    readonly TextWriter? _cleanupOutput;

    public static string SystemTempPath => System.IO.Path.GetTempPath();

    /// <summary>The directory that holds every <see cref="TempDirectory"/> of this test process.</summary>
    public static string RunRoot => RunRootPath.Value;

    /// <summary>
    /// Points this process's TMPDIR at the physical temp folder. The product reports resolved paths, so a
    /// path built from a linked temp folder (macOS reaches its own through the /var link) would never match.
    /// Changing the variable covers every reader: the runtime, the product and child processes.
    /// </summary>
    internal static void UsePhysicalSystemTempPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var configured = System.IO.Path.TrimEndingDirectorySeparator(SystemTempPath);
        var physical = ResolvePhysicalPath(configured);
        if (!string.Equals(configured, physical, StringComparison.Ordinal))
        {
            Environment.SetEnvironmentVariable("TMPDIR", physical);
        }
    }

    internal static string ResolvePhysicalPath(string path) =>
        SearchPaths.ResolveSymbolicLinks(
            path, candidate => new DirectoryInfo(candidate).LinkTarget, Environment.CurrentDirectory);

    internal static void EnsureWindowsTempPathBudget() =>
        EnsureWindowsTempPathBudget(SystemTempPath, OperatingSystem.IsWindows());

    internal static void EnsureWindowsTempPathBudget(string tempPath, bool isWindows)
    {
        if (!isWindows)
        {
            return;
        }

        var normalized = System.IO.Path.TrimEndingDirectorySeparator(tempPath);
        if (normalized.Length > WindowsMaxTempRootLength)
        {
            throw new InvalidOperationException(
                $"Windows TEMP root '{normalized}' is {normalized.Length} characters, exceeding the {WindowsMaxTempRootLength}-character budget for linked-worktree test fixtures. Select a shorter TEMP/TMP root before running GitWizardTests.");
        }
    }

    public string Path { get; }

    public TempDirectory(string prefix = "gw-test-", bool create = true, TextWriter? cleanupOutput = null)
    {
        _cleanupOutput = cleanupOutput;
        // The run root already isolates processes. Keep child names short because Git
        // embeds both the repository and checkout names in linked-worktree metadata paths.
        var directoryNumber = Interlocked.Increment(ref _nextDirectoryNumber);
        Path = System.IO.Path.Combine(RunRoot, $"{prefix}{directoryNumber:x8}");
        if (create)
        {
            Directory.CreateDirectory(Path);
        }
    }

    /// <summary>
    /// Removes the run root, including anything a fixture failed to delete or never disposed, and reports
    /// each tree that still cannot be deleted. Called once when the test assembly finishes.
    /// </summary>
    public static void DeleteRunRoot()
    {
        if (RunRootPath.IsValueCreated)
        {
            TempDirectoryCleanup.DeleteOrReport(RunRoot);
            TestRunOwnership.Release(RunRoot);
        }
    }

    static string CreateRunRoot()
    {
        var root = Directory.CreateTempSubdirectory(RunRootPrefix).FullName;
        TestRunOwnership.Claim(root);
        return root;
    }

    public static void DeleteTree(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        var normalizedTarget = System.IO.Path.TrimEndingDirectorySeparator(directory);
        var normalizedTemp = System.IO.Path.TrimEndingDirectorySeparator(SystemTempPath);
        if (string.Equals(normalizedTarget, normalizedTemp, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (Directory.Exists(directory))
        {
            TempDirectoryCleanup.ClearReadOnly(directory);
            Directory.Delete(directory, recursive: true);
        }
    }

    public void Dispose() => TempDirectoryCleanup.DeleteOrReport(Path, _cleanupOutput);
}
