namespace GitWizard.Watch;

public sealed partial class RepositoryWatchService
{
    // Accumulates one debounce window's worth of classified events. Repeated Changed
    // events for the same root coalesce into a single Changed event per debounce window
    // (or per lifecycle phase), while lifecycle transitions (Created/Deleted) are emitted
    // in the exact order they occurred.
    sealed class PendingChanges
    {
        sealed class RootPendingState
        {
            public RepositoryChangeKind? LastEvent { get; set; }
            public bool HasChangedSinceLifecycle { get; set; }
        }

        readonly List<RepositoryChangeEvent> _events = [];
        readonly Dictionary<string, RootPendingState> _stateByRoot = new(WatchPath.StringComparer);
        readonly Dictionary<string, RepositoryChangeFilter> _movedInCandidates = new(WatchPath.StringComparer);
        readonly Dictionary<string, RepositoryChangeFilter> _movedDescendants = new(WatchPath.StringComparer);
        readonly AncestorPathIndex _pendingByAncestor = new();

        public void AddMovedInCandidate(string candidate, RepositoryChangeFilter filter)
        {
            if (_movedInCandidates.TryAdd(candidate, filter))
            {
                ReplacePendingRoot(WatchPath.Parse(candidate));
            }
        }

        public bool HasDeletedRoot(WatchPath candidate) =>
            _stateByRoot.TryGetValue(candidate.Original, out var state) && state.LastEvent == RepositoryChangeKind.Deleted;

        public bool AddMovedInDescendants(
            string previousPath, string currentPath, RepositoryChangeFilter filter,
            bool isPairedRename, bool seedExactRoot = false)
        {
            var previous = WatchPath.Parse(previousPath);
            var current = WatchPath.Parse(currentPath);
            var returnsToSamePath = previous.IsEqualTo(current);
            var matches = new List<WatchPath>();
            foreach (var candidate in _pendingByAncestor.Descendants(previous))
            {
                if (IsActivePendingRoot(candidate, filter))
                {
                    matches.Add(WatchPath.Parse(candidate));
                }
            }

            if (isPairedRename &&
                (seedExactRoot ||
                 (_movedDescendants.TryGetValue(previous.Original, out var exactFilter) && exactFilter == filter) ||
                 (_movedInCandidates.TryGetValue(previous.Original, out exactFilter) && exactFilter == filter)))
            {
                matches.Add(previous);
            }

            if (matches.Count == 0)
            {
                return false;
            }

            var added = false;
            foreach (var root in matches)
            {
                _movedInCandidates.Remove(root.Original);
                _movedDescendants.Remove(root.Original);
                if (!HasDeletedRoot(root))
                {
                    _pendingByAncestor.Remove(root, root.Original);
                }

                WatchPath currentRoot;
                if (root.IsEqualTo(previous))
                {
                    currentRoot = current;
                }
                else
                {
                    var relative = root.Original[previous.Original.Length..].TrimStart(current.IsWindows ? ['\\', '/'] : ['/']);
                    var separator = current.IsWindows ? '\\' : '/';
                    currentRoot = WatchPath.Parse(current.Original.TrimEnd(separator, '/') + separator + relative);
                }

                _movedDescendants[currentRoot.Original] = filter;
                ReplacePendingRoot(currentRoot);
                if (filter.AdmitsMovedDescendant(currentRoot, returnsToSamePath))
                {
                    AddMovedInCandidate(currentRoot.Original, filter);
                    added = true;
                }
            }

            return added;
        }

        bool IsActivePendingRoot(string path, RepositoryChangeFilter filter) =>
            (_stateByRoot.TryGetValue(path, out var state) && state.LastEvent == RepositoryChangeKind.Deleted) ||
            (_movedInCandidates.TryGetValue(path, out var candidateFilter) && candidateFilter == filter) ||
            (_movedDescendants.TryGetValue(path, out var movedFilter) && movedFilter == filter);

        void ReplacePendingRoot(WatchPath root)
        {
            _pendingByAncestor.Remove(root, root.Original);
            _pendingByAncestor.Add(root, root.Original);
        }

        // Returns true when the call queued a new event rather than coalescing into a queued one.
        public bool Add(string root, RepositoryChangeKind kind)
        {
            if (!_stateByRoot.TryGetValue(root, out var state))
            {
                _stateByRoot[root] = state = new RootPendingState();
            }

            if (kind == RepositoryChangeKind.Changed)
            {
                if (state.HasChangedSinceLifecycle)
                {
                    return false;
                }

                state.LastEvent = RepositoryChangeKind.Changed;
                state.HasChangedSinceLifecycle = true;
                _events.Add(new RepositoryChangeEvent(root, RepositoryChangeKind.Changed));
                return true;
            }

            if (state.LastEvent == kind)
            {
                return false;
            }

            state.LastEvent = kind;
            state.HasChangedSinceLifecycle = false;
            if (kind == RepositoryChangeKind.Deleted)
            {
                ReplacePendingRoot(WatchPath.Parse(root));
            }

            _events.Add(new RepositoryChangeEvent(root, kind));
            return true;
        }

        public RepositoryChangeEvent[] DrainEvents()
        {
            var events = _events.ToArray();
            _events.Clear();
            _stateByRoot.Clear();
            return events;
        }

        // Drained after DrainEvents; the flush probes these paths for a repository before
        // turning them into Created events.
        public KeyValuePair<string, RepositoryChangeFilter>[] DrainMovedInCandidates()
        {
            var candidates = _movedInCandidates.ToArray();
            _movedInCandidates.Clear();
            _movedDescendants.Clear();
            _pendingByAncestor.Clear();
            return candidates;
        }
    }
}
