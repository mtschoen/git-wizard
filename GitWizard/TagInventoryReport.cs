using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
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
            var matchingTags = repository.Tags.Where(tag => IsTagMatch(tag.FriendlyName, matchPattern)).ToList();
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

    internal static bool IsTagMatch(string tagName, string pattern)
    {
        if (pattern == "*")
        {
            return true;
        }

        if (!pattern.Contains('*') && !pattern.Contains('?'))
        {
            return string.Equals(tagName, pattern, StringComparison.Ordinal);
        }

        var regexPattern = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(tagName, regexPattern, RegexOptions.None);
    }

    static readonly char[] LineSeparators = ['\r', '\n'];

    internal static async Task<IReadOnlySet<string>> FetchRemoteTagsAsync(
        string remoteUrl,
        Func<ProcessStartInfo, CancellationToken, Task<(string Output, int ExitCode)>>? runGit = null,
        Func<CancellationToken, Task>? waitForTimeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var displayUrl = RemoteUrlDisplay.WithoutUserInfo(remoteUrl);
        string output;
        int exitCode;

        try
        {
            using var lookupCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var completionTask = (runGit ?? RunLsRemoteAsync)(CreateLsRemoteStartInfo(remoteUrl), lookupCancellation.Token);
            var timeoutTask = waitForTimeout?.Invoke(delayCancellation.Token)
                ?? Task.Delay(TimeSpan.FromSeconds(10), delayCancellation.Token);
            var completedTask = await Task.WhenAny(completionTask, timeoutTask).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (completedTask == timeoutTask)
            {
                await lookupCancellation.CancelAsync().ConfigureAwait(false);
                var timeoutMessage = $"git ls-remote timed out for {displayUrl}";
                GitWizardLog.Log(timeoutMessage, GitWizardLog.LogType.Warning);
                throw new TimeoutException(timeoutMessage);
            }

            await delayCancellation.CancelAsync().ConfigureAwait(false);
            (output, exitCode) = await completionTask.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not TimeoutException
            && (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            var message = RemoteUrlDisplay.InMessage(exception.Message, remoteUrl, displayUrl);
            var errorMessage = $"Failed to fetch remote tags for {displayUrl}: {message}";
            GitWizardLog.Log(errorMessage, GitWizardLog.LogType.Error);
            throw new InvalidOperationException(errorMessage, exception);
        }

        if (exitCode != 0)
        {
            throw new InvalidOperationException($"git ls-remote failed with exit code {exitCode} for {displayUrl}");
        }

        return ParseLsRemoteOutput(output);
    }

    static async Task<(string Output, int ExitCode)> RunLsRemoteAsync(
        ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("git process did not start.");
        await using var registration = cancellationToken.Register(static state =>
        {
            if (state is Process runningProcess)
            {
                TryKillProcess(runningProcess);
            }
        }, process);

        var readOutputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var readErrorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await Task.WhenAll(process.WaitForExitAsync(cancellationToken), readOutputTask, readErrorTask).ConfigureAwait(false);
        return (await readOutputTask.ConfigureAwait(false), process.ExitCode);
    }

    static ProcessStartInfo CreateLsRemoteStartInfo(string remoteUrl)
    {
        var processStartInfo = new ProcessStartInfo
        {
            FileName = "git",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        GitCli.ClearRepositoryEnvironment(processStartInfo);
        processStartInfo.ArgumentList.Add("ls-remote");
        processStartInfo.ArgumentList.Add("--tags");
        processStartInfo.ArgumentList.Add(remoteUrl);
        return processStartInfo;
    }

    static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (InvalidOperationException ex)
        {
            GitWizardLog.Log($"git ls-remote already exited during cleanup: {ex.Message}", GitWizardLog.LogType.Verbose);
        }
        catch (Exception ex)
        {
            GitWizardLog.Log($"Failed to kill git ls-remote during cleanup: {ex.Message}", GitWizardLog.LogType.Verbose);
        }
    }

    static HashSet<string> ParseLsRemoteOutput(string output)
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in output.Split(LineSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var tabIndex = line.IndexOf('\t');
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
