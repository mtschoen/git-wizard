using GitWizard.Watch;
using GitWizard.Watch.Linux;

namespace GitWizard.Discovery;

public partial class RepositoryDiscoveryCoordinator
{
    async Task<WatchStartupResult> PrepareLinuxWatchAsync(
        DiscoveryRequest request,
        DiscoveryScope scope,
        IProgress<WatchStartupProgress>? progress,
        CancellationToken cancellationToken)
    {
        var dependencies = Dependencies;
        var previousList = await dependencies.ReadListAsync(cancellationToken).ConfigureAwait(false) ?? [];
        var source = dependencies.CreateLinuxSource();
        var accumulator = new DiscoveryAccumulator(scope, new HashSet<string>(WatchPath.StringComparer));

        try
        {
            progress?.Report(new WatchStartupProgress(WatchStartupPhase.Opening));
            // Search roots are always submitted for arming. For retained-only roots, skip confirmed
            // absences so a missing-directory error does not keep a deleted repository cached.
            var absentRetainedRoots = scope.RetainedRoots
                .Except(scope.SearchRoots, WatchPath.StringComparer)
                .Where(root => ElevatedHelperVolumeChangeSource.IsConclusivelyMissing(root, dependencies.GetFileAttributes))
                .ToHashSet(WatchPath.StringComparer);
            var allRoots = scope.SearchRoots.Concat(scope.RetainedRoots.Where(root => !absentRetainedRoots.Contains(root)))
                .Distinct(WatchPath.StringComparer)
                .ToArray();

            var armResult = await ArmLinuxSourceAsync(source, allRoots, progress, cancellationToken).ConfigureAwait(false);
            foreach (var (root, message) in armResult.Errors)
            {
                accumulator.Errors[root] = message;
            }

            if (allRoots.All(armResult.Errors.ContainsKey) && (allRoots.Length > 0 || scope.ExpansionErrors.Count > 0))
            {
                await source.DisposeAsync().ConfigureAwait(false);
                source = null;
                return CreateUnmarkedLinuxStartup(armResult, accumulator, absentRetainedRoots);
            }

            progress?.Report(new WatchStartupProgress(WatchStartupPhase.Discovering));
            await ObserveMarkedLinuxRootsAsync(request, armResult, accumulator, absentRetainedRoots, cancellationToken).ConfigureAwait(false);
            var inventory = accumulator.BuildInventory(DiscoveryRoute.RecursiveOnly, []);
            await PersistAsync(previousList, inventory, cancellationToken).ConfigureAwait(false);

            if (inventory.Outcome is DiscoveryOutcome.CompleteEmpty or DiscoveryOutcome.Unusable)
            {
                await source.DisposeAsync().ConfigureAwait(false);
                source = null;
            }

            var result = new WatchStartupResult(inventory, armResult, source, [LinuxWatchRouting.Volume], scope);
            source = null;
            return result;
        }
        finally
        {
            if (source is not null)
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // A source that elevates while arming (the pkexec helper) reports the prompt and the answer
    // as the same startup phases the Windows broker connection does.
    static async Task<VolumeArmResult> ArmLinuxSourceAsync(IVolumeChangeSource source, string[] roots,
        IProgress<WatchStartupProgress>? progress, CancellationToken cancellationToken)
    {
        if (source is not IElevationConnection connection)
        {
            return await source.ArmAndCatchUpAsync(roots, cancellationToken).ConfigureAwait(false);
        }

        void OnConnecting() => progress?.Report(new WatchStartupProgress(WatchStartupPhase.RequestingElevation));
        void OnConnected() => progress?.Report(new WatchStartupProgress(WatchStartupPhase.BrokerConnected));
        connection.Connecting += OnConnecting;
        connection.Connected += OnConnected;
        try
        {
            return await source.ArmAndCatchUpAsync(roots, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            connection.Connecting -= OnConnecting;
            connection.Connected -= OnConnected;
        }
    }

    // A repository missing under a search root that failed expansion or failed to arm may sit on an
    // unmounted volume rather than be deleted, so its entry stays incomplete instead of being dropped.
    static string? FindCoveringSearchFailure(DiscoveryScope scope, VolumeArmResult armResult, string root)
    {
        var candidate = WatchPath.Parse(root);
        foreach (var search in scope.SearchRoots)
        {
            if (armResult.Errors.TryGetValue(search, out var armError) &&
                candidate.IsUnderOrEqual(WatchPath.Parse(search)))
            {
                return armError;
            }
        }

        foreach (var (configuredRoot, expansionError) in scope.ExpansionErrors)
        {
            if (GitWizardApi.ExpandIgnoredPath(configuredRoot) is { } expanded &&
                candidate.IsUnderOrEqual(WatchPath.Parse(expanded)))
            {
                return expansionError;
            }
        }

        return null;
    }

    bool RepositoryExists(string root) =>
        Dependencies.CandidateExists(root, RepositoryCandidateKind.Ordinary) ||
        Dependencies.CandidateExists(root, RepositoryCandidateKind.GitFile) ||
        Dependencies.CandidateExists(root, RepositoryCandidateKind.Bare);

    static WatchStartupResult CreateUnmarkedLinuxStartup(VolumeArmResult armResult, DiscoveryAccumulator accumulator,
        HashSet<string> absentRetainedRoots)
    {
        var scope = accumulator.Scope;
        foreach (var root in scope.SearchRoots)
        {
            accumulator.Observations.Add(new RootObservation(root, false, false, DiscoverySource.Scan, null,
                armResult.Errors.GetValueOrDefault(root, "Mark failed.")));
        }

        foreach (var root in scope.RetainedRoots.Where(root => !absentRetainedRoots.Contains(root)))
        {
            accumulator.Observations.Add(new RootObservation(root, true, false, DiscoverySource.Scan, null,
                armResult.Errors.GetValueOrDefault(root, "Mark failed.")));
        }

        var unusableInventory = accumulator.BuildInventory(DiscoveryRoute.RecursiveOnly, []);
        return new WatchStartupResult(unusableInventory, armResult, null, [LinuxWatchRouting.Volume], scope);
    }

    async Task ObserveMarkedLinuxRootsAsync(
        DiscoveryRequest request,
        VolumeArmResult armResult,
        DiscoveryAccumulator accumulator,
        HashSet<string> absentRetainedRoots,
        CancellationToken cancellationToken)
    {
        var dependencies = Dependencies;
        var scope = accumulator.Scope;
        foreach (var root in scope.SearchRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (armResult.Errors.TryGetValue(root, out var markError))
            {
                accumulator.Observations.Add(new RootObservation(root, false, false, DiscoverySource.Scan, null, markError));
                continue;
            }

            var crawlResult = await dependencies.CrawlRootAsync(request, root, cancellationToken).ConfigureAwait(false);
            accumulator.AddCrawlResult(root, crawlResult, DiscoverySource.Scan);
        }

        foreach (var root in scope.RetainedRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (absentRetainedRoots.Contains(root))
            {
                // A parent crawl can see a remounted repository even though its filesystem was not armed.
                accumulator.Paths.Remove(root);
                var failure = FindCoveringSearchFailure(scope, armResult, root);
                if (failure is null && !ElevatedHelperVolumeChangeSource.IsConclusivelyMissing(root, dependencies.GetFileAttributes))
                {
                    failure = "Directory was missing before arming; its absence could not be confirmed afterward. Retained for the next watch start.";
                    accumulator.Errors[root] = failure;
                }

                accumulator.Observations.Add(new RootObservation(
                    root, true, failure is null, DiscoverySource.Scan, null, failure));
                continue;
            }

            if (armResult.Errors.TryGetValue(root, out var markError))
            {
                accumulator.Observations.Add(new RootObservation(root, true, false, DiscoverySource.Scan, null, markError));
                continue;
            }

            if (RepositoryExists(root) && CandidateAdmissionPolicy.AdmitsInventoryCandidate(scope, root))
            {
                accumulator.Paths.Add(root);
            }

            accumulator.Observations.Add(new RootObservation(root, true, true, DiscoverySource.Scan, null, null));
        }
    }
}
