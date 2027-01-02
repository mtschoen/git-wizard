using System.Collections.Concurrent;
using System.Globalization;
using LibGit2Sharp;

namespace GitWizard;

readonly record struct GitWizardRepositoryRefreshContext(
    RefreshSizeTally? SizeTally, CancellationToken CancellationToken, FetchSession? Fetch = null,
    bool SkipWorktrees = false, CommonRepositoryRefreshCache? SharedBranches = null, bool IsNestedWorktreeRefresh = false);

// One refresh owns these slots. Hold a slot only during a local-commit or branch
// pass; release it before refreshing a child or taking another repository's gate.
internal sealed class CommonRepositoryRefreshCache
{
    readonly ConcurrentDictionary<string, Slot> _slots = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal Slot GetSlot(string commonDirectory) => _slots.GetOrAdd(commonDirectory, static _ => new Slot());

    internal sealed class Slot
    {
        bool? _canShareBranches;

        internal Lock Gate { get; } = new();
        internal LocalCommitSnapshot? LocalCommits { get; set; }
        internal BranchSnapshot? Branches { get; set; }

        // HasUpstream and its diagnostics depend on the effective checkout config.
        // Probe once, on reuse only. If config may vary, share tip calculations
        // but let each checkout resolve its own upstreams.
        internal bool CanShareBranches(Repository repository) =>
            _canShareBranches ??= GitCli.RunRawQuiet(repository, 5_000,
                "config", "--includes", "--name-only", "--get-regexp",
                @"^(includeif\..*\.path|extensions\.worktreeconfig)$").ExitCode == 1;
    }

    internal sealed record LocalCommitSnapshot(
        IReadOnlyDictionary<string, string>? DeletedOnRemote,
        int Count, IReadOnlySet<string> LocalTips, IReadOnlySet<string> LocalOnlyTips);

    internal readonly record struct BranchKey(
        string? DefaultBranch, string? ComparisonTip, string? BaseBranch, string? BaseTip,
        bool AllBranches, bool HasLocalOnlyTips, bool IsShallow,
        IReadOnlyDictionary<string, string>? DeletedOnRemote);

    internal sealed record BranchSnapshot(
        BranchKey Key, IReadOnlyList<BranchInfo>? Branches, int LocalOnlyCount,
        DateTimeOffset? OldestLocalOnlyDate, IReadOnlyList<BranchDivergenceCacheEntry>? CacheEntries)
    {
        internal static List<BranchInfo>? CopyBranches(IReadOnlyList<BranchInfo>? branches) =>
            branches?.Select(branch => new BranchInfo
            {
                Name = branch.Name,
                IsMerged = branch.IsMerged,
                MergedBy = branch.MergedBy,
                MergedInto = branch.MergedInto,
                AheadOfDefault = branch.AheadOfDefault,
                BehindDefault = branch.BehindDefault,
                LastCommitDate = branch.LastCommitDate,
                HasUpstream = branch.HasUpstream
            }).ToList();
    }
}

/// <summary>
/// Counts, for one refresh run, where each repository's size came from, so a single log line says how many
/// repositories took the discovery index size and how many walked their directory and why.
/// </summary>
sealed class RefreshSizeTally
{
    int _indexed;
    int _absentFromIndex;
    int _notOffered;

    public int Indexed => _indexed;
    public int AbsentFromIndex => _absentFromIndex;
    public int NotOffered => _notOffered;

    public void NoteIndexed() => Interlocked.Increment(ref _indexed);

    public void NoteAbsentFromIndex() => Interlocked.Increment(ref _absentFromIndex);

    public void NoteNotOffered() => Interlocked.Increment(ref _notOffered);

    /// <summary>The run's one summary line, or null when no repository reached the size phase through an offer.</summary>
    public string? Describe()
    {
        if (Indexed + AbsentFromIndex + NotOffered == 0)
        {
            return null;
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"Refresh sizes: {Indexed} from the discovery index; {AbsentFromIndex + NotOffered} walked " +
            $"({AbsentFromIndex} had no index size, {NotOffered} refreshed without an offered index size because the run fetches remotes or has no discovery index).");
    }
}
