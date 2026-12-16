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

        // Dispatch MFTLib's elevated journal-broker child mode (launched by --watch's
        // self-elevation) before any other startup work.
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

            return await DispatchAsync(runConfiguration, stdout, stderr).ConfigureAwait(false);
        }
        finally
        {
            GitWizardLog.LogMethod = logMethod;
            GitWizardLog.TypedLogMethod = typedLogMethod;
            GitWizardLog.SilentMode = silentMode;
            GitWizardLog.VerboseMode = verboseMode;
        }
    }

    static async Task<int> DispatchAsync(RunConfiguration runConfiguration, TextWriter stdout, TextWriter stderr)
    {
        switch (runConfiguration.Command)
        {
            case CommandKind.IndexCacheStatus:
                return await RunIndexCacheStatusAsync(stdout, stderr).ConfigureAwait(false);
            case CommandKind.ClearIndexCache:
                return await RunIndexCacheClearAsync(stdout, stderr).ConfigureAwait(false);
            case CommandKind.DbSize:
                await stdout.WriteLineAsync(ByteSizeFormatter.Format(GitWizardApi.GetLocalFilesSize())).ConfigureAwait(false);
                return 0;
            // McMaster already printed the text; don't fall through to a full report.
            case CommandKind.HelpPrinted:
                return 0;
            case CommandKind.Report:
            case CommandKind.Sweep:
            case CommandKind.Tags:
            case CommandKind.Branches:
            case CommandKind.Prune:
            case CommandKind.ScanOnly:
            case CommandKind.Merge:
            case CommandKind.Watch:
                break;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(runConfiguration), runConfiguration.Command, "Unknown command.");
        }

        if (GetImmediateExitCode(runConfiguration, stderr) is { } exitCode)
        {
            return exitCode;
        }

        return await RunCommandCoreAsync(runConfiguration, stdout: stdout, stderr: stderr).ConfigureAwait(false);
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
            GitWizardLog.LogMethod = stderr.WriteLine;
            switch (runConfiguration.Command)
            {
                case CommandKind.Sweep:
                case CommandKind.Tags:
                case CommandKind.Branches:
                case CommandKind.Prune:
                    configuration ??= await GetConfigurationAsync(runConfiguration).ConfigureAwait(false);
                    if (configuration is null)
                    {
                        return 1;
                    }

                    return await (runConfiguration.Command switch
                    {
                        CommandKind.Sweep => RunSweepAsync(runConfiguration, configuration, coordinator, stdout, stderr, cancellationToken),
                        CommandKind.Tags => RunTagsAsync(runConfiguration, configuration, coordinator, stdout, stderr, cancellationToken),
                        CommandKind.Branches => RunBranchesAsync(runConfiguration, configuration, coordinator, stdout, stderr, cancellationToken),
                        _ => RunPruneAsync(runConfiguration, configuration, coordinator, stdout, stderr, cancellationToken),
                    }).ConfigureAwait(false);
                case CommandKind.Merge:
                case CommandKind.ScanOnly:
                    var (interactiveConfiguration, prepareExitCode) =
                        await PrepareInteractiveRunAsync(runConfiguration, configuration, stderr).ConfigureAwait(false);
                    if (prepareExitCode is { } refusalExitCode)
                    {
                        return refusalExitCode;
                    }

                    configuration = interactiveConfiguration;
                    if (configuration is null)
                    {
                        return 1;
                    }

                    if (runConfiguration.Command == CommandKind.Merge)
                    {
                        return await TryRunMergeAsync(runConfiguration, configuration, stderr, cancellationToken).ConfigureAwait(false);
                    }

                    return await RunScanOnlyAsync(runConfiguration, configuration, coordinator, stdout, stderr, cancellationToken).ConfigureAwait(false);
                case CommandKind.Watch:
                    return await RunWatchCommandAsync(
                        runConfiguration, configuration, coordinator, (stdout, stderr), BeginDataFolderOwnership, cancellationToken)
                        .ConfigureAwait(false);
                case CommandKind.Report:
                    return await RunDefaultReportCoreAsync(runConfiguration, configuration, coordinator, stdout, stderr, cancellationToken).ConfigureAwait(false);
                case CommandKind.HelpPrinted:
                case CommandKind.IndexCacheStatus:
                case CommandKind.ClearIndexCache:
                case CommandKind.DbSize:
                    throw new ArgumentOutOfRangeException(
                        nameof(runConfiguration), runConfiguration.Command, "This command exits before RunCommandCoreAsync.");
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(runConfiguration), runConfiguration.Command, "Unknown command.");
            }
        }
        finally
        {
            GitWizardLog.LogMethod = originalLogMethod;
        }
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
        GitWizardApi.LocalEntryCreated = ownership is null ? null : ownership.Reassign;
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

            GitWizardApi.LocalEntryCreated = null;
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
        var result = MftIndexCacheMaintenance.Clear(GitWizardApi.GetLocalFilesPath());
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
    internal static int? GetImmediateExitCode(RunConfiguration runConfiguration, TextWriter stderr)
    {
        var originalLogMethod = GitWizardLog.LogMethod;
        GitWizardLog.LogMethod = stderr.WriteLine;
        try
        {
            return HandleImmediateExitFlags(runConfiguration, stderr);
        }
        finally
        {
            GitWizardLog.LogMethod = originalLogMethod;
        }
    }

    static int? HandleImmediateExitFlags(RunConfiguration runConfiguration, TextWriter stderr)
    {
        if (runConfiguration.DeleteAllLocalFiles)
        {
            // A refusal is a command failure, so it is printed even under --silent.
            if (!GitWizardApi.TryDeleteAllLocalFiles(out var refusal))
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

        GitWizardApi.ClearCache();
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

        // If it's a file, read lines from it
        if (File.Exists(argument))
        {
            return [.. File.ReadLines(argument)
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .Select(line => line.Trim())];
        }

        // Otherwise treat as comma-separated
        return [.. argument.Split(',')
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())];
    }

    internal static bool EnsureUsableSearchPaths(GitWizardConfiguration configuration)
    {
        var usableCount = configuration.SearchPaths.Count(path => GitWizardApi.ExpandSearchPath(path) != null);
        if (usableCount != 0)
        {
            return true;
        }

        GitWizardLog.SilentMode = false;
        foreach (var searchPath in configuration.SearchPaths)
        {
            GitWizardLog.Log($"Could not get repository paths at {searchPath} because it is not a directory", GitWizardLog.LogType.Error);
        }

        GitWizardLog.Log(
            $"{usableCount} of {configuration.SearchPaths.Count} configured search paths are usable",
            GitWizardLog.LogType.Error);
        return false;
    }
}
