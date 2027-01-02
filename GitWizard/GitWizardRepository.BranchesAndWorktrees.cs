using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    internal void MarkRefreshFailed(string error, IUpdateHandler? updateHandler = null)
    {
        RefreshError = error;
        IsRefreshing = false;

        try
        {
            updateHandler?.OnRepositoryRefreshCompleted(this);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, "Exception thrown by MarkRefreshFailed OnRepositoryRefreshCompleted callback.");
        }
    }

    internal static Func<string, int, string[], GitCliResult> FetchRunner(FetchPrompting prompting) =>
        prompting == FetchPrompting.NonInteractive
            ? GitCli.RunNonInteractiveInDirectory
            : GitCli.RunQuietInDirectory;

    // Returns true only when the fetch process exits successfully, so callers can record a
    // trustworthy LastFetchTime. Returns false when the fetch fails, never starts or times out,
    // so a stale timestamp is left in place rather than overwritten.
    internal static bool FetchAllRemotes(string workingDirectory, FetchPrompting prompting,
        Func<string, int, string[], GitCliResult>? runGit = null)
    {
        // Submodules are fetched by their own refresh, so a failure lands on the submodule's entry.
        // Git and remote helpers can echo credentials. Log only the outcome.
        var result = (runGit ?? FetchRunner(prompting))(workingDirectory, 60_000, ["fetch", "--all", "--no-recurse-submodules", "-q"]);
        if (result.TimedOut)
        {
            GitWizardLog.Log($"git fetch --all timed out for {workingDirectory}", GitWizardLog.LogType.Warning);
        }
        else if (result.ExitCode is not null)
        {
            GitWizardLog.Log($"git fetch --all failed with exit code {result.ExitCode} for {workingDirectory}",
                GitWizardLog.LogType.Warning);
        }

        return result.Succeeded;
    }

    void RefreshHeadInfo(Repository repository)
    {
        CurrentBranch = repository.Head.FriendlyName;
        IsDetachedHead = repository.Head.Reference is not SymbolicReference;
        if (IsDetachedHead)
        {
            FindMatchingBranch(repository);
        }
        else
        {
            MatchingBranchName = null;
        }

        LastCommitDate = repository.Head.Tip?.Author.When;
        DaysSinceLastCommit = LastCommitDate is { } commitDate
            ? (int)(RefreshClock.GetLocalNow() - commitDate).TotalDays
            : null;
    }

    void FindMatchingBranch(Repository repository)
    {
        MatchingBranchName = null;
        try
        {
            var detachedTip = repository.Head.Tip;
            if (detachedTip == null)
            {
                return;
            }

            foreach (var branch in repository.Branches)
            {
                if (branch.IsRemote)
                {
                    continue;
                }

                try
                {
                    if (branch.Tip == null || branch.Tip.Sha != detachedTip.Sha)
                    {
                        continue;
                    }

                    MatchingBranchName = branch.FriendlyName;
                    return;
                }
                catch (Exception exception)
                {
                    GitWizardLog.LogException(exception, $"Exception checking branch {branch.FriendlyName} for matching detached HEAD in {WorkingDirectory}");
                }
            }
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Exception finding matching branch for detached HEAD in {WorkingDirectory}");
        }
    }

    /// <summary>
    /// Resolve the branch to compare others against: main, then master, then
    /// develop (first local that exists), falling back to the current branch
    /// when HEAD is not detached. Returns null only for a detached HEAD with no
    /// main/master/develop.
    /// </summary>
    static Branch? ResolveDefaultBranch(Repository repository)
    {
        foreach (var name in new[] { "main", "master", "develop" })
        {
            var candidate = repository.Branches[name];
            if (candidate is { IsRemote: false })
            {
                return candidate;
            }
        }

        return repository.Head.Reference is SymbolicReference ? repository.Head : null;
    }

    internal void RefreshBranchDivergence(Repository repository, bool allBranches, Repository? history = null,
        CommonRepositoryRefreshCache.Slot? shared = null, bool nestedWorktree = false, CancellationToken cancellationToken = default)
    {
        BranchDivergenceComputationsForTesting = 0;
        Branch? baseBranch = null;
        try
        {
            baseBranch = BaseBranchResolver.Resolve(repository, IsStillOnRemote);
            history ??= repository;
            cancellationToken.ThrowIfCancellationRequested();
            lock (shared?.Gate ?? _refreshGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CollectOrReuseBranches();
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogRepositoryException(exception, $"Exception collecting branches for {WorkingDirectory}");
        }

        RefreshStashes(repository, baseBranch?.Tip);
        return;

        void CollectOrReuseBranches()
        {
            var defaultBranch = ResolveDefaultBranch(repository);
            DefaultBranch = defaultBranch?.FriendlyName;
            var comparisonBranch = defaultBranch?.Tip != null ? defaultBranch : baseBranch;
            var key = new CommonRepositoryRefreshCache.BranchKey(DefaultBranch, comparisonBranch?.Tip?.Sha,
                baseBranch?.CanonicalName, baseBranch?.Tip?.Sha, allBranches, _localOnlyTipShas != null,
                history.Info.IsShallow, _deletedOnRemote);
            var snapshot = shared?.Branches;
            if (shared != null && snapshot != null && snapshot.Key == key && shared.CanShareBranches(repository))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Branches = CommonRepositoryRefreshCache.BranchSnapshot.CopyBranches(snapshot.Branches);
                LocalOnlyBranchCount = snapshot.LocalOnlyCount;
                OldestLocalOnlyBranchDate = snapshot.OldestLocalOnlyDate;
                BranchDivergenceCache = !nestedWorktree && snapshot.CacheEntries != null ? [.. snapshot.CacheEntries] : null;
                return;
            }

            var complete = CollectBranches(repository, history, allBranches, (comparisonBranch, baseBranch),
                snapshot?.CacheEntries, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (shared != null && snapshot == null && complete)
            {
                shared.Branches = new CommonRepositoryRefreshCache.BranchSnapshot(key,
                    CommonRepositoryRefreshCache.BranchSnapshot.CopyBranches(Branches),
                    LocalOnlyBranchCount, OldestLocalOnlyBranchDate, BranchDivergenceCache?.ToArray());
            }
        }
    }

    /// <summary>
    /// Populate <see cref="Branches"/> with local branches' divergence from the
    /// default branch. Default population is "actionable" only (drops the
    /// default branch and any branch sitting exactly at its tip); pass
    /// <paramref name="allBranches"/> to emit the full inventory. Merge state comes from the
    /// cheap <see cref="MergeDetector.DetectCheap"/> tiers against
    /// the base branch (remote default first), which also feeds
    /// <see cref="LocalOnlyBranchCount"/>.
    /// </summary>
    bool CollectBranches(Repository repository, Repository history, bool allBranches, (Branch? Comparison, Branch? Base) branches,
        IReadOnlyList<BranchDivergenceCacheEntry>? sharedEntries, CancellationToken cancellationToken)
    {
        var (comparisonBranch, baseBranch) = branches;
        var isShallow = history.Info.IsShallow;
        Branches = null;
        LocalOnlyBranchCount = 0;
        OldestLocalOnlyBranchDate = null;
        var comparisonTip = ResolveHistoryTip(comparisonBranch?.Tip);
        if (comparisonTip == null && _localOnlyTipShas == null)
        {
            BranchDivergenceCache = null;
            return true;
        }

        var previousCache = IndexBranchDivergenceCache(isShallow, BranchDivergenceCache, sharedEntries);
        var nextCache = new Dictionary<(string BranchTipSha, string? ComparisonTipSha, string? BaseTipSha), BranchDivergenceCacheEntry>();
        var collected = new List<BranchInfo>();
        var comparisonMatcher = new BaseBranchResolver.BaseBranchMatcher(comparisonBranch);
        var baseMatcher = new BaseBranchResolver.BaseBranchMatcher(baseBranch);
        var baseTip = ResolveHistoryTip(baseBranch?.Tip);
        var complete = true;
        foreach (var branch in repository.Branches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (branch.IsRemote || branch.Tip is not { } branchTip)
                {
                    continue;
                }

                var historyTip = ResolveHistoryTip(branchTip)
                    ?? throw new InvalidOperationException($"Branch tip {branchTip.Sha} is missing from the common history.");
                var entry = GetOrComputeBranchDivergence(history, historyTip, comparisonTip, baseTip, previousCache);
                if (!isShallow)
                {
                    nextCache[entry.Key] = entry;
                }
                var listed = comparisonTip != null && (allBranches ||
                    (!comparisonMatcher.Matches(branch) && (entry.Ahead != 0 || entry.Behind != 0)));

                var localOnly = _localOnlyTipShas?.Contains(branchTip.Sha) == true;
                if (!listed && !localOnly)
                {
                    continue;
                }

                var mergedBy = baseMatcher.Matches(branch) ? null : entry.MergedBy;
                if (localOnly && mergedBy == null)
                {
                    CountLocalOnlyBranch(branchTip.Author.When);
                }

                if (listed)
                {
                    collected.Add(CreateBranchInfo(repository, branch, branchTip, entry, mergedBy, baseBranch?.FriendlyName));
                }
            }
            catch (Exception exception)
            {
                complete = false;
                LogRepositoryException(exception, $"Exception collecting branch {branch.FriendlyName} for {WorkingDirectory}");
            }
        }

        BranchDivergenceCache = nextCache.Count > 0 ? [.. nextCache.Values] : null;
        Branches = collected.Count > 0 ? collected : null;
        return complete;

        Commit? ResolveHistoryTip(Commit? tip) => tip == null || history == repository ? tip : history.Lookup<Commit>(tip.Id);
    }

    static BranchInfo CreateBranchInfo(Repository repository, Branch branch, Commit tip,
        BranchDivergenceCacheEntry entry, string? mergedBy, string? baseName) => new()
        {
            Name = branch.FriendlyName,
            IsMerged = mergedBy != null,
            MergedBy = mergedBy,
            MergedInto = mergedBy != null ? baseName : null,
            AheadOfDefault = entry.Ahead,
            BehindDefault = entry.Behind,
            LastCommitDate = tip.Author.When,
            HasUpstream = ResolveTrackedBranch(repository, branch) != null
        };

    void CountLocalOnlyBranch(DateTimeOffset lastCommitDate)
    {
        LocalOnlyBranchCount++;
        if (OldestLocalOnlyBranchDate == null || lastCommitDate < OldestLocalOnlyBranchDate)
        {
            OldestLocalOnlyBranchDate = lastCommitDate;
        }
    }

    /// <summary>
    /// Compute how far the CURRENTLY CHECKED OUT branch (<c>repository.Head</c>) has diverged from
    /// its upstream remote-tracking branch, and store the result on
    /// <see cref="GitWizardRepository.BehindRemoteCount"/> / <see cref="GitWizardRepository.AheadOfRemoteCount"/>.
    /// This is deliberately independent of <see cref="CollectBranches"/>'s "actionable" branch
    /// filter - the default branch (the branch you are about to publish from) is always dropped
    /// from <c>Branches</c> unless it diverges from ITSELF, so it would otherwise never surface a
    /// behind-remote signal. Left at 0/0 for a detached HEAD or a branch with no upstream (mirrors
    /// <c>HasUpstream</c> on <see cref="BranchInfo"/>: no tracking branch means nothing to compare).
    /// </summary>
    internal void RefreshRemoteDivergence(Repository repository)
    {
        BehindRemoteCount = 0;
        AheadOfRemoteCount = 0;

        if (IsDetachedHead)
        {
            return;
        }

        try
        {
            var head = repository.Head;
            if (head.Tip == null)
            {
                return;
            }

            var tracked = ResolveTrackedBranch(repository, head);
            var trackedTip = tracked?.Tip;
            if (trackedTip == null || tracked is { IsRemote: true } && !IsStillOnRemote(tracked))
            {
                return;
            }

            var divergence = repository.ObjectDatabase.CalculateHistoryDivergence(head.Tip, trackedTip);
            AheadOfRemoteCount = divergence.AheadBy ?? 0;
            BehindRemoteCount = divergence.BehindBy ?? 0;
        }
        catch (Exception exception)
        {
            LogRepositoryException(exception, $"Exception computing remote divergence for {WorkingDirectory}");
        }
    }

    public void CheckoutBranch(string branchName)
    {
        if (string.IsNullOrEmpty(WorkingDirectory))
        {
            throw new InvalidOperationException($"Cannot checkout branch '{branchName}': working directory is not initialized");
        }

        using var repository = new Repository(WorkingDirectory);
        var branch = repository.Branches[branchName];
        Commands.Checkout(repository, branch);
    }

    /// <summary>
    /// Computes the total disk size of all files under <paramref name="path"/> recursively.
    /// </summary>
    /// <remarks>
    /// <para>Callers always pass a validated <see cref="WorkingDirectory"/>, so the path is
    /// guaranteed to be non-null/empty and exist at the time of the call. The check above
    /// the caller is already defensive enough - no need to duplicate it here.</para>
    /// <para>This enumerates ALL files recursively including <c>.git/</c> objects, LFS storage,
    /// build output, etc. For repos with large git object stores the first full scan may
    /// take a long time. The existing <c>RefreshStatus</c> timeout covers this.</para>
    /// </remarks>
    internal static long ComputeDirectorySize(string path)
    {
        long totalSize = 0;
        try
        {
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                totalSize += file.Length;
            }
        }
        catch (UnauthorizedAccessException exception)
        {
            // Some directories may not be accessible (e.g., $Recycle.Bin, System Volume Information).
            GitWizardLog.Log($"ComputeDirectorySize: skipping inaccessible path: {exception.Message}", GitWizardLog.LogType.Verbose);
        }
        catch (IOException exception)
        {
            // Potential I/O errors on corrupted or networked filesystems; skip and continue.
            GitWizardLog.Log($"ComputeDirectorySize: I/O error, skipping: {exception.Message}", GitWizardLog.LogType.Verbose);
        }
        catch (Exception exception)
        {
            // Catch-all for unexpected exceptions (PathTooLongException, ArgumentException,
            // etc.) - log and return partial result rather than crashing the refresh.
            GitWizardLog.LogException(exception, $"Exception enumerating files for {path}");
        }

        return totalSize;
    }
}
