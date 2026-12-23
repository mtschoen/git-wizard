using System.Collections.Concurrent;
using GitWizard;
using LibGit2Sharp;

namespace GitWizardTests.TestSupport;

// Log capture and repository config helpers shared by the upstream diagnostic fixtures.
public abstract class UpstreamDiagnosticsFixture
{
    private protected const string DiagnosticMarker = "does not name a configured remote";

    private protected Action<string?> _originalLogMethod = Console.WriteLine;
    private protected bool _originalSilentMode;
    private protected readonly ConcurrentQueue<string> _loggedMessages = new();

    [SetUp]
    public void SetUp()
    {
        _loggedMessages.Clear();
        _originalLogMethod = GitWizardLog.LogMethod;
        _originalSilentMode = GitWizardLog.SilentMode;
        GitWizardLog.SilentMode = false;
        GitWizardLog.LogMethod = message =>
        {
            if (message != null)
            {
                _loggedMessages.Enqueue(message);
            }
        };
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.SilentMode = _originalSilentMode;
        GitWizardLog.LogMethod = _originalLogMethod;
    }

    private protected int DiagnosticsFor(string branchName) =>
        _loggedMessages.Count(message =>
            message.Contains(branchName, StringComparison.Ordinal) &&
            message.Contains(DiagnosticMarker, StringComparison.Ordinal));

    private protected int ExceptionRecordsFor(string branchName) =>
        _loggedMessages.Count(message =>
            message.Contains(branchName, StringComparison.Ordinal) &&
            message.Contains("Exception", StringComparison.Ordinal));

    private protected static void SetUpstreamRemote(string repositoryPath, string branchName, string remoteValue)
    {
        // Keep the branch name dot-free: the config key is composed by string, and a
        // dotted branch name would not parse back as the same section.
        using var repository = new Repository(repositoryPath);
        repository.Config.Set($"branch.{branchName}.remote", remoteValue);
        repository.Config.Set($"branch.{branchName}.merge", $"refs/heads/{branchName}");
    }

    /// <summary>
    /// Write a <c>branch.&lt;name&gt;.remote</c> value directly into the config file rather than
    /// through <c>git config</c> or <c>Configuration.Set</c>: a value large enough to
    /// exceed a pipe's buffer (git-wizard#197 round-6 review) also exceeds the ~32K Windows
    /// command-line length limit, so it cannot be passed as a process argument at all.
    /// </summary>
    private protected static void SetUpstreamRemoteDirectlyInConfigFile(string repositoryPath, string branchName, string remoteValue)
    {
        var configPath = Path.Combine(repositoryPath, ".git", "config");
        File.AppendAllText(configPath,
            $"\n[branch \"{branchName}\"]\n\tremote = {remoteValue}\n\tmerge = refs/heads/{branchName}\n");
    }

    private protected static void CheckoutBranch(string repositoryPath, string branchName)
    {
        using var repository = new Repository(repositoryPath);
        Commands.Checkout(repository, repository.Branches[branchName]);
    }

    private protected static string GitDirectory(string repositoryPath) =>
        Path.Combine(repositoryPath, ".git").Replace('\\', '/');

    private protected static string WriteIncludeFile(string directory, string fileName, string contents)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        File.WriteAllText(path, contents);
        return path;
    }

    /// <summary>
    /// Register a <c>gitdir:</c> conditional include matched exactly against
    /// <paramref name="gitDirectory"/> (forward slashes, no trailing slash - the form git's own
    /// documentation uses for a single repository; a trailing slash turns the pattern into a
    /// <c>**</c>-suffixed glob for a group of repositories and, verified empirically against git
    /// 2.46 on Windows, does not match the exact directory it is anchored to) that pulls in
    /// <paramref name="includeFilePath"/>. Only config resolution with repository context (native
    /// <c>Branch.TrackedBranch</c>) evaluates conditional includes; a standalone
    /// <c>Configuration.BuildFrom</c> read of the base config file never sees the override.
    /// </summary>
    private protected static void AddConditionalInclude(string repositoryPath, string gitDirectory, string includeFilePath)
    {
        TempRepoFixture.RunGit(repositoryPath, "config", "--add",
            $"includeIf.gitdir:{gitDirectory}.path", includeFilePath.Replace('\\', '/'));
    }
}
