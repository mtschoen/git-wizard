using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using MFTLib.Index;

namespace GitWizard.Discovery;

public enum DiscoveryOutcome
{
    CompleteEmpty = 0,
    CompleteNonempty = 1,
    Partial = 2,
    Unusable = 3
}

public enum DiscoveryRoute
{
    Indexed = 0,
    Mixed = 1,
    RecursiveOnly = 2
}

public enum DiscoverySource
{
    RepositoryList = 0,
    Snapshot = 1,
    Scan = 2,
    Replay = 3,
    Recursive = 4
}

public enum DiscoveryPurpose
{
    Ordinary = 0,
    Rebuild = 1,
    Watch = 2,

    /// <summary>
    /// Brings warm-started indexes current via journal catch-up and rescans roots that cannot catch up.
    /// </summary>
    Current = 3
}

public enum RepositoryCandidateKind
{
    Ordinary = 0,
    GitFile = 1,
    Bare = 2
}

public sealed record RepositoryCandidate(string Path, RepositoryCandidateKind Kind);

public sealed record DiscoveryRequest(
    GitWizardConfiguration Configuration,
    DiscoveryPurpose Purpose,
    bool AllowRepositoryList,
    bool NoMft,
    IReadOnlyList<string> RetainedRoots)
{
    public IReadOnlyList<string> RetainedRoots { get; } = Array.AsReadOnly<string>([.. RetainedRoots]);

    /// <summary>Receives the library's samples while a search root is walked, or null when nothing displays them.</summary>
    internal IProgress<IndexScanProgress>? ScanProgress { get; init; }
}

public sealed record RootObservation(
    string Root,
    bool ExactRoot,
    bool Complete,
    DiscoverySource Source,
    DateTime? ScanTimestamp,
    string? Error)
{
    internal bool IsNamingSkip { get; init; }
}

public sealed record DiscoveryInventory
{
    public required DiscoveryOutcome Outcome { get; init; }

    public required DiscoveryRoute Route { get; init; }

    public required IReadOnlyList<string> Paths
    {
        get;
        init => field = Array.AsReadOnly<string>([.. value]);
    } = [];

    // Saved-list warnings are separate from current scan coverage.
    internal IReadOnlyList<string> SavedTrailingSpaceSkips { get; init; } = [];

    public required IReadOnlyList<string> RequestedNtfsDrives
    {
        get;
        init => field = Array.AsReadOnly<string>([.. value]);
    } = [];

    public required IReadOnlyList<RootObservation> Observations
    {
        get;
        init => field = Array.AsReadOnly<RootObservation>([.. value]);
    } = [];

    public required IReadOnlyList<MftRootStatus> RootStatuses
    {
        get;
        init => field = Array.AsReadOnly<MftRootStatus>([.. value]);
    } = [];

    public required IReadOnlyDictionary<string, string> Errors
    {
        get;
        init => field = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(value));
    } = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());

    public required IReadOnlyList<string> WatchExcludedRoots
    {
        get;
        init => field = Array.AsReadOnly<string>([.. value]);
    } = [];

    /// <summary>
    /// Configured search paths that do not exist or could not be expanded, so nothing under them was searched.
    /// </summary>
    public IReadOnlyList<string> MissingSearchPaths
    {
        get;
        init => field = Array.AsReadOnly<string>([.. value]);
    } = [];

    /// <summary>
    /// How many subtrees were access-denied, keyed like <see cref="Errors"/>. The discovery sources report a count
    /// only, never the folder names.
    /// </summary>
    public IReadOnlyDictionary<string, int> AccessDeniedSubtreeCounts
    {
        get;
        init => field = new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(value));
    } = new ReadOnlyDictionary<string, int>(new Dictionary<string, int>());

    [JsonIgnore]
    public bool CanPublishFullInventory => Outcome is
        DiscoveryOutcome.CompleteEmpty or DiscoveryOutcome.CompleteNonempty;
}

public sealed record RecursiveDiscovery(
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> FailedSubtrees,
    IReadOnlyDictionary<string, string> Errors)
{
    public IReadOnlyList<string> Paths { get; } = Array.AsReadOnly<string>([.. Paths]);

    public IReadOnlyList<string> FailedSubtrees { get; } = Array.AsReadOnly<string>([.. FailedSubtrees]);

    public IReadOnlyDictionary<string, string> Errors { get; } = new ReadOnlyDictionary<string, string>(
        new Dictionary<string, string>(Errors));

    /// <summary>
    /// How many subtrees the walk could not enter; the walk reports a count only, never the folder names.
    /// </summary>
    public int AccessDeniedSubtreeCount { get; init; }

    /// <summary>
    /// The final path the walked root resolved to, when the walk completed; the discovered paths are under it.
    /// Null when the crawl did not report one, in which case the configured root is its coverage.
    /// </summary>
    public string? ResolvedRoot { get; init; }
}
