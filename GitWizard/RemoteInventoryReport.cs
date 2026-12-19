using System.Text.RegularExpressions;
using LibGit2Sharp;

namespace GitWizard;

[Serializable]
public sealed class RemoteInventoryReport : IPartialDiscoveryReport
{
    public const string CurrentSchemaVersion = "1.0";

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string MatchPattern { get; set; } = "*";
    public string MatchKind { get; set; } = "glob";
    public List<RepositoryRemoteItem> Repositories { get; set; } = [];
    public PartialDiscoverySummary? Discovery { get; set; }

    public static RemoteInventoryReport Scan(
        IEnumerable<string> repositoryPaths,
        string matchPattern = "*",
        bool matchRegex = false) => Scan(repositoryPaths, matchPattern, matchRegex, null);

    internal static RemoteInventoryReport Scan(
        IEnumerable<string> repositoryPaths,
        string matchPattern,
        bool matchRegex,
        Func<Repository, string[], GitCliResult>? runGit)
    {
        ArgumentNullException.ThrowIfNull(repositoryPaths);
        if (string.IsNullOrWhiteSpace(matchPattern))
        {
            matchPattern = matchRegex ? ".*" : "*";
        }

        var regex = matchRegex
            ? new Regex(matchPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            : null;
        var report = new RemoteInventoryReport
        {
            MatchPattern = matchPattern,
            MatchKind = matchRegex ? "regex" : "glob"
        };
        foreach (var path in ModuleDirectories.Expand(repositoryPaths).Distinct().Order(StringComparer.Ordinal))
        {
            var item = ScanRepository(path, matchPattern, regex, runGit);
            if (item is not null)
            {
                report.Repositories.Add(item);
            }
        }

        return report;
    }

    static RepositoryRemoteItem? ScanRepository(
        string path,
        string matchPattern,
        Regex? regex,
        Func<Repository, string[], GitCliResult>? runGit)
    {
        var item = new RepositoryRemoteItem { Path = path };
        try
        {
            if (!Repository.IsValid(path))
            {
                return ModuleDirectories.IsModuleDirectoryPath(path)
                    ? ScanOrphanModule(path, matchPattern, regex)
                    : OmitIfGitEntryAccessible(path);
            }

            using var repository = ModuleDirectories.Open(path);
            item.Kind = Classify(repository, path);
            foreach (var remote in repository.Network.Remotes)
            {
                var url = RemoteUrlDisplay.WithoutUserInfo(remote.Url);
                var pushUrl = string.IsNullOrEmpty(remote.PushUrl)
                    ? null
                    : RemoteUrlDisplay.WithoutUserInfo(remote.PushUrl);
                if (!Matches(url, matchPattern, regex) && (pushUrl is null || !Matches(pushUrl, matchPattern, regex)))
                {
                    continue;
                }

                item.Remotes.Add(new RemoteInventoryInfo { Name = remote.Name, Url = url, PushUrl = pushUrl });
            }

            if (item.Remotes.Count == 0)
            {
                return null;
            }

            item.CurrentBranch = repository.Info.IsHeadDetached ? null : repository.Head.FriendlyName;
            if (!repository.Info.IsBare && item.Kind != "module-directory")
            {
                var status = (runGit ?? GitCli.RunStatus)(repository,
                [
                    "--no-optional-locks", "status", "--porcelain=v2", "-z", "--untracked-files=no",
                    "--ignore-submodules=all"
                ]);
                if (!status.Succeeded)
                {
                    item.Error = "git status failed";
                }
                else
                {
                    item.Dirty = status.Output.AsSpan().Contains('\0');
                }
            }

            return item;
        }
        catch (Exception exception)
        {
            item.Error = exception.Message;
            return item;
        }
    }

    static RepositoryRemoteItem? OmitIfGitEntryAccessible(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var gitPath = Path.Combine(path, ".git");
        if (File.Exists(gitPath))
        {
            using var _ = File.Open(gitPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return null;
        }

        if (!Directory.Exists(gitPath))
        {
            return null;
        }

        using var entries = Directory.EnumerateFileSystemEntries(gitPath).GetEnumerator();
        _ = entries.MoveNext();

        var headPath = Path.Combine(gitPath, "HEAD");
        if (Directory.Exists(headPath))
        {
            return null;
        }

        try
        {
            using var _ = File.Open(headPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return null;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    static RepositoryRemoteItem? ScanOrphanModule(string path, string matchPattern, Regex? regex)
    {
        var item = new RepositoryRemoteItem { Path = path, Kind = "module-directory" };
        using var configuration = Configuration.BuildFrom(path);
        var remotes = new Dictionary<string, RemoteInventoryInfo>(StringComparer.Ordinal);
        foreach (var entry in configuration.Find(@"^remote\..*\.(url|pushurl)$"))
        {
            var parts = entry.Key.Split('.');
            var name = string.Join('.', parts.Skip(1).Take(parts.Length - 2));
            var remote = remotes.TryGetValue(name, out var existing)
                ? existing
                : remotes[name] = new RemoteInventoryInfo { Name = name };
            if (parts[^1] == "url")
            {
                remote.Url = RemoteUrlDisplay.WithoutUserInfo(entry.Value);
            }
            else
            {
                remote.PushUrl = RemoteUrlDisplay.WithoutUserInfo(entry.Value);
            }
        }

        foreach (var remote in remotes.Values)
        {
            if (Matches(remote.Url, matchPattern, regex) ||
                (remote.PushUrl is not null && Matches(remote.PushUrl, matchPattern, regex)))
            {
                item.Remotes.Add(remote);
            }
        }

        if (item.Remotes.Count == 0)
        {
            return null;
        }

        var head = File.ReadAllText(Path.Combine(path, "HEAD")).Trim();
        const string branchPrefix = "ref: refs/heads/";
        item.CurrentBranch = head.StartsWith(branchPrefix, StringComparison.Ordinal) ? head[branchPrefix.Length..] : null;
        return item;
    }

    static bool Matches(string value, string pattern, Regex? regex) =>
        regex is not null
            ? regex.IsMatch(value)
            : GlobPattern.IsMatch(value.ToUpperInvariant(), pattern.ToUpperInvariant());

    static string Classify(Repository repository, string path)
    {
        if (ModuleDirectories.IsModuleDirectoryPath(path))
        {
            return "module-directory";
        }

        if (repository.Info.WorkingDirectory is null)
        {
            return "repository";
        }

        var gitDirectory = Path.GetFullPath(repository.Info.Path);
        if (File.Exists(Path.Combine(gitDirectory, "commondir")))
        {
            return "worktree";
        }

        return File.Exists(Path.Combine(repository.Info.WorkingDirectory, ".git")) ? "submodule" : "repository";
    }
}

[Serializable]
public sealed class RepositoryRemoteItem
{
    public string Path { get; set; } = string.Empty;
    public string Kind { get; set; } = "repository";
    public List<RemoteInventoryInfo> Remotes { get; set; } = [];
    public string? CurrentBranch { get; set; }
    public bool? Dirty { get; set; }
    public string? Error { get; set; }
}

[Serializable]
public sealed class RemoteInventoryInfo
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string? PushUrl { get; set; }
}
