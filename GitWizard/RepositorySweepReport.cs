using System.Text.RegularExpressions;
using LibGit2Sharp;

namespace GitWizard;

/// <summary>
/// Compact repository-safety inventory for automation and fleet sweeps.
/// </summary>
[Serializable]
public sealed partial class RepositorySweepReport : IPartialDiscoveryReport
{
    public const string CurrentSchemaVersion = "1.0";

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public List<RepositorySweepItem> Repositories { get; set; } = [];
    public PartialDiscoverySummary? Discovery { get; set; }

    /// <summary>
    /// Inspect each repository independently, preserving failures as data so one unreadable
    /// checkout cannot invalidate the complete machine sweep.
    /// </summary>
    public static RepositorySweepReport Scan(IEnumerable<string> repositoryPaths)
    {
        ArgumentNullException.ThrowIfNull(repositoryPaths);

        var report = new RepositorySweepReport();
        foreach (var path in new SortedSet<string>(repositoryPaths, StringComparer.Ordinal))
        {
            report.Repositories.Add(ScanRepository(path, static repositoryPath => new Repository(repositoryPath)));
        }

        return report;
    }

    internal static RepositorySweepItem ScanRepository(string path, Func<string, Repository> openRepository,
        Func<Repository, GitCliResult>? readGitStatus = null)
    {
        var item = new RepositorySweepItem { Path = path };
        try
        {
            using var repository = openRepository(path);
            // A bare repository has no working tree, but its branches and stashes still need the audit.
            if (!repository.Info.IsBare)
            {
                item.DirtyTrackedFiles = CollectDirtyTrackedFiles(repository, readGitStatus);
            }

            var remoteTips = repository.Branches
                .Where(branch => branch.IsRemote && branch.Tip != null)
                .Select(branch => branch.Tip)
                .ToList();
            item.UnpushedBranches = CollectUnpushedBranches(repository, remoteTips);
            if (repository.Info.IsHeadDetached && repository.Head.Tip is { } headTip)
            {
                item.DetachedHeadCommitCount = CountCommitsOnNoRemote(repository, headTip, remoteTips);
            }

            item.StashCount = repository.Stashes.Count();
        }
        catch (Exception exception)
        {
            item.Error = GitWizardRepository.IsOwnershipBlocked(exception)
                ? GitWizardRepository.OwnershipBlockedError
                : exception.Message;
        }

        return item;
    }

    static List<string> CollectDirtyTrackedFiles(Repository repository, Func<Repository, GitCliResult>? readGitStatus)
    {
        const FileStatus trackedChanges =
            FileStatus.NewInIndex |
            FileStatus.ModifiedInIndex |
            FileStatus.DeletedFromIndex |
            FileStatus.RenamedInIndex |
            FileStatus.TypeChangeInIndex |
            FileStatus.ModifiedInWorkdir |
            FileStatus.DeletedFromWorkdir |
            FileStatus.RenamedInWorkdir |
            FileStatus.TypeChangeInWorkdir |
            FileStatus.Unreadable |
            FileStatus.Conflicted;

        // LibGit2 disagrees with Git about submodule ignore precedence, so Git answers for those.
        if (SubmoduleIgnoreSettings.AreDeclared(repository))
        {
            return CollectGitStatusDirtyTrackedFiles(repository, readGitStatus);
        }

        RepositoryStatus status;
        try
        {
            status = repository.RetrieveStatus();
        }
        catch (LibGit2SharpException exception) when (SplitRepositoryIndex.IsUnsupported(exception))
        {
            return CollectGitStatusDirtyTrackedFiles(repository, readGitStatus);
        }

        return [.. status
            .Where(entry => (entry.State & trackedChanges) != 0)
            .Select(entry => entry.FilePath)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
    }

    // Status -z emits the destination first and a second NUL field for rename/copy sources.
    [GeneratedRegex(@"\G(?:(?:[RC][^\x00]|[^\x00][RC]) (?<path>[^\x00]+)\x00[^\x00]+\x00|[^RC\x00]{2} (?<path>[^\x00]+)\x00)")]
    private static partial Regex TrackedStatusPattern();

    static List<string> CollectGitStatusDirtyTrackedFiles(Repository repository,
        Func<Repository, GitCliResult>? readGitStatus)
    {
        var result = readGitStatus?.Invoke(repository) ?? ReadGitStatus(repository);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("Git could not retrieve status.");
        }

        var matches = TrackedStatusPattern().Matches(result.Output);
        var lastMatch = matches.Count == 0 ? null : matches[^1];
        var consumedLength = lastMatch == null ? 0 : lastMatch.Index + lastMatch.Length;
        if (consumedLength != result.Output.Length)
        {
            throw new InvalidOperationException("Git returned unrecognized status output.");
        }

        return [.. matches
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
    }

    // No ignore flag: Git resolves --ignore-submodules over submodule.<name>.ignore in
    // config over .gitmodules over diff.ignoreSubmodules, and keeps staged gitlinks visible.
    static GitCliResult ReadGitStatus(Repository repository) =>
        GitCli.RunStatus(repository, "--no-optional-locks", "status", "--porcelain=v1", "-z",
            "--renames", "--untracked-files=no");

    static int CountCommitsOnNoRemote(Repository repository, Commit tip, List<Commit> remoteTips)
    {
        var filter = new CommitFilter { IncludeReachableFrom = tip };
        if (remoteTips.Count > 0)
        {
            filter.ExcludeReachableFrom = remoteTips;
        }

        return repository.Commits.QueryBy(filter).Count();
    }

    static List<UnpushedBranchInfo> CollectUnpushedBranches(Repository repository, List<Commit> remoteTips)
    {
        var branches = new List<UnpushedBranchInfo>();
        foreach (var branch in repository.Branches.Where(branch => !branch.IsRemote && branch.Tip != null))
        {
            var commitCount = CountCommitsOnNoRemote(repository, branch.Tip, remoteTips);
            if (commitCount > 0)
            {
                branches.Add(new UnpushedBranchInfo
                {
                    Name = branch.FriendlyName,
                    CommitCount = commitCount
                });
            }
        }

        return [.. branches.OrderBy(branch => branch.Name, StringComparer.Ordinal)];
    }
}

[Serializable]
public sealed class RepositorySweepItem
{
    public string Path { get; set; } = string.Empty;
    public List<string> DirtyTrackedFiles { get; set; } = [];
    public List<UnpushedBranchInfo> UnpushedBranches { get; set; } = [];
    public int DetachedHeadCommitCount { get; set; }
    public int StashCount { get; set; }
    public string? Error { get; set; }
}

[Serializable]
public sealed class UnpushedBranchInfo
{
    public string Name { get; set; } = string.Empty;
    public int CommitCount { get; set; }
}
