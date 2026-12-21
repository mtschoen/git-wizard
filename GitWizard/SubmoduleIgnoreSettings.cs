using LibGit2Sharp;

namespace GitWizard;

/// <summary>
/// Detects repositories that declare a per-submodule <c>ignore</c> setting. LibGit2's status
/// does not follow Git's precedence for those settings, so the sweep asks Git itself instead.
/// </summary>
static class SubmoduleIgnoreSettings
{
    const string GitmodulesFileName = ".gitmodules";

    /// <summary>
    /// True when the working tree has a <c>.gitmodules</c> file and a
    /// <c>submodule.&lt;name&gt;.ignore</c> key exists in it or in the repository's configuration.
    /// </summary>
    internal static bool AreDeclared(Repository repository)
    {
        var workingDirectory = repository.Info.WorkingDirectory;
        if (string.IsNullOrEmpty(workingDirectory))
        {
            return false;
        }

        var gitmodulesPath = Path.Combine(workingDirectory, GitmodulesFileName);
        if (!File.Exists(gitmodulesPath))
        {
            return false;
        }

        using var repositoryConfig = SharedGitDirectories.OpenCommonConfiguration(repository);
        if (repositoryConfig != null && ContainsIgnoreKey(repositoryConfig))
        {
            return true;
        }

        using var gitmodules = Configuration.BuildFrom(gitmodulesPath);
        return ContainsIgnoreKey(gitmodules);
    }

    static bool ContainsIgnoreKey(Configuration configuration) =>
        configuration.Any(entry =>
            entry.Key.StartsWith("submodule.", StringComparison.OrdinalIgnoreCase)
            && entry.Key.EndsWith(".ignore", StringComparison.OrdinalIgnoreCase));
}
