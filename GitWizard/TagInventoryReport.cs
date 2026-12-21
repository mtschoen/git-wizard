using System.Collections.Concurrent;
using JetBrains.Annotations;
using LibGit2Sharp;

namespace GitWizard;

/// <summary>
/// Machine-readable tag inventory for automation and fleet-wide tag auditing/reaping.
/// </summary>
[Serializable]
public sealed class TagInventoryReport : IPartialDiscoveryReport
{
    public const string CurrentSchemaVersion = "1.0";

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string MatchPattern { get; set; } = "*";
    public List<RepositoryTagItem> Repositories { get; set; } = [];
    public PartialDiscoverySummary? Discovery { get; set; }

    /// <summary>
    /// Scan repositories for tags matching the pattern and report whether they exist on remotes.
    /// </summary>
    public static TagInventoryReport Scan(
        IEnumerable<string> repositoryPaths,
        string matchPattern = "*",
        Func<string, Task<IReadOnlySet<string>>>? remoteTagFetcher = null)
    {
        // Invariant: synchronous wrapper for callers without an async context.
        return ScanAsync(repositoryPaths, matchPattern, remoteTagFetcher).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Asynchronously scan repositories for tags matching the pattern and report whether they exist on remotes.
    /// </summary>
    public static async Task<TagInventoryReport> ScanAsync(
        IEnumerable<string> repositoryPaths,
        string matchPattern = "*",
        Func<string, Task<IReadOnlySet<string>>>? remoteTagFetcher = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repositoryPaths);

        if (string.IsNullOrWhiteSpace(matchPattern))
        {
            matchPattern = "*";
        }

        var report = new TagInventoryReport
        {
            MatchPattern = matchPattern
        };

        var remoteCache = new ConcurrentDictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var effectiveFetcher = remoteTagFetcher ?? (url => FetchRemoteTagsAsync(url, cancellationToken: cancellationToken));

        var sortedPaths = new SortedSet<string>(repositoryPaths, StringComparer.Ordinal);
        foreach (var path in sortedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = await ScanRepositoryAsync(path, matchPattern, effectiveFetcher, remoteCache, cancellationToken)
                .ConfigureAwait(false);
            if (item != null)
            {
                report.Repositories.Add(item);
            }
        }

        return report;
    }

    static async Task<RepositoryTagItem?> ScanRepositoryAsync(
        string path,
        string matchPattern,
        Func<string, Task<IReadOnlySet<string>>> remoteTagFetcher,
        ConcurrentDictionary<string, IReadOnlySet<string>> remoteCache,
        CancellationToken cancellationToken)
    {
        var item = new RepositoryTagItem { Path = path };

        try
        {
            if (!Repository.IsValid(path))
            {
                return null;
            }

            using var repository = new Repository(path);
            var matchingTags = repository.Tags.Where(tag => GlobPattern.IsMatch(tag.FriendlyName, matchPattern)).ToList();
            if (matchingTags.Count == 0)
            {
                return null;
            }

            var remoteTagMap = await CollectRemoteTagsAsync(
                repository.Network.Remotes, remoteTagFetcher, remoteCache, item, cancellationToken).ConfigureAwait(false);
            item.Tags = BuildTagItems(matchingTags, remoteTagMap);
            return item;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            item.Error = exception.Message;
            return item;
        }
    }

    static async Task<Dictionary<string, IReadOnlySet<string>>> CollectRemoteTagsAsync(
        RemoteCollection remotes,
        Func<string, Task<IReadOnlySet<string>>> remoteTagFetcher,
        ConcurrentDictionary<string, IReadOnlySet<string>> remoteCache,
        RepositoryTagItem item,
        CancellationToken cancellationToken)
    {
        var remoteTagMap = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var remote in remotes)
        {
            if (string.IsNullOrEmpty(remote.Url))
            {
                continue;
            }

            if (!remoteCache.TryGetValue(remote.Url, out var remoteTags))
            {
                try
                {
                    remoteTags = await remoteTagFetcher(remote.Url).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    item.Error ??= RemoteUrlDisplay.InMessage(
                        exception.Message, remote.Url, RemoteUrlDisplay.WithoutUserInfo(remote.Url));
                    continue;
                }

                remoteCache[remote.Url] = remoteTags;
            }

            remoteTagMap[remote.Name] = remoteTags;
        }

        return remoteTagMap;
    }

    static List<TagInfo> BuildTagItems(
        List<Tag> matchingTags,
        Dictionary<string, IReadOnlySet<string>> remoteTagMap)
    {
        var tags = new List<TagInfo>(matchingTags.Count);
        foreach (var tag in matchingTags)
        {
            var commitSha = tag.PeeledTarget?.Sha ?? tag.Target.Sha;
            var remotesWithTag = new List<string>();
            foreach (var (remoteName, remoteTags) in remoteTagMap)
            {
                if (remoteTags.Contains(tag.FriendlyName))
                {
                    remotesWithTag.Add(remoteName);
                }
            }

            tags.Add(new TagInfo
            {
                Name = tag.FriendlyName,
                CommitSha = commitSha,
                ExistsOnRemote = remotesWithTag.Count > 0,
                Remotes = remotesWithTag
            });
        }

        return [.. tags.OrderBy(tag => tag.Name, StringComparer.Ordinal)];
    }

    static readonly char[] LineSeparators = ['\r', '\n'];

    const int LsRemoteTimeoutMilliseconds = 10_000;

    internal static async Task<IReadOnlySet<string>> FetchRemoteTagsAsync(
        string remoteUrl,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var displayUrl = RemoteUrlDisplay.WithoutUserInfo(remoteUrl);

        // The display command keeps URL credentials out of GitCli's log messages.
        var result = await GitCli.RunDetachedAsync(LsRemoteTimeoutMilliseconds, timeProvider,
            $"git ls-remote --tags {displayUrl}", cancellationToken, "ls-remote", "--tags", remoteUrl)
            .ConfigureAwait(false);

        if (result.TimedOut)
        {
            throw new TimeoutException($"git ls-remote timed out for {displayUrl}");
        }

        if (result.ExitCode is { } exitCode)
        {
            throw new InvalidOperationException($"git ls-remote failed with exit code {exitCode} for {displayUrl}");
        }

        if (!result.Succeeded)
        {
            var errorMessage = $"Failed to fetch remote tags for {displayUrl}: git could not be started.";
            GitWizardLog.Log(errorMessage, GitWizardLog.LogType.Error);
            throw new InvalidOperationException(errorMessage);
        }

        return ParseLsRemoteOutput(result.Output);
    }

    static HashSet<string> ParseLsRemoteOutput(string output)
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in output.Split(LineSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var tabIndex = line.AsSpan().IndexOf('\t');
            if (tabIndex < 0)
            {
                continue;
            }

            var refName = line[(tabIndex + 1)..].Trim();
            const string tagPrefix = "refs/tags/";
            if (!refName.StartsWith(tagPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rawTag = refName[tagPrefix.Length..];
            if (rawTag.EndsWith("^{}", StringComparison.Ordinal))
            {
                rawTag = rawTag[..^3];
            }

            tags.Add(rawTag);
        }

        return tags;
    }
}

/// <summary>
/// Tag inventory for a single repository.
/// </summary>
[Serializable]
public sealed class RepositoryTagItem
{
    public string Path { get; set; } = string.Empty;
    public List<TagInfo> Tags { get; set; } = [];
    [UsedImplicitly]
    public string? Error { get; set; }
}

/// <summary>
/// Information about a single tag in a repository.
/// </summary>
[Serializable]
public sealed class TagInfo
{
    public string Name { get; set; } = string.Empty;
    public string CommitSha { get; set; } = string.Empty;
    public bool ExistsOnRemote { get; set; }
    public List<string> Remotes { get; set; } = [];
}
