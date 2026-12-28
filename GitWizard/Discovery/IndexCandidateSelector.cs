using MFTLib.Index;

namespace GitWizard.Discovery;

public static class IndexCandidateSelector
{
    internal const string GitEntryName = ".git";

    internal static IReadOnlyList<FileEntry> SelectGitEntries(
        FileIndexSet index, bool includeGitFiles, CancellationToken cancellationToken = default)
    {
        return (FileEntry[])[.. index.Search(new SearchQuery(GitEntryName, NameMatchMode.Exact), cancellationToken)
            .Where(entry => !entry.IsDeleted && (includeGitFiles || (TryReadIsDirectory(entry, out var isDirectory) && isDirectory)))];
    }

    internal readonly record struct RecoveryMarkerEntry(FileEntry Entry, bool IsBare);

    internal static IReadOnlyList<RecoveryMarkerEntry> SelectRecoveryMarkers(FileIndexSet index)
    {
        var found = ScanByNames(index, null, CancellationToken.None);
        var layouts = new Lazy<BareLayoutIndex>(() => BareLayoutIndex.Build(found[2], found[3]));
        var markers = new List<RecoveryMarkerEntry>(found[0].Count);
        foreach (var entry in found[0])
        {
            if (!entry.IsDeleted)
            {
                markers.Add(new RecoveryMarkerEntry(entry, IsBare: false));
            }
        }

        foreach (var entry in found[1])
        {
            if (entry.IsDeleted || !TryReadIsDirectory(entry, out var isDirectory) || isDirectory)
            {
                continue;
            }

            FileEntry? parent = null;
            string parentPath;
            try
            {
                if (entry.Parent is not { IsDirectory: true } entryParent)
                {
                    continue;
                }

                parent = entryParent;
                if (!layouts.Value.Contains(entryParent))
                {
                    continue;
                }

                parentPath = entryParent.Path;
            }
            catch (InvalidOperationException exception) when (
                exception is not ObjectDisposedException &&
                (entry.IsDeleted || parent is { IsDeleted: true }))
            {
                continue;
            }

            if (RepositoryCandidateProbe.IsInsideGitDirectory(parentPath))
            {
                continue;
            }

            markers.Add(new RecoveryMarkerEntry(entry, IsBare: true));
        }

        return markers;
    }

    /// <summary>
    /// Selects ordinary, gitfile, and bare repository candidates from the index matching the discovery scope.
    /// </summary>
    public static IReadOnlyList<RepositoryCandidate> SelectRepositoryCandidates(
        FileIndexSet index, DiscoveryScope scope, CancellationToken cancellationToken = default) =>
        SelectRepositoryCandidates(index, scope, null, cancellationToken);

    internal static IReadOnlyList<RepositoryCandidate> SelectRepositoryCandidates(
        FileIndexSet index, DiscoveryScope scope, CandidateSelectionDiagnostics? diagnostics,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        scope = ResolvedDiscoveryScope.Create(index, scope);
        var results = new List<RepositoryCandidate>();
        var seenPaths = new HashSet<string>(WatchPath.StringComparer);

        foreach (var member in index.Indices.Where(member => member.Status.Block is not null))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Each member's queries are already restricted to its directory view by MFTLib.
            // The remaining scope predicates are candidate admission (including exact retained roots).
            var candidates = SelectRootCandidates(new FileIndexSet([member]), scope, diagnostics, cancellationToken);
            results.AddRange(candidates.Where(candidate => seenPaths.Add(candidate.Path)));
        }

        return results.AsReadOnly();
    }

    // The four exact names discovery needs, in the order ScanByNames returns their entry lists.
    internal static readonly string[] DiscoveryNames = [GitEntryName, "HEAD", "objects", "refs"];

    // Every index scan the selection starts goes through here so a test can count them. The lists are
    // materialized because each candidate scope reads them again.
    internal static IReadOnlyList<IReadOnlyList<FileEntry>> ScanByNames(
        FileIndexSet index, CandidateSelectionDiagnostics? diagnostics, CancellationToken cancellationToken)
    {
        diagnostics?.RecordIndexScan();
        return index.SearchExactNames(DiscoveryNames, cancellationToken: cancellationToken);
    }

    internal readonly record struct CandidateScope(
        WatchPath TranslatedRoot,
        bool IsExact,
        bool CoversDriveRoot,
        CandidateAdmissionPolicy Policy);

    internal static IEnumerable<string> SelectDottedFolders(FileIndexSet index, DiscoveryScope scope,
        CancellationToken cancellationToken)
    {
        var scopes = CandidateScopes(scope);
        foreach (var entry in index.Search(new SearchQuery("*.", NameMatchMode.Glob) { IsDirectory = true }, cancellationToken))
        {
            string path;
            try
            {
                path = entry.Path;
            }
            catch (InvalidDataException)
            {
                continue;
            }
            catch (InvalidOperationException exception) when (exception is not ObjectDisposedException && entry.IsDeleted)
            {
                continue;
            }

            var directory = WatchPath.Parse(path);
            // A stored volume root row can be named "." while its rendered path is an ordinary folder.
            if (directory.Original.EndsWith('.') && !RepositoryCandidateProbe.IsInsideGitDirectory(path) &&
                scopes.Any(admission => AdmitsScopedDirectory(admission, directory, entry)))
            {
                yield return directory.Original;
            }
        }
    }

    static CandidateScope[] CandidateScopes(DiscoveryScope scope)
    {
        var roots = scope.SearchRoots.Select(root => (Root: root, IsExact: false)).ToList();
        roots.AddRange(scope.RetainedRoots
            .Select(retainedRoot => (Root: retainedRoot, Path: WatchPath.Parse(retainedRoot)))
            .Where(retained => !scope.SearchRoots.Any(searchRoot => retained.Path.IsUnderOrEqual(WatchPath.Parse(searchRoot))))
            .Select(retained => (retained.Root, true)));

        var policy = CandidateAdmissionPolicy.ForScope(scope);
        return [.. roots.Select(item =>
        {
            var root = WatchPath.Parse(item.Root);
            return new CandidateScope(root, item.IsExact, !item.IsExact && IsLogicalDriveRoot(root), policy);
        })];
    }

    static IEnumerable<RepositoryCandidate> SelectRootCandidates(FileIndexSet index, DiscoveryScope scope,
        CandidateSelectionDiagnostics? diagnostics, CancellationToken cancellationToken)
    {
        var found = ScanByNames(index, diagnostics, cancellationToken);
        var gitEntries = found[0];
        var headEntries = found[1];
        var layouts = new Lazy<BareLayoutIndex>(() => BareLayoutIndex.Build(found[2], found[3]));
        foreach (var admission in CandidateScopes(scope))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var candidate in SelectGitMarkerCandidates(gitEntries, admission, diagnostics)
                         .Concat(SelectBareCandidates(headEntries, admission, layouts, diagnostics)))
            {
                yield return candidate;
            }
        }
    }

    // A scope root is a logical Windows path even when the index was built on another host, so the
    // host-dependent IsDriveRoot alone would miss "X:/" on Linux.
    static bool IsLogicalDriveRoot(WatchPath root) =>
        SearchPaths.IsDriveRoot(root.Original) ||
        (root.IsWindows && root.Comparison is [_, ':', '/']);

    static IEnumerable<RepositoryCandidate> SelectGitMarkerCandidates(
        IEnumerable<FileEntry> gitEntries, CandidateScope candidateScope, CandidateSelectionDiagnostics? diagnostics)
    {
        foreach (var entry in gitEntries)
        {
            if (entry.IsDeleted || !TryReadIsDirectory(entry, out var isDirectory))
            {
                continue;
            }

            if (candidateScope.CoversDriveRoot && !isDirectory)
            {
                continue;
            }

            if (!TryGetScopedParent(entry, candidateScope, out _, out var candidate, diagnostics))
            {
                continue;
            }

            var kind = isDirectory ? RepositoryCandidateKind.Ordinary : RepositoryCandidateKind.GitFile;
            yield return new RepositoryCandidate(candidate.Original, kind);
        }
    }

    static IEnumerable<RepositoryCandidate> SelectBareCandidates(
        IEnumerable<FileEntry> headEntries, CandidateScope candidateScope, Lazy<BareLayoutIndex> layouts,
        CandidateSelectionDiagnostics? diagnostics)
    {
        foreach (var entry in headEntries)
        {
            if (entry.IsDeleted || !TryReadIsDirectory(entry, out var isDirectory) || isDirectory)
            {
                continue;
            }

            if (!TryGetScopedParent(entry, candidateScope, out var parent, out var candidate, diagnostics))
            {
                continue;
            }

            if (candidate.Comparison.Split('/').Any(segment =>
                    string.Equals(segment, GitEntryName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!layouts.Value.Contains(parent))
            {
                continue;
            }

            yield return new RepositoryCandidate(candidate.Original, RepositoryCandidateKind.Bare);
        }
    }

    // A handle whose row slot a newer file reused reads IsDeleted, but a handle can also be superseded
    // between that check and a column read. Such a read throws InvalidOperationException, and the
    // entry is gone, so the callers skip it.
    internal static bool TryReadIsDirectory(FileEntry entry, out bool isDirectory)
    {
        try
        {
            isDirectory = entry.IsDirectory;
            return true;
        }
        catch (InvalidOperationException exception) when (exception is not ObjectDisposedException)
        {
            isDirectory = false;
            return false;
        }
    }

    internal static bool TryGetScopedParent(
        FileEntry entry, CandidateScope candidateScope, out FileEntry parent, out WatchPath candidate,
        CandidateSelectionDiagnostics? diagnostics = null)
    {
        candidate = default;
        parent = default;
        string parentPath;
        try
        {
            if (entry.Parent is not { IsDirectory: true } entryParent)
            {
                return false;
            }

            parent = entryParent;
            parentPath = parent.Path;
        }
        catch (InvalidDataException)
        {
            // The parent chain is longer than the index can name, so this candidate is unobservable,
            // which is different from a handle superseded mid-read.
            diagnostics?.RecordUnresolvedPath();
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        candidate = WatchPath.Parse(parentPath);
        return AdmitsScopedDirectory(candidateScope, candidate, parent);
    }

    static bool AdmitsScopedDirectory(CandidateScope candidateScope, WatchPath candidate, FileEntry directory)
    {
        var root = candidateScope.TranslatedRoot;
        var matches = candidateScope.IsExact ? candidate.IsEqualTo(root) : candidate.IsUnderOrEqual(root);
        return matches &&
               candidateScope.Policy.AdmitsWithin(
                    root, candidate, depth => HasHiddenAttributeWithin(directory, depth));
    }

    // The nearest `depth` directories, starting at the candidate directory itself, are the ones
    // between the search root and the candidate. A directory superseded mid-read has no attribute.
    static bool HasHiddenAttributeWithin(FileEntry directory, int depth)
    {
        try
        {
            var current = directory;
            for (var level = 0; level < depth; level++)
            {
                if (current.Attributes.HasFlag(FileAttributes.Hidden))
                {
                    return true;
                }

                if (current.Parent is not { } next)
                {
                    return false;
                }

                current = next;
            }

            return false;
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }

}
