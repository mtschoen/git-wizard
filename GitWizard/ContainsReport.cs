using LibGit2Sharp;

namespace GitWizard;

[Serializable]
public sealed class ContainsReport : IPartialDiscoveryReport
{
    public const string CurrentSchemaVersion = "1.0";

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public List<string> Requested { get; set; } = [];
    public List<ContainsResult> Results { get; set; } = [];
    public PartialDiscoverySummary? Discovery { get; set; }

    public static ContainsReport Scan(
        IEnumerable<string> repositoryPaths,
        IEnumerable<string> revisions) => Scan(repositoryPaths, revisions, null);

    internal static ContainsReport Scan(
        IEnumerable<string> repositoryPaths,
        IEnumerable<string> revisions,
        Func<Repository, string[], GitCliResult>? runGit)
    {
        ArgumentNullException.ThrowIfNull(repositoryPaths);
        ArgumentNullException.ThrowIfNull(revisions);
        var objectStores = ObjectStoreGroups(ModuleDirectories.Expand(repositoryPaths)).ToList();
        var report = new ContainsReport { Requested = revisions.ToList() };
        foreach (var revision in report.Requested)
        {
            var result = new ContainsResult { Argument = revision };
            var fullObjectId = IsFullObjectId(revision);
            foreach (var group in objectStores)
            {
                var item = ScanObjectStore(group, revision, fullObjectId, runGit);
                if (item is not null)
                {
                    result.Repositories.Add(item);
                }
            }

            report.Results.Add(result);
        }

        return report;
    }

    static IEnumerable<List<string>> ObjectStoreGroups(IEnumerable<string> paths)
    {
        var groups = new Dictionary<string, List<string>>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var unreadable = new List<List<string>>();
        foreach (var path in paths)
        {
            try
            {
                if (!Repository.IsValid(path) && !ModuleDirectories.IsModuleDirectoryPath(path))
                {
                    continue;
                }

                using var repository = ModuleDirectories.Open(path);
                var (commonDirectory, isMain) = SharedGitDirectories.ResolveCommonDirectory(repository);
                if (!groups.TryGetValue(commonDirectory, out var group))
                {
                    group = [];
                    groups.Add(commonDirectory, group);
                }

                if (ModuleDirectories.IsModuleDirectoryPath(path))
                {
                    if (group.Count == 0)
                    {
                        group.Add(path);
                    }
                }
                else
                {
                    group.RemoveAll(ModuleDirectories.IsModuleDirectoryPath);
                    if (isMain)
                    {
                        group.Insert(0, path);
                    }
                    else
                    {
                        group.Add(path);
                    }
                }
            }
            catch
            {
                unreadable.Add([path]);
            }
        }

        return groups.Values.Concat(unreadable);
    }

    static ContainsRepositoryItem? ScanObjectStore(
        List<string> group,
        string revision,
        bool fullObjectId,
        Func<Repository, string[], GitCliResult>? runGit)
    {
        var item = new ContainsRepositoryItem
        {
            Path = group[0],
            SharedBy = group.Skip(1).Order(StringComparer.Ordinal).ToList()
        };
        try
        {
            if (!Repository.IsValid(group[0]) && ModuleDirectories.IsModuleDirectoryPath(group[0]))
            {
                return ScanOrphanModule(group, revision, fullObjectId);
            }

            using var repository = ModuleDirectories.Open(group[0]);
            Commit? commit;
            string sha;
            if (fullObjectId)
            {
                if (!ObjectId.TryParse(revision, out var objectId) || !repository.ObjectDatabase.Contains(objectId))
                {
                    return null;
                }

                sha = objectId.Sha;
                commit = repository.Lookup<Commit>(objectId);
            }
            else
            {
                var found = repository.Lookup(revision);
                if (found is null)
                {
                    return null;
                }

                sha = found.Sha;
                commit = repository.Lookup<Commit>(revision);
            }

            item.Sha = sha;
            item.BranchWalk = "complete";
            if (commit is null)
            {
                return item;
            }

            var branches = (runGit ?? GitCli.RunQuiet)(repository,
            [
                "for-each-ref", "--contains", sha, "--format=%(refname:short)", "refs/heads"
            ]);
            if (!branches.Succeeded)
            {
                item.BranchWalk = branches.TimedOut ? "timeout" : "failed";
                item.Error = branches.TimedOut ? "git for-each-ref timed out" : "git for-each-ref failed";
                return item;
            }

            item.Branches = branches.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Order(StringComparer.Ordinal).ToList();
            return item;
        }
        catch (TimeoutException exception)
        {
            item.BranchWalk = "timeout";
            item.Error = exception.Message;
            return item;
        }
        catch (Exception exception)
        {
            item.BranchWalk = "failed";
            item.Error = exception.Message;
            return item;
        }
    }

    static ContainsRepositoryItem? ScanOrphanModule(List<string> group, string revision, bool fullObjectId)
    {
        var item = new ContainsRepositoryItem { Path = group[0], SharedBy = group.Skip(1).ToList() };
        var path = group[0];
        var sha = revision;
        if (!fullObjectId)
        {
            var resolved = GitCli.RunGitDirectory(path, "rev-parse", "--verify", revision);
            if (!resolved.Succeeded)
            {
                return null;
            }

            sha = resolved.Output.Trim();
        }

        var objectType = GitCli.RunGitDirectory(path, "cat-file", "-t", sha);
        if (!objectType.Succeeded)
        {
            return null;
        }

        item.Sha = sha;
        item.BranchWalk = "complete";
        if (objectType.Output.Trim() != "commit")
        {
            return item;
        }

        var branches = GitCli.RunGitDirectory(path,
            "for-each-ref", "--contains", sha, "--format=%(refname:short)", "refs/heads");
        if (!branches.Succeeded)
        {
            item.BranchWalk = branches.TimedOut ? "timeout" : "failed";
            item.Error = branches.TimedOut ? "git for-each-ref timed out" : "git for-each-ref failed";
            return item;
        }

        item.Branches = branches.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Order(StringComparer.Ordinal).ToList();
        return item;
    }

    static bool IsFullObjectId(string revision) =>
        revision.Length is 40 or 64 && revision.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');
}

[Serializable]
public sealed class ContainsResult
{
    public string Argument { get; set; } = string.Empty;
    public List<ContainsRepositoryItem> Repositories { get; set; } = [];
}

[Serializable]
public sealed class ContainsRepositoryItem
{
    public string Path { get; set; } = string.Empty;
    public List<string> SharedBy { get; set; } = [];
    public string Sha { get; set; } = string.Empty;
    public List<string> Branches { get; set; } = [];
    public string BranchWalk { get; set; } = "complete";
    public string? Error { get; set; }
}
