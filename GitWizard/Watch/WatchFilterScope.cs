namespace GitWizard.Watch;

/// <summary>
/// The search-side inputs of the per-volume <see cref="RepositoryChangeFilter"/>: where new
/// repositories may appear and which of them the search would exclude.
/// </summary>
public sealed record WatchFilterScope(
    IReadOnlyCollection<string> SearchRoots,
    IReadOnlyCollection<string> IgnoredPaths,
    bool IncludeTempDirectories,
    bool SkipHiddenDirectories);
