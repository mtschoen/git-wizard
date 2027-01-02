using System.Text.Json;
using System.Text.Json.Serialization;
using GitWizard.Discovery;

namespace GitWizard.CLI;

public static partial class Program
{
    internal static async Task<int> RunDefaultReportCoreAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration? configuration = null,
        RepositoryDiscoveryCoordinator? coordinator = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken cancellationToken = default)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;
        var updateHandler = new UpdateHandler(runConfiguration.Silent || GitWizardLog.SilentMode ? TextWriter.Null : stderr);
        using var logScope = new ReportLogScope(updateHandler, runConfiguration, stdout, stderr);
        var originalLogMethod = GitWizardLog.LogMethod;
        try
        {
            GitWizardLog.LogMethod = stderr.WriteLine;
            var (interactiveConfiguration, prepareExitCode) =
                await PrepareInteractiveRunAsync(runConfiguration, configuration, stderr).ConfigureAwait(false);
            if (prepareExitCode is { } refusalExitCode)
            {
                return refusalExitCode;
            }

            configuration = interactiveConfiguration;
            if (configuration is null)
            {
                if (!string.IsNullOrEmpty(runConfiguration.CustomConfigurationPath) && !runConfiguration.Silent && !GitWizardLog.SilentMode)
                {
                    await stderr.WriteLineAsync($"Could not load custom configuration at path: {runConfiguration.CustomConfigurationPath}").ConfigureAwait(false);
                }
                return 1;
            }

            var explicitPaths = ParseExplicitPaths(runConfiguration);
            var isFullInventory = explicitPaths == null;

            if (isFullInventory)
            {
                if (await TryOutputCachedReportAsync(runConfiguration, updateHandler, stdout, cancellationToken)
                        .ConfigureAwait(false) is { } cachedExitCode)
                {
                    return cachedExitCode;
                }

                if (!EnsureUsableSearchPaths(configuration))
                {
                    return OutputFailedRun(updateHandler.CaptureRun(), runConfiguration, stdout, 1);
                }
            }

            var report = await GenerateReportForRunAsync(
                runConfiguration, configuration, explicitPaths, updateHandler, coordinator).ConfigureAwait(false);

            await using (report)
            {
                var exitCode = GetDiscoveryExitCode(report.DiscoveryInventory, isFullInventory);
                if (exitCode is { } failureExitCode)
                {
                    if (report.DiscoveryInventory is not null)
                    {
                        RecordDiscoveryDiagnostics(report.DiscoveryInventory, updateHandler);
                    }

                    return OutputFailedRun(updateHandler.CaptureRun(), runConfiguration, stdout, failureExitCode);
                }

                report.Run = updateHandler.CaptureRun();
                if (!await TrySaveReportAsync(runConfiguration, report, stderr, cancellationToken).ConfigureAwait(false))
                {
                    return SaveFailureExitCode;
                }
                report.Run = updateHandler.CaptureRun();

                return OutputReport(report, runConfiguration, stdout);
            }
        }
        finally
        {
            GitWizardLog.LogMethod = originalLogMethod;
        }
    }

    static async Task<int?> TryOutputCachedReportAsync(
        RunConfiguration runConfiguration,
        UpdateHandler updateHandler,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        if (runConfiguration.RebuildReport || runConfiguration.RefreshReport)
        {
            return null;
        }

        var cachedReport = await GitWizardReport.GetCachedReportAsync(cancellationToken).ConfigureAwait(false);
        if (cachedReport is null)
        {
            return null;
        }

        await using (cachedReport)
        {
            var cachedRun = cachedReport.Run ?? new ReportRunSummary();
            cachedReport.Run = cachedRun with
            {
                Warnings = [.. cachedRun.Warnings, .. updateHandler.CaptureRun().Warnings]
            };
            return OutputReport(cachedReport, runConfiguration, stdout, fromCache: true);
        }
    }

    internal static Task<GitWizardReport> GenerateReportForRunAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration configuration,
        string[]? explicitPaths,
        IUpdateHandler updateHandler,
        RepositoryDiscoveryCoordinator? coordinator)
    {
        if (explicitPaths == null)
        {
            var reportOptions = new GitWizardReportOptions
            {
                NoMft = runConfiguration.NoMft,
                FetchRemotes = runConfiguration.Fetch,
                FetchPrompting = FetchPrompting.NonInteractive,
                AllBranches = runConfiguration.AllBranches,
                ComputeLocalCommitCount = !runConfiguration.NoLocalCommitCount,
                SkipWorktrees = runConfiguration.NoWorktrees,
                DiscoveryCoordinator = coordinator,
                DiscoveryPurpose = runConfiguration.RebuildRepositoryList ? DiscoveryPurpose.Rebuild : DiscoveryPurpose.Ordinary,
                AllowRepositoryList = !runConfiguration.RebuildRepositoryList
            };

            return GitWizardReport.GenerateReportAsync(configuration, null, updateHandler, reportOptions);
        }

        var explicitOptions = new GitWizardReportOptions
        {
            NoMft = runConfiguration.NoMft,
            FetchRemotes = runConfiguration.Fetch,
            FetchPrompting = FetchPrompting.NonInteractive,
            AllBranches = runConfiguration.AllBranches,
            ComputeLocalCommitCount = !runConfiguration.NoLocalCommitCount,
            SkipWorktrees = runConfiguration.NoWorktrees
        };
        return GitWizardReport.GenerateReportAsync(configuration, explicitPaths, updateHandler, explicitOptions);
    }

    static void RecordDiscoveryDiagnostics(DiscoveryInventory inventory, UpdateHandler updateHandler)
    {
        using var diagnostics = new StringWriter();
        WriteDiscoveryDiagnostics(inventory, diagnostics);
        foreach (var line in diagnostics.ToString().Split(
            Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
        {
            updateHandler.RecordWarning(line);
        }
    }

    static int OutputFailedRun(ReportRunSummary run, RunConfiguration configuration,
        TextWriter stdout, int exitCode)
    {
        if (configuration.Silent || GitWizardLog.SilentMode)
        {
            return exitCode;
        }

        if (configuration.Json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new { run },
                GetSerializerOptions(configuration, JsonIgnoreCondition.WhenWritingDefault)));
        }
        else
        {
            ReportTextFormatter.WriteRun(stdout, run);
        }
        return exitCode;
    }

    internal static int OutputReport(GitWizardReport report, RunConfiguration runConfiguration, TextWriter stdout,
        bool fromCache = false)
    {
        report.Run ??= new ReportRunSummary();
        var filteredReport = ApplyFilter(runConfiguration, report);
        var unreadablePaths = FindUnreadableExplicitPaths(runConfiguration, filteredReport);
        var exitCode = ReportNeedsAttention(filteredReport) || unreadablePaths.Count > 0 ? 1 : 0;
        if (GitWizardLog.SilentMode || runConfiguration.Silent)
        {
            return exitCode;
        }

        if (runConfiguration.Json)
        {
            WriteReportJson(runConfiguration, filteredReport, stdout);
            stdout.WriteLine();
        }
        else
        {
            ReportTextFormatter.Write(stdout, filteredReport, fromCache, unreadablePaths);
        }
        return exitCode;
    }

    static List<(string Path, RepositoryHealthFinding Finding)> FindUnreadableExplicitPaths(
        RunConfiguration runConfiguration, GitWizardReport report)
    {
        if (string.IsNullOrEmpty(runConfiguration.PathsArgument))
        {
            return [];
        }

        return [.. RepositoryHealthFindings.FindUnreadablePaths(report)
            .Where(entry => string.IsNullOrEmpty(runConfiguration.FilterPattern) ||
                            MatchesFilter(entry.Path, runConfiguration.FilterPattern))];
    }

    /// <summary>
    /// Handle the --merge flag: validate required args, refresh the supplied repos, and merge
    /// them into the existing report at --save-path (atomic write, other entries preserved).
    /// </summary>
    static async Task<int> TryRunMergeAsync(RunConfiguration runConfiguration, GitWizardConfiguration configuration,
        TextWriter stderr, CancellationToken cancellationToken)
    {
        try
        {
            return await RunMergeAsync(runConfiguration, configuration, stderr, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await stderr.WriteLineAsync($"Failed to save report to {runConfiguration.SavePath}: {exception.Message}")
                .ConfigureAwait(false);
            return SaveFailureExitCode;
        }
    }

    static async Task<int> RunMergeAsync(RunConfiguration runConfiguration, GitWizardConfiguration configuration,
        TextWriter stderr, CancellationToken cancellationToken)
    {
        var savePath = runConfiguration.SavePath;
        var explicitPaths = ParseExplicitPaths(runConfiguration);

        if (string.IsNullOrWhiteSpace(savePath) && !string.IsNullOrEmpty(savePath))
        {
            throw new ArgumentException("The save path cannot be whitespace.");
        }

        if (explicitPaths == null || explicitPaths.Length == 0 || string.IsNullOrEmpty(savePath))
        {
            GitWizardLog.Log(
                "--merge requires both --paths (repos to refresh) and --save-path (report to merge into).",
                GitWizardLog.LogType.Error);
            return 2;
        }

        GitWizardLog.Log($"Merging {explicitPaths.Length} repo(s) into {savePath}");
        var updateHandler = new UpdateHandler(stderr);
        var mergeOptions = new GitWizardReportOptions
        {
            FetchRemotes = runConfiguration.Fetch,
            FetchPrompting = FetchPrompting.NonInteractive,
            AllBranches = runConfiguration.AllBranches,
            ComputeLocalCommitCount = !runConfiguration.NoLocalCommitCount,
            SkipWorktrees = runConfiguration.NoWorktrees
        };
        await GitWizardReport.MergeIntoFileAsync(savePath, configuration, explicitPaths, updateHandler,
            mergeOptions, cancellationToken).ConfigureAwait(false);
        return 0;
    }

    static async Task<bool> TrySaveReportAsync(
        RunConfiguration runConfiguration,
        GitWizardReport report,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        // Always save a cache
        var cachePath = GitWizardReport.GetCachedReportPath();
        if (!await TrySaveFileAsync(cachePath, token => report.SaveAsync(cachePath, token), stderr, cancellationToken)
                .ConfigureAwait(false))
        {
            return false;
        }

        var savePath = runConfiguration.SavePath;
        if (savePath == null)
        {
            return true;
        }

        GitWizardLog.Log($"Saving report to {savePath}");
        return await TrySaveFileAsync(savePath, token => report.SaveAsync(savePath, token), stderr, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="save"/> and reports a failure on <paramref name="stderr"/> as
    /// <c>Failed to save report to {path}</c>; every report and inventory save shares it, so the
    /// message and the exit-4 contract match.
    /// </summary>
    static async Task<bool> TrySaveFileAsync(
        string path,
        Func<CancellationToken, Task> save,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        try
        {
            await save(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await stderr.WriteLineAsync($"Failed to save report to {path}: {exception.Message}").ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>
    /// Streams the report JSON to <paramref name="stdout"/> without building the whole document as a
    /// string.
    /// </summary>
    internal static void WriteReportJson(RunConfiguration runConfiguration, GitWizardReport report, TextWriter stdout)
    {
        // Stamp the current schema version so console output never carries
        // a stale version loaded from an older cache.
        report.SchemaVersion = GitWizardReport.CurrentSchemaVersion;
        var options = GetSerializerOptions(runConfiguration, JsonIgnoreCondition.WhenWritingDefault);

        using var jsonWriter = new Utf8JsonWriter(new Utf8TextWriterBuffer(stdout),
            new JsonWriterOptions { Indented = options.WriteIndented, Encoder = options.Encoder });
        JsonSerializer.Serialize(jsonWriter, report, options);
    }

    internal static GitWizardReport ApplyFilter(RunConfiguration runConfiguration, GitWizardReport report)
    {
        if (string.IsNullOrEmpty(runConfiguration.FilterPattern))
        {
            return report;
        }

        return report.CopyWithRepositories(path => MatchesFilter(path, runConfiguration.FilterPattern));
    }

    internal static bool ReportNeedsAttention(GitWizardReport report)
    {
        foreach (var kvp in report.Repositories)
        {
            if (kvp.Value.HasPendingChanges || kvp.Value.LocalOnlyCommits || kvp.Value.BehindRemoteCount > 0 ||
                RepositoryHealthFindings.Find(kvp.Value).Any())
            {
                return true;
            }
        }

        return false;
    }
}
