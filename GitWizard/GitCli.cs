using System.Diagnostics;
using System.Text;
using LibGit2Sharp;

namespace GitWizard;

/// <summary>
/// Outcome of one git CLI invocation. <see cref="Succeeded"/> is false when git failed to
/// start, timed out or exited non-zero. Status callers own their fallback warning;
/// other operations log failures here according to their invocation mode.
/// <see cref="ExitCode"/> is set when a non-zero exit caused the failure.
/// </summary>
internal sealed record GitCliResult(bool Succeeded, string Output, bool TimedOut = false, int? ExitCode = null);

/// <summary>
/// Runs the git CLI for repository operations and large-repository status queries.
/// </summary>
internal static partial class GitCli
{
    const int DefaultTimeoutMilliseconds = 30_000;

    readonly record struct InvocationOptions(
        string? GitDirectory = null, string? WorkingDirectory = null, TimeProvider? TimeProvider = null,
        int? TimeoutMilliseconds = null, bool StatusOutput = false, bool IndexRefresh = false,
        bool DiscardOutput = false, bool RawOutput = false, string? DisplayCommand = null,
        IReadOnlyDictionary<string, string>? Environment = null, CancellationToken CancellationToken = default);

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
        RunCore(repository, logNonZeroExit: true, arguments);

    internal static Task<GitCliResult> RunAsync(Repository repository, TimeProvider? timeProvider, params string[] arguments) =>
        RunCoreAsync(repository, logNonZeroExit: true, arguments, new InvocationOptions(TimeProvider: timeProvider));

    /// <summary>
    /// Run git like <see cref="Run"/>, but do not log a warning when git exits non-zero.
    /// </summary>
    public static GitCliResult RunQuiet(Repository repository, params string[] arguments) =>
        RunCore(repository, logNonZeroExit: false, arguments);

    /// <summary>
    /// Run git in a working directory, discarding stdout and stderr. The caller logs timeouts and non-zero exit codes.
    /// </summary>
    internal static GitCliResult RunQuietInDirectory(string workingDirectory, int timeoutMilliseconds, string[] arguments) =>
        RunCore(null, logNonZeroExit: false, arguments,
            new InvocationOptions(WorkingDirectory: workingDirectory, TimeoutMilliseconds: timeoutMilliseconds,
                DiscardOutput: true));

    internal static Task<GitCliResult> RunQuietInDirectoryAsync(string workingDirectory, int timeoutMilliseconds,
        TimeProvider? timeProvider, params string[] arguments) =>
        RunCoreAsync(null, logNonZeroExit: false, arguments,
            new InvocationOptions(WorkingDirectory: workingDirectory, TimeoutMilliseconds: timeoutMilliseconds,
                TimeProvider: timeProvider, DiscardOutput: true));

    /// <summary>
    /// Preserve NULs and embedded newlines for porcelain status. The repository caller owns
    /// the once-per-repository fallback warning, including start failures and timeouts.
    /// </summary>
    internal static GitCliResult RunStatus(Repository repository, params string[] arguments) =>
        RunCore(repository, logNonZeroExit: false, arguments, new InvocationOptions(StatusOutput: true));

    /// <summary>
    /// Run git in the repository with a caller-chosen timeout and stdout returned byte-faithfully
    /// (no line re-joining), so NUL-terminated and multi-line values survive. Non-zero exits are not logged.
    /// </summary>
    internal static GitCliResult RunRawQuiet(Repository repository, int timeoutMilliseconds, params string[] arguments) =>
        RunCore(repository, logNonZeroExit: false, arguments,
            new InvocationOptions(TimeoutMilliseconds: timeoutMilliseconds, RawOutput: true));

    /// <summary>
    /// Run git outside any repository (for example <c>ls-remote</c>). <paramref name="displayCommand"/>
    /// replaces the command line in log messages, so a caller whose arguments carry credentials keeps them out of the log.
    /// Cancelling <paramref name="cancellationToken"/> kills the process tree and throws
    /// <see cref="OperationCanceledException"/>; a timeout kills it and returns <see cref="GitCliResult.TimedOut"/>.
    /// </summary>
    internal static Task<GitCliResult> RunDetachedAsync(int timeoutMilliseconds, TimeProvider? timeProvider,
        string displayCommand, CancellationToken cancellationToken, params string[] arguments) =>
        RunCoreAsync(null, logNonZeroExit: false, arguments,
            new InvocationOptions(TimeProvider: timeProvider, TimeoutMilliseconds: timeoutMilliseconds,
                DisplayCommand: displayCommand, CancellationToken: cancellationToken));

    internal static GitCliResult RunGitDirectory(string gitDirectory, params string[] arguments) =>
        RunCore(null, logNonZeroExit: false, arguments, new InvocationOptions(GitDirectory: gitDirectory));

    internal static GitCliResult RunIndexRefresh(Repository repository) =>
        RunCore(repository, logNonZeroExit: true, ["update-index", "--refresh"], new InvocationOptions(IndexRefresh: true));

    internal static async Task<string> ReadGlobalUserEmailAsync()
    {
        var result = await RunCoreAsync(null, logNonZeroExit: false, ["config", "--global", "user.email"])
            .ConfigureAwait(false);
        return result.Succeeded ? result.Output.Trim() : string.Empty;
    }

    static GitCliResult RunCore(Repository? repository, bool logNonZeroExit, string[] arguments,
        InvocationOptions options = default)
    {
        // Synchronous refresh owns the process until exit. The async runner does not capture the caller's context.
        return RunCoreAsync(repository, logNonZeroExit, arguments, options).GetAwaiter().GetResult();
    }

    static async Task<GitCliResult> RunCoreAsync(Repository? repository, bool logNonZeroExit, string[] arguments,
        InvocationOptions options = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            WorkingDirectory = options.WorkingDirectory ?? string.Empty
        };
        ClearRepositoryEnvironment(startInfo);
        foreach (var (name, value) in options.Environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        var workingDirectory = repository?.Info.WorkingDirectory;
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            startInfo.ArgumentList.Add("-C");
            startInfo.ArgumentList.Add(workingDirectory);
        }
        else if (repository is not null || options.GitDirectory is not null)
        {
            startInfo.ArgumentList.Add("--git-dir");
            startInfo.ArgumentList.Add(Path.GetFullPath(options.GitDirectory ?? repository?.Info.Path ??
                throw new InvalidOperationException("Git directory is unavailable.")));
            if (options.GitDirectory is not null)
            {
                startInfo.ArgumentList.Add("--work-tree");
                startInfo.ArgumentList.Add(Path.GetFullPath(options.GitDirectory));
            }
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var commandLine = options.DisplayCommand ?? $"git {string.Join(' ', arguments)}";
        if (options.DisplayCommand is null &&
            (repository is not null || options.GitDirectory is not null || options.WorkingDirectory is not null))
        {
            commandLine += $" ({options.WorkingDirectory ?? workingDirectory ?? options.GitDirectory ?? repository?.Info.Path})";
        }

        try
        {
            return await RunProcess(startInfo, commandLine, logNonZeroExit, options).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, options))
        {
            if (!options.StatusOutput)
            {
                GitWizardLog.LogException(exception, $"Exception running {commandLine}");
            }
            return new GitCliResult(false, string.Empty);
        }
    }

    static async Task<GitCliResult> RunProcess(ProcessStartInfo startInfo, string commandLine, bool logNonZeroExit,
        InvocationOptions options)
    {
        using var process = Process.Start(startInfo);
        if (process == null)
        {
            if (!options.StatusOutput)
            {
                GitWizardLog.Log($"Failed to start {commandLine}", GitWizardLog.LogType.Warning);
            }
            return new GitCliResult(false, string.Empty);
        }

        // Drain both pipes while git runs so a large output cannot block it until the timeout.
        using var timeout = new CancellationTokenSource(
            TimeSpan.FromMilliseconds(options.TimeoutMilliseconds ?? DefaultTimeoutMilliseconds),
            options.TimeProvider ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, options.CancellationToken);
        var cancellationToken = linked.Token;
        if (options.DiscardOutput)
        {
            return await RunDiscardOutputProcessAsync(process, cancellationToken).ConfigureAwait(false);
        }

        StringBuilder? outputBuilder = null;
        var errorOutput = process.StandardError.ReadToEndAsync(cancellationToken);
        using var outputToDiscard = options.IndexRefresh ? process.StandardOutput : null;
        var outputDrain = outputToDiscard?.BaseStream.CopyToAsync(Stream.Null, cancellationToken) ?? Task.CompletedTask;
        Task<string>? rawOutput = null;
        if (options.StatusOutput || options.RawOutput)
        {
            rawOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        }
        else if (!options.IndexRefresh)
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

            options.CancellationToken.ThrowIfCancellationRequested();

            if (!options.StatusOutput)
            {
                GitWizardLog.Log($"{commandLine} timed out", GitWizardLog.LogType.Warning);
            }

            // Do not wait again: an exited parent can leave descendants holding its pipes.
            return new GitCliResult(false, string.Empty, TimedOut: true);
        }

        var error = await errorOutput.ConfigureAwait(false);
        var expectedNeedsUpdate = options.IndexRefresh && process.ExitCode == 1 && string.IsNullOrWhiteSpace(error);
        if (process.ExitCode != 0 && !expectedNeedsUpdate)
        {
            if (logNonZeroExit)
            {
                GitWizardLog.Log($"{commandLine} exited {process.ExitCode}: {error.Trim()}", GitWizardLog.LogType.Warning);
            }

            return new GitCliResult(false, output, ExitCode: process.ExitCode);
        }

        return new GitCliResult(true, output);
    }

    static bool IsCallerCancellation(Exception exception, InvocationOptions options) =>
        exception is OperationCanceledException && options.CancellationToken.IsCancellationRequested;

    static async Task<GitCliResult> RunDiscardOutputProcessAsync(Process process, CancellationToken cancellationToken)
    {
        // Drain both pipes while git runs so large output cannot block it, without waiting for
        // EOF from surviving descendants (such as an SSH ControlMaster or credential daemon)
        // after git itself exits.
        var drainCts = new CancellationTokenSource();
        var outputDrain = Task.CompletedTask;
        var errorDrain = Task.CompletedTask;
        try
        {
            outputDrain = DrainAndDisposeAsync(process.StandardOutput, drainCts.Token);
            errorDrain = DrainAndDisposeAsync(process.StandardError, drainCts.Token);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            return new GitCliResult(false, string.Empty, TimedOut: true);
        }
        finally
        {
            try
            {
                await drainCts.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                _ = DisposeWhenCompleteAsync(drainCts, outputDrain, errorDrain);
            }
        }

        return process.ExitCode == 0
            ? new GitCliResult(true, string.Empty)
            : new GitCliResult(false, string.Empty, ExitCode: process.ExitCode);
    }

    static async Task DrainAndDisposeAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        using (reader)
        {
            try
            {
                await reader.BaseStream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when git exits while a descendant still holds the pipe open.
            }
            catch (ObjectDisposedException)
            {
                // Expected when the process stream is disposed after git exits.
            }
            catch (IOException)
            {
                // Expected when the pipe closes during teardown.
            }
        }
    }

    static async Task DisposeWhenCompleteAsync(CancellationTokenSource drainCts, Task outputDrain, Task errorDrain)
    {
        using (drainCts)
        {
            await Task.WhenAll(outputDrain, errorDrain).ConfigureAwait(false);
        }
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
