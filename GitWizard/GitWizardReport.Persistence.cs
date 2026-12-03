using System.Text.Json;
using System.Text.Json.Nodes;

namespace GitWizard;

public partial class GitWizardReport
{
    /// <summary>
    /// Targeted single-repo merge refresh used by the CLI <c>-merge</c> flag (issue #42).
    /// Reads the existing report at <paramref name="savePath"/> if present (otherwise starts
    /// from an empty report), refreshes only the supplied <paramref name="repositoryPaths"/>,
    /// upserts those entries into the existing report's repository collection by path key -
    /// leaving every other entry intact - stamps <see cref="CurrentSchemaVersion"/> on the
    /// whole report, and writes it back atomically (temp file in the same directory followed
    /// by an overwriting rename) so a concurrent reader never observes a half-written file.
    /// </summary>
    /// <remarks>
    /// Concurrency: two callers merging disjoint repos race on the file as a whole - last
    /// writer wins (a merge that started from a now-stale snapshot will clobber the other
    /// caller's entries). This is acceptable for the projdash fallback use case; there is no
    /// lockfile. See <c>docs/report-schema.md</c>.
    /// </remarks>
    /// <param name="savePath">Path to the report JSON to read and write.</param>
    /// <param name="configuration">Configuration used to refresh the supplied repos.</param>
    /// <param name="repositoryPaths">The repository paths to refresh and upsert.</param>
    /// <param name="updateHandler">Optional handler for progress updates.</param>
    /// <param name="allBranches">When true, include all branches in each refreshed repo.</param>
    /// <param name="computeLocalCommitCount">When false, skip the expensive per-branch local-commit-count iteration.</param>
    /// <returns>The merged report (also written to <paramref name="savePath"/>).</returns>
    public static GitWizardReport MergeIntoFile(string savePath, GitWizardConfiguration configuration,
        ICollection<string> repositoryPaths, IUpdateHandler? updateHandler = null, bool allBranches = false,
        bool computeLocalCommitCount = true)
    {
        // Refresh just the supplied repos in an isolated report so we get fresh entries for them
        // without disturbing anything else (Refresh prunes deleted paths and would otherwise
        // touch the whole collection, so it must run on a throwaway report - not the on-disk one).
        // CA2000 wants this owned report disposed, but GitWizardReport is IAsyncDisposable only
        // and MergeIntoFile is synchronous, so honouring it would mean blocking on the disposal
        // task - which the sync-over-async gate rejects, and rightly. Disposal exists solely to
        // tear down a discovery session; this path never opens one, so there is nothing to
        // release and the object is ordinary garbage once the method returns.
#pragma warning disable CA2000
        var refreshed = new GitWizardReport(configuration);
#pragma warning restore CA2000
        if (repositoryPaths.Count > 0)
        {
            refreshed.Refresh(repositoryPaths, updateHandler, allBranches: allBranches, computeLocalCommitCount: computeLocalCommitCount);
        }

        // Read the existing report as a JSON DOM rather than deserializing into GitWizardReport.
        // Deserialize-then-reserialize would drop every `private set` field (e.g. CurrentBranch)
        // on the UNTOUCHED entries - defeating the "leave other entries intact" contract (#42).
        // Keep the original nodes, except for remote credentials in reports written by older versions.
        var root = ReadJsonObjectFromFile(savePath) ?? new JsonObject();
        var jsonText = ApplyRefreshedEntries(root, refreshed, repositoryPaths);
        WriteAtomic(savePath, jsonText);
        return BuildMergeResult(jsonText, refreshed, configuration);
    }

    /// <summary>
    /// Upserts the refreshed repositories and probe entries into the existing report DOM, bounds the
    /// probe cache, stamps the schema version and returns the merged JSON text. Pure in-memory work
    /// shared by <see cref="MergeIntoFile"/> and <see cref="MergeIntoFileAsync"/>.
    /// </summary>
    static string ApplyRefreshedEntries(JsonObject root, GitWizardReport refreshed, ICollection<string> repositoryPaths)
    {
        if (root[nameof(Repositories)] is not JsonObject repositories)
        {
            repositories = new JsonObject();
            root[nameof(Repositories)] = repositories;
        }

        foreach (var (path, repository) in repositories)
        {
            if (!refreshed.Repositories.ContainsKey(path) && repository is JsonObject entry)
            {
                RedactStoredRemoteUrls(entry);
            }
        }

        // Replace only the refreshed repos; retain the other fields on existing entries.
        foreach (var kvp in refreshed.Repositories)
        {
            repositories[kvp.Key] = JsonSerializer.SerializeToNode(kvp.Value, SerializerOptions);
        }

        if (root[nameof(NonRepositoryProbes)] is not JsonObject probes)
        {
            probes = new JsonObject();
            root[nameof(NonRepositoryProbes)] = probes;
        }

        foreach (var path in repositoryPaths)
        {
            var key = GitWizardApi.NormalizePath(path);
            if (refreshed.NonRepositoryProbes.TryGetValue(key, out var entry))
            {
                probes[key] = JsonSerializer.SerializeToNode(entry, SerializerOptions);
            }
            else
            {
                probes.Remove(key);
            }
        }

        EvictLeastRecentlyUsedProbes(probes, NonRepositoryProbeCache.DefaultCapacity);

        root[nameof(SchemaVersion)] = CurrentSchemaVersion;

        return root.ToJsonString(SerializerOptions);
    }

    static void RedactStoredRemoteUrls(JsonObject repository)
    {
        if (repository[nameof(GitWizardRepository.RemoteUrls)] is JsonArray urls)
        {
            foreach (var node in urls.ToArray())
            {
                if (node is JsonValue value && value.TryGetValue<string>(out var url))
                {
                    var displayUrl = RemoteUrlDisplay.WithoutUserInfo(url);
                    if (!string.Equals(url, displayUrl, StringComparison.Ordinal))
                    {
                        value.ReplaceWith(displayUrl);
                    }
                }
            }
        }

        RedactChildren(repository[nameof(GitWizardRepository.Submodules)]);
        RedactChildren(repository[nameof(GitWizardRepository.Worktrees)]);
    }

    static void RedactChildren(JsonNode? children)
    {
        if (children is JsonObject repositories)
        {
            foreach (var (_, repository) in repositories)
            {
                if (repository is JsonObject entry)
                {
                    RedactStoredRemoteUrls(entry);
                }
            }
        }
    }

    /// <summary>
    /// Builds the report returned from a merge: deserializes the merged JSON and overlays the
    /// freshly refreshed repositories so they carry their full in-memory state.
    /// </summary>
    static GitWizardReport BuildMergeResult(string jsonText, GitWizardReport refreshed, GitWizardConfiguration configuration)
    {
        // Build the returned view: deserialize the merged DOM (gives every entry, though
        // private-set fields on the UNTOUCHED entries read back null - a pre-existing limitation
        // of reading a report into typed objects), then overlay the freshly-refreshed repos so
        // the RETURNED target entries carry their full in-memory state (e.g. CurrentBranch). The
        // ON-DISK file (the #42 contract surface) preserved untouched fields other than credentials.
        var result = JsonSerializer.Deserialize<GitWizardReport>(jsonText)
                     ?? new GitWizardReport(configuration);
        foreach (var kvp in refreshed.Repositories)
        {
            result.Repositories[kvp.Key] = kvp.Value;
        }

        return result;
    }

    // The merged probe collection holds persisted entries from earlier runs plus the new ones, so the
    // bound applies to the whole collection. Unrelated entries survive unless they are least recently used.
    static void EvictLeastRecentlyUsedProbes(JsonObject probes, int capacity)
    {
        if (probes.Count <= capacity)
        {
            return;
        }

        var evictionOrder = probes
            .Select(pair => (pair.Key, LastUsedUtc: pair.Value?.Deserialize<NonRepositoryProbeEntry>(SerializerOptions)?.LastUsedUtc
                                                    ?? DateTimeOffset.MinValue))
            .OrderBy(candidate => candidate.LastUsedUtc)
            .ThenBy(candidate => candidate.Key, StringComparer.Ordinal)
            .Take(probes.Count - capacity)
            .ToArray();
        foreach (var (key, _) in evictionOrder)
        {
            probes.Remove(key);
        }
    }

    static JsonObject? ReadJsonObjectFromFile(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var handle = File.OpenHandle(path);
            var length = checked((int)RandomAccess.GetLength(handle));
            var buffer = new byte[length];
            var totalRead = 0;
            while (totalRead < length)
            {
                var read = RandomAccess.Read(handle, buffer.AsSpan(totalRead), totalRead);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }
            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, totalRead);
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception,
                $"Failed to read/parse report at {path}; starting merge from an empty report.");
            return null;
        }
    }

    public void Save(string path)
    {
        if (DiscoveryInventory is { CanPublishFullInventory: false })
        {
            throw new InvalidOperationException("Incomplete discovery report cannot be saved.");
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            SchemaVersion = CurrentSchemaVersion;
            var snapshot = CreateSnapshotForSerialization();
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(stream, snapshot, SerializerOptions);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Failed to save report to path: {path}.");
        }
    }

    /// <summary>
    /// Builds a throwaway <see cref="GitWizardReport"/> that shares this report's scalar and
    /// set-valued state but carries a <see cref="SortedDictionary{TKey,TValue}"/> copy of
    /// <see cref="Repositories"/> taken under <c>lock (Repositories)</c>. Used by
    /// <see cref="Save"/>, <see cref="SaveAsync"/>, and <see cref="SaveAtomic"/> so that
    /// serialization walks a private, immutable copy of the dictionary instead of the live
    /// one, which an in-flight orphan refresh from a concurrent Refresh call could otherwise
    /// still be mutating (see <see cref="RefreshSingleRepository"/>,
    /// <see cref="PruneDeletedRepositories"/>, <see cref="PruneNonRepositoryPaths"/>).
    /// </summary>
    GitWizardReport CreateSnapshotForSerialization()
    {
        SortedDictionary<string, GitWizardRepository> repositoriesSnapshot;
        lock (Repositories)
        {
            repositoriesSnapshot = new SortedDictionary<string, GitWizardRepository>(Repositories);
        }

        SortedDictionary<string, NonRepositoryProbeEntry> probesSnapshot;
        lock (NonRepositoryProbes)
        {
            probesSnapshot = new SortedDictionary<string, NonRepositoryProbeEntry>(
                NonRepositoryProbes, GitWizardApi.PathComparer);
        }

        return new GitWizardReport
        {
            SchemaVersion = SchemaVersion,
            BranchScope = BranchScope,
            SearchPaths = SearchPaths,
            IgnoredPaths = IgnoredPaths,
            SkipHiddenDirectories = SkipHiddenDirectories,
            IncludeTempDirectories = IncludeTempDirectories,
            Repositories = repositoriesSnapshot,
            DeletedPaths = DeletedPaths,
            NonRepositoryPaths = NonRepositoryPaths,
            NonRepositoryProbes = probesSnapshot,
            Run = Run,
        };
    }

    /// <summary>
    /// Write the report to <paramref name="path"/> atomically: serialize to a temp file in the
    /// same directory, then rename it over the destination. The rename is atomic on a single
    /// volume, so a concurrent reader sees either the old file or the new one - never a
    /// partially-written file. Stamps <see cref="CurrentSchemaVersion"/> before writing.
    /// </summary>
    public void SaveAtomic(string path)
    {
        if (DiscoveryInventory is { CanPublishFullInventory: false })
        {
            throw new InvalidOperationException("Incomplete discovery report cannot be saved.");
        }

        SchemaVersion = CurrentSchemaVersion;
        var snapshot = CreateSnapshotForSerialization();
        WriteAtomic(path, stream => JsonSerializer.Serialize(stream, snapshot, SerializerOptions));
    }

    /// <summary>
    /// Write <paramref name="jsonText"/> to <paramref name="path"/> atomically: serialize to a
    /// temp file in the same directory, then rename it over the destination. The rename is atomic
    /// on a single volume, so a concurrent reader sees either the old file or the new one - never
    /// a partially-written file. Shared by <see cref="SaveAtomic"/> and <see cref="MergeIntoFile"/>.
    /// </summary>
    static void WriteAtomic(string path, string jsonText)
    {
        WriteAtomic(path, stream => stream.Write(System.Text.Encoding.UTF8.GetBytes(jsonText)));
    }

    /// <summary>
    /// Atomic write of whatever <paramref name="writeContent"/> streams to the temp file, so a large
    /// report never has to exist as one in-memory string or byte array.
    /// </summary>
    static void WriteAtomic(string path, Action<Stream> writeContent)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Temp file in the SAME directory as the destination so File.Move stays on one volume
        // (cross-volume moves are a copy+delete and lose atomicity).
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                writeContent(stream);
            }
            // overwrite: true performs an atomic replace on the same volume.
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Failed to atomically save report to path: {path}.");
            TryDeleteTempFile(tempPath);
        }
    }

    static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception cleanupException)
        {
            GitWizardLog.LogException(cleanupException, $"Failed to clean up temp file {tempPath}.");
        }
    }
}
