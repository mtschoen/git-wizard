using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using GitWizard;
using GitWizard.Discovery;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardUI.Services;
using GitWizardUI.ViewModels.Services;

namespace GitWizardUI.ViewModels;

public sealed partial class LiveWatchViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    // A Deleted(root) is held here, not removed immediately, so a Created event that follows
    // within RenameCorrelationWindowMilliseconds and matches its remote URL can be resolved as a
    // rename instead of an independent delete+add. RepositoryWatchService's own debounce window
    // already coalesces a same-window rename's Deleted+Created into back-to-back events, so this
    // window mainly bridges the rarer case where they land in different debounce flushes.
    const int RenameCorrelationWindowMilliseconds = 300;

    readonly IUiDispatcher _ui;
    readonly RepositoryListViewModel _repositoryList;
    readonly RefreshCoordinator _refresh;
    readonly StatusHeaderViewModel _statusHeader;
    readonly PreparedDiscoveryIndexStore _preparedDiscoveryIndex;
    readonly ErrorLogViewModel _errorLog;
    readonly Dictionary<string, (GitWizardRepository Repository, CancellationTokenSource ExpireCts, long SequenceNumber)> _pendingDeletedRepos = new();
    readonly Dictionary<string, long> _pendingCreateSequenceNumbers = new();
    readonly ScanErrorChangeFilter _reportedLiveScanErrors = new();
    // Roots being refreshed by a Live change. The value records that another change arrived during
    // the refresh, so exactly one more refresh follows it. Read and written on the UI thread only.
    readonly Dictionary<string, bool> _inFlightWindowsRefreshes = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, bool> _inFlightPosixRefreshes = new(StringComparer.Ordinal);
    long _liveEventSequenceNumber;
    long _liveRunSequenceNumber;

    internal LiveWatchViewModel(UiEnvironment environment,
        RepositoryListViewModel repositoryList, RefreshCoordinator refresh,
        StatusHeaderViewModel statusHeader, PreparedDiscoveryIndexStore preparedDiscoveryIndex,
        ErrorLogViewModel errorLog)
    {
        _ui = environment.Dispatcher;
        _timeProvider = environment.TimeProvider;
        _repositoryList = repositoryList;
        _refresh = refresh;
        _statusHeader = statusHeader;
        _preparedDiscoveryIndex = preparedDiscoveryIndex;
        _errorLog = errorLog;
        _refresh.PropertyChanged += OnRefreshPropertyChanged;
    }

    void OnRefreshPropertyChanged(object? sender, PropertyChangedEventArgs arguments)
    {
        if (arguments.PropertyName != nameof(RefreshCoordinator.IsRefreshing))
        {
            return;
        }

        OnPropertyChanged(nameof(CanToggleLive));
        OnPropertyChanged(nameof(LiveTooltip));
    }

    /// <summary>
    /// True while a <see cref="LiveWatchController"/> session is running (elevated USN-journal
    /// watch on Windows), auto-updating the repository list as tracked/search-root repos
    /// change on disk. Toggled via <see cref="ToggleLiveAsync"/>.
    /// </summary>
    public bool IsLive
    {
        get;
        internal set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            _liveRunSequenceNumber++;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanToggleLive));
            OnPropertyChanged(nameof(LiveButtonText));
            OnPropertyChanged(nameof(LiveTooltip));
        }
    }

    /// <summary>True while the broker is arming and building its per-volume path indexes.</summary>
    public bool IsLiveStarting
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
            OnPropertyChanged(nameof(CanToggleLive));
            OnPropertyChanged(nameof(LiveButtonText));
            OnPropertyChanged(nameof(LiveTooltip));
        }
    }

    public string LiveButtonText => IsLiveStarting ? "Starting Live..." : "Live";

    /// <summary>
    /// Live mode may not be started mid-refresh: a full scan rebuilds
    /// <see cref="RepositoryListViewModel.RepositoryMap"/>/<see cref="RepositoryListViewModel.AllRepositories"/>
    /// from scratch, which would race a live event's incremental add/update/remove against that
    /// rebuild. Stopping is always allowed.
    /// On Linux, Live mode requires kernel 5.9+ and supported filesystems via fanotify.
    /// </summary>
    public bool CanToggleLive => IsLive || IsLiveStarting || (!_refresh.IsRefreshing && IsLiveSupported);

    internal LiveWatchController? Controller { get; private set; }

    // Swappable dependency for testability: the real coordinator arms an elevated broker
    // session (a live UAC prompt), which an automated test can never drive. Tests substitute
    // a prepared WatchStartupResult around a fake IVolumeChangeSource to exercise
    // ToggleLiveAsync end-to-end.

    internal Func<DiscoveryRequest, MftIndexSession?, IProgress<WatchStartupProgress>?, CancellationToken, Task<WatchStartupResult>> PrepareWatchAsync
    {
        get => field ??= static (request, prepared, progress, cancellationToken) =>
            DesktopLinuxWatchSource.CreateCoordinator().PrepareWatchAsync(request, prepared, progress, cancellationToken);
        set;
    }

    internal Func<bool> IsElevated { get; set; } = VolumeChangeSourceFactory.IsElevated;

    internal Func<OSPlatform, bool> IsPlatform { get; set; } = RuntimeInformation.IsOSPlatform;

    Func<FanotifyCapabilityResult>? _liveCapabilityProbe;

    internal Func<FanotifyCapabilityResult> CapabilityProbe
    {
        get => _liveCapabilityProbe ?? DefaultLiveCapabilityProbe;
        set
        {
            _liveCapabilityProbe = value;
            OnPropertyChanged(nameof(CanToggleLive));
            OnPropertyChanged(nameof(LiveTooltip));
        }
    }

    bool IsLiveSupported =>
        IsPlatform(OSPlatform.Linux) || _liveCapabilityProbe != null
            ? CapabilityProbe().IsSupported
            : IsPlatform(OSPlatform.Windows);

    public string LiveTooltip
    {
        get
        {
            if (IsPlatform(OSPlatform.Linux) || _liveCapabilityProbe != null)
            {
                return CapabilityProbe().Status switch
                {
                    FanotifyCapabilityStatus.UnsupportedKernel => "Live mode requires Linux kernel 5.9 or newer (unsupported kernel).",
                    FanotifyCapabilityStatus.UnsupportedFileSystem => "Live mode is unsupported on this filesystem (fanotify marks not supported).",
                    _ => "Start or stop live repository monitoring (requires elevation when starting)"
                };
            }

            return IsPlatform(OSPlatform.Windows)
                ? "Start or stop live repository monitoring (requires elevation when starting)"
                : "Live mode currently requires Windows or Linux.";
        }
    }

    internal async Task ApplyLiveEventAsync(RepositoryChangeEvent changeEvent)
    {
        var sequenceNumber = Interlocked.Increment(ref _liveEventSequenceNumber);
        switch (changeEvent.Kind)
        {
            case RepositoryChangeKind.Changed:
                await ApplyLiveChangedUpThroughSuperprojectsAsync(changeEvent.RepoRoot).ConfigureAwait(false);
                break;
            case RepositoryChangeKind.Created:
                await ApplyLiveCreatedAsync(changeEvent.RepoRoot, sequenceNumber).ConfigureAwait(false);
                break;
            case RepositoryChangeKind.Deleted:
                ApplyLiveDeleted(changeEvent.RepoRoot, sequenceNumber);
                break;
            case RepositoryChangeKind.Renamed:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(changeEvent), changeEvent.Kind, "Unknown repository change kind.");
        }
    }

    async Task ApplyLiveChangedAsync(string repoRoot)
    {
        var path = WatchPath.Parse(repoRoot);
        var inFlightRefreshes = path.IsWindows ? _inFlightWindowsRefreshes : _inFlightPosixRefreshes;
        var key = path.Comparison;
        GitWizardRepository? repository = null;
        await _ui.InvokeAsync(() =>
        {
            if (inFlightRefreshes.ContainsKey(key))
            {
                inFlightRefreshes[key] = true;
                return;
            }

            if (_repositoryList.RepositoryMap.TryGetValue(repoRoot, out var node))
            {
                repository = node.Repository;
                inFlightRefreshes.Add(key, false);
            }
        }).ConfigureAwait(false);

        while (repository is not null)
        {
            var refreshing = repository;
            try
            {
                await Task.Run(() => refreshing.Refresh()).ConfigureAwait(false);
            }
            catch
            {
                _ui.Post(() => inFlightRefreshes.Remove(key));
                throw;
            }

            _ui.Post(() => _repositoryList.UpdateCompletedRepository(refreshing, streaming: _refresh.IsRefreshing));

            // Decide between a follow-up and releasing the root in one UI callback, so a change
            // cannot arrive between the two and be lost.
            await _ui.InvokeAsync(() =>
            {
                repository = null;
                if (inFlightRefreshes[key] && (IsLive || IsLiveStarting) &&
                    _repositoryList.RepositoryMap.TryGetValue(repoRoot, out var node))
                {
                    repository = node.Repository;
                    inFlightRefreshes[key] = false;
                    return;
                }

                inFlightRefreshes.Remove(key);
            }).ConfigureAwait(false);
        }
    }

    async Task ApplyLiveCreatedAsync(string repoRoot, long sequenceNumber)
    {
        await _ui.InvokeAsync(() => _pendingCreateSequenceNumbers[repoRoot] = sequenceNumber).ConfigureAwait(false);
        var repository = new GitWizardRepository(repoRoot);
        await Task.Run(() => repository.Refresh()).ConfigureAwait(false);

        // A short-lived repository (CI/test scratch repos) may already be gone by the time its
        // refresh ran: drop it quietly instead of adding a phantom node.
        if (!Directory.Exists(repoRoot))
        {
            return;
        }

        _ui.Post(() =>
        {
            if (!_pendingCreateSequenceNumbers.TryGetValue(repoRoot, out var pendingSeq) || pendingSeq != sequenceNumber)
            {
                return;
            }

            _pendingCreateSequenceNumbers.Remove(repoRoot);

            if (_pendingDeletedRepos.TryGetValue(repoRoot, out var pending) && pending.SequenceNumber < sequenceNumber)
            {
                _pendingDeletedRepos.Remove(repoRoot);
                _ = CancellationTokenSourceDisposal.CancelAndDisposeAsync(pending.ExpireCts);
            }

            var renamedFrom = TryCorrelateRename(repoRoot, repository);

            // Admit the replacement before removing a correlated old path so group reconciliation sees
            // the post-rename membership instead of collapsing an expanded minimum-size group.
            _repositoryList.AddRepository(repository, streaming: _refresh.IsRefreshing);
            if (renamedFrom != null)
            {
                _repositoryList.RemoveRepositoryPathFromUi(renamedFrom);
            }

            // The repository was refreshed before it was adopted, so no RefreshCompleted command will
            // follow: settle the new row's status here (a fresh row starts in Refreshing).
            _repositoryList.UpdateCompletedRepository(repository, streaming: _refresh.IsRefreshing);
        });
    }

    void ApplyLiveDeleted(string repoRoot, long sequenceNumber)
    {
        _ui.Post(() =>
        {
            if (_pendingCreateSequenceNumbers.TryGetValue(repoRoot, out var pendingSeq) && pendingSeq < sequenceNumber)
            {
                _pendingCreateSequenceNumbers.Remove(repoRoot);
            }

            if (!_repositoryList.RepositoryMap.TryGetValue(repoRoot, out var node))
            {
                return;
            }

            if (_pendingDeletedRepos.TryGetValue(repoRoot, out var existing))
            {
                _ = CancellationTokenSourceDisposal.CancelAndDisposeAsync(existing.ExpireCts);
            }

            var expireCts = new CancellationTokenSource();
            _pendingDeletedRepos[repoRoot] = (node.Repository, expireCts, sequenceNumber);
            _ = ExpirePendingDeleteAsync(repoRoot, sequenceNumber, _liveRunSequenceNumber, expireCts.Token);
        });
    }

    // Checks every still-pending Deleted against the newly Created repo's remote URLs (reusing
    // the same FindRenamedRepo the batch-refresh path uses), cancels the matched entry's expiry
    // timer, and returns the old path so the caller can remove it - or null if this Created is
    // unrelated to any pending delete.
    string? TryCorrelateRename(string repoRoot, GitWizardRepository repository)
    {
        var healthyRepos = new Dictionary<string, GitWizardRepository> { [repoRoot] = repository };
        foreach (var (oldPath, pending) in _pendingDeletedRepos)
        {
            if (RepositoryGroupKeys.FindRenamedRepo(pending.Repository, oldPath, healthyRepos) != repoRoot)
            {
                continue;
            }

            _ = CancellationTokenSourceDisposal.CancelAndDisposeAsync(pending.ExpireCts);
            _pendingDeletedRepos.Remove(oldPath);
            return oldPath;
        }

        return null;
    }

    async Task ExpirePendingDeleteAsync(string repoRoot, long sequenceNumber, long runSequenceNumber, CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromMilliseconds(RenameCorrelationWindowMilliseconds), _timeProvider, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        _ui.Post(() =>
        {
            // Cancellation cannot retract a callback already queued on the dispatcher.
            // Validate both the Live run and the deletion before consuming any state.
            if (!IsLive || _liveRunSequenceNumber != runSequenceNumber ||
                !_pendingDeletedRepos.TryGetValue(repoRoot, out var pending) || pending.SequenceNumber != sequenceNumber)
            {
                return;
            }

            _pendingDeletedRepos.Remove(repoRoot);
            _ = CancellationTokenSourceDisposal.CancelAndDisposeAsync(pending.ExpireCts);
            _repositoryList.RemoveRepositoryPathFromUi(repoRoot);
        });
    }

    void ClearPendingDeletes()
    {
        foreach (var pending in _pendingDeletedRepos.Values)
        {
            _ = CancellationTokenSourceDisposal.CancelAndDisposeAsync(pending.ExpireCts);
        }

        _pendingDeletedRepos.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await StopLiveAsync().ConfigureAwait(false);
        Controller = null;

        await _ui.InvokeAsync(() =>
        {
            ClearLiveReadiness();
            _liveWatchHistory?.Dispose();
            _liveWatchHistory = null;
        }).ConfigureAwait(false);

        _refresh.PropertyChanged -= OnRefreshPropertyChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    FanotifyCapabilityResult DefaultLiveCapabilityProbe()
    {
        if (IsPlatform(OSPlatform.Linux) && OperatingSystem.IsLinux())
        {
            return ProbeLinuxCapability();
        }

        if (IsPlatform(OSPlatform.Windows))
        {
            return new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
        }

        return new FanotifyCapabilityResult(FanotifyCapabilityStatus.UnsupportedKernel, 0);
    }

    [SupportedOSPlatform("linux")]
    static FanotifyCapabilityResult ProbeLinuxCapability()
    {
        try
        {
            return VolumeChangeSourceFactory.ProbeLinuxCapability();
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, "Failed to probe Linux fanotify capabilities.");
            return new FanotifyCapabilityResult(FanotifyCapabilityStatus.UnsupportedKernel, 0);
        }
    }
}
