using GitWizard.Discovery;
using LibGit2Sharp;

namespace GitWizard;

public static class RepositoryInventory
{
    /// <summary>
    /// Discovers all git clones across the machine or explicit paths with full inventory and completeness tracking.
    /// </summary>
    public static async Task<RepositoryDiscoveryResult> DiscoverAllCloneInventoryAsync(
        GitWizardConfiguration configuration,
        ICollection<string>? explicitPaths,
        bool noMft,
        RepositoryDiscoveryCoordinator coordinator,
        IUpdateHandler? updateHandler = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(coordinator);

        if (explicitPaths?.Count > 0)
        {
            var expandedPaths = ExpandAllClonePaths(explicitPaths);
            var inventory = new DiscoveryInventory
            {
                Outcome = DiscoveryOutcome.CompleteNonempty,
                Route = DiscoveryRoute.RecursiveOnly,
                Paths = expandedPaths,
                RequestedNtfsDrives = [],
                Observations = [],
                RootStatuses = [],
                Errors = new Dictionary<string, string>(),
                WatchExcludedRoots = []
            };
            return new RepositoryDiscoveryResult(inventory);
        }

        var searchConfig = new GitWizardConfiguration
        {
            SearchPaths = new SortedSet<string>(configuration.SearchPaths, StringComparer.Ordinal),
            IgnoredPaths = new SortedSet<string>(configuration.IgnoredPaths, StringComparer.Ordinal),
            SkipHiddenDirectories = configuration.SkipHiddenDirectories,
            IncludeTempDirectories = configuration.IncludeTempDirectories,
            ForkPath = configuration.ForkPath
        };

        var request = new DiscoveryRequest(
            searchConfig,
            DiscoveryPurpose.Ordinary,
            false,
            noMft,
            []);

        var discoveryResult = await coordinator.DiscoverAsync(request, updateHandler, cancellationToken).ConfigureAwait(false);
        var expandedClonePaths = ExpandAllClonePaths(discoveryResult.Inventory.Paths);

        var expandedInventory = discoveryResult.Inventory with { Paths = expandedClonePaths };

        var session = discoveryResult.DetachSession();
        await discoveryResult.DisposeAsync().ConfigureAwait(false);
        return new RepositoryDiscoveryResult(expandedInventory, session);
    }

    /// <summary>
    /// Every discovered path, followed by the linked worktrees and submodule checkouts that discovery did not list.
    /// Unlike <see cref="ExpandAllClonePaths"/>, keeps a discovered path that cannot be opened, so a scan reports it.
    /// </summary>
    internal static IReadOnlyList<string> IncludeLinkedClones(IReadOnlyList<string> discoveredPaths)
    {
        var listed = discoveredPaths.Select(SearchPaths.ResolveOnDiskPath).ToHashSet(SearchPaths.PathComparer);
        return [.. discoveredPaths, .. ExpandAllClonePaths(discoveredPaths).Where(listed.Add)];
    }

    /// <summary>
    /// Takes a collection of repository roots and expands it to include all linked
    /// worktrees and initialized submodule checkouts (recursing nested submodules/worktrees).
    /// </summary>
    public static IReadOnlyList<string> ExpandAllClonePaths(IEnumerable<string> repositoryPaths)
    {
        ArgumentNullException.ThrowIfNull(repositoryPaths);

        var allClones = new HashSet<string>(SearchPaths.PathComparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

        foreach (var path in repositoryPaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            CollectCloneAndDescendants(path, allClones);
        }

        return (List<string>)[.. allClones.OrderBy(p => p, StringComparer.Ordinal)];
    }

    static void CollectCloneAndDescendants(string repositoryPath, HashSet<string> allClones)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
        {
            return;
        }

        var clonePath = SearchPaths.ResolveOnDiskPath(repositoryPath);
        if (allClones.Contains(clonePath))
        {
            return;
        }

        try
        {
            if (!Repository.IsValid(repositoryPath))
            {
                return;
            }

            allClones.Add(clonePath);

            using var repository = new Repository(repositoryPath);
            CollectWorktrees(repository, repositoryPath, allClones);
            if (!repository.Info.IsBare)
            {
                CollectSubmodules(repository, repositoryPath, allClones);
            }
        }
        catch (Exception exception)
        {
            GitWizardRepository.LogRepositoryOpenException(repositoryPath, exception);
        }
    }

    static void CollectWorktrees(Repository repository, string repositoryPath, HashSet<string> allClones)
    {
        try
        {
            foreach (var worktree in repository.Worktrees)
            {
                try
                {
                    if (worktree == null)
                    {
                        continue;
                    }

                    using var worktreeRepository = worktree.WorktreeRepository;
                    var worktreePath = worktreeRepository?.Info?.WorkingDirectory;
                    if (!string.IsNullOrEmpty(worktreePath))
                    {
                        CollectCloneAndDescendants(worktreePath, allClones);
                    }
                }
                catch (Exception exception)
                {
                    GitWizardLog.LogException(exception, $"Exception reading worktree for {repositoryPath}");
                }
            }
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Exception enumerating worktrees for {repositoryPath}");
        }
    }

    static void CollectSubmodules(Repository repository, string repositoryPath, HashSet<string> allClones)
    {
        try
        {
            var workingDirectory = repository.Info.WorkingDirectory ?? repositoryPath;
            foreach (var submodule in repository.Submodules)
            {
                try
                {
                    if (submodule == null || submodule.WorkDirCommitId == null)
                    {
                        continue;
                    }

                    var submodulePath = Path.Combine(workingDirectory, submodule.Path);
                    CollectCloneAndDescendants(submodulePath, allClones);
                }
                catch (Exception exception)
                {
                    GitWizardLog.LogException(exception, $"Exception reading submodule for {repositoryPath}");
                }
            }
        }
        catch (LibGit2SharpException exception) when (SplitRepositoryIndex.IsUnsupported(exception))
        {
            CollectSplitIndexSubmodules(repository, repositoryPath, allClones);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Exception enumerating submodules for {repositoryPath}");
        }
    }

    static void CollectSplitIndexSubmodules(Repository repository, string repositoryPath, HashSet<string> allClones)
    {
        var workingDirectory = repository.Info.WorkingDirectory ?? repositoryPath;
        var index = SplitRepositoryIndex.Read(repository);
        var declared = GitWizardRepository.ParseGitmodules(workingDirectory).Values;
        var pathGroups = index.GitlinkPaths.Concat(declared)
            .Union(SplitRepositoryIndex.ReadHeadGitlinkPaths(repository), StringComparer.Ordinal)
            .GroupBy(path => path, index.PathComparer);
        foreach (var paths in pathGroups)
        {
            foreach (var path in paths)
            {
                try
                {
                    if (GitWizardRepository.ReadSplitIndexSubmoduleHead(workingDirectory, path) != null)
                    {
                        CollectCloneAndDescendants(Path.Combine(workingDirectory, path), allClones);
                        break;
                    }
                }
                catch (Exception exception)
                {
                    GitWizardLog.LogException(exception, $"Exception reading submodule for {repositoryPath}");
                }
            }
        }
    }
}
