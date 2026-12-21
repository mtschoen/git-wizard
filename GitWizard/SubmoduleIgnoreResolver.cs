using LibGit2Sharp;

namespace GitWizard;

/// <summary>What Git hides about a submodule when it reports its superproject's status.</summary>
enum SubmoduleIgnore
{
    /// <summary>Nothing is hidden: untracked files, modifications and a new checked-out commit all count.</summary>
    None = 0,

    /// <summary>Untracked files inside the submodule are hidden.</summary>
    Untracked = 1,

    /// <summary>Everything inside the submodule's working tree is hidden; only a new checked-out commit counts.</summary>
    Dirty = 2,

    /// <summary>Neither its working tree nor its checked-out commit is compared with the recorded gitlink.</summary>
    All = 3,
}

/// <summary>
/// Resolves each submodule's <see cref="SubmoduleIgnore"/> value the way Git does: the repository's
/// configuration key <c>submodule.&lt;name&gt;.ignore</c>, then the same key in <c>.gitmodules</c>, then
/// <c>diff.ignoreSubmodules</c>. A value Git does not recognize is skipped at its level.
/// </summary>
static class SubmoduleIgnoreResolver
{
    const string GitmodulesFileName = ".gitmodules";

    /// <summary>
    /// Resolve the value for every declared submodule whose key is in <paramref name="wantedKeys"/>.
    /// The repository configuration and <c>.gitmodules</c> are each read once, however many submodules ask.
    /// </summary>
    internal static Dictionary<string, SubmoduleIgnore> Resolve(Repository repository, string workingDirectory,
        IReadOnlySet<string> wantedKeys)
    {
        var resolved = new Dictionary<string, SubmoduleIgnore>(StringComparer.Ordinal);
        var declared = GitWizardRepository.ParseGitmodules(workingDirectory);
        var gitmodulesPath = Path.Combine(workingDirectory, GitmodulesFileName);
        using var gitmodules = File.Exists(gitmodulesPath) ? Configuration.BuildFrom(gitmodulesPath) : null;
        // Never touch repository.Config: in LibGit2Sharp 0.32.0 the first access installs a
        // configuration built from <Info.Path>/config onto the native handle, dropping a linked
        // worktree's shared <common>/config and wiping its remotes and tracking entries.
        var configPath = Path.Combine(SharedGitDirectories.ResolveCommonDirectory(repository).Path, "config");
        using var repositoryConfig = File.Exists(configPath) ? Configuration.BuildFrom(configPath) : null;
        var fallback = Parse(repositoryConfig?.Get<string>("diff.ignoreSubmodules")?.Value) ?? SubmoduleIgnore.None;
        foreach (var (name, declaredPath) in declared)
        {
            var key = GitWizardRepository.SubmoduleKey(workingDirectory, declaredPath);
            if (!wantedKeys.Contains(key))
            {
                continue;
            }

            resolved[key] = Parse(repositoryConfig?.Get<string>("submodule", name, "ignore")?.Value)
                ?? Parse(gitmodules?.Get<string>("submodule", name, "ignore")?.Value)
                ?? fallback;
        }

        return resolved;
    }

    static SubmoduleIgnore? Parse(string? value) => value switch
    {
        "none" => SubmoduleIgnore.None,
        "untracked" => SubmoduleIgnore.Untracked,
        "dirty" => SubmoduleIgnore.Dirty,
        "all" => SubmoduleIgnore.All,
        _ => null,
    };
}
