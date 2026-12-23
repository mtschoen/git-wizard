namespace GitWizard;

public enum RepositoryHealthFindingKind
{
    UnhealthySubmodule = 0,
    Unknown = 1,
}

/// <summary>One reason a repository needs attention, worded for a single line of a text report.</summary>
public sealed record RepositoryHealthFinding(RepositoryHealthFindingKind Kind, string Description);

/// <summary>
/// The findings the report model holds beyond a repository's own status flags: unhealthy submodules and
/// states that could not be determined, including those of submodules and linked worktrees. The text
/// report and the exit code both read this, so they cannot disagree.
/// </summary>
public static class RepositoryHealthFindings
{
    public static IEnumerable<RepositoryHealthFinding> Find(GitWizardRepository repository) =>
        Find(repository, string.Empty, string.Empty, includeWorktrees: true);

    /// <summary>The findings of one checkout and its submodules, leaving out its other linked worktrees.</summary>
    internal static IEnumerable<RepositoryHealthFinding> FindInCheckout(GitWizardRepository repository) =>
        Find(repository, string.Empty, string.Empty, includeWorktrees: false);

    /// <summary>
    /// The paths the run was asked about that are not repositories of the report, each with the reason.
    /// Only meaningful when the caller named the paths: in a full inventory these are stale cache entries.
    /// </summary>
    public static IEnumerable<(string Path, RepositoryHealthFinding Finding)> FindUnreadablePaths(GitWizardReport report) =>
        report.DeletedPaths.Select(path => (path, Unknown("path does not exist")))
            .Concat(report.NonRepositoryPaths.Select(path => (path, Unknown("not a git repository"))))
            .OrderBy(entry => entry.path, StringComparer.Ordinal);

    static RepositoryHealthFinding Unknown(string reason) =>
        new(RepositoryHealthFindingKind.Unknown, $"unknown ({reason})");

    // subject is the "worktree x: " text before a finding; submodulePath is the path, ending in '/', of
    // the submodule being walked, relative to the repository or worktree that contains it.
    static IEnumerable<RepositoryHealthFinding> Find(GitWizardRepository repository, string subject, string submodulePath,
        bool includeWorktrees)
    {
        if (repository.RefreshError is { } error)
        {
            var about = submodulePath.Length == 0 ? subject : $"{subject}submodule {submodulePath.TrimEnd('/')}: ";
            var unknown = Unknown($"refresh failed: {error.ReplaceLineEndings(" ")}");
            yield return unknown with { Description = about + unknown.Description };
        }

        foreach (var (path, health) in repository.SubmoduleHealth)
        {
            if (health.Status == SubmoduleHealthStatus.Healthy)
            {
                continue;
            }

            var about = $"{subject}submodule {submodulePath}{path}: ";
            var issues = string.Join("; ", health.Issues);
            if (health.Status == SubmoduleHealthStatus.UpstreamUnknown)
            {
                var unknown = Unknown(issues);
                yield return unknown with { Description = about + unknown.Description };
            }
            else
            {
                yield return new RepositoryHealthFinding(RepositoryHealthFindingKind.UnhealthySubmodule,
                    $"{about}{health.Status} ({issues})");
            }
        }

        foreach (var (path, submodule) in repository.Submodules ?? [])
        {
            if (submodule is null)
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(repository.WorkingDirectory ?? string.Empty, path).Replace('\\', '/');
            foreach (var finding in Find(submodule, subject, $"{submodulePath}{relativePath}/", includeWorktrees))
            {
                yield return finding;
            }
        }

        if (!includeWorktrees)
        {
            yield break;
        }

        foreach (var (path, worktree) in repository.Worktrees ?? [])
        {
            if (worktree is null)
            {
                continue;
            }

            foreach (var finding in Find(worktree, $"{subject}worktree {path}: ", string.Empty, includeWorktrees))
            {
                yield return finding;
            }
        }
    }
}
