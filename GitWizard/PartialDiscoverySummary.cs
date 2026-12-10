using GitWizard.Discovery;
using GitWizard.Watch;

namespace GitWizard;

/// <summary>
/// What a partial discovery left out, carried by the inventory commands' reports (<c>Discovery</c>)
/// so a script can tell a partial run from a complete one. Absent from a complete run.
/// </summary>
[Serializable]
public sealed class PartialDiscoverySummary
{
    /// <summary>Always false: the report lists the repositories that were discovered, not every repository.</summary>
    public bool Complete { get; set; }

    /// <summary>Configured search paths that do not exist or could not be expanded.</summary>
    public List<string> MissingSearchPaths { get; set; } = [];

    /// <summary>Roots that were searched incompletely, with the reason.</summary>
    public List<PartialDiscoveryFailedRoot> FailedRoots { get; set; } = [];

    /// <summary>
    /// The summary for <paramref name="inventory"/>, or null when its discovery was not partial.
    /// </summary>
    public static PartialDiscoverySummary? FromInventory(DiscoveryInventory? inventory)
    {
        if (inventory is not { Outcome: DiscoveryOutcome.Partial })
        {
            return null;
        }

        var missing = new HashSet<string>(inventory.MissingSearchPaths, WatchPath.StringComparer);
        return new PartialDiscoverySummary
        {
            MissingSearchPaths = [.. inventory.MissingSearchPaths],
            FailedRoots =
            [
                .. inventory.Errors
                    .Where(error => !missing.Contains(error.Key))
                    .Select(error => new PartialDiscoveryFailedRoot
                    {
                        Root = error.Key,
                        Error = error.Value,
                        AccessDeniedSubtreeCount = inventory.AccessDeniedSubtreeCounts.GetValueOrDefault(error.Key)
                    })
            ]
        };
    }
}

/// <summary>
/// One root that discovery searched incompletely.
/// </summary>
[Serializable]
public sealed class PartialDiscoveryFailedRoot
{
    public string Root { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;

    /// <summary>
    /// How many subtrees under the root were access-denied; the discovery sources report this count only,
    /// so the folder names are unavailable. Zero when the failure was not an access-denied subtree.
    /// </summary>
    public int AccessDeniedSubtreeCount { get; set; }
}

/// <summary>
/// An inventory command report that can say its discovery was partial.
/// </summary>
public interface IPartialDiscoveryReport
{
    /// <summary>Null for a complete discovery, which keeps the JSON unchanged.</summary>
    PartialDiscoverySummary? Discovery { get; set; }
}
