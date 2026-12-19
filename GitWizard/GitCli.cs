using System.Diagnostics;
using System.Text;
using LibGit2Sharp;

namespace GitWizard;

/// <summary>
/// Outcome of one git CLI invocation. <see cref="Succeeded"/> is false when git failed to
/// start, timed out or exited non-zero. Status callers own their fallback warning;
/// other operations log failures here according to their invocation mode.
/// </summary>
internal sealed record GitCliResult(bool Succeeded, string Output, bool TimedOut = false);

/// <summary>
/// Runs the git CLI for repository operations and large-repository status queries.
/// </summary>
internal static class GitCli
{
    const int TimeoutMilliseconds = 30000;

    // Git environment variables that redirect repository, worktree, index, object-store or config
    // lookup. Clearing them ensures child git commands operate on the target repository rather than
    // inheriting overrides from a hook, alias or parent worktree environment.
    static readonly string[] RepositoryEnvironmentVariables =
    [
        "GIT_DIR",
        "GIT_WORK_TREE",
        "GIT_INDEX_FILE",
        "GIT_COMMON_DIR",
        "GIT_OBJECT_DIRECTORY",
        "GIT_ALTERNATE_OBJECT_DIRECTORIES",
        "GIT_IMPLICIT_WORK_TREE",
        "GIT_PREFIX",
        "GIT_GRAFT_FILE",
        "GIT_SHALLOW_FILE",
        "GIT_NO_REPLACE_OBJECTS",
        "GIT_REPLACE_REF_BASE",
        "GIT_CONFIG",
        "GIT_CONFIG_PARAMETERS",
        "GIT_CONFIG_COUNT"
    ];

    internal static void ClearRepositoryEnvironment(ProcessStartInfo startInfo)
    {
        foreach (var variable in RepositoryEnvironmentVariables)
        {
            startInfo.Environment.Remove(variable);
        }
    }

    /// <summary>
    /// Run git in the repository's working directory (or via --git-dir for a bare repository),
    /// logging any failure with the command line and git's stderr.
    /// </summary>
    public static GitCliResult Run(Repository repository, params string[] arguments) =>
        RunAsync(repository, null, arguments).GetAwaiter().GetResult();

    internal static Task<GitCliResult> RunAsync(Repository repository, TimeProvider? timeProvider, params string[] arguments) =>
        RunCoreAsync(repository, logNonZeroExit: true, arguments, timeProvider: timeProvider);

    /// <summary>
    /// Run git like <see cref="Run"/>, but do not log a warning when git exits non-zero.
    /// </summary>
    public static GitCliResult RunQuiet(Repository repository, params string[] arguments) =>
        RunCore(repository, logNonZeroExit: false, arguments);

    /// <summary>
    /// Preserve NULs and embedded newlines for porcelain status. The repository caller owns
    /// the once-per-repository fallback warning, including start failures and timeouts.
    /// </summary>
    internal static GitCliResult RunStatus(Repository repository, params string[] arguments) =>
        RunCore(repository, logNonZeroExit: false, arguments, statusOutput: true);

    internal static GitCliResult RunGitDirectory(string gitDirectory, params string[] arguments) =>
        // Orphan module scans use the same synchronous GitCli contract as repository scans.
        RunCoreAsync(null, logNonZeroExit: false, arguments, gitDirectoryOverride: gitDirectory)
            .GetAwaiter().GetResult();

    internal static GitCliResult RunIndexRefresh(Repository repository) =>
        RunCore(repository, logNonZeroExit: true, ["update-index", "--refresh"], indexRefresh: true);

    internal static async Task<string> ReadGlobalUserEmailAsync()
    {
        var result = await RunCoreAsync(null, logNonZeroExit: false, ["config", "--global", "user.email"])
            .ConfigureAwait(false);
        return result.Succeeded ? result.Output.Trim() : string.Empty;
    }

    static GitCliResult RunCore(Repository repository, bool logNonZeroExit, string[] arguments,
        bool statusOutput = false, bool indexRefresh = false)
    {
        // Synchronous refresh owns the process until exit. The async runner does not capture the caller's context.
        return RunCoreAsync(repository, logNonZeroExit, arguments, (statusOutput, indexRefresh)).GetAwaiter().GetResult();
    }

    static async Task<GitCliResult> RunCoreAsync(Repository? repository, bool logNonZeroExit, string[] arguments,
        (bool Status, bool IndexRefresh) outputMode = default, string? gitDirectoryOverride = null,
        TimeProvider? timeProvider = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        ClearRepositoryEnvironment(startInfo);
        var workingDirectory = repository?.Info.WorkingDirectory;
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            startInfo.ArgumentList.Add("-C");
            startInfo.ArgumentList.Add(workingDirectory);
        }
        else if (repository is not null || gitDirectoryOverride is not null)
        {
            startInfo.ArgumentList.Add("--git-dir");
            startInfo.ArgumentList.Add(Path.GetFullPath(gitDirectoryOverride ?? repository?.Info.Path ??
                throw new InvalidOperationException("Git directory is unavailable.")));
            if (gitDirectoryOverride is not null)
            {
                startInfo.ArgumentList.Add("--work-tree");
                startInfo.ArgumentList.Add(Path.GetFullPath(gitDirectoryOverride));
            }
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var commandLine = $"git {string.Join(' ', arguments)}";
        if (repository is not null || gitDirectoryOverride is not null)
        {
            commandLine += $" ({workingDirectory ?? gitDirectoryOverride ?? repository?.Info.Path})";
        }

        try
        {
            return await RunProcess(startInfo, commandLine, logNonZeroExit, outputMode.Status, outputMode.IndexRefresh,
                timeProvider ?? TimeProvider.System).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (!outputMode.Status)
            {
                GitWizardLog.LogException(exception, $"Exception running {commandLine}");
            }
            return new GitCliResult(false, string.Empty);
        }
    }

    static async Task<GitCliResult> RunProcess(ProcessStartInfo startInfo, string commandLine, bool logNonZeroExit,
        bool statusOutput, bool indexRefresh, TimeProvider timeProvider)
    {
        using var process = Process.Start(startInfo);
        if (process == null)
        {
            if (!statusOutput)
            {
                GitWizardLog.Log($"Failed to start {commandLine}", GitWizardLog.LogType.Warning);
            }
            return new GitCliResult(false, string.Empty);
        }

        // Drain both pipes while git runs so a large output cannot block it until the timeout.
        StringBuilder? outputBuilder = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(TimeoutMilliseconds), timeProvider);
        var cancellationToken = timeout.Token;
        var errorOutput = process.StandardError.ReadToEndAsync(cancellationToken);
        using var outputToDiscard = indexRefresh ? process.StandardOutput : null;
        var outputDrain = outputToDiscard?.BaseStream.CopyToAsync(Stream.Null, cancellationToken) ?? Task.CompletedTask;
        Task<string>? rawOutput = null;
        if (statusOutput)
        {
            rawOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        }
        else if (!indexRefresh)
        {
            outputBuilder = new StringBuilder();
            process.OutputDataReceived += (_, args) => AppendLine(outputBuilder, args.Data);
            process.BeginOutputReadLine();
        }

        string output;
        try
        {
            var exitAndDrains = Task.WhenAll(process.WaitForExitAsync(cancellationToken), errorOutput, outputDrain);
            var raw = await ReadProcessOutputAsync(exitAndDrains, rawOutput ?? Task.FromResult(string.Empty),
                cancellationToken).ConfigureAwait(false);
            output = outputBuilder?.ToString() ?? raw;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            if (!statusOutput)
            {
                GitWizardLog.Log($"{commandLine} timed out", GitWizardLog.LogType.Warning);
            }

            // Do not wait again: an exited parent can leave descendants holding its pipes.
            return new GitCliResult(false, string.Empty, TimedOut: true);
        }

        var error = await errorOutput.ConfigureAwait(false);
        var expectedNeedsUpdate = indexRefresh && process.ExitCode == 1 && string.IsNullOrWhiteSpace(error);
        if (process.ExitCode != 0 && !expectedNeedsUpdate)
        {
            if (logNonZeroExit)
            {
                GitWizardLog.Log($"{commandLine} exited {process.ExitCode}: {error.Trim()}", GitWizardLog.LogType.Warning);
            }

            return new GitCliResult(false, output);
        }

        return new GitCliResult(true, output);
    }

    internal static async Task<string> ReadProcessOutputAsync(Task processExit, Task<string> output,
        CancellationToken cancellationToken)
    {
        // One budget covers both process completion and inherited output handles.
        await Task.WhenAll(processExit, output).WaitAsync(cancellationToken).ConfigureAwait(false);
        return await output.ConfigureAwait(false);
    }

    static void AppendLine(StringBuilder builder, string? line)
    {
        if (line == null)
        {
            return;
        }

        builder.Append(line).Append('\n');
    }
}
