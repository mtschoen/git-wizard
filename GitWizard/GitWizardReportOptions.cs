using GitWizard.Discovery;

namespace GitWizard;

/// <summary>
/// Bundles the optional refresh flags for <see cref="GitWizardReport.GenerateReportAsync"/> so the
/// method stays under the parameter-count limit as new flags are added.
/// </summary>
public class GitWizardReportOptions
{
    /// <summary>When true, fetch from each repository's remotes before computing ahead/behind state.</summary>
    public bool FetchRemotes { get; set; }

    /// <summary>Whether that fetch may prompt for credentials.</summary>
    public FetchPrompting FetchPrompting { get; init; } = FetchPrompting.Interactive;

    /// <summary>When true, run the expensive <c>git update-index --refresh</c> on each repository.</summary>
    public bool DeepRefresh { get; set; }

    /// <summary>When true, skip MFT-based discovery and walk the filesystem directly.</summary>
    public bool NoMft { get; set; }

    /// <summary>When true, include the default branch and branches sitting at the default tip.</summary>
    public bool AllBranches { get; set; }

    /// <summary>When false, skip the expensive single walk that counts local-only commits across all local branches and HEAD (LocalCommitCount/LocalOnlyCommits). Default is true.</summary>
    public bool ComputeLocalCommitCount { get; init; } = true;

    /// <summary>
    /// When true, linked worktrees are neither enumerated nor refreshed, so the report has no
    /// <c>Worktrees</c> maps. Saving over the cached report, or merging into a report file, keeps the
    /// maps already stored there.
    /// </summary>
    public bool SkipWorktrees { get; init; }

    /// <summary>When true, retain any elevated MftIndexSession created during MFT discovery on the report.</summary>
    public bool RetainDiscoveryIndex { get; set; }

    /// <summary>Purpose of the discovery pass (default is Ordinary).</summary>
    public DiscoveryPurpose DiscoveryPurpose { get; init; } = DiscoveryPurpose.Ordinary;

    /// <summary>When true, allows reading from the cached repository list.</summary>
    public bool AllowRepositoryList { get; init; } = true;

    /// <summary>Injected coordinator for testing and routing.</summary>
    public RepositoryDiscoveryCoordinator? DiscoveryCoordinator { get; init; }
}
