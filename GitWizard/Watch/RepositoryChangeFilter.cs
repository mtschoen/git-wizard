using System.Diagnostics.CodeAnalysis;
using GitWizard.Discovery;

namespace GitWizard.Watch;

/// <summary>
/// Result of <see cref="RepositoryChangeFilter.Classify"/>: tracked roots with modified
/// content, new repository roots discovered under a search root, tracked roots whose
/// repository was deleted, and untracked directories renamed into a search root or bare-layout
/// entries created in one (<see cref="MovedInCandidates"/>, left for the service layer to probe
/// for a repository - this filter never touches the filesystem).
/// </summary>
public readonly record struct FilterResult(
    IReadOnlyCollection<string> Changed, IReadOnlyCollection<string> Created,
    IReadOnlyCollection<string> Deleted, IReadOnlyCollection<string> MovedInCandidates);

/// <summary>
/// Maps raw volume change batches back to tracked and search repository roots.
/// </summary>
/// <remarks>
/// I/O-free and cross-platform-testable: classification only consumes
/// <see cref="VolumeChangeEntry"/> records and never touches the filesystem, so it can be
/// exercised with synthetic entries on any OS. The tracked root set is mutable across a
/// watch run via <see cref="AddRepositoryRoot"/> and <see cref="RemoveRepositoryRoot"/>;
/// search roots are fixed at construction. Mutation is single-threaded (the watch pump
/// thread) and never runs concurrently with <see cref="Classify"/>.
/// </remarks>
public sealed partial class RepositoryChangeFilter
{
    // Tracked roots keyed by comparison form, one table per path syntax because Windows paths fold
    // case and POSIX paths do not. A path's containing root is found by looking up its ancestors,
    // so classification costs the path's depth instead of the number of tracked repositories.
    readonly Dictionary<string, WatchPath> _windowsRoots = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, WatchPath> _posixRoots = new(StringComparer.Ordinal);
    readonly Dictionary<string, WatchPath>.AlternateLookup<ReadOnlySpan<char>> _windowsRootLookup;
    readonly Dictionary<string, WatchPath>.AlternateLookup<ReadOnlySpan<char>> _posixRootLookup;
    readonly WatchPath[] _orderedSearchRoots;
    readonly WatchPath[] _orderedIgnoredPaths;
    readonly bool _includeTempDirectories;
    readonly CandidateAdmissionPolicy _admission;

    internal bool SkipHiddenDirectories => _admission.SkipHiddenDirectories;

    /// <summary>
    /// Build the filter for one volume.
    /// </summary>
    /// <param name="repositoryRootPaths">Tracked repository roots on that volume.</param>
    /// <param name="searchRoots">
    /// Configured discovery roots, used by <see cref="Classify"/> to recognize newly created
    /// repositories.
    /// </param>
    /// <param name="ignoredPaths">
    /// Configured ignored paths to exclude from classification. Any change entry or repository
    /// under an ignored path is skipped regardless of whether temp inclusion is enabled.
    /// </param>
    /// <param name="includeTempDirectories">When false (the default), a repository under a temp
    /// directory (<see cref="TempDirectories"/>) is not reported as changed or created,
    /// unless the containing search root is itself inside a temp directory.</param>
    /// <param name="skipHiddenDirectories">When true, a new repository below a dot-prefixed
    /// directory (relative to its search root) is not reported as created or as a moved-in
    /// candidate. This filter stays I/O-free; the watch service checks Windows
    /// <see cref="FileAttributes.Hidden"/> on disk before adopting a candidate.</param>
    public RepositoryChangeFilter(
        IReadOnlyCollection<string> repositoryRootPaths,
        IReadOnlyCollection<string>? searchRoots = null,
        IReadOnlyCollection<string>? ignoredPaths = null,
        bool includeTempDirectories = false,
        bool skipHiddenDirectories = false)
    {
        _windowsRootLookup = _windowsRoots.GetAlternateLookup<ReadOnlySpan<char>>();
        _posixRootLookup = _posixRoots.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var rootPath in repositoryRootPaths)
        {
            AddRepositoryRoot(rootPath);
        }

        _orderedSearchRoots = OrderRootsForClassify(searchRoots ?? []);
        _orderedIgnoredPaths = OrderRootsForClassify(ignoredPaths ?? []);
        _includeTempDirectories = includeTempDirectories;
        _admission = new CandidateAdmissionPolicy(_orderedIgnoredPaths, includeTempDirectories, skipHiddenDirectories);
    }

    public RepositoryChangeFilter(
        IReadOnlyCollection<string> repositoryRootPaths,
        IReadOnlyCollection<string>? searchRoots,
        bool includeTempDirectories)
        : this(repositoryRootPaths, searchRoots, null, includeTempDirectories)
    {
    }

    /// <summary>
    /// Classifies a single volume change entry without mutating the filter's tracked roots.
    /// Returns the classified change kind and matching repository root, or <see langword="null"/>
    /// if the entry is not relevant to any tracked or search root. A <see cref="VolumeEntryKind.MovedIn"/>
    /// entry that names a candidate for a new repository root (rather than a change under an
    /// already-tracked one) is not classified here - see <see cref="TryClassifyMovedInCandidate"/>.
    /// </summary>
    public (RepositoryChangeKind Kind, string Root)? ClassifyEntry(VolumeChangeEntry entry) =>
        ClassifyEntry(entry, out _);

    internal (RepositoryChangeKind Kind, string Root)? ClassifyEntry(
        VolumeChangeEntry entry, out string? createdBareCandidate)
    {
        createdBareCandidate = null;
        var path = WatchPath.Parse(entry.FullPath);
        if (IsIgnored(path) || IsGitDirectoryLockFile(path))
        {
            return null;
        }

        switch (entry.Kind)
        {
            case VolumeEntryKind.Modified:
                {
                    var root = FindContainingTrackedRoot(path);
                    return root is null ? null : ChangedUnder(root.Value);
                }
            case VolumeEntryKind.Created:
                {
                    var trackedRoot = FindContainingTrackedRoot(path);
                    if (trackedRoot is not null)
                    {
                        return ChangedUnder(trackedRoot.Value);
                    }

                    if (path.TryGetGitDirectoryParent(out var parent) && AdmitsNewRoot(parent))
                    {
                        return (RepositoryChangeKind.Created, parent.Original);
                    }

                    TryClassifyCreatedBareCandidate(path, out createdBareCandidate);
                    return null;
                }
            case VolumeEntryKind.Deleted:
                {
                    if (FindDeletedRoot(path) is { } deletedRoot)
                    {
                        return !IsExcludedTempPath(deletedRoot)
                            ? (RepositoryChangeKind.Deleted, deletedRoot.Original)
                            : null;
                    }

                    var rootChanged = FindContainingTrackedRoot(path);
                    return rootChanged is null ? null : ChangedUnder(rootChanged.Value);
                }
            case VolumeEntryKind.MovedIn:
                {
                    var candidate = path.TryGetGitDirectoryParent(out var parent) ? parent : path;
                    var trackedRoot = FindContainingTrackedRoot(candidate);
                    if (trackedRoot is null)
                    {
                        return null;
                    }

                    // A case-only rename of a tracked root itself is a moved-in candidate
                    // (the service layer re-adds it under its new casing), not a content change.
                    if (candidate.IsEqualTo(trackedRoot.Value)
                        && !string.Equals(candidate.Original, trackedRoot.Value.Original, StringComparison.Ordinal))
                    {
                        return null;
                    }

                    return ChangedUnder(trackedRoot.Value);
                }
            default:
                return null;
        }
    }

    /// <summary>
    /// Checks whether <paramref name="entry"/> represents a moved-in repository root candidate
    /// (an untracked directory or .git marker renamed into a search root, or a case-only rename
    /// of an existing tracked root). If so, returns <see langword="true"/> and outputs the
    /// candidate path to be probed by the watch service at debounce flush. Ignored and excluded
    /// temp paths never produce a candidate.
    /// </summary>
    public bool TryClassifyMovedInCandidate(VolumeChangeEntry entry, [NotNullWhen(true)] out string? candidateRoot)
    {
        if (entry.Kind != VolumeEntryKind.MovedIn)
        {
            candidateRoot = null;
            return false;
        }

        var path = WatchPath.Parse(entry.FullPath);
        if (IsIgnored(path))
        {
            candidateRoot = null;
            return false;
        }

        var candidate = path.TryGetGitDirectoryParent(out var parent) ? parent : path;
        var trackedRoot = FindContainingTrackedRoot(candidate);
        if (trackedRoot is not null)
        {
            if (candidate.IsEqualTo(trackedRoot.Value)
                && !string.Equals(candidate.Original, trackedRoot.Value.Original, StringComparison.Ordinal)
                && AdmitsWithinSearchRoot(candidate))
            {
                candidateRoot = candidate.Original;
                return true;
            }

            candidateRoot = null;
            return false;
        }

        if (AdmitsNewRoot(candidate))
        {
            candidateRoot = candidate.Original;
            return true;
        }

        candidateRoot = null;
        return false;
    }

    /// <summary>
    /// Classifies a batch of raw volume change entries into modified tracked roots, new
    /// repository roots discovered under a search root, tracked roots whose repository was
    /// deleted, and untracked moved-in candidates. Does not mutate the filter's tracked roots.
    /// </summary>
    public FilterResult Classify(IReadOnlyList<VolumeChangeEntry> entries)
    {
        var changed = new HashSet<string>(WatchPath.StringComparer);
        var created = new HashSet<string>(WatchPath.StringComparer);
        var deleted = new HashSet<string>(WatchPath.StringComparer);
        var movedInCandidates = new HashSet<string>(WatchPath.StringComparer);

        foreach (var entry in entries)
        {
            deleted.UnionWith(FindDeletedDescendants(entry));
            if (TryClassifyMovedInCandidate(entry, out var candidate))
            {
                movedInCandidates.Add(candidate);
                continue;
            }

            var classification = ClassifyEntry(entry, out var createdBareCandidate);
            if (createdBareCandidate is not null)
            {
                movedInCandidates.Add(createdBareCandidate);
                continue;
            }

            if (classification is null)
            {
                continue;
            }

            var (kind, root) = classification.Value;
            switch (kind)
            {
                case RepositoryChangeKind.Changed:
                    changed.Add(root);
                    break;
                case RepositoryChangeKind.Created:
                    created.Add(root);
                    break;
                case RepositoryChangeKind.Deleted:
                    deleted.Add(root);
                    break;
                case RepositoryChangeKind.Renamed:
                    throw new InvalidOperationException("Rename correlation belongs to the watch consumer.");
                default:
                    throw new ArgumentOutOfRangeException(nameof(entries), kind, "Unknown repository change kind.");
            }
        }

        return new FilterResult(changed, created, deleted, movedInCandidates);
    }

    bool IsIgnored(WatchPath path) =>
        FindContainingRoot(path, _orderedIgnoredPaths) is not null;

    // Git takes and releases lock files in a tracked repository's .git directory for read-only
    // commands such as `git status`, and the journal records each one. They are never a change:
    // a real write renames the lock onto its target, and that target is a separate entry.
    bool IsGitDirectoryLockFile(WatchPath path)
    {
        var root = FindContainingTrackedRoot(path);
        return root is not null && path.IsLockFileInGitDirectoryOf(root.Value);
    }

    // A root not yet tracked enters the Live list only when a search root claims and admits it
    // through the shared path-only ignored, temporary and dot-prefixed hidden rules.
    bool AdmitsNewRoot(WatchPath root) =>
        FindContainingRoot(root, _orderedSearchRoots) is { } searchRoot
        && _admission.AdmitsWithin(searchRoot, root);

    // Checks search-root admission for a candidate that already passed root-origin selection (a
    // Created root, a case-only rename of a tracked root, or a same-window replacement of a
    // deleted tracked root). An exact retained root outside every search root has no enclosing
    // search root to restrict it.
    internal bool AdmitsWithinSearchRoot(WatchPath candidate, Func<int, bool>? hasHiddenAttributeWithin = null) =>
        FindContainingRoot(candidate, _orderedSearchRoots) is not { } searchRoot
        || _admission.AdmitsWithin(searchRoot, candidate, hasHiddenAttributeWithin);

    internal bool AdmitsMovedDescendant(WatchPath candidate, bool returnsToSamePath) =>
        !RepositoryCandidateProbe.IsInsideGitDirectory(candidate.Original) &&
        (AdmitsNewRoot(candidate) ||
         (returnsToSamePath && !IsIgnored(candidate) && !IsExcludedTempPath(candidate) && AdmitsWithinSearchRoot(candidate)));

    (RepositoryChangeKind Kind, string Root)? ChangedUnder(WatchPath root) =>
        !IsExcludedTempPath(root)
            ? (RepositoryChangeKind.Changed, root.Original)
            : null;

    bool IsExcludedTempPath(WatchPath path)
    {
        if (_includeTempDirectories)
        {
            return false;
        }

        if (!TempDirectories.IsTempPath(path.Original))
        {
            return false;
        }

        var searchRoot = FindContainingRoot(path, _orderedSearchRoots);
        return searchRoot is null || !TempDirectories.IsTempPath(searchRoot.Value.Original);
    }

    internal bool ContainsExactRepositoryRoot(string rootPath)
    {
        var root = WatchPath.Parse(rootPath);
        return (root.IsWindows ? _windowsRoots : _posixRoots).TryGetValue(root.Comparison, out var existing) &&
               string.Equals(existing.Original, root.Original, StringComparison.Ordinal);
    }

    /// <summary>
    /// Adds <paramref name="rootPath"/> to the tracked repository roots mid-run. The watch
    /// service calls this when a repository is created under a search root, so later edits
    /// inside it classify as Changed without a watch restart. A root that is already tracked
    /// is not added twice.
    /// </summary>
    public void AddRepositoryRoot(string rootPath)
    {
        var root = WatchPath.Parse(rootPath);
        if ((root.IsWindows ? _windowsRoots : _posixRoots).TryAdd(root.Comparison, root))
        {
            UpdateAncestors(root, add: true);
        }
    }

    /// <summary>
    /// Removes <paramref name="rootPath"/> from the tracked repository roots mid-run. The watch
    /// service calls this when a tracked repository's root or .git directory is
    /// deleted, so a later re-creation under a search root classifies as Created again
    /// instead of a Changed no consumer can apply. Removing an untracked root is a no-op.
    /// </summary>
    public void RemoveRepositoryRoot(string rootPath)
    {
        var root = WatchPath.Parse(rootPath);
        if ((root.IsWindows ? _windowsRoots : _posixRoots).Remove(root.Comparison, out var removed))
        {
            UpdateAncestors(removed, add: false);
        }
    }

    // The longest tracked root the path is under or equal to: the path itself, then each ancestor
    // from the deepest up. A root keeps its trailing separator only as a drive or filesystem
    // root, so each ancestor is tried with its separator before without it.
    WatchPath? FindContainingTrackedRoot(WatchPath path)
    {
        var lookup = path.IsWindows ? _windowsRootLookup : _posixRootLookup;
        var comparison = path.Comparison;
        if (lookup.TryGetValue(comparison, out var root))
        {
            return root;
        }

        var separator = comparison.LastIndexOf('/');
        while (separator >= 0)
        {
            if (lookup.TryGetValue(comparison.AsSpan(0, separator + 1), out root) ||
                lookup.TryGetValue(comparison.AsSpan(0, separator), out root))
            {
                return root;
            }

            separator = separator == 0 ? -1 : comparison.LastIndexOf('/', separator - 1);
        }

        return null;
    }

    // The longest tracked root the path equals or names the .git child of: the path itself, then
    // the root before "/.git", or before ".git" when the root keeps its trailing separator.
    WatchPath? FindDeletedRoot(WatchPath path)
    {
        var lookup = path.IsWindows ? _windowsRootLookup : _posixRootLookup;
        var comparison = path.Comparison;
        if (lookup.TryGetValue(comparison, out var root))
        {
            return root;
        }

        var kind = path.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!comparison.EndsWith(IndexCandidateSelector.GitEntryName, kind))
        {
            return null;
        }

        var parent = comparison.AsSpan(0, comparison.Length - IndexCandidateSelector.GitEntryName.Length);
        if (parent.EndsWith("/") &&
            (lookup.TryGetValue(parent, out root) || lookup.TryGetValue(parent[..^1], out root)))
        {
            return root;
        }

        return null;
    }

    static WatchPath? FindContainingRoot(WatchPath path, WatchPath[] orderedRoots)
    {
        var pathLength = path.Comparison.Length;
        foreach (var root in orderedRoots)
        {
            if (root.Comparison.Length > pathLength)
            {
                continue;
            }

            if (path.IsUnderOrEqual(root))
            {
                return root;
            }
        }

        return null;
    }

    // Classify path handling goes through WatchPath, which retains each path's syntax
    // (Windows-rooted vs POSIX) rather than rewriting separators. A '/' to '\\' rewrite would
    // report a Linux repository root back to consumers as "\repos\repo-a".
    static WatchPath[] OrderRootsForClassify(IReadOnlyCollection<string> roots) =>
        [.. roots.Select(WatchPath.Parse).OrderByDescending(root => root.Comparison.Length)];
}
