using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using GitWizard.Discovery;

namespace GitWizard;

[Serializable]
public partial class GitWizardReport : IAsyncDisposable
{
    static GitWizardReport? _cachedReport;
    static readonly Lock ReportLock = new();

    internal static void ResetCachedReport()
    {
        lock (ReportLock)
        {
            _cachedReport = null;
        }
    }

    /// <summary>Shared serializer options for report (de)serialization and the
    /// DOM-level merge. Matches the options the persistence writers use.</summary>
    static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        WriteIndented = true,
    };

    /// <summary>
    /// The current schema version emitted by this build. Stamped onto every
    /// report at save time so a cached report never carries a stale
    /// version string forward.
    /// </summary>
    public const string CurrentSchemaVersion = "2.1";

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>
    /// Documents what the per-repo <c>Branches</c> lists contain: "actionable"
    /// (the default - merged-but-behind + unmerged-ahead branches only) or
    /// "all" (full inventory, via --all-branches). Consumers must not assume
    /// Branches is exhaustive unless this is "all".
    /// </summary>
    public string? BranchScope { get; set; }

    // Ordinal, never culture-aware: a culture comparer collapses names that differ only by ignorable
    // characters and orders the saved file by the machine's locale. Populate keeps the ordinal instance
    // when the JSON is read.
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public SortedSet<string> SearchPaths { get; set; } = new(StringComparer.Ordinal);

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public SortedSet<string> IgnoredPaths { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether this report's scan should skip directories whose last path segment
    /// starts with '.'. Mirrors <see cref="GitWizardConfiguration.SkipHiddenDirectories"/>.
    /// <c>null</c> (the default) includes hidden directories.
    /// </summary>
    public bool? SkipHiddenDirectories { get; set; }

    /// <summary>
    /// Whether this report's scan includes temp directories. Mirrors
    /// <see cref="GitWizardConfiguration.IncludeTempDirectories"/>. <c>null</c> (the default)
    /// excludes them.
    /// </summary>
    public bool? IncludeTempDirectories { get; set; }

    [JsonConverter(typeof(OrdinalSortedDictionaryConverter<GitWizardRepository>))]
    public SortedDictionary<string, GitWizardRepository> Repositories { get; set; } = new(StringComparer.Ordinal);
    [JsonInclude]
    public HashSet<string> DeletedPaths { get; private set; } = [];

    /// <summary>
    /// Cached paths whose directory exists but no longer resolves to a valid git repository
    /// (e.g. the <c>.git</c> folder was removed). Populated by <see cref="Refresh"/> and pruned
    /// from <see cref="Repositories"/>, distinct from <see cref="DeletedPaths"/> (missing
    /// directory, which may just be a transiently-unmounted drive).
    /// </summary>
    [JsonInclude]
    public HashSet<string> NonRepositoryPaths { get; private set; } = [];

    /// <summary>Non-repository probe outcomes retained by normalized full path and directory write time.</summary>
    [JsonInclude]
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    [AllowNull]
    public SortedDictionary<string, NonRepositoryProbeEntry> NonRepositoryProbes
    {
        get;
        private set => field = value ?? new(global::GitWizard.SearchPaths.PathComparer);
    } = new(global::GitWizard.SearchPaths.PathComparer);

    /// <summary>Immutable inventory from the discovery pass, or null if explicit paths were used or report was deserialized.</summary>
    [JsonIgnore]
    public DiscoveryInventory? DiscoveryInventory { get; internal set; }

    [JsonPropertyName("run")]
    public ReportRunSummary? Run { get; set; }

    public static string GetCachedReportPath()
    {
        return Path.Combine(LocalFiles.GetLocalFilesPath(), "report.json");
    }

    public static GitWizardReport? GetCachedReport()
    {
        lock (ReportLock)
        {
            if (_cachedReport != null)
            {
                return _cachedReport;
            }
        }

        var reportPath = GetCachedReportPath();
        if (!File.Exists(reportPath))
        {
            return null;
        }

        string jsonText;
        try
        {
            jsonText = File.ReadAllText(reportPath);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, "Failed to get cached report.");
            return null;
        }

        return CacheDeserializedReport(jsonText, reportPath);
    }

    static void RemoveRefused<TRepository>(SortedDictionary<string, TRepository>? repositories)
        where TRepository : GitWizardRepository?
    {
        foreach (var path in repositories?.Keys.ToArray() ?? [])
        {
            var isAdmitted = PathAdmission.Evaluate(path, PathAdmissionContext.SavedRepository).IsAdmitted;
            var repository = repositories![path];
            if (!isAdmitted)
            {
                repositories.Remove(path);
            }
            else if (repository is not null)
            {
                RemoveRefused(repository.Worktrees);
                RemoveRefused(repository.Submodules);
            }
        }
    }

    /// <summary>
    /// Deserializes the cached report text into the process-wide cache; a malformed file is logged and
    /// leaves the cache as it was. Returns whatever the cache then holds.
    /// </summary>
    static GitWizardReport? CacheDeserializedReport(string jsonText, string reportPath)
    {
        try
        {
            var report = JsonSerializer.Deserialize<GitWizardReport>(jsonText);
            RemoveRefused(report?.Repositories);
            lock (ReportLock)
            {
                _cachedReport = report;
            }
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception,
                $"Failed to deserialize cached report.\nYou may need to modify or delete the file at {reportPath}.\n");
        }

        lock (ReportLock)
        {
            return _cachedReport;
        }
    }

    public static async Task<GitWizardReport?> GetCachedReportAsync(CancellationToken cancellationToken = default)
    {
        lock (ReportLock)
        {
            if (_cachedReport != null)
            {
                return _cachedReport;
            }
        }

        var reportPath = GetCachedReportPath();
        if (!File.Exists(reportPath))
        {
            return null;
        }

        string jsonText;
        try
        {
            jsonText = await File.ReadAllTextAsync(reportPath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, "Failed to get cached report.");
            return null;
        }

        return CacheDeserializedReport(jsonText, reportPath);
    }

    public GitWizardReport()
    {
    }

    public GitWizardReport(GitWizardConfiguration configuration)
    {
        SearchPaths = configuration.SearchPaths;
        IgnoredPaths = configuration.IgnoredPaths;
        SkipHiddenDirectories = configuration.SkipHiddenDirectories;
        IncludeTempDirectories = configuration.IncludeTempDirectories;
    }

    /// <summary>
    /// Generate a report with the given configuration
    /// </summary>
    /// <param name="configuration">The configuration to use for this report.</param>
    /// <param name="repositoryPaths">The repository paths to include in the report.</param>
    /// <param name="updateHandler">Optional handler for UI updates.</param>
    /// <param name="options">Optional refresh flags; defaults to all-off when omitted.</param>
    /// <returns>The generated report.</returns>
    public static async Task<GitWizardReport> GenerateReportAsync(GitWizardConfiguration configuration,
        ICollection<string>? repositoryPaths = null, IUpdateHandler? updateHandler = null,
        GitWizardReportOptions? options = null)
    {
        options ??= new GitWizardReportOptions();

        var report = new GitWizardReport(configuration);
        try
        {
            ResetCachedReport();
            var cachedReport = await GetCachedReportAsync().ConfigureAwait(false);
            if (cachedReport is not null)
            {
                report._previousReport = cachedReport;
                lock (cachedReport.NonRepositoryProbes)
                {
                    foreach (var (path, entry) in cachedReport.NonRepositoryProbes)
                    {
                        if (entry.PolicyVersion == NonRepositoryProbeEntry.CurrentPolicyVersion)
                        {
                            report.NonRepositoryProbes[path] = entry;
                        }
                    }
                }
            }

            if (repositoryPaths == null)
            {
                var discovered = new SortedSet<string>(StringComparer.Ordinal);
                await report.GetRepositoryPathsAsync(discovered, updateHandler, options, retainDiscoveryIndex: true).ConfigureAwait(false);
                repositoryPaths = discovered;
            }

            var pathsToRefresh = report.DiscoveryInventory is { CanPublishFullInventory: false } ? [.. report.DiscoveryInventory.Paths] : repositoryPaths;
            report.Refresh(pathsToRefresh, report.CreateRefreshContext(updateHandler, options));
            await report.CompleteDiscoverySizesAsync().ConfigureAwait(false);
            if (!options.RetainDiscoveryIndex)
            {
                await report.SetDiscoveryIndexAsync(null).ConfigureAwait(false);
            }

            report.BranchScope = options.AllBranches ? "all" : "actionable";

            return report;
        }
        catch
        {
            await report.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public void Refresh(ICollection<string> repositoryPaths, IUpdateHandler? updateHandler = null,
        bool fetchRemotes = false, bool deepRefresh = false, bool allBranches = false,
        bool computeLocalCommitCount = true)
    {
        Refresh(repositoryPaths, CreateRefreshContext(updateHandler, new GitWizardReportOptions
        {
            FetchRemotes = fetchRemotes,
            DeepRefresh = deepRefresh,
            AllBranches = allBranches,
            ComputeLocalCommitCount = computeLocalCommitCount
        }));
    }

    RepositoryRefreshContext CreateRefreshContext(IUpdateHandler? updateHandler, GitWizardReportOptions options)
    {
        var probeCache = new NonRepositoryProbeCache(NonRepositoryProbes, TimeProvider.System, Directory.Exists,
            path => new DateTimeOffset(Directory.GetLastWriteTimeUtc(path), TimeSpan.Zero));
        return new RepositoryRefreshContext(updateHandler, options.FetchRemotes, options.DeepRefresh,
            options.AllBranches, options.ComputeLocalCommitCount, probeCache)
        {
            Fetch = new FetchSession(options.FetchPrompting),
            SkipWorktrees = options.SkipWorktrees
        };
    }

    // Test seam: callers inject the probe cache's capacity, clock and filesystem facts.
    internal void Refresh(ICollection<string> repositoryPaths, RepositoryRefreshContext refreshContext)
    {
        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
        var probeCache = refreshContext.ProbeCache;
        probeCache.DropMissingPaths();
        _skippedWorktrees = refreshContext.SkipWorktrees;
        var validPaths = OrderPathsForRefresh(PruneDeletedRepositories(repositoryPaths));
        var updateHandler = refreshContext.UpdateHandler;

        var count = 0;

        try
        {
            updateHandler?.StartProgress("Scanning repositories", validPaths.Count);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, "Exception thrown by Refresh StartProgress callback.");
        }

        using (GitWizardRepository.UnresolvedUpstreamDiagnosticScope.Open())
        {
            Parallel.ForEach(Partitioner.Create(validPaths, EnumerablePartitionerOptions.NoBuffering), parallelOptions, path =>
            {
                RefreshSingleRepository(path, refreshContext);

                try
                {
                    updateHandler?.UpdateProgress(Interlocked.Increment(ref count));
                }
                catch (Exception exception)
                {
                    GitWizardLog.LogException(exception, "Exception thrown by Refresh UpdateProgress callback.");
                }
            });
        }

        _indexedSizes = null;
        _previousReport = null;
        if (refreshContext.SizeTally.Describe() is { } sizeSummary)
        {
            GitWizardLog.Log(sizeSummary);
        }

        PruneNonRepositoryPaths(validPaths, probeCache);
    }

    // Identifies repos whose directory no longer exists, records them on DeletedPaths, prunes
    // them from Repositories, and returns the remaining still-present paths to refresh.
    List<string> PruneDeletedRepositories(ICollection<string> repositoryPaths)
    {
        var validPaths = new List<string>();
        var deletedPaths = new HashSet<string>();

        foreach (var path in repositoryPaths)
        {
            if (Directory.Exists(path))
            {
                validPaths.Add(path);
            }
            else
            {
                deletedPaths.Add(path);
            }
        }

        // Locked for the same reason as PruneNonRepositoryPaths: this Remove races the
        // dictionary against RefreshSingleRepository's lock (Repositories) add-if-missing
        // from a concurrent Refresh call on the same report.
        lock (Repositories)
        {
            foreach (var deleted in deletedPaths)
            {
                Repositories.Remove(deleted);
            }
        }

        DeletedPaths = deletedPaths;
        if (deletedPaths.Count > 0)
        {
            GitWizardLog.Log($"Cleaned {deletedPaths.Count} deleted repository(s) from cache");
        }

        return validPaths;
    }

    public IEnumerable<string> GetRepositoryPaths()
    {
        // Locked and materialized into a list up front rather than yielded lazily: an
        // iterator's lock would otherwise stay held across the yield return suspension
        // (held for as long as the caller takes to consume the enumerable), which could
        // block a concurrent Refresh call indefinitely instead of just for the snapshot copy.
        lock (Repositories)
        {
            return new List<string>(Repositories.Keys);
        }
    }
}
