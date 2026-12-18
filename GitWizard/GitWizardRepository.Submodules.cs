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
    StaleUpstream = 5,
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

    HashSet<string> RefreshSubmodules(IUpdateHandler? updateHandler, Repository repository, string workingDirectory, CancellationToken cancellationToken)
    {
        var refreshedKeys = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (repository.Info.IsBare)
            {
                // A bare repository has no working tree, so libgit2 throws on submodule enumeration.
                return refreshedKeys;
            }

            // Look up each declared submodule by name. Enumerating repository.Submodules would make libgit2
            // scan the whole index and the HEAD tree for gitlinks, which dominates refresh on repositories
            // with hundreds of thousands of entries; a by-name lookup is a config read plus a binary search.
            var declared = ParseGitmodules(workingDirectory);
            RemoveUndeclaredSubmodules(workingDirectory, declared.Values);
            var declaredNames = declared.Keys;
            SortedDictionary<string, GitWizardRepository?>? submodulesMap = null;
            foreach (var name in declaredNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var submodule = repository.Submodules[name];
                if (submodule == null)
                {
                    continue;
                }

                submodulesMap ??= Submodules ??= new SortedDictionary<string, GitWizardRepository?>(StringComparer.Ordinal);
                var submoduleRepository = GetOrCreateSubmoduleRepository(submodule, workingDirectory, updateHandler, submodulesMap);
                if (submoduleRepository == null)
                {
                    continue;
                }

                try
                {
                    var outcome = submoduleRepository.RefreshWithOutcome(updateHandler,
                        sizeContext: new GitWizardRepositoryRefreshContext(null, cancellationToken));
                    if (outcome == RepositoryRefreshOutcome.Success && submoduleRepository.RefreshError == null)
                    {
                        refreshedKeys.Add(SubmoduleKey(workingDirectory, submodule.Path));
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

    void RemoveUndeclaredSubmodules(string workingDirectory, IEnumerable<string> declaredPaths)
    {
        if (Submodules == null)
        {
            return;
        }

        var declaredKeys = declaredPaths.Select(path => SubmoduleKey(workingDirectory, path)).ToHashSet(StringComparer.Ordinal);
        lock (Submodules)
        {
            foreach (var key in Submodules.Keys.Where(key => !declaredKeys.Contains(key)).ToArray())
            {
                Submodules.Remove(key);
            }
        }
    }

    /// <summary>The key under which <see cref="Submodules"/> stores the child at <paramref name="relativePath"/>.</summary>
    static string SubmoduleKey(string workingDirectory, string relativePath)
    {
        var path = Path.Combine(workingDirectory, relativePath);
        return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? path.ToLowerInvariant() : path;
    }

    GitWizardRepository? GetOrCreateSubmoduleRepository(
        Submodule submodule,
        string workingDirectory,
        IUpdateHandler? updateHandler,
        SortedDictionary<string, GitWizardRepository?> submodulesMap)
    {
        var path = SubmoduleKey(workingDirectory, submodule.Path);

        GitWizardRepository? submoduleRepository;
        bool hasExisting;
        lock (submodulesMap)
        {
            hasExisting = submodulesMap.TryGetValue(path, out submoduleRepository);
        }

        if (submodule.WorkDirCommitId == null)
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
    void CheckSubmoduleHealth(Repository repository, string workingDirectory)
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

            // Only declared paths are examined, each with a direct index lookup (a binary search). Walking the
            // whole index to find undeclared gitlinks costs seconds on repositories with hundreds of thousands
            // of entries, so a gitlink with no .gitmodules declaration is not reported.
            var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, path) in declared)
            {
                if (!checkedPaths.Add(path))
                {
                    continue;
                }

                var isIndexed = repository.Index[path]?.Mode == Mode.GitLink;
                var info = new SubmoduleHealthInfo { Path = path };

                if (isIndexed)
                {
                    EvaluateCheckedOutSubmodule(repository, name, path, info);
                }
                else
                {
                    info.Status = SubmoduleHealthStatus.MissingFromIndex;
                    info.Issues.Add($"'{path}' is declared in .gitmodules but missing from the index");
                }

                if (info.Status != SubmoduleHealthStatus.Healthy)
                {
                    SubmoduleHealth[path] = info;
                }
            }

            HasSubmoduleIssues = SubmoduleHealth.Count > 0;
        }
        catch (Exception exception)
        {
            LogRepositoryException(exception, $"Exception checking submodule health for {WorkingDirectory}");
        }
    }

    static void EvaluateCheckedOutSubmodule(Repository repository, string name, string path, SubmoduleHealthInfo info)
    {
        var submodule = repository.Submodules[name];
        var indexCommit = submodule?.IndexCommitId;
        var workDirCommit = submodule?.WorkDirCommitId;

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
            CheckStaleUpstream(repository, path, indexCommit, info);
        }
    }

    /// <summary>
    /// Resolve the default branch from the submodule repository itself (not the parent) and
    /// compare its tip - falling back to the remote-tracking branch if the checkout is detached
    /// at the gitlink - against the gitlink commit, recording <see cref="SubmoduleHealthStatus.StaleUpstream"/>
    /// when the submodule's upstream has moved on without the superproject's pointer.
    /// </summary>
    static void CheckStaleUpstream(Repository repository, string path, ObjectId indexCommit, SubmoduleHealthInfo info)
    {
        try
        {
            var submodulePath = Path.Combine(repository.Info.WorkingDirectory, path);

            var submoduleRepo = Repository.IsValid(submodulePath)
                ? new Repository(submodulePath)
                : null;

            try
            {
                var defaultBranch = submoduleRepo != null ? ResolveDefaultBranch(submoduleRepo) : null;
                var tip = defaultBranch?.Tip;
                var gitLinkSha = indexCommit.Sha;

                // If the default branch tip is the same as the gitlink (detached at gitlink),
                // try the remote-tracking branch instead, since the remote may have advanced.
                if (tip != null && tip.Sha == gitLinkSha)
                {
                    var defaultBranchName = defaultBranch?.FriendlyName ?? "main";
                    // Prefer "origin", fall back to the first available remote (null if there is none).
                    var remoteName = submoduleRepo?.Network.Remotes.FirstOrDefault(r => r.Name == "origin")?.Name
                        ?? submoduleRepo?.Network.Remotes.FirstOrDefault()?.Name;
                    var remoteBranch = remoteName != null ? submoduleRepo?.Branches[$"{remoteName}/{defaultBranchName}"] : null;
                    tip = remoteBranch?.Tip;
                }

                if (tip == null || submoduleRepo == null)
                {
                    return;
                }

                // Look up the gitlink commit in the submodule's own database.
                var submoduleDb = submoduleRepo.ObjectDatabase;
                var gitLinkInSubmodule = submoduleRepo.Lookup<Commit>(indexCommit.Sha);
                if (gitLinkInSubmodule == null)
                {
                    return;
                }

                var divergence = submoduleDb.CalculateHistoryDivergence(gitLinkInSubmodule, tip);
                info.BehindUpstreamCount = divergence.BehindBy ?? 0;
                if (info.BehindUpstreamCount <= 0)
                {
                    return;
                }

                info.Status = SubmoduleHealthStatus.StaleUpstream;
                info.Issues.Add(
                    $"'{path}' is behind upstream by {info.BehindUpstreamCount} commit(s) - the superproject-recorded pointer ({Shorten(gitLinkSha)}) is stale relative to the submodule's default branch ({Shorten(tip.Sha)})");
            }
            finally
            {
                submoduleRepo?.Dispose();
            }
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Exception computing behind-upstream divergence for submodule '{path}' in {repository.Info.WorkingDirectory}");
        }
    }

    /// <summary>
    /// Parse <c>.gitmodules</c> into a map of submodule name to declared path. Returns an
    /// empty map when the file is absent.
    /// </summary>
    static Dictionary<string, string> ParseGitmodules(string workingDirectory)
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
