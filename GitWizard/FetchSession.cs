using System.Collections.Concurrent;

namespace GitWizard;

/// <summary>
/// The fetches of one refresh run, at most one per common git directory. A checkout, its linked
/// worktrees and a separately listed submodule share remote-tracking refs, so they share one fetch
/// and its outcome, and concurrent refreshes cannot collide on ref locks.
/// </summary>
sealed class FetchSession(FetchPrompting prompting, Func<string, int, string[], GitCliResult>? runGit = null)
{
    /// <summary>Starts every failure description, which is how readers of a saved report recognize one.</summary>
    internal const string FailurePrefix = "Fetch failed: ";

    /// <summary>Joins a fetch failure to a later error of the same refresh; never part of a fetch failure.</summary>
    internal const string ErrorSeparator = "; ";

    /// <summary>True when the refresh error reports a failed fetch and nothing else.</summary>
    internal static bool IsOnlyFetchFailure(string refreshError) =>
        refreshError.StartsWith(FailurePrefix, StringComparison.Ordinal) &&
        !refreshError.Contains(ErrorSeparator, StringComparison.Ordinal);

    readonly ConcurrentDictionary<string, Lazy<string?>> _failures =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Fetch every remote of the checkout. Returns null on success, else what failed.</summary>
    internal string? Fetch(string workingDirectory, string commonGitDirectory) =>
        _failures.GetOrAdd(commonGitDirectory, _ => new Lazy<string?>(() => Run(workingDirectory))).Value;

    string? Run(string workingDirectory)
    {
        GitCliResult? result = null;
        var run = runGit ?? GitWizardRepository.FetchRunner(prompting);
        var succeeded = GitWizardRepository.FetchAllRemotes(workingDirectory, prompting, (directory, timeout, arguments) =>
            result = run(directory, timeout, arguments));
        if (succeeded)
        {
            return null;
        }

        // Git's own messages can carry credentials, so only the kind of failure is recorded.
        if (result?.TimedOut == true)
        {
            return FailurePrefix + "git fetch --all timed out";
        }

        return FailurePrefix + (result?.ExitCode is { } exitCode
            ? $"git fetch --all exited with code {exitCode}"
            : "git fetch --all could not be run");
    }
}
