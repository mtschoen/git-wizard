using MFTLib.Index;

namespace GitWizard.Discovery;

/// <summary>
/// Collects the paths, errors, observations, and drive outcomes of one discovery pass and turns
/// them into the pass's <see cref="DiscoveryInventory" />.
/// </summary>
sealed class DiscoveryAccumulator
{
    public DiscoveryAccumulator(DiscoveryScope scope, ICollection<string> paths)
    {
        Scope = scope;
        CandidateScope = scope;
        Paths = paths;
        Errors = new Dictionary<string, string>(scope.ExpansionErrors, WatchPath.StringComparer);
        foreach (var (folder, skip) in scope.SkippedFolders)
        {
            RecordNamingSkip(folder, skip.Reason, skip.ExactRoot);
        }
    }

    public DiscoveryScope Scope { get; }
    public DiscoveryScope CandidateScope { get; set; }
    public ICollection<string> Paths { get; }
    public Dictionary<string, string> Errors { get; }
    public Task<IReadOnlyDictionary<string, long>>? RepositorySizes { get; set; }
    public CancellationTokenSource? RepositorySizeCancellation { get; set; }
    public List<RootObservation> Observations { get; } = [];
    public HashSet<string> RescannedDrives { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> AccessDeniedSubtreeCounts { get; } = new(WatchPath.StringComparer);
    public HashSet<string> ObservedDrives { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> QueryableDrives { get; } = new(StringComparer.OrdinalIgnoreCase);
    IReadOnlyList<MftRootStatus> FinalStatuses { get; set; } = [];

    public void SkipDottedFolder(string path) =>
        RecordNamingSkip(path, CandidateAdmissionPolicy.TrailingPeriodReason, exactRoot: false);

    public bool SkipDottedRepository(string path, bool replay = false)
    {
        if (CandidateAdmissionPolicy.FindTrailingPeriodFolder(path) is not { } dottedFolder)
        {
            return false;
        }

        if (!RepositoryCandidateProbe.IsInsideGitDirectory(path) &&
            (!replay || CandidateAdmissionPolicy.AdmitsInventoryCandidate(CandidateScope, path)))
        {
            SkipDottedFolder(dottedFolder);
        }
        return true;
    }

    public bool SkipSpaceSuffixedRepository(string path)
    {
        if (!CandidateAdmissionPolicy.IsSpaceSuffixedRepository(path))
        {
            return false;
        }

        // Only the confirmed repository is omitted; descendants can still be observed.
        RecordNamingSkip(path, CandidateAdmissionPolicy.TrailingSpaceReason, exactRoot: true);
        return true;
    }

    void RecordNamingSkip(string path, string reason, bool exactRoot)
    {
        if (Errors.TryAdd(path, reason))
        {
            Observations.Add(new RootObservation(path, exactRoot, false, DiscoverySource.Scan, null, reason)
            {
                IsNamingSkip = true
            });
        }
    }

    public void RecordDriveStatuses(IReadOnlyList<MftRootStatus> statuses)
    {
        FinalStatuses = statuses;
        foreach (var status in statuses)
        {
            var hadPriorError = Errors.ContainsKey(status.Drive);
            if (status.IndexStatus is not { } indexStatus)
            {
                Errors[status.Drive] = $"Drive {status.Drive} has no index status.";
            }
            else if (IsFailed(indexStatus))
            {
                Errors[status.Drive] = GetIndexStatusFailureMessage(indexStatus);
                if (indexStatus.Block is { AccessDeniedSubtreeCount: > 0 } block)
                {
                    AccessDeniedSubtreeCounts[status.Drive] = ToSubtreeCount(block.AccessDeniedSubtreeCount);
                }

                if (!hadPriorError && HasOnlyDeniedSubtrees(indexStatus))
                {
                    QueryableDrives.Add(status.Drive);
                }
            }
            else if (!hadPriorError)
            {
                ObservedDrives.Add(status.Drive);
                QueryableDrives.Add(status.Drive);
            }
        }
    }

    /// <summary>
    /// Adds one observation per configured search root, or per retained root when <paramref name="exactRoot" /> is set.
    /// Status lookup uses the configured root, but a successful observation names the matching
    /// <see cref="CandidateScope" /> root: its coverage must be in the resolved coordinates the inventory paths use,
    /// or reconciliation could not recognize a resolved entry as rescanned.
    /// </summary>
    public void AddIndexedObservations(bool exactRoot, DiscoverySource unrescannedSource, IUpdateHandler? snapshotUpdates)
    {
        var configuredRoots = exactRoot ? Scope.RetainedRoots : Scope.SearchRoots;
        var resolvedRoots = exactRoot ? CandidateScope.RetainedRoots : CandidateScope.SearchRoots;
        foreach (var (root, resolvedRoot) in configuredRoots.Zip(resolvedRoots))
        {
            var indexedRoot = Scope.IndexRoots.Contains(root, WatchPath.StringComparer) ? root :
                Scope.SearchRoots.FirstOrDefault(search => WatchPath.Parse(root).IsUnderOrEqual(WatchPath.Parse(search))) ?? root;
            var key = ToStatusKey(indexedRoot);
            var rootStatus = FinalStatuses.FirstOrDefault(item =>
                string.Equals(item.Drive, key, StringComparison.OrdinalIgnoreCase));
            var isSuccess = ObservedDrives.Contains(key);
            if (QueryableDrives.Contains(key) &&
                CandidateAdmissionPolicy.FindTrailingPeriodFolder(resolvedRoot) is { } skippedFolder)
            {
                SkipDottedFolder(skippedFolder);
                continue;
            }
            var source = RescannedDrives.Contains(key) ? DiscoverySource.Scan : unrescannedSource;
            var timestamp = isSuccess ? rootStatus?.IndexStatus?.Block?.ScanTimestamp : null;
            var error = isSuccess ? null : Errors.GetValueOrDefault(key);

            if (rootStatus?.IndexStatus is { } observed)
            {
                snapshotUpdates?.SendUpdateMessage($"Index {root}: producer: {observed.Producer?.ToString() ?? "unavailable"}; " +
                    $"MFT unavailable: {observed.MftUnavailable?.ToString() ?? "none"}");
            }

            if (isSuccess && source == DiscoverySource.Snapshot && timestamp.HasValue)
            {
                snapshotUpdates?.SendUpdateMessage($"Using index snapshot for {root}: (scan timestamp {timestamp.Value:O}; may be stale)");
            }

            Observations.Add(new RootObservation(
                isSuccess ? resolvedRoot : root, exactRoot, isSuccess, source, timestamp, error));
        }
    }

    /// <summary>
    /// Statuses, observed drives, rescans and errors are keyed by the index root key text (a volume letter or a normalized
    /// directory path), while scope roots are path-shaped, so each root is converted before it is looked up.
    /// </summary>
    static string ToStatusKey(string root) =>
        RootKeyProjection.ParseRootKeys([root]) is [var parsed] ? parsed.ToString() : root;

    public void AddCrawlResult(string root, RecursiveDiscovery crawlResult, DiscoverySource source)
    {
        foreach (var path in crawlResult.Paths)
        {
            Paths.Add(path);
        }

        foreach (var (key, message) in crawlResult.Errors)
        {
            Errors[key] = message;
        }

        if (crawlResult.AccessDeniedSubtreeCount > 0)
        {
            AccessDeniedSubtreeCounts[root] = crawlResult.AccessDeniedSubtreeCount;
        }

        var isComplete = crawlResult.Errors.Count == 0 && crawlResult.FailedSubtrees.Count == 0;
        var crawlError = isComplete ? null : crawlResult.Errors.GetValueOrDefault(root);
        var observedRoot = isComplete ? crawlResult.ResolvedRoot ?? root : root;
        Observations.Add(new RootObservation(observedRoot, false, isComplete, source, null, crawlError));

        foreach (var failedSubtree in crawlResult.FailedSubtrees)
        {
            var subtreeError = crawlResult.Errors.GetValueOrDefault(failedSubtree, "Access denied");
            Observations.Add(new RootObservation(failedSubtree, false, false, source, null, subtreeError));
        }
    }

    public void AddExpansionErrorObservations()
    {
        foreach (var root in Scope.SearchRoots.Concat(Scope.RetainedRoots))
        {
            if (!Scope.ExpansionErrors.TryGetValue(root, out var expansionError))
            {
                continue;
            }

            if (Observations.Any(item => WatchPath.StringComparer.Equals(item.Root, root)))
            {
                continue;
            }

            var isExact = Scope.RetainedRoots.Contains(root, WatchPath.StringComparer);
            Observations.Add(new RootObservation(root, isExact, false, DiscoverySource.Recursive, null, expansionError));
        }
    }

    public DiscoveryInventory BuildInventory(DiscoveryRoute route, IReadOnlyList<string> requestedNtfsDrives)
    {
        var finalPaths = Paths.Distinct(WatchPath.StringComparer).ToArray();
        return new DiscoveryInventory
        {
            Outcome = DetermineOutcome(finalPaths.Length),
            Route = route,
            Paths = finalPaths,
            RequestedNtfsDrives = requestedNtfsDrives,
            Observations = Observations,
            RootStatuses = FinalStatuses,
            Errors = Errors,
            MissingSearchPaths = [.. Scope.ExpansionErrors.Keys],
            AccessDeniedSubtreeCounts = AccessDeniedSubtreeCounts,
            WatchExcludedRoots = Array.AsReadOnly<string>([.. FinalStatuses
                .Where(item => item.IndexStatus?.Producer != ProducerKind.Mft || Errors.ContainsKey(item.Drive))
                .Select(item => item.Drive)])
        };
    }

    DiscoveryOutcome DetermineOutcome(int pathCount)
    {
        if (Scope.HasNoRoots)
        {
            if (Scope.SkippedFolders.Count == 0)
            {
                Errors[DiscoveryScope.NoRootsErrorKey] = DiscoveryScope.NoRootsErrorMessage;
            }
            return DiscoveryOutcome.Unusable;
        }

        var hasFailures = Errors.Count > 0 || Observations.Any(item => !item.Complete);
        if (!hasFailures)
        {
            return pathCount == 0 ? DiscoveryOutcome.CompleteEmpty : DiscoveryOutcome.CompleteNonempty;
        }

        return pathCount > 0 || Observations.Any(item => item.Complete)
            ? DiscoveryOutcome.Partial
            : DiscoveryOutcome.Unusable;
    }

    internal static int ToSubtreeCount(uint count) => (int)Math.Min(count, int.MaxValue);

    static bool HasOnlyDeniedSubtrees(RootStatus indexStatus) =>
        indexStatus is
        {
            State: RootState.Ready,
            Producer: ProducerKind.Walk,
            Failure: null,
            Block: { IsCapacityExhausted: false, AccessDeniedSubtreeCount: > 0 }
        };

    static bool IsFailed(RootStatus indexStatus) =>
        indexStatus.State is RootState.Failed or RootState.Offline ||
        indexStatus.Failure is not null ||
        indexStatus.Block is { IsCapacityExhausted: true } or { AccessDeniedSubtreeCount: > 0 };

    static string GetIndexStatusFailureMessage(RootStatus indexStatus)
    {
        if (indexStatus.Block is { IsCapacityExhausted: true })
        {
            return $"The index block for {indexStatus.Root} could not store a journal change and needs a rescan.";
        }
        if (indexStatus.Block is { AccessDeniedSubtreeCount: > 0 } block)
        {
            return $"{block.AccessDeniedSubtreeCount} subtree(s) under {indexStatus.Root} were access-denied.";
        }
        return indexStatus.Failure?.Message ?? $"Drive is {indexStatus.State}.";
    }
}
