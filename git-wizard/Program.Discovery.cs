using GitWizard.Discovery;
namespace GitWizard.CLI;

public static partial class Program
{
    /// <summary>
    /// Exit code of a read-only machine-wide inventory or scan-only run that scanned the repositories it discovered
    /// while its discovery was partial (a search path missing or subtrees that were access-denied). Distinct from
    /// exit 3, which refuses to produce anything.
    /// </summary>
    internal const int PartialDiscoveryExitCode = 5;

    /// <summary>The report, inventory result or merge target could not be written to its file.</summary>
    internal const int SaveFailureExitCode = 4;

    /// <summary>
    /// Exit 3 when a full-inventory report run's discovery cannot publish a full inventory (partial or unusable).
    /// </summary>
    static int? GetDiscoveryExitCode(DiscoveryInventory? inventory, bool fullInventory)
    {
        return fullInventory && inventory is { CanPublishFullInventory: false } ? 3 : null;
    }

    /// <summary>
    /// Exit 3 when a read-only machine-wide inventory run found nothing usable; a partial discovery still scans what it found.
    /// </summary>
    static int? GetInventoryRefusalExitCode(DiscoveryInventory? inventory, bool fullInventory)
    {
        return fullInventory && inventory is { Outcome: DiscoveryOutcome.Unusable } ? 3 : null;
    }

    static void WritePartialDiscoverySummary(DiscoveryInventory inventory, TextWriter writer)
    {
        if (PartialDiscoverySummary.FromInventory(inventory) is not { } summary)
        {
            return;
        }

        foreach (var missing in summary.MissingSearchPaths)
        {
            writer.WriteLine($"Discovery partial: search path does not exist and was not searched: {missing}");
        }

        foreach (var failed in summary.FailedRoots)
        {
            var detail = failed.AccessDeniedSubtreeCount > 0
                ? $"{failed.AccessDeniedSubtreeCount} subtree(s) were access-denied; their names are unavailable from this discovery source"
                : failed.Error;
            writer.WriteLine($"Discovery partial: {failed.Root} was searched incompletely: {detail}");
        }

        writer.WriteLine(
            $"Discovery partial: only the repositories that were discovered are included (exit {PartialDiscoveryExitCode}).");
    }

    /// <summary>
    /// The one discovery route for the commands. Explicit paths bypass discovery; with
    /// <paramref name="includeLinkedClones"/> the inventory also lists each repository's linked
    /// worktrees and submodule checkouts (the tags and branches commands).
    /// </summary>
    static Task<RepositoryDiscoveryResult> DiscoverForCommandAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration configuration,
        CommandEnvironment environment,
        ICollection<string>? explicitPaths = null,
        bool includeLinkedClones = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var coordinator = environment.Coordinator ?? new RepositoryDiscoveryCoordinator();
        var updateHandler = GitWizardLog.VerboseMode && !GitWizardLog.SilentMode ? new UpdateHandler(environment.Stderr) : null;

        if (includeLinkedClones)
        {
            return RepositoryInventory.DiscoverAllCloneInventoryAsync(
                configuration,
                explicitPaths,
                runConfiguration.NoMft,
                coordinator,
                updateHandler,
                cancellationToken);
        }

        if (explicitPaths != null)
        {
            return Task.FromResult(new RepositoryDiscoveryResult(CreateExplicitPathInventory(explicitPaths)));
        }

        var rebuild = runConfiguration.RebuildRepositoryList || runConfiguration.Command is CommandKind.ScanOnly or CommandKind.Sweep;
        var purpose = rebuild
            ? DiscoveryPurpose.Rebuild
            : DiscoveryPurpose.Ordinary;

        var allowList = !rebuild;

        var request = new DiscoveryRequest(
            configuration,
            purpose,
            allowList,
            runConfiguration.NoMft,
            []);

        return coordinator.DiscoverAsync(request, updateHandler, cancellationToken);
    }

    static DiscoveryInventory CreateExplicitPathInventory(ICollection<string> explicitPaths) => new()
    {
        Outcome = DiscoveryOutcome.CompleteNonempty,
        Route = DiscoveryRoute.RecursiveOnly,
        Paths = (string[])[.. explicitPaths],
        RequestedNtfsDrives = [],
        Observations = [],
        RootStatuses = [],
        Errors = new Dictionary<string, string>(),
        WatchExcludedRoots = []
    };

    static void WriteDiscoveryErrors(IReadOnlyDictionary<string, string> errors, TextWriter writer)
    {
        foreach (var (key, error) in errors)
        {
            writer.WriteLine($"Discovery error ({key}): {error}");
        }
    }

    static void WriteDiscoveryDiagnostics(DiscoveryInventory inventory, TextWriter writer)
    {
        WriteDiscoveryErrors(inventory.Errors, writer);
        foreach (var root in inventory.WatchExcludedRoots)
        {
            writer.WriteLine($"Watch excluded root: {root}");
        }
        foreach (var obs in inventory.Observations)
        {
            if (obs.Source == DiscoverySource.Snapshot && obs.ScanTimestamp.HasValue)
            {
                writer.WriteLine($"Using index snapshot for {obs.Root} (scan timestamp {obs.ScanTimestamp.Value:O}; may be stale)");
            }
        }
    }
}
