using System.ComponentModel;
using System.Runtime.CompilerServices;
using GitWizard;
using GitWizard.Discovery;
using GitWizardUI.ViewModels.Services;

namespace GitWizardUI.ViewModels;

public sealed partial class RefreshCoordinator : IUpdateHandler, INotifyPropertyChanged
{
    readonly IUiDispatcher _ui;
    readonly TimeProvider _timeProvider;
    readonly RepositoryListViewModel _repositoryList;
    readonly StatusHeaderViewModel _statusHeader;
    readonly PreparedDiscoveryIndexStore _preparedDiscoveryIndex;
    readonly ErrorLogViewModel _errorLog;
    long _scanStartTimestamp;
    TimeSpan _scanElapsed;

    internal RefreshCoordinator(IUiDispatcher ui, TimeProvider timeProvider,
        RepositoryListViewModel repositoryList, StatusHeaderViewModel statusHeader,
        PreparedDiscoveryIndexStore preparedDiscoveryIndex, ErrorLogViewModel errorLog)
    {
        _ui = ui;
        _timeProvider = timeProvider;
        _repositoryList = repositoryList;
        _statusHeader = statusHeader;
        _preparedDiscoveryIndex = preparedDiscoveryIndex;
        _errorLog = errorLog;
    }

    public double ProgressValue
    {
        get;
        private set
        {
            if (!(Math.Abs(field - value) > 0.001))
            {
                return;
            }

            field = value;
            OnPropertyChanged();
        }
    }

    public bool IsProgressVisible
    {
        get;
        private set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            OnPropertyChanged();
        }
    }

    /// <summary>True while a discovery walk runs: the walk cannot know how much is left.</summary>
    public bool IsProgressIndeterminate
    {
        get;
        private set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            OnPropertyChanged();
        }
    }

    public string ProgressText
    {
        get;
        private set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            OnPropertyChanged();
        }
    } = string.Empty;

    public bool IsRefreshing
    {
        get;
        internal set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanRefresh));
        }
    }

    public bool CanRefresh => !IsRefreshing;

    /// <summary>
    /// True from the moment a refresh starts, through any discovery walk, until the first repository
    /// surfaces (or the determinate progress bar takes over). Drives an indeterminate "Scanning..."
    /// indicator that fills the otherwise-empty list during the initial discovery/cache-read gap,
    /// which can run 15-20s on a cold start.
    /// </summary>
    public bool IsScanning
    {
        get;
        internal set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            OnPropertyChanged();
        }
    }

    // Test seam: lets a test drive refresh discovery through a coordinator backed by fake
    // dependencies instead of the real platform index. Null in production.
    internal RepositoryDiscoveryCoordinator? DiscoveryCoordinator { get; set; }

    // GITWIZARD_NO_MFT=1 walks the filesystem instead of reading the MFT, so no elevated broker (UAC
    // prompt) is launched. scripts/update-screenshots.ps1 sets it for unattended headless captures.
    internal static bool NoMftRequested => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITWIZARD_NO_MFT"));

    /// <summary>
    /// Hard refresh: force a fresh discovery scan (rebuild purpose), then refresh. The cached
    /// repository list and report are left in place until the scan's outcome is known - an
    /// unusable or partial discovery preserves them rather than clearing them up front.
    /// Bound to Shift+click on the Refresh button.
    /// </summary>
    public async Task HardRefreshAsync()
    {
        if (IsRefreshing)
        {
            return;
        }

        await RefreshAsync(rebuild: true).ConfigureAwait(false);
    }

    public async Task RefreshAsync(bool fetchRemotes = false, bool rebuild = false)
    {
        if (IsRefreshing)
        {
            return;
        }

        IsRefreshing = true;
        IsScanning = true;
        _statusHeader.ShowRefreshMessage(fetchRemotes ? "Fetching remotes and refreshing..." : "Refreshing...");

        try
        {
            await RefreshCoreAsync(fetchRemotes, rebuild).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !_uiDrainShutdown.IsCancellationRequested)
        {
            var message = $"Refresh failed: {exception.Message}";
            _statusHeader.LastRefreshMessage = message;
            EndProgress();
            CompleteRefresh();
            _ui.Post(() => _statusHeader.ShowRefreshMessage(message));
            _errorLog.PostError(_ui, message);
            throw;
        }
    }

    async Task RefreshCoreAsync(bool fetchRemotes, bool rebuild)
    {
        _repositoryList.CurrentUserEmail ??= await GitWizardConfiguration.ReadGlobalUserEmailAsync();

        // Read cached repo paths and config first (lightweight file I/O).
        // Pre-populate UI from cached report so repos appear immediately while the
        // full refresh runs in the background. This eliminates the 30+ second empty-list
        // gap on large repo sets where individual refreshes take a long time (issue #98).
        string[]? cachedPaths;
        GitWizardConfiguration configuration;
        GitWizardReport? cachedReport;
        try
        {
            var shutdown = _uiDrainShutdown.Token;
            cachedPaths = await LocalFiles.GetCachedRepositoryPathsAsync(shutdown).ConfigureAwait(false);
            configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync(shutdown).ConfigureAwait(false);
            cachedReport = await GitWizardReport.GetCachedReportAsync(shutdown).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_uiDrainShutdown.IsCancellationRequested)
        {
            // Disposal began: abandon the refresh as WaitForUICommandsToDrainAsync does.
            return;
        }

        if (_uiDrainShutdown.IsCancellationRequested)
        {
            // Absent cache files and an already-loaded configuration return without observing
            // the token; check shutdown explicitly before dispatching UI work or discovery.
            return;
        }

        // A rebuild runs discovery instead of re-checking the cached paths; the cached paths
        // still drive pre-population, and the coordinator's inventory decides what is persisted.
        var (resolvedCachedPaths, savedPathsByRefreshPath) = ResolveCachedPathsForRefresh(cachedPaths);
        var repositoryPaths = rebuild ? null : resolvedCachedPaths;

        // Clear displayed list, group state, and the backing collections so that only
        // nodes from the cached report (pre-population) + fresh scan (AddRepository)
        // survive. This prevents stale or deleted repos from accumulating across
        // repeated refresh cycles. The visible collection must be changed on the UI thread.
        await _ui.InvokeAsync(() =>
        {
            _repositoryList.ClearRepositories();
            _repositoryList.PrePopulateFromReport(resolvedCachedPaths, cachedReport);
        }).ConfigureAwait(false);

        var (deletedPaths, renamedOldPaths, nonRepositoryPaths, freshPaths, publishable) =
            await RunRefreshScanAsync(configuration, repositoryPaths, fetchRemotes, rebuild).ConfigureAwait(false);

        await UpdateCachedPathsAfterScanAsync(
            ExpandSavedPaths(deletedPaths, savedPathsByRefreshPath),
            ExpandSavedPaths(renamedOldPaths, savedPathsByRefreshPath),
            ExpandSavedPaths(nonRepositoryPaths, savedPathsByRefreshPath)).ConfigureAwait(false);

        // Wait for the UI command queue to fully drain before pruning. RepositoryCreated
        // commands are queued before a refresh determines that a path is no longer a repo,
        // so pruning earlier could let a late command restore a stale row.
        if (!await WaitForUICommandsToDrainAsync().ConfigureAwait(false))
        {
            return;
        }

        await _ui.InvokeAsync(() =>
        {
            // Only a publishable inventory observed every configured root, so only then may
            // pre-populated rows be pruned for missing from the fresh scan. An incomplete
            // discovery retains the rows its scope did not cover.
            if (publishable)
            {
                _repositoryList.PruneStalePrePopulatedRepos(freshPaths, renamedOldPaths);
            }

            _repositoryList.RemoveRenamedReposFromUi(renamedOldPaths);
        }).ConfigureAwait(false);

        // CompleteRefresh runs one sorted rebuild (ApplyFilterAndGrouping) and swaps in the sorted
        // collection while preserving selection and scroll position.
        CompleteRefresh();
    }

    internal void CompleteRefresh()
    {
        _repositoryList.ApplyFilterAndGrouping(suppressAnchorCapture: true);
        IsScanning = false;
        if (_discoveryWalkActive)
        {
            // An unusable discovery refreshes no repositories, so nothing else takes over the walk's progress.
            EndProgress();
        }

        IsRefreshing = false;
    }

    // Drop deleted, renamed (old path), and stale non-repo entries from the cached
    // repository-path list.
    internal static async Task UpdateCachedPathsAfterScanAsync(HashSet<string> deletedPaths, HashSet<string> renamedOldPaths,
        HashSet<string> nonRepositoryPaths)
    {
        var cachedPaths = await LocalFiles.GetCachedRepositoryPathsAsync().ConfigureAwait(false);
        if (cachedPaths == null)
        {
            return;
        }

        var pathsToRemove = deletedPaths.Union(renamedOldPaths).Union(nonRepositoryPaths).ToHashSet();
        if (pathsToRemove.Count > 0)
        {
            var updatedPaths = cachedPaths.Where(p => !pathsToRemove.Contains(p)).ToList();
            await LocalFiles.SaveCachedRepositoryPathsAsync(updatedPaths).ConfigureAwait(false);
        }
    }

    static (string[]? RefreshPaths, Dictionary<string, List<string>> SavedByRefresh) ResolveCachedPathsForRefresh(
        string[]? cachedPaths)
    {
        var savedByRefresh = new Dictionary<string, List<string>>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (cachedPaths is null)
        {
            return (null, savedByRefresh);
        }

        foreach (var savedPath in cachedPaths)
        {
            if (SearchPaths.ResolveCachedRefreshPath(savedPath) is { } refreshPath)
            {
                if (!savedByRefresh.TryGetValue(refreshPath, out var entries))
                {
                    savedByRefresh[refreshPath] = entries = [];
                }

                entries.Add(savedPath);
            }
        }

        return ([.. savedByRefresh.Keys], savedByRefresh);
    }

    static HashSet<string> ExpandSavedPaths(HashSet<string> paths, Dictionary<string, List<string>> savedByRefresh) =>
        [.. paths.SelectMany(path => savedByRefresh.TryGetValue(path, out var entries) ? entries.Prepend(path) : [path])];

    // Run the CPU-bound git scan on the thread pool; returns the deleted, renamed-old, and stale
    // non-repo paths, the set of healthy repo paths discovered by the scan, and whether the
    // discovery inventory may publish a full inventory (false for partial/unusable outcomes).
    Task<(HashSet<string> DeletedPaths, HashSet<string> RenamedOldPaths, HashSet<string> NonRepositoryPaths, HashSet<string> FreshPaths, bool Publishable)> RunRefreshScanAsync(
        GitWizardConfiguration configuration, string[]? repositoryPaths, bool fetchRemotes, bool rebuild = false) =>
        Task.Run(async () =>
        {
            _scanStartTimestamp = _timeProvider.GetTimestamp();
            await using var report = await GitWizardReport.GenerateReportAsync(
                configuration, repositoryPaths, this, CreateReportOptions(fetchRemotes, rebuild)).ConfigureAwait(false);
            _scanElapsed = _timeProvider.GetElapsedTime(_scanStartTimestamp);

            await _preparedDiscoveryIndex.SetAsync(report.DetachDiscoveryIndex()).ConfigureAwait(false);

            var publishable = report.DiscoveryInventory is not { CanPublishFullInventory: false };

            // Capture deleted and stale non-repo paths for cache cleanup on main thread
            HashSet<string> deletedPaths = [.. report.DeletedPaths];
            HashSet<string> nonRepositoryPaths = [.. report.NonRepositoryPaths];
            HashSet<string> freshPaths = [.. report.Repositories.Keys];
            var renamedOldPaths = new HashSet<string>();

            // Detect renamed repos: find errored repos whose remote URLs
            // match a newly discovered (non-error) repo at a different path
            var erroredRepos = report.Repositories
                .Where(kvp => kvp.Value.HasStatusError)
                .ToList();
            var healthyRepos = report.Repositories
                .Where(kvp => !kvp.Value.HasStatusError)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

            foreach (var (path, repo) in erroredRepos)
            {
                var newHealthyPath = RepositoryGroupKeys.FindRenamedRepo(repo, path, healthyRepos);
                if (newHealthyPath == null || newHealthyPath == path)
                {
                    continue;
                }

                renamedOldPaths.Add(path);
                GitWizardLog.Log($"Repository renamed: {path} -> {newHealthyPath}");
            }

            var refreshMsg = $"Refresh completed in {(float)_scanElapsed.TotalMilliseconds / 1000:F2} seconds";
            if (deletedPaths.Count > 0)
            {
                refreshMsg += $", {deletedPaths.Count} deleted";
            }

            if (renamedOldPaths.Count > 0)
            {
                refreshMsg += $", {renamedOldPaths.Count} renamed";
            }

            if (nonRepositoryPaths.Count > 0)
            {
                refreshMsg += $", {nonRepositoryPaths.Count} stale";
            }

            if (!publishable)
            {
                refreshMsg += " - discovery incomplete; previous entries preserved";
                _errorLog.PostError(_ui, "Discovery was incomplete; the previous repository list and report were preserved.");
                if (report.DiscoveryInventory is { } inventory)
                {
                    foreach (var (root, message) in inventory.Errors)
                    {
                        _errorLog.PostError(_ui, $"Discovery error on {root}: {message}");
                    }
                }
            }
            _statusHeader.LastRefreshMessage = refreshMsg;

            if (publishable)
            {
                await SavePublishedCacheAsync(report, repositoryPaths == null, renamedOldPaths).ConfigureAwait(false);
            }

            return (deletedPaths, renamedOldPaths, nonRepositoryPaths, freshPaths, publishable);
        });

    static async Task SavePublishedCacheAsync(GitWizardReport report, bool saveRepositoryList,
        HashSet<string> renamedOldPaths)
    {
        foreach (var oldPath in renamedOldPaths)
        {
            report.Repositories.Remove(oldPath);
        }

        // Finish publication even if refresh is cancelled. An interrupted save leaves the previous cache intact.
        if (saveRepositoryList)
        {
            await LocalFiles.SaveCachedRepositoryPathsAsync(report.GetRepositoryPaths(), CancellationToken.None)
                .ConfigureAwait(false);
        }

        await report.SaveAsync(GitWizardReport.GetCachedReportPath(), CancellationToken.None).ConfigureAwait(false);
    }

    internal GitWizardReportOptions CreateReportOptions(bool fetchRemotes, bool rebuild) =>
        new()
        {
            FetchRemotes = fetchRemotes,
            // Someone is at the desktop, so a sign-in dialog can be answered.
            FetchPrompting = FetchPrompting.Interactive,
            DeepRefresh = fetchRemotes,
            NoMft = NoMftRequested,
            RetainDiscoveryIndex = true,
            DiscoveryPurpose = rebuild ? DiscoveryPurpose.Rebuild : DiscoveryPurpose.Ordinary,
            DiscoveryCoordinator = DiscoveryCoordinator
        };

    public event PropertyChangedEventHandler? PropertyChanged;

    void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
