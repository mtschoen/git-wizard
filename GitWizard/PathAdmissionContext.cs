namespace GitWizard;

/// <summary>
/// What <see cref="PathAdmission"/> needs to know about the route a path arrived by. The presets are
/// the routes with more than one caller.
/// </summary>
sealed record PathAdmissionContext
{
    /// <summary>An existing directory named in configuration, where <c>~</c> and variables are allowed.</summary>
    public static PathAdmissionContext SearchRoot { get; } = new()
    {
        ExpandsVariables = true,
        RequiresDirectory = true,
        ResolvesOnDisk = true
    };

    /// <summary>A repository kept from an earlier run, which may no longer exist.</summary>
    public static PathAdmissionContext RetainedRoot { get; } = new()
    {
        ExpandsVariables = true,
        ResolvesOnDisk = true
    };

    /// <summary>Read back from <c>repositories.txt</c> or <c>report.json</c>, where a hand edit can leave padding.</summary>
    public static PathAdmissionContext SavedRepository { get; } = new() { TrimsPadding = true };

    /// <summary>A working tree git registers for a linked worktree, which may no longer exist.</summary>
    public static PathAdmissionContext RegisteredWorktree { get; } = new() { ResolvesOnDisk = true };

    /// <summary>A submodule path as declared, relative to <paramref name="workingDirectory"/>.</summary>
    public static PathAdmissionContext Submodule(string workingDirectory) => new() { ParentDirectory = workingDirectory };

    /// <summary>A repository discovery or Live found, judged against the configured scope and exclusions.</summary>
    public static PathAdmissionContext Candidate(PathAdmissionScope scope) => new()
    {
        ExcludesGitDirectories = true,
        Scope = scope
    };

    /// <summary>
    /// Whether Windows drops a trailing period or space from this path's folder names. The host decides,
    /// not the path's syntax; a test sets it to cover either host.
    /// </summary>
    public bool AppliesWindowsNameRules { get; init; } = OperatingSystem.IsWindows();

    public bool ExpandsVariables { get; init; }
    public bool TrimsPadding { get; init; }
    public bool RequiresDirectory { get; init; }

    /// <summary>Hands the path back in the form <see cref="SearchPaths.ResolveOnDiskPath"/> gives every published path.</summary>
    public bool ResolvesOnDisk { get; init; }

    /// <summary>When set, the path is relative to this directory and must stay below it.</summary>
    public string? ParentDirectory { get; init; }

    /// <summary>Refuses a path inside a <c>.git</c> directory, which holds git's own files and never a repository.</summary>
    public bool ExcludesGitDirectories { get; init; }

    /// <summary>When set, the path must be a repository this scope allows.</summary>
    public PathAdmissionScope? Scope { get; init; }

    /// <summary>The candidate is already in the inventory, so it needs no search root to claim it.</summary>
    public bool IsRetained { get; init; }

    /// <summary>
    /// Answers whether any of the nearest N directories of the candidate, counting the candidate itself,
    /// carries the Hidden attribute. Null for a route that must not read the disk.
    /// </summary>
    public Func<WatchPath, int, bool>? HasHiddenAttributeWithin { get; init; }
}

/// <summary>
/// The search roots, retained roots and configured exclusions a candidate is judged against. Data only:
/// <see cref="PathAdmission"/> holds the rules.
/// </summary>
sealed class PathAdmissionScope(
    IEnumerable<string> searchRoots,
    IEnumerable<string> retainedRoots,
    IEnumerable<string> ignoredRoots,
    bool includeTempDirectories,
    bool skipHiddenDirectories)
{
    public IReadOnlyList<WatchPath> LongestFirstSearchRoots { get; } =
        (WatchPath[])[.. searchRoots.Select(WatchPath.Parse).OrderByDescending(root => root.Comparison.Length)];

    public IReadOnlyList<WatchPath> RetainedRoots { get; } = (WatchPath[])[.. retainedRoots.Select(WatchPath.Parse)];
    public IReadOnlyList<WatchPath> IgnoredRoots { get; } = (WatchPath[])[.. ignoredRoots.Select(WatchPath.Parse)];
    public bool IncludeTempDirectories { get; } = includeTempDirectories;
    public bool SkipHiddenDirectories { get; } = skipHiddenDirectories;
}
