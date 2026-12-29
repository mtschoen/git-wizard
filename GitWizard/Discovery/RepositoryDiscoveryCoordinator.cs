using GitWizard.Watch;
using MFTLib.Index;

namespace GitWizard.Discovery;

public partial class RepositoryDiscoveryCoordinator
{
    public Task<RepositoryDiscoveryResult> DiscoverAsync(
        DiscoveryRequest request,
        IUpdateHandler? updateHandler,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = DiscoveryScope.Create(request);
        return DiscoverScopeAsync(request, scope, null, updateHandler, cancellationToken);
    }

    internal async Task<RepositoryDiscoveryResult> DiscoverScopeAsync(
        DiscoveryRequest request,
        DiscoveryScope scope,
        MftIndexSession? prepared,
        IUpdateHandler? updateHandler,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        var dependencies = Dependencies;

        var previousList = await dependencies.ReadListAsync(cancellationToken).ConfigureAwait(false) ?? [];
        if (request.Purpose == DiscoveryPurpose.Ordinary && request.AllowRepositoryList && previousList.Length > 0)
        {
            var resolvedPaths = ResolveCachedListPaths(previousList, dependencies.IsWindows);
            return CreateRepositoryListResult(scope, resolvedPaths, updateHandler);
        }

        var accumulator = new DiscoveryAccumulator(scope, new List<string>());
        MftIndexSession? session = null;
        using var scanProgress = updateHandler is null ? null : new DiscoveryScanProgress(updateHandler);
        try
        {
            if (Dependencies.IsWindows && scope.IndexRoots.Count > 0)
            {
                session = await OpenAndRefreshIndexSessionAsync(
                    request, prepared, accumulator, scanProgress, updateHandler, cancellationToken).ConfigureAwait(false);
            }
            else if (prepared is not null)
            {
                await prepared.DisposeAsync().ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (session is not null)
            {
                accumulator.RecordDriveStatuses(session.CaptureRootStatuses());
                var observed = AddIndexedCandidates(session.IndexSet, accumulator, cancellationToken);
                if (observed is not null)
                {
                    StartRepositorySizePass(observed, accumulator, cancellationToken);
                }
            }

            if (session is not null)
            {
                var unrescannedSource = (request.Purpose, request.NoMft) switch
                {
                    (DiscoveryPurpose.Current, true) => DiscoverySource.Scan,
                    (DiscoveryPurpose.Current, false) => DiscoverySource.Replay,
                    _ => DiscoverySource.Snapshot
                };
                accumulator.AddIndexedObservations(false, unrescannedSource, updateHandler);
                accumulator.AddIndexedObservations(true, unrescannedSource, null);
            }

            if (!Dependencies.IsWindows)
            {
                await CrawlRecursiveRootsAsync(request with { ScanProgress = scanProgress }, accumulator, updateHandler, cancellationToken).ConfigureAwait(false);
            }

            accumulator.AddExpansionErrorObservations();
            var inventory = accumulator.BuildInventory(DetermineRoute(session), WatchVolumes(session));
            if (dependencies.IsWindows && request.Purpose == DiscoveryPurpose.Current)
            {
                inventory = inventory with { SavedTrailingSpaceSkips = GetSavedTrailingSpaceSkips(previousList, accumulator.Errors) };
            }
            await PersistAsync(previousList, inventory, cancellationToken).ConfigureAwait(false);

            var result = new RepositoryDiscoveryResult(inventory,
                new RepositoryDiscoverySession(session, accumulator.RepositorySizes, accumulator.RepositorySizeCancellation));
            session = null;
            return result;
        }
        finally
        {
            if (session is not null)
            {
                await new RepositoryDiscoverySession(session, accumulator.RepositorySizes,
                    accumulator.RepositorySizeCancellation).DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    static string[] GetSavedTrailingSpaceSkips(string[] previousList, Dictionary<string, string> discoveryErrors)
    {
        var reportedPaths = discoveryErrors
            .Where(entry => string.Equals(entry.Value, CandidateAdmissionPolicy.TrailingSpaceReason, StringComparison.Ordinal))
            .Select(entry => TrailingSpaceWarningKey(entry.Key))
            .ToHashSet(WatchPath.StringComparer);

        return previousList.Where(IsPreservedLiteralTrailingSpacePath)
            .Distinct(WatchPath.StringComparer)
            .Where(path => !reportedPaths.Contains(TrailingSpaceWarningKey(path)))
            .ToArray();
    }

    // Compare spellings without Win32 normalization, which can trim the literal space.
    static string TrailingSpaceWarningKey(string path)
    {
        const string extendedPrefix = @"\\?\";
        const string extendedUncPrefix = @"\\?\UNC\";
        if (path.StartsWith(extendedUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[extendedUncPrefix.Length..];
        }

        return path.StartsWith(extendedPrefix, StringComparison.Ordinal) &&
               path.AsSpan(extendedPrefix.Length) is [var driveLetter, ':', '\\', ..] && char.IsAsciiLetter(driveLetter)
            ? path[extendedPrefix.Length..]
            : path;
    }

    static string[] ResolveCachedListPaths(string[] previousList, bool isWindows)
    {
        var seen = new HashSet<string>(WatchPath.StringComparer);
        var resolved = new List<string>(previousList.Length);
        foreach (var savedPath in previousList)
        {
            var candidate = isWindows
                ? SearchPaths.ResolveCachedRefreshPath(savedPath)
                : savedPath.Trim();
            if (candidate is null)
            {
                GitWizardLog.Log($"({savedPath}): {CandidateAdmissionPolicy.TrailingSpaceReason}", GitWizardLog.LogType.Warning);
                continue;
            }

            if (isWindows && CandidateAdmissionPolicy.FindTrailingPeriodFolder(candidate) is not null)
            {
                GitWizardLog.Log($"({savedPath}): {CandidateAdmissionPolicy.TrailingPeriodReason}", GitWizardLog.LogType.Warning);
                continue;
            }

            if (candidate.Length > 0 && seen.Add(candidate))
            {
                resolved.Add(candidate);
            }
        }

        return [.. resolved];
    }

    static RepositoryDiscoveryResult CreateRepositoryListResult(
        DiscoveryScope scope, string[] previousList, IUpdateHandler? updateHandler)
    {
        var listObservations = scope.SearchRoots.Select(root =>
            new RootObservation(root, false, true, DiscoverySource.RepositoryList, null, null)).ToArray();

        var listInventory = new DiscoveryInventory
        {
            Outcome = previousList.Length == 0 ? DiscoveryOutcome.CompleteEmpty : DiscoveryOutcome.CompleteNonempty,
            Route = DetermineRoute(null),
            Paths = previousList,
            RequestedNtfsDrives = [],
            Observations = listObservations,
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };

        updateHandler?.SendUpdateMessage($"Loaded {previousList.Length} repositories from repository list.");
        return new RepositoryDiscoveryResult(listInventory);
    }

    async Task CrawlRecursiveRootsAsync(
        DiscoveryRequest request,
        DiscoveryAccumulator accumulator,
        IUpdateHandler? progressHandler,
        CancellationToken cancellationToken)
    {
        var roots = accumulator.Scope.SearchRoots;
        if (roots.Count > 0)
        {
            StartCrawlProgress(progressHandler, roots.Count, walksDirectories: true);
        }

        var completed = 0;
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var crawlResult = await Dependencies.CrawlRootAsync(request, root, cancellationToken).ConfigureAwait(false);
            accumulator.AddCrawlResult(root, crawlResult, DiscoverySource.Recursive);
            UpdateCrawlProgress(progressHandler, ++completed);
        }
    }

    static void StartCrawlProgress(IUpdateHandler? progressHandler, int total, bool walksDirectories)
    {
        const string description = "Getting GitWizardRepository Paths";
        try
        {
            if (walksDirectories)
            {
                progressHandler?.StartDiscoveryWalk(description, total);
            }
            else
            {
                progressHandler?.StartProgress(description, total);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            GitWizardLog.LogException(exception, "Exception thrown by discovery StartProgress callback.");
        }
    }

    static void UpdateCrawlProgress(IUpdateHandler? progressHandler, int completed)
    {
        try
        {
            progressHandler?.UpdateProgress(completed);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            GitWizardLog.LogException(exception, "Exception thrown by discovery UpdateProgress callback.");
        }
    }

    static async Task<MftIndexSession?> ReusePreparedSessionAsync(DiscoveryScope scope, MftIndexSession? prepared,
        bool requireExactRoots = false)
    {
        if (prepared is null)
        {
            return null;
        }

        try
        {
            // A root whose MFT was unavailable for elevation (declined or never connected) is not rescanned by a
            // later pass, so reusing its session would fail the user's next action without asking; open afresh.
            if (!prepared.IsDisposed && !prepared.IsFaulted && !HasElevationUnavailableRoot(prepared))
            {
                var available = RootKeyProjection.ParseRootKeys(prepared.Drives).ToHashSet();
                var requested = RootKeyProjection.ParseRootKeys(scope.IndexRoots);
                if (requested.Length == scope.IndexRoots.Count && requested.All(available.Contains) &&
                    (!requireExactRoots || available.SetEquals(requested)))
                {
                    var reused = prepared;
                    prepared = null;
                    return reused;
                }
            }

            return null;
        }
        finally
        {
            if (prepared is not null)
            {
                await prepared.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    static bool HasElevationUnavailableRoot(MftIndexSession session) =>
        session.CaptureRootStatuses().Any(root => root.IndexStatus?.MftUnavailable is
            MftUnavailableReason.ElevationDeclined or MftUnavailableReason.BrokerUnavailable);

    static async Task RescanDrivesNeedingScanAsync(
        MftIndexSession session,
        DiscoveryPurpose purpose,
        DiscoveryAccumulator accumulator,
        IProgress<WatchStartupProgress>? progress,
        CancellationToken cancellationToken)
    {
        var drivesNeedingScan = session.CaptureRootStatuses()
            .Where(driveStatus => NeedsScan(purpose, driveStatus))
            .Select(driveStatus => driveStatus.Drive)
            .ToArray();
        foreach (var drive in drivesNeedingScan)
        {
            progress?.Report(new WatchStartupProgress(WatchStartupPhase.Scanning, drive));
        }

        if (drivesNeedingScan.Length == 0)
        {
            return;
        }

        var rootsNeedingScan = RootKeyProjection.ParseRootKeys(drivesNeedingScan).ToHashSet();
        var rescanning = session.Indices.Where(index => rootsNeedingScan.Contains(index.Status.Root)).ToArray();
        await RescanIndicesAsync(session, rescanning, accumulator, cancellationToken).ConfigureAwait(false);
    }

    FileIndexSet? AddIndexedCandidates(FileIndexSet index, DiscoveryAccumulator accumulator, CancellationToken cancellationToken)
    {
        if (accumulator.QueryableDrives.Count == 0)
        {
            return null;
        }

        var queryable = new FileIndexSet([.. index.Indices.Where(member =>
            accumulator.QueryableDrives.Contains(member.Status.Root.ToString()))]);
        accumulator.CandidateScope = ResolvedDiscoveryScope.Create(queryable, accumulator.Scope);
        foreach (var folder in IndexCandidateSelector.SelectDottedFolders(queryable, accumulator.CandidateScope, cancellationToken))
        {
            accumulator.SkipDottedFolder(folder);
        }
        foreach (var candidate in IndexCandidateSelector.SelectRepositoryCandidates(queryable, accumulator.CandidateScope, cancellationToken))
        {
            if (!accumulator.SkipDottedRepository(candidate.Path) &&
                Dependencies.CandidateExists(candidate.Path, candidate.Kind) &&
                !accumulator.SkipSpaceSuffixedRepository(candidate.Path))
            {
                accumulator.Paths.Add(candidate.Path);
            }
        }

        return queryable;
    }

    void StartRepositorySizePass(FileIndexSet observed, DiscoveryAccumulator accumulator, CancellationToken cancellationToken)
    {
        var sizeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        accumulator.RepositorySizeCancellation = sizeCancellation;
        accumulator.RepositorySizes = Task.Run(
            () => Dependencies.ComputeRepositorySizes(observed, [.. accumulator.Paths], sizeCancellation.Token),
            CancellationToken.None);
    }

    static IReadOnlyList<string> WatchVolumes(MftIndexSession? session) => session?.ObservedMftVolumes ?? [];

    static DiscoveryRoute DetermineRoute(MftIndexSession? session)
    {
        if (session is null || session.Indices.Count == 0)
        {
            return DiscoveryRoute.RecursiveOnly;
        }

        var mftCount = session.Indices.Count(index => index.Status.Producer == ProducerKind.Mft);
        if (mftCount == 0)
        {
            return DiscoveryRoute.RecursiveOnly;
        }

        return mftCount == session.Indices.Count ? DiscoveryRoute.Indexed : DiscoveryRoute.Mixed;
    }

    internal static bool NeedsScan(DiscoveryPurpose purpose, MftRootStatus drive)
    {
        if (drive.IndexStatus is not { } status || status.Failure?.Kind == RootFailureKind.InUse)
        {
            return false;
        }

        if (status.State == RootState.Offline)
        {
            return status.Producer == ProducerKind.Mft &&
                   purpose is DiscoveryPurpose.Watch or DiscoveryPurpose.Current &&
                   status.Watch.CheckpointLoss is { } offlineLoss &&
                   !IsResolvedByOpeningScan(offlineLoss, status);
        }

        if (purpose == DiscoveryPurpose.Rebuild)
        {
            return true;
        }

        if (status.Failure?.Kind is RootFailureKind.CacheDeclined or RootFailureKind.CacheIdentityMismatch
            or RootFailureKind.CacheDirectoryUnusable)
        {
            return true;
        }

        if (purpose == DiscoveryPurpose.Current &&
            status.Block?.Origin == BlockOrigin.WarmStartedFromCache &&
            !status.Watch.IsSupported)
        {
            return true;
        }

        if (purpose is DiscoveryPurpose.Watch or DiscoveryPurpose.Current)
        {
            if (status.Block is { IsCapacityExhausted: true })
            {
                return true;
            }

            return status.Watch.CheckpointLoss is { } loss && !IsResolvedByOpeningScan(loss, status);
        }

        return false;
    }

    // CheckpointLoss is a standing report. An ordinary open that met an unresumable block already
    // cold-scanned it and keeps the RootOpening report as the explanation; only a cache-only open
    // adopts the unresumable block itself (WarmStartedFromCache), which a watch must replace first.
    // That replacing rescan clears the library's report, so the session retains it beforehand.
    static bool IsResolvedByOpeningScan(JournalCheckpointLoss loss, RootStatus status) =>
        loss.DetectedDuring == JournalCheckpointLossDetection.RootOpening &&
        status.Block?.Origin == BlockOrigin.ProducedByScan;
}
