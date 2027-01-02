using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using LibGit2Sharp;

namespace GitWizard;

public enum SubmoduleHealthStatus
{
    Healthy = 0,
    Uninitialized = 1,
    WrongRef = 2,
    MissingFromIndex = 3,
    MissingFromGitmodules = 4,
    StaleUpstream = 5,
    UpstreamUnknown = 6,
}

public class SubmoduleHealthInfo
{
    [UsedImplicitly]
    public string Path { get; set; } = string.Empty;
    [UsedImplicitly]
    public string? ExpectedCommitSha { get; set; }
    public string? ActualCommitSha { get; set; }
    public SubmoduleHealthStatus Status { get; set; }
    [UsedImplicitly]
    public List<string> Issues { get; set; } = [];

    /// <summary>How many commits the superproject-recorded gitlink SHA is behind the tip of the submodule's default branch. Non-zero when the gitlink pointer is stale relative to the submodule's upstream (git-wizard#80).</summary>
    public int BehindUpstreamCount { get; set; }

    /// <summary>The full SHA of the superproject-recorded gitlink commit (the expected commit for this submodule).</summary>
    [UsedImplicitly]
    public string? GitLinkSha { get; set; }
}

public partial class GitWizardRepository
{
    [JsonInclude]
    [JsonConverter(typeof(OrdinalSortedDictionaryConverter<GitWizardRepository>))]
    public SortedDictionary<string, GitWizardRepository?>? Submodules { get; internal set; }

    [JsonInclude] public bool HasSubmoduleIssues { get; internal set; }
    [JsonInclude]
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    [AllowNull]
    public SortedDictionary<string, SubmoduleHealthInfo> SubmoduleHealth
    {
        get;
        private set => field = value ?? new(StringComparer.OrdinalIgnoreCase);
    } = new(StringComparer.OrdinalIgnoreCase);

    HashSet<string> RefreshSubmodules(IUpdateHandler? updateHandler, Repository repository, string workingDirectory,
        out SplitRepositoryIndex? splitIndex, CommonRepositoryRefreshCache? sharedBranches, CancellationToken cancellationToken)
    {
        splitIndex = null;
        var refreshedKeys = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (repository.Info.IsBare)
            {
                // A bare repository has no working tree, so libgit2 throws on submodule enumeration.
                return refreshedKeys;
            }

            if (SplitRepositoryIndex.IsUnsupported(repository))
            {
                splitIndex = SplitRepositoryIndex.Read(repository);
            }

            // Look up each declared submodule by name. Enumerating repository.Submodules would make libgit2
            // scan the whole index and the HEAD tree for gitlinks, which dominates refresh on repositories
            // with hundreds of thousands of entries; a by-name lookup is a config read plus a binary search.
            var declared = ParseGitmodules(workingDirectory)
                .Where(submodule => PathAdmission.Evaluate(submodule.Value, PathAdmissionContext.Submodule(workingDirectory)).IsAdmitted)
                .ToDictionary(StringComparer.Ordinal);
            RemoveUndeclaredSubmodules(workingDirectory, splitIndex, declared.Values);
            SortedDictionary<string, GitWizardRepository?>? submodulesMap = null;
            foreach (var (name, declaredPath) in declared)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var submodule = splitIndex == null ? repository.Submodules[name] : null;
                if (splitIndex == null && submodule == null)
                {
                    continue;
                }

                var relativePath = submodule?.Path ?? splitIndex?.GetGitlinkPath(declaredPath) ?? declaredPath;
                var path = SubmoduleKey(workingDirectory, relativePath);
                var workDirCommit = splitIndex == null
                    ? submodule?.WorkDirCommitId
                    : ReadSplitIndexSubmoduleHead(workingDirectory, relativePath);
                submodulesMap ??= Submodules ??= new SortedDictionary<string, GitWizardRepository?>(StringComparer.Ordinal);
                var submoduleRepository = GetOrCreateSubmoduleRepository(path, workDirCommit, updateHandler, submodulesMap);
                if (submoduleRepository == null)
                {
                    continue;
                }

                try
                {
                    submoduleRepository.RefreshWithOutcome(updateHandler, _fetchSession != null,
                        sizeContext: new GitWizardRepositoryRefreshContext(null, cancellationToken, _fetchSession,
                            _skipWorktrees, sharedBranches));
                    if (submoduleRepository.PendingChangesChecked)
                    {
                        refreshedKeys.Add(path);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    GitWizardLog.LogException(exception,
                        $"Exception refreshing submodule for {submoduleRepository.WorkingDirectory}");
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogRepositoryException(exception, $"Exception enumerating submodules for {WorkingDirectory}");
        }

        return refreshedKeys;
    }

    void RemoveUndeclaredSubmodules(string workingDirectory, SplitRepositoryIndex? splitIndex,
        IEnumerable<string> declaredPaths)
    {
        if (Submodules == null)
        {
            return;
        }

        var declaredKeys = declaredPaths.Select(path => SubmoduleKey(workingDirectory, splitIndex?.GetGitlinkPath(path) ?? path))
            .ToHashSet(StringComparer.Ordinal);
        lock (Submodules)
        {
            foreach (var key in Submodules.Keys.Where(key => !declaredKeys.Contains(key)).ToArray())
            {
                Submodules.Remove(key);
            }
        }
    }

    /// <summary>The key under which <see cref="Submodules"/> stores the child at <paramref name="relativePath"/>.</summary>
    internal static string SubmoduleKey(string workingDirectory, string relativePath)
    {
        var path = Path.Combine(workingDirectory, relativePath);
        return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? path.ToLowerInvariant() : path;
    }

    GitWizardRepository? GetOrCreateSubmoduleRepository(
        string path,
        ObjectId? workDirCommit,
        IUpdateHandler? updateHandler,
        SortedDictionary<string, GitWizardRepository?> submodulesMap)
    {
        GitWizardRepository? submoduleRepository;
        bool hasExisting;
        lock (submodulesMap)
        {
            hasExisting = submodulesMap.TryGetValue(path, out submoduleRepository);
        }

        if (workDirCommit == null)
        {
            // Keep an existing child's identity for reinitialization, but leave it out of this pass.
            if (hasExisting)
            {
                return null;
            }

            // Uninitialized submodules will have a null work directory commit id
            lock (submodulesMap)
            {
                submodulesMap[path] = null;
            }

            try
            {
                updateHandler?.OnUninitializedSubmoduleCreated(this, path);
            }
            catch (Exception exception)
            {
                GitWizardLog.LogException(exception,
                    "Exception thrown by Refresh OnUninitializedSubmoduleCreated callback.");
            }

            return null;
        }

        if (hasExisting && submoduleRepository != null)
        {
            return submoduleRepository;
        }

        try
        {
            if (Repository.IsValid(path))
            {
                submoduleRepository = new GitWizardRepository(path);
                lock (submodulesMap)
                {
                    submodulesMap[path] = submoduleRepository;
                }

                try
                {
                    updateHandler?.OnSubmoduleCreated(this, submoduleRepository);
                }
                catch (Exception exception)
                {
                    GitWizardLog.LogException(exception,
                        "Exception thrown by Refresh OnSubmoduleCreated callback.");
                }
            }
            else
            {
                GitWizardLog.LogException(new InvalidOperationException("Submodule in unknown state"), $"Unknown submodule state for {path}");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            GitWizardLog.LogException(exception,
                $"Exception updating submodules for {WorkingDirectory}");
        }

        return submoduleRepository;
    }

    /// <summary>
    /// Reconcile the submodules declared in <c>.gitmodules</c> against the gitlinks
    /// recorded in the index and the state of each checked-out submodule, recording any
    /// mismatches in <see cref="SubmoduleHealth"/>. Healthy submodules are not recorded.
    /// </summary>
    void CheckSubmoduleHealth(Repository repository, string workingDirectory, SplitRepositoryIndex? splitIndex)
    {
        HasSubmoduleIssues = false;
        SubmoduleHealth = new SortedDictionary<string, SubmoduleHealthInfo>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (repository.Info.IsBare)
            {
                // No index in a bare repository, so there are no gitlinks to reconcile.
                return;
            }

            // Submodule name -> path, as declared in .gitmodules.
            var declared = ParseGitmodules(workingDirectory);

            // Declared paths use direct index lookups (binary searches). Undeclared index gitlinks
            // are found by scanning the binary .git/index directly (avoiding libgit2's per-entry
            // P/Invoke and allocation cost on large repositories).
            var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, path) in declared)
            {
                if (!checkedPaths.Add(path))
                {
                    continue;
                }

                var admission = PathAdmission.Evaluate(path, PathAdmissionContext.Submodule(workingDirectory));
                if (!admission.IsAdmitted)
                {
                    // Never opened, so nothing about it is known; leaving it out would read as healthy.
                    SubmoduleHealth[path] = new SubmoduleHealthInfo
                    {
                        Path = path,
                        Status = SubmoduleHealthStatus.UpstreamUnknown,
                        Issues = [admission.Reason]
                    };
                    continue;
                }

                var (splitPath, splitCommit) = splitIndex?.GetGitlink(path) ?? default;
                if (splitPath != null && splitCommit == null)
                {
                    // Unmerged stages identify a gitlink but don't specify a resolved commit.
                    continue;
                }

                var isIndexed = splitIndex == null ? repository.Index[path]?.Mode == Mode.GitLink : splitCommit != null;
                var checkoutPath = splitPath ?? path;
                var info = new SubmoduleHealthInfo { Path = checkoutPath };

                if (isIndexed)
                {
                    var submodule = splitIndex == null ? repository.Submodules[name] : null;
                    var workDirCommit = splitIndex == null
                        ? submodule?.WorkDirCommitId
                        : ReadSplitIndexSubmoduleHead(workingDirectory, checkoutPath);
                    // The submodule's refresh ran first, so it knows which of its tracking refs are gone.
                    GitWizardRepository? refreshed = null;
                    Submodules?.TryGetValue(SubmoduleKey(workingDirectory, checkoutPath), out refreshed);
                    EvaluateCheckedOutSubmodule(repository, checkoutPath, splitCommit ?? submodule?.IndexCommitId, workDirCommit, info,
                        refreshed == null ? null : refreshed.IsStillOnRemote);
                }
                else
                {
                    info.Status = SubmoduleHealthStatus.MissingFromIndex;
                    info.Issues.Add($"'{path}' is declared in .gitmodules but missing from the index");
                }

                if (info.Status != SubmoduleHealthStatus.Healthy)
                {
                    SubmoduleHealth[checkoutPath] = info;
                }
            }

            var gitlinkPaths = splitIndex?.GitlinkPaths ?? FindIndexGitlinks(repository);
            AddUndeclaredGitlinks(gitlinkPaths, checkedPaths);

            HasSubmoduleIssues = SubmoduleHealth.Count > 0;
        }
        catch (Exception exception)
        {
            LogRepositoryException(exception, $"Exception checking submodule health for {WorkingDirectory}");
        }
    }

    void AddUndeclaredGitlinks(IEnumerable<string> gitlinkPaths, HashSet<string> declaredPaths)
    {
        foreach (var path in gitlinkPaths)
        {
            if (declaredPaths.Contains(path))
            {
                continue;
            }

            SubmoduleHealth[path] = new SubmoduleHealthInfo
            {
                Path = path,
                Status = SubmoduleHealthStatus.MissingFromGitmodules,
                Issues = [$"'{path}' is a gitlink in the index but is not declared in .gitmodules"]
            };
        }
    }

    internal static ObjectId? ReadSplitIndexSubmoduleHead(string workingDirectory, string path)
    {
        // Declarations without a gitlink still identify checkouts, but cannot name paths outside the parent.
        if (PathAdmission.Evaluate(path, PathAdmissionContext.Submodule(workingDirectory)).AdmittedPath is not { } childPath)
        {
            return null;
        }

        var marker = Path.Combine(childPath, ".git");
        if ((!File.Exists(marker) && !Directory.Exists(marker)) || !Repository.IsValid(childPath))
        {
            return null;
        }

        using var child = new Repository(childPath);
        return child.Info.IsBare ? null : child.Head.Tip?.Id;
    }

    static void EvaluateCheckedOutSubmodule(Repository repository, string path, ObjectId? indexCommit,
        ObjectId? workDirCommit, SubmoduleHealthInfo info, Func<Branch, bool>? isOnRemote)
    {
        // No checked-out commit means the submodule was never initialized
        // (e.g. cloned without --recursive).
        if (workDirCommit == null)
        {
            info.Status = SubmoduleHealthStatus.Uninitialized;
            info.Issues.Add($"'{path}' is not initialized (run 'git submodule update --init')");
            return;
        }

        info.ExpectedCommitSha = indexCommit?.Sha;
        info.ActualCommitSha = workDirCommit.Sha;
        info.GitLinkSha = indexCommit?.Sha;

        if (indexCommit?.Equals(workDirCommit) == false)
        {
            info.Status = SubmoduleHealthStatus.WrongRef;
            info.Issues.Add(
                $"'{path}' is checked out at {Shorten(info.ActualCommitSha)} but the superproject expects {Shorten(indexCommit.Sha)}");
            return;
        }

        // The gitlink and workdir checkout agree - check if the recorded pointer is stale
        // relative to the submodule's upstream (git-wizard#80).
        // Guard: indexCommit should not be null here (workdir is initialized, gitlink is in the index).
        // If it is, the submodule is in an inconsistent state and we skip stale-upstream analysis.
        if (indexCommit != null)
        {
            CheckStaleUpstream(repository, path, indexCommit, info, isOnRemote);
        }
    }

    /// <summary>
    /// Parse <c>.gitmodules</c> into a map of submodule name to declared path. Returns an
    /// empty map when the file is absent.
    /// </summary>
    internal static Dictionary<string, string> ParseGitmodules(string workingDirectory)
    {
        var result = new Dictionary<string, string>();
        var gitmodulesPath = Path.Combine(workingDirectory, ".gitmodules");
        if (!File.Exists(gitmodulesPath))
        {
            return result;
        }

        string? currentName = null;
        foreach (var rawLine in File.ReadLines(gitmodulesPath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line[0] == '[' && line[^1] == ']')
            {
                var section = line[1..^1].Trim();
                currentName = section.StartsWith("submodule ", StringComparison.OrdinalIgnoreCase)
                    ? section["submodule ".Length..].Trim().Trim('"')
                    : null;
            }
            else if (currentName != null && line.StartsWith("path", StringComparison.OrdinalIgnoreCase))
            {
                var parts = line.Split('=', 2);
                if (parts.Length == 2)
                {
                    result[currentName] = parts[1].Trim();
                }
            }
        }

        return result;
    }

    static string Shorten(string sha) => sha.Length <= 7 ? sha : sha[..7];
}
