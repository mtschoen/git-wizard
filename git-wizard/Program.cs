using GitWizard.Discovery;
using MFTLib;

namespace GitWizard.CLI;

public static partial class Program
{
    const string SessionStartMessage = """
        Session Start Message
        =======================================================================================================================
        git-wizard Session Started
        =======================================================================================================================
        """;

    public static async Task Main()
    {
        var args = Environment.GetCommandLineArgs();

        // Dispatch the elevated --broker child mode for MFT discovery and --watch before startup.
        if (ElevatedEntryPoint.RunBrokerIfRequested(args))
        {
            return;
        }

        if (WindowsDefender.TryRunElevatedHelper(args) is { } helperExitCode)
        {
            Environment.Exit(helperExitCode);
            return;
        }

        var exitCode = await RunAsync(args, Console.Out, Console.Error).ConfigureAwait(false);
        if (exitCode != 0)
        {
            Environment.Exit(exitCode);
        }
    }

    internal static async Task<int> RunAsync(string[] processArguments, TextWriter stdout, TextWriter stderr)
    {
        var logMethod = GitWizardLog.LogMethod;
        var typedLogMethod = GitWizardLog.TypedLogMethod;
        var silentMode = GitWizardLog.SilentMode;
        var verboseMode = GitWizardLog.VerboseMode;
        try
        {
            GitWizardLog.LogMethod = stdout.WriteLine;
            GitWizardLog.TypedLogMethod = null;
            GitWizardLog.SilentMode = false;
            GitWizardLog.VerboseMode = false;
            var runConfiguration = CliParser.ParseProcessArgs(processArguments, stdout, stderr);
            if (runConfiguration.HasParseError)
            {
                GitWizardLog.Log("Aborting due to CLI parsing errors.", GitWizardLog.LogType.Error);
                return 2;
            }

            return await RunCommandCoreAsync(runConfiguration, stdout: stdout, stderr: stderr).ConfigureAwait(false);
        }
        finally
        {
            GitWizardLog.LogMethod = logMethod;
            GitWizardLog.TypedLogMethod = typedLogMethod;
            GitWizardLog.SilentMode = silentMode;
            GitWizardLog.VerboseMode = verboseMode;
        }
    }

    internal static async Task<int> RunCommandCoreAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration? configuration = null,
        RepositoryDiscoveryCoordinator? coordinator = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken cancellationToken = default)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        var originalLogMethod = GitWizardLog.LogMethod;
        try
        {
            switch (runConfiguration.Command)
            {
                case CommandKind.IndexCacheStatus:
                    return await RunIndexCacheStatusAsync(stdout, stderr).ConfigureAwait(false);
                case CommandKind.ClearIndexCache:
                    return await RunIndexCacheClearAsync(stdout, stderr).ConfigureAwait(false);
                case CommandKind.DbSize:
                    await stdout.WriteLineAsync(ByteSizeFormatter.Format(LocalFiles.GetLocalFilesSize())).ConfigureAwait(false);
                    return 0;
                case CommandKind.HelpPrinted:
                    return 0;
                case CommandKind.Sweep:
                    return await RunInventoryAsync(settings => RunSweepAsync(runConfiguration, settings, coordinator, stdout, stderr, cancellationToken)).ConfigureAwait(false);
                case CommandKind.Tags:
                    return await RunInventoryAsync(settings => RunTagsAsync(runConfiguration, settings, coordinator, stdout, stderr, cancellationToken)).ConfigureAwait(false);
                case CommandKind.Branches:
                    return await RunInventoryAsync(settings => RunBranchesAsync(runConfiguration, settings, coordinator, stdout, stderr, cancellationToken)).ConfigureAwait(false);
                case CommandKind.Prune:
                    return await RunInventoryAsync(settings => RunPruneAsync(runConfiguration, settings, coordinator, stdout, stderr, cancellationToken)).ConfigureAwait(false);
                case CommandKind.Remotes:
                    return await RunInventoryAsync(settings => RunRemotesAsync(runConfiguration, settings, coordinator, stdout, stderr, cancellationToken)).ConfigureAwait(false);
                case CommandKind.Contains:
                    return await RunInventoryAsync(settings => RunContainsAsync(runConfiguration, settings, coordinator, stdout, stderr, cancellationToken)).ConfigureAwait(false);
                case CommandKind.Check:
                    return await RunAfterLocalFilesAsync(() => RunCheckAsync(runConfiguration, stdout, cancellationToken)).ConfigureAwait(false);
                case CommandKind.Merge:
                    return await RunInteractiveAsync(settings => TryRunMergeAsync(runConfiguration, settings, stderr, cancellationToken)).ConfigureAwait(false);
                case CommandKind.ScanOnly:
                    return await RunInteractiveAsync(settings => RunScanOnlyAsync(runConfiguration, settings, coordinator, stdout, stderr, cancellationToken)).ConfigureAwait(false);
                case CommandKind.Watch:
                    return await RunAfterLocalFilesAsync(() => RunWatchCommandAsync(
                        runConfiguration, configuration, coordinator, (stdout, stderr), BeginDataFolderOwnership, cancellationToken))
                        .ConfigureAwait(false);
                case CommandKind.Report:
                    return await RunAfterLocalFilesAsync(() => RunDefaultReportCoreAsync(
                        runConfiguration, configuration, coordinator, stdout, stderr, cancellationToken)).ConfigureAwait(false);
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(runConfiguration), runConfiguration.Command, "Unknown command.");
            }
        }
        catch (PathRefusedException exception)
        {
            // The user typed the path, so this is a usage error, printed even under --silent.
            await stderr.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 2;
        }
        finally
        {
            GitWizardLog.LogMethod = originalLogMethod;
        }

        Task<int> RunAfterLocalFilesAsync(Func<Task<int>> run)
        {
            GitWizardLog.LogMethod = stderr.WriteLine;
            return HandleImmediateExitFlags(runConfiguration, stderr) is { } exitCode ? Task.FromResult(exitCode) : run();
        }

        Task<int> RunInventoryAsync(Func<GitWizardConfiguration, Task<int>> run) => RunAfterLocalFilesAsync(async () =>
        {
            var settings = configuration ?? await GetConfigurationAsync(runConfiguration).ConfigureAwait(false);
            return settings is null ? 1 : await run(settings).ConfigureAwait(false);
        });

        Task<int> RunInteractiveAsync(Func<GitWizardConfiguration, Task<int>> run) => RunAfterLocalFilesAsync(async () =>
        {
            var (settings, exitCode) =
                await PrepareInteractiveRunAsync(runConfiguration, configuration, stderr).ConfigureAwait(false);
            return exitCode ?? (settings is null ? 1 : await run(settings).ConfigureAwait(false));
        });
    }

    internal static async Task<int> RunWatchCommandAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration? configuration,
        RepositoryDiscoveryCoordinator? coordinator,
        (TextWriter Stdout, TextWriter Stderr) output,
        Func<ElevatedDataFolderOwnership?> beginOwnership,
        CancellationToken cancellationToken = default)
    {
        using var ownership = beginOwnership();
        LocalFiles.LocalEntryCreated = ownership is null ? null : ownership.Reassign;
        try
        {
            var (interactiveConfiguration, prepareExitCode) =
                await PrepareInteractiveRunAsync(runConfiguration, configuration, output.Stderr).ConfigureAwait(false);
            if (prepareExitCode is { } refusalExitCode)
            {
                return refusalExitCode;
            }

            configuration = interactiveConfiguration;
            if (configuration is null)
            {
                return 1;
            }

            return await RunWatchAsync(runConfiguration, configuration, coordinator, output.Stdout, output.Stderr, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (ownership is not null)
            {
                GitWizardLog.FlushForProcessExit();
            }

            LocalFiles.LocalEntryCreated = null;
        }
    }

    // The session banner, configuration load and Defender setup shared by the report-style commands.
    static async Task<(GitWizardConfiguration? Configuration, int? ExitCode)> PrepareInteractiveRunAsync(
        RunConfiguration runConfiguration, GitWizardConfiguration? configuration, TextWriter stderr)
    {
        if (runConfiguration.SetupDefender && !WindowsDefender.IsActive())
        {
            // A refusal is a command failure, so it is printed even under --silent.
            await stderr.WriteLineAsync(WindowsDefender.UnavailableMessage).ConfigureAwait(false);
            return (null, 1);
        }

        GitWizardLog.Log(SessionStartMessage);
        configuration ??= await GetConfigurationAsync(runConfiguration).ConfigureAwait(false);

        if (configuration is null || !runConfiguration.SetupDefender)
        {
            return (configuration, null);
        }

        GitWizardLog.Log("Setting up Windows Defender exclusions...");
        WindowsDefender.AddExclusionsAfterActiveCheck();

        return (configuration, null);
    }

    static async Task<int> RunIndexCacheClearAsync(TextWriter stdout, TextWriter stderr)
    {
        var result = MftIndexCacheMaintenance.Clear(LocalFiles.GetLocalFilesPath());
        await stdout.WriteLineAsync(result.ToClearText()).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            await stderr.WriteLineAsync("Index cache clear incomplete; see per-drive outcomes and errors above.").ConfigureAwait(false);
        }

        return result.Succeeded ? 0 : 1;
    }

    // Handle the local-file flags before any report is generated
    // (--delete-all-local-files, --clear-cache). A null exit code continues into the command.
    // Diagnostics logged while these flags run go to stderr so stdout carries only the report.
    static int? HandleImmediateExitFlags(RunConfiguration runConfiguration, TextWriter stderr)
    {
        if (runConfiguration.DeleteAllLocalFiles)
        {
            // A refusal is a command failure, so it is printed even under --silent.
            if (!LocalFiles.TryDeleteAllLocalFiles(out var refusal))
            {
                stderr.WriteLine(refusal);
                return 1;
            }

            if (!runConfiguration.RefreshReport)
            {
                return 0;
            }
        }

        if (!runConfiguration.ClearCache)
        {
            return null;
        }

        LocalFiles.ClearCache();
        return runConfiguration.RefreshReport ? null : 0;
    }

    static async Task<GitWizardConfiguration?> GetConfigurationAsync(RunConfiguration runConfiguration)
    {
        var customConfigurationPath = runConfiguration.CustomConfigurationPath;
        if (customConfigurationPath == null)
        {
            return await GitWizardConfiguration.GetGlobalConfigurationAsync().ConfigureAwait(false);
        }

        var configuration = await GitWizardConfiguration.GetConfigurationAtPathAsync(customConfigurationPath).ConfigureAwait(false);
        if (configuration != null)
        {
            return configuration;
        }

        GitWizardLog.Log($"Could not find custom configuration at path: {customConfigurationPath}", GitWizardLog.LogType.Error);
        return null;
    }

    internal static string[]? ParseExplicitPaths(RunConfiguration runConfiguration)
    {
        var argument = runConfiguration.PathsArgument;
        if (string.IsNullOrEmpty(argument))
        {
            return null;
        }

        // If it's a file, read lines from it; otherwise treat as comma-separated.
        var entries = File.Exists(argument)
            ? File.ReadLines(argument)
            : argument.Split(',');

        return [.. entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry))
            .Select(entry => PathAdmission.Require(entry, new PathAdmissionContext { TrimsPadding = true, ResolvesOnDisk = true }))
            .Distinct(StringComparer.Ordinal)];
    }

    internal static bool EnsureUsableSearchPaths(GitWizardConfiguration configuration)
    {
        var admissions = configuration.SearchPaths
            .Select(path => (Path: path, PathAdmission.Evaluate(path, PathAdmissionContext.SearchRoot).Refusal)).ToArray();
        if (admissions.Any(admission => admission.Refusal is null))
        {
            return true;
        }

        GitWizardLog.SilentMode = false;
        // PathAdmission has already said why it refused an unsupported name.
        foreach (var (searchPath, _) in admissions.Where(admission => admission.Refusal != PathRefusal.UnsupportedWindowsName))
        {
            GitWizardLog.Log($"Could not get repository paths at {searchPath} because it is not a directory", GitWizardLog.LogType.Error);
        }

        GitWizardLog.Log(
            $"0 of {configuration.SearchPaths.Count} configured search paths are usable",
            GitWizardLog.LogType.Error);
        return false;
    }
}
