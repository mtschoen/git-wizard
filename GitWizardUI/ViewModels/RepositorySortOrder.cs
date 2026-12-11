using System.Collections.ObjectModel;

namespace GitWizardUI.ViewModels;

static class RepositorySortOrder
{
    // Working Directory sort must order by path explicitly. Discovered repository paths are
    // cached lowercase while paths created during a Live watch arrive with OS-native
    // drive-letter/segment case (issue #240's evidence), so the comparison must be
    // case-insensitive on Windows to avoid interleaving/splitting what is the same path.
    // Non-Windows platforms keep ordinal comparison, since their filesystems are case-sensitive.
    static readonly StringComparer WorkingDirectoryComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    static int CompareWorkingDirectory(string a, string b) => WorkingDirectoryComparer.Compare(a, b);

    internal static List<RepositoryNodeViewModel> ApplySort(List<RepositoryNodeViewModel> repositories, SortMode mode)
    {
        return mode switch
        {
            SortMode.WorkingDirectory => [.. repositories.OrderBy(r => r.WorkingDirectory, WorkingDirectoryComparer)],
            SortMode.RecentlyUsed => [.. repositories.OrderByDescending(r => r.Repository.LastCommitDate ?? DateTimeOffset.MinValue)],
            SortMode.RemoteUrl => [.. repositories
                .OrderBy(r => r.Repository.RemoteUrls.Count > 0
                    ? RepositoryGroupKeys.NormalizeRemoteUrl(r.Repository.RemoteUrls[0])
                    : "\uffff", StringComparer.Ordinal)], // sort no-remote to end
            SortMode.SizeOnDisk => [.. repositories.OrderByDescending(r => r.Repository.SizeOnDisk)],
            SortMode.Prunable => [.. repositories.OrderByDescending(r => r.PrunableCount)],
            SortMode.StaleBranches => [.. repositories.OrderBy(r => r.Repository.OldestLocalOnlyBranchDate ?? DateTimeOffset.MaxValue)], // no local-only branch sorts last
            _ => repositories,
        };
    }

    // Inserts node at its sorted position when SortMode.WorkingDirectory is active (so a single
    // Live arrival lands in path order without a full rebuild); otherwise appends, matching
    // every other sort mode's arrival-order behavior between rebuilds. Returns the index actually
    // inserted at so a caller that must also mirror the insertion into an expanded group's flat
    // display rows can locate it without a second scan.
    //
    // This is the per-row path: it costs one binary search (O(log n) comparisons) plus the
    // underlying ObservableCollection's O(n) shift, which is fine for rare single arrivals (an
    // isolated Live-watch event outside a refresh). During a refresh, arrivals are appended in
    // arrival order (O(1) per row with zero positional inserts) and the entire collection is sorted
    // once when the refresh completes (CompleteRefresh / ApplyFilterAndGrouping).
    internal static int InsertRepositoryNode(ObservableCollection<RepositoryNodeViewModel> nodes, RepositoryNodeViewModel node, SortMode mode)
    {
        var index = mode == SortMode.WorkingDirectory
            ? FindSortedInsertionIndex(nodes, node.WorkingDirectory)
            : nodes.Count;

        nodes.Insert(index, node);
        return index;
    }

    // Binary search for the upper-bound insertion index: the first position whose existing entry
    // sorts strictly after workingDirectory. Equal-key entries (arrival order between repositories
    // that briefly share a display path) end up before the new node, matching the linear scan this
    // replaced. startIndex bounds the search from below when merging a pre-sorted batch.
    static int FindSortedInsertionIndex(ObservableCollection<RepositoryNodeViewModel> nodes, string workingDirectory, int startIndex = 0)
    {
        var low = Math.Clamp(startIndex, 0, nodes.Count);
        var high = nodes.Count;
        while (low < high)
        {
            var middleOffset = (high - low) / 2;
            var mid = low + middleOffset;
            if (CompareWorkingDirectory(nodes[mid].WorkingDirectory, workingDirectory) <= 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    // Sorts a whole batch once for a bulk-append caller (PrePopulateFromReport), instead of
    // inserting each row with InsertRepositoryNode. Only WorkingDirectory sort actually reorders
    // the batch; every other mode's between-rebuild contract is arrival order, matching
    // InsertRepositoryNode's own append fallback. OrderBy is a stable sort, so arrival order is
    // preserved among any equal-path entries, same as the per-row path.
    internal static List<RepositoryNodeViewModel> SortBatchForDisplay(List<RepositoryNodeViewModel> batch, SortMode mode) =>
        mode == SortMode.WorkingDirectory
            ? [.. batch.OrderBy(node => node.WorkingDirectory, Comparer<string>.Create(CompareWorkingDirectory))]
            : batch;

    // Merges a batch of nodes into an already populated collection in sorted order. Used outside
    // a refresh when merging pre-sorted batches (e.g. grouped pre-population or test callers).
    // During an active refresh, drains append rows in arrival order without positional inserts,
    // deferring sorting to the single end-of-refresh collection rebuild.
    internal static void MergeBatchIntoDisplay(ObservableCollection<RepositoryNodeViewModel> nodes, List<RepositoryNodeViewModel> batch, SortMode mode)
    {
        if (batch.Count == 0)
        {
            return;
        }

        if (nodes.Count == 0)
        {
            foreach (var node in SortBatchForDisplay(batch, mode))
            {
                nodes.Add(node);
            }

            return;
        }

        if (mode != SortMode.WorkingDirectory)
        {
            foreach (var node in batch)
            {
                nodes.Add(node);
            }

            return;
        }

        var sortedBatch = SortBatchForDisplay(batch, mode);
        var searchStart = 0;
        foreach (var node in sortedBatch)
        {
            var index = FindSortedInsertionIndex(nodes, node.WorkingDirectory, searchStart);
            if (index == nodes.Count)
            {
                nodes.Add(node);
            }
            else
            {
                nodes.Insert(index, node);
            }

            searchStart = index + 1;
        }
    }
}
