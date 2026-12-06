using GitWizard.Watch;

namespace GitWizard.Discovery;

public partial class RepositoryDiscoveryCoordinator(RepositoryDiscoveryDependencies dependencies)
{
    readonly RepositoryDiscoveryDependencies? _dependencies = dependencies;

    public RepositoryDiscoveryCoordinator()
        : this(RepositoryDiscoveryDependencies.CreateDefault())
    {
    }

    static bool ShouldRetain(string path, Dictionary<string, bool> exactRoots,
        List<(WatchPath Root, bool Complete)> recursiveRoots)
    {
        var target = WatchPath.Parse(path);
        var specificity = exactRoots.TryGetValue(path, out var complete) ? target.Comparison.Length : -1;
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
        // Ordinary reports reuse nonempty lists as complete membership. Partial discovery can
        // reconcile an existing list with a complete observation, but must not seed a new list.
        if (inventory.Outcome == DiscoveryOutcome.Unusable ||
            (inventory.Outcome == DiscoveryOutcome.Partial &&
                (previous.Length == 0 || !inventory.Observations.Any(item => item.Complete))))
        {
            return;
        }

        if (_dependencies is null)
        {
            return;
        }

        var pathsToSave = inventory.CanPublishFullInventory &&
            inventory.Observations.All(item => item.Source != DiscoverySource.Snapshot)
            ? inventory.Paths
            : ReconcilePaths(previous, inventory);

        await _dependencies.WriteListAsync(pathsToSave, cancellationToken).ConfigureAwait(false);
    }
}
