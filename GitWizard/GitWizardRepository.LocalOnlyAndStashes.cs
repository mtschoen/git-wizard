using LibGit2Sharp;

namespace GitWizard;

// Local-only commit counting and stash inventory, split from GitWizardRepository.cs to keep that file under the size limit.
public partial class GitWizardRepository
{
    /// <summary>
    /// Cached per-branch divergence and cheap-merge results from the most recent refresh,
    /// keyed by (branch tip SHA, comparison tip SHA, base tip SHA). Null for shallow repositories.
    /// </summary>
    public List<BranchDivergenceCacheEntry>? BranchDivergenceCache { get; set; }

    /// <summary>
    /// Number of per-branch divergence and merge-base computations performed during the most
    /// recent <see cref="CollectBranches"/> pass. Exposed to tests to verify cache hits and misses.
    /// </summary>
    internal int BranchDivergenceComputationsForTesting { get; private set; }

    static Dictionary<(string BranchTipSha, string? ComparisonTipSha, string? BaseTipSha), BranchDivergenceCacheEntry> IndexBranchDivergenceCache(
        bool isShallow, IReadOnlyList<BranchDivergenceCacheEntry>? entries, IReadOnlyList<BranchDivergenceCacheEntry>? sharedEntries)
    {
        var indexed = new Dictionary<(string BranchTipSha, string? ComparisonTipSha, string? BaseTipSha), BranchDivergenceCacheEntry>();
        if (!isShallow)
        {
            foreach (var entry in (entries ?? []).Concat(sharedEntries ?? []))
            {
                indexed[entry.Key] = entry;
            }
        }

        return indexed;
    }

    BranchDivergenceCacheEntry GetOrComputeBranchDivergence(
        Repository repository,
        Commit branchTip,
        Commit? comparisonTip,
        Commit? baseTip,
        Dictionary<(string BranchTipSha, string? ComparisonTipSha, string? BaseTipSha), BranchDivergenceCacheEntry> cache)
    {
        var key = (branchTip.Sha, comparisonTip?.Sha, baseTip?.Sha);
        if (!cache.TryGetValue(key, out var entry))
        {
            entry = ComputeBranchDivergenceEntry(repository, branchTip, comparisonTip, baseTip);
            cache[key] = entry;
        }

        return entry;
    }

    BranchDivergenceCacheEntry ComputeBranchDivergenceEntry(
        Repository repository, Commit branchTip, Commit? comparisonTip, Commit? baseTip)
    {
        BranchDivergenceComputationsForTesting++;
        var ahead = 0;
        var behind = 0;
        if (comparisonTip != null)
        {
            var divergence = repository.ObjectDatabase.CalculateHistoryDivergence(branchTip, comparisonTip);
            ahead = divergence.AheadBy ?? 0;
            behind = divergence.BehindBy ?? 0;
        }

        var mergedBy = baseTip != null
            ? MergeDetector.DetectCheap(repository, branchTip, baseTip)
            : null;

        return new BranchDivergenceCacheEntry
        {
            BranchTipSha = branchTip.Sha,
            ComparisonTipSha = comparisonTip?.Sha,
            BaseTipSha = baseTip?.Sha,
            Ahead = ahead,
            Behind = behind,
            MergedBy = mergedBy
        };
    }

    /// <summary>
    /// Count commits reachable from any LOCAL branch or from HEAD but not from any
    /// remote-tracking branch - genuinely unpushed commits, counted once
    /// across all of them. HEAD matters when it is detached: its commits may be on
    /// no branch at all. The old per-branch approach counted an
    /// untracked branch's ENTIRE history as unpushed, so already-pushed
    /// mainline commits were multiply-counted and the total could exceed
    /// the repo's commit count. With no remotes, nothing is excluded and
    /// every local commit counts (a brand-new repo is all-local).
    /// </summary>
    /// <param name="repository">The repository to scan.</param>
    /// <param name="history">The repository handle that sees the common shallow boundary.</param>
    /// <param name="shared">This refresh's slot for the common Git directory, if it has siblings.</param>
    /// <param name="cancellationToken">The token for the current checkout.</param>
    internal void RefreshLocalOnlyCommits(Repository repository, Repository? history = null,
        CommonRepositoryRefreshCache.Slot? shared = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (shared?.Gate ?? _refreshGate)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var headTip = repository.Head.Tip;
                if (shared?.LocalCommits is { } snapshot && snapshot.DeletedOnRemote == _deletedOnRemote
                    && (!IsDetachedHead || headTip == null || snapshot.LocalTips.Contains(headTip.Sha)))
                {
                    LocalCommitCount = snapshot.Count;
                    LocalOnlyCommits = snapshot.Count > 0;
                    _localOnlyTipShas = snapshot.LocalOnlyTips;
                    return;
                }

                var computed = CountLocalOnlyCommits(repository, history ?? repository, headTip, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (shared != null && (!IsDetachedHead || headTip == null || computed.LocalTips.Contains(headTip.Sha)))
                {
                    shared.LocalCommits = computed;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _localOnlyTipShas = null;
                LogRepositoryException(exception, $"Exception counting local-only commits for {WorkingDirectory}");
            }
        }
    }

    CommonRepositoryRefreshCache.LocalCommitSnapshot CountLocalOnlyCommits(Repository repository, Repository history,
        Commit? headTip, CancellationToken cancellationToken)
    {
        LocalOnlyCommits = false;
        LocalCommitCount = 0;

        var localTips = repository.Branches
            .Where(branch => !branch.IsRemote)
            .Select(branch => branch.Tip)
            .Where(tip => tip != null)
            .ToList();
        var localTipShas = localTips.Select(tip => tip.Sha).ToHashSet(StringComparer.Ordinal);
        var localOnlyTipShas = new HashSet<string>(StringComparer.Ordinal);

        // An attached HEAD repeats a branch tip, which the walk visits once.
        var walkTips = headTip != null ? [.. localTips, headTip] : localTips;
        var filter = new CommitFilter { IncludeReachableFrom = walkTips };

        var remoteTips = RemoteTips(repository);
        if (remoteTips.Count > 0)
        {
            filter.ExcludeReachableFrom = remoteTips;
        }

        // A branch has unpushed commits exactly when its tip is one of them (a tip
        // reachable from a remote ref makes its whole history reachable too), so the walk
        // that counts commits also identifies local-only branches at no extra cost.
        IEnumerable<Commit> unpushedCommits = walkTips.Count == 0 ? [] : history.Commits.QueryBy(filter);
        foreach (var commit in unpushedCommits)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LocalCommitCount++;
            if (localTipShas.Contains(commit.Sha))
            {
                localOnlyTipShas.Add(commit.Sha);
            }
        }

        LocalOnlyCommits = LocalCommitCount > 0;
        _localOnlyTipShas = localOnlyTipShas;
        return new CommonRepositoryRefreshCache.LocalCommitSnapshot(_deletedOnRemote, LocalCommitCount, localTipShas, localOnlyTipShas);
    }

    /// <summary>
    /// Count stashes and those whose changes are all on <paramref name="baseTip"/> (content tier
    /// only). Skipped on a linked worktree: <c>refs/stash</c> is shared with the main checkout,
    /// whose row already counts it.
    /// </summary>
    internal void RefreshStashes(Repository repository, Commit? baseTip)
    {
        StashCount = 0;
        MergedStashCount = 0;
        if (IsWorktree)
        {
            return;
        }

        try
        {
            var stashes = StashMergeDetector.Inventory(repository, baseTip);
            StashCount = stashes.Count;
            MergedStashCount = stashes.Count(stash => stash.IsMerged);
        }
        catch (Exception exception)
        {
            LogRepositoryException(exception, $"Exception inventorying stashes for {WorkingDirectory}");
        }
    }
}
