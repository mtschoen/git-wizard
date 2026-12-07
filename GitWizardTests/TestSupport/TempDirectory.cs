namespace GitWizardTests.TestSupport;

/// <summary>
/// Owned scratch directory. Every instance lives under one per-process run root inside the system temp
/// folder. Assembly teardown retries cleanup of the whole root, including undisposed fixtures.
/// An interrupted run can leave its root behind; later runs do not touch it.
/// </summary>
sealed class TempDirectory : IDisposable
{
    internal const string RunRootPrefix = "gw-run-";
    static readonly Lazy<string> RunRootPath = new(() => Directory.CreateTempSubdirectory(RunRootPrefix).FullName);
    readonly TextWriter? _cleanupOutput;

    public static string SystemTempPath => System.IO.Path.GetTempPath();

    /// <summary>The directory that holds every <see cref="TempDirectory"/> of this test process.</summary>
    public static string RunRoot => RunRootPath.Value;

    public string Path { get; }

    public TempDirectory(string prefix = "gw-test-", bool create = true, TextWriter? cleanupOutput = null)
    {
        _cleanupOutput = cleanupOutput;
        Path = System.IO.Path.Combine(RunRoot, prefix + Guid.NewGuid().ToString("N"));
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
        }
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
