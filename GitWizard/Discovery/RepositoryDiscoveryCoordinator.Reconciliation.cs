
namespace GitWizard.Discovery;

public partial class RepositoryDiscoveryCoordinator(RepositoryDiscoveryDependencies dependencies)
{
    RepositoryDiscoveryDependencies Dependencies { get; } =
        dependencies ?? throw new ArgumentNullException(nameof(dependencies));

    public RepositoryDiscoveryCoordinator()
        : this(RepositoryDiscoveryDependencies.CreateDefault())
    {
    }

    static bool ShouldRetain(string path, Dictionary<string, bool> exactRoots,
        List<(WatchPath Root, bool Complete)> recursiveRoots)
    {
        var target = WatchPath.Parse(path);
        var specificity = exactRoots.TryGetValue(path, out var complete) ? target.Comparison.Length : -1;
        if (specificity < 0 && target.IsWindows && path.EndsWith(' ') &&
            SearchPaths.ResolveCachedRefreshPath(path) is { Length: > 0 } trimmed &&
            exactRoots.TryGetValue(trimmed, out complete))
        {
            target = WatchPath.Parse(trimmed);
            specificity = target.Comparison.Length;
        }

        foreach (var (root, rootComplete) in recursiveRoots)
        {
            var rootSpecificity = root.Comparison.Length;
            if ((rootSpecificity > specificity || (rootSpecificity == specificity && !rootComplete)) &&
                target.IsUnderOrEqual(root))
            {
                specificity = rootSpecificity;
                complete = rootComplete;
            }
        }

        return !complete;
    }

    /// <summary>
    /// Reconciles a previous repository list with a discovery inventory: an unusable
    /// inventory keeps the previous list, a publishable full inventory replaces it, and a
    /// partial inventory retains previous entries the inventory did not completely observe.
    /// </summary>
    public static IReadOnlyList<string> ReconcilePaths(
        IReadOnlyList<string> previous, DiscoveryInventory inventory)
    {
        if (inventory.Outcome == DiscoveryOutcome.Unusable)
        {
            return (string[])[.. previous];
        }

        if (inventory.CanPublishFullInventory &&
            inventory.Observations.All(item => item.Source != DiscoverySource.Snapshot))
        {
            return (string[])[.. inventory.Paths];
        }

        // Retained roots can contribute one exact observation per row during Live startup.
        var exactRoots = new Dictionary<string, bool>(WatchPath.StringComparer);
        var recursiveRoots = new List<(WatchPath Root, bool Complete)>();
        foreach (var observation in inventory.Observations)
        {
            if (observation.Complete && observation.Source == DiscoverySource.Snapshot)
            {
                continue;
            }

            if (observation.ExactRoot)
            {
                // All equal roots have the same specificity; an incomplete observation wins the tie.
                if (!observation.Complete)
                {
                    exactRoots[observation.Root] = false;
                }
                else
                {
                    exactRoots.TryAdd(observation.Root, true);
                }
            }
            else
            {
                recursiveRoots.Add((WatchPath.Parse(observation.Root), observation.Complete));
            }
        }

        var retained = previous.Where(path => ShouldRetain(path, exactRoots, recursiveRoots));
        return (string[])[.. retained.Concat(inventory.Paths).Distinct(WatchPath.StringComparer)];
    }

    async Task PersistAsync(
        string[] previous, DiscoveryInventory inventory, CancellationToken cancellationToken)
    {
        // A naming exclusion is intentional. It can seed a first list, but a scan with
        // another coverage gap must not seed a list that ordinary reports would reuse.
        if (inventory.Outcome == DiscoveryOutcome.Unusable ||
            (inventory.Outcome == DiscoveryOutcome.Partial &&
                (!inventory.Observations.Any(item => item.Complete) ||
                    (previous.Length == 0 && !HasOnlyNamingSkips(inventory)))))
        {
            return;
        }

        var pathsToSave = inventory.CanPublishFullInventory &&
            inventory.Observations.All(item => item.Source != DiscoverySource.Snapshot)
            ? inventory.Paths
            : ReconcilePaths(previous, inventory);

        await Dependencies.WriteListAsync(pathsToSave, cancellationToken).ConfigureAwait(false);
    }

    static bool HasOnlyNamingSkips(DiscoveryInventory inventory) =>
        inventory.Observations.All(item => item.Complete || item.IsNamingSkip) &&
        inventory.Observations.Count(item => item.IsNamingSkip && inventory.Errors.TryGetValue(item.Root, out var error) &&
            string.Equals(item.Error, error, StringComparison.Ordinal)) == inventory.Errors.Count;
}
