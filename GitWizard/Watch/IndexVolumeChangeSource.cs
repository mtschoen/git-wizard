using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MFTLib;
using MFTLib.Index;

namespace GitWizard.Watch;

/// <summary>Owns an index session and translates its live changes into repository-watch batches.</summary>
public sealed partial class IndexVolumeChangeSource : IVolumeChangeSource, IVolumeChangeDiagnostics, IUsnJournalGrower, IVolumeScanProgress, IPumpLifecycle
{
    readonly Func<IReadOnlyList<string>, IProgress<IndexScanProgress>, CancellationToken, Task<MftIndexSession>> _openSession;
    readonly Channel<VolumeChangeBatch> _output = Channel.CreateUnbounded<VolumeChangeBatch>();
    readonly Lock _lifecycleLock = new();
    readonly Lock _faultLock = new();
    readonly Lock _usableDrivesLock = new();
    readonly HashSet<char> _usableDrives = [];
    readonly Dictionary<char, string> _driveRealRoots = new();
    readonly TaskCompletionSource _pumpStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<VolumeArmResult>? _arming;
    TaskCompletionSource? _armFinished;
    Task? _stopping;
    Task? _disposal;
    bool _disposed;
    bool _watchClaimed;
    bool _watchStarted;
    FileIndex[] _watchedIndices = [];
    (RootKey Root, WatchPath Path)[] _watchedRootPaths = [];
    readonly Dictionary<FileIndex, Action<WatchStateChange>> _watchStateHandlers = [];
    int _deathReported;

    public event Action<string>? SourceDied;
    public event Action<string, string>? DriveFailed;
    public event Action<JournalWarning>? JournalWarningDetected;
    public event Action<VolumeScanProgress>? ScanProgress;

    /// <summary>
    /// Completes once <c>index.StartWatchingAsync</c> has returned during arming - well before
    /// WatchAsync can be called, since arming is awaited to completion first. A source that is
    /// armed but never becomes watchable (no usable drives) never starts a pump, so this stays
    /// incomplete for that run.
    /// </summary>
    public Task PumpStarted => _pumpStarted.Task;

    public IndexVolumeChangeSource(
        Func<IReadOnlyList<string>, IProgress<IndexScanProgress>, CancellationToken, Task<MftIndexSession>> openSession,
        MftIndexSession? preparedIndex = null)
    {
        ArgumentNullException.ThrowIfNull(openSession);
        _openSession = openSession;
        Session = preparedIndex;
    }

    public UsnJournalSettings QueryUsnJournalSettings(VolumeKey volume)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("USN journals require Windows.");
        }

        var owner = Session ?? throw new InvalidOperationException("No index session available.");
        var index = owner.IndexFor(volume)
            ?? throw new InvalidOperationException($"No index holds drive {volume}.");
        return index.QueryUsnJournalSettings();
    }

    public long QueryMaximumRecommendedSize(VolumeKey volume)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("USN journals require Windows.");
        }

        return UsnJournalSettings.QueryMaximumRecommendedSize(volume);
    }

    public Task<UsnJournalGrowthResult> GrowUsnJournalAsync(
        VolumeKey volume,
        UsnJournalSettings target,
        CancellationToken cancellationToken,
        bool allowAboveMaximumRecommendedSize = false)
    {
        // The session launches the broker on first use, so a grow never needs a connected process up front.
        var owner = Session ?? throw new InvalidOperationException("No index session available.");
        var brokerSession = owner.BrokerSession
            ?? throw new InvalidOperationException("The index session has no broker session.");
        return brokerSession.GrowUsnJournalAsync(volume, target, cancellationToken, allowAboveMaximumRecommendedSize);
    }

    public Task<VolumeArmResult> ArmAndCatchUpAsync(IReadOnlyCollection<string> volumes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_arming is not null)
            {
                throw new InvalidOperationException("This source has already been armed.");
            }

            var armFinished = _armFinished =
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _arming = ArmCoreAsync((string[])[.. volumes], armFinished, ct);
        }
    }

    async Task<VolumeArmResult> ArmCoreAsync(IReadOnlyCollection<string> volumes,
        TaskCompletionSource armFinished, CancellationToken cancellationToken)
    {
        // Yield so the lifecycle task is published before opening can invoke caller code.
        await Task.Yield();
        Discovery.BrokerLaunchGate? launchGate = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requestedKeys = RootKeyProjection.ParseRootKeys(volumes);
            var requested = requestedKeys.Select(drive => drive.ToString()).ToArray();
            if (Session?.IsDisposed != false || Session.IsFaulted ||
                !requestedKeys.ToHashSet().SetEquals(RootKeyProjection.ParseRootKeys(Session.Drives)))
            {
                var prepared = Session;
                Session = null;
                if (prepared is not null)
                {
                    await prepared.DisposeAsync().ConfigureAwait(false);
                }

                Session = await _openSession(requested, new ArmScanProgress(requested, ReportScanProgress),
                    cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Arming starts every watch on the one broker: a decline here must not prompt per root.
            launchGate = Session.LaunchGate;
            launchGate?.BeginPass();
            var errors = CollectArmedDriveErrors(Session);
            var warnings = new List<JournalWarning>();
            var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync(cancellationToken).ConfigureAwait(false);

            foreach (var drive in Session.Indices.Select(index => index.Status))
            {
                ProcessArmedDrive(drive, configuration, errors, warnings, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            PublishArmedDrives(Session, requested, errors);

            if (Session.Indices.Any(index => index.Status is { State: RootState.Ready, Watch.IsSupported: true }))
            {
                await EnsureWatchStartedAsync(Session, cancellationToken).ConfigureAwait(false);

                await CatchUpArmedDrivesAsync(Session, errors, cancellationToken).ConfigureAwait(false);
            }

            // The warnings above were built before watching started: report the drives as they are now.
            warnings.Clear();
            warnings.AddRange(CollectArmedJournalWarnings(Session, configuration));
            CollectArmedCapacityWarnings(Session);
            return new VolumeArmResult(errors, warnings);
        }
        catch
        {
            // Stop a watch this arm started before its index is disposed under it.
            await StopOnceAsync().ConfigureAwait(false);
            var owner = Session;
            Session = null;
            if (owner is not null)
            {
                await owner.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            launchGate?.EndPass();
            armFinished.TrySetResult();
        }
    }

    async Task CatchUpArmedDrivesAsync(MftIndexSession owner, Dictionary<string, string> errors,
        CancellationToken cancellationToken)
    {
        // Every armed root owns a catch-up wait, even after a startup fault removes its
        // volume from the usable set.
        var catchUpTasks = _watchedIndices.Select(index => WaitRootAsync(owner, index, cancellationToken)).ToArray();
        await Task.WhenAll(catchUpTasks).ConfigureAwait(false);

        foreach (var index in _watchedIndices)
        {
            // An armed directory can leave the block during catch-up while its volume still watches.
            if (index.Status is not { State: RootState.Failed } failed)
            {
                continue;
            }

            var message = failed.Failure?.Message ?? $"Drive is {failed.State}.";
            RecordStartupDriveFailure(owner.VolumeFor(failed.Root).Letter, message);
        }
        var catchUpDrives = _watchedIndices.Select(index => owner.VolumeFor(index.Status.Root).Letter).Distinct().ToArray();
        ExcludeDrivesWithFailedWatch(owner, catchUpDrives);

        lock (_faultLock)
        {
            foreach (var (drive, message) in _startupErrors)
            {
                errors[drive.ToString()] = message;
            }
        }
    }

    static Dictionary<string, string> CollectArmedDriveErrors(MftIndexSession owner)
    {
        var errors = new Dictionary<string, string>(owner.ScanErrors, StringComparer.OrdinalIgnoreCase);
        foreach (var status in owner.CaptureRootStatuses())
        {
            if (status.IndexStatus?.Failure?.Message is { Length: > 0 } message)
            {
                errors[status.Drive] = message;
            }
            else if (status.IndexStatus?.State is RootState.Failed or RootState.Offline)
            {
                errors[status.Drive] = $"Drive is {status.IndexStatus.State}.";
            }
            else
            {
                errors.Remove(status.Drive);
            }
        }

        return errors;
    }

    Task EnsureWatchStartedAsync(MftIndexSession owner, CancellationToken cancellationToken)
    {
        lock (_lifecycleLock)
        {
            if (_watchStarted)
            {
                return Task.CompletedTask;
            }

            _watchStarted = true;
            return StartWatch(owner, cancellationToken);
        }
    }

    public async IAsyncEnumerable<VolumeChangeBatch> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var claimed = false;
        try
        {
            MftIndexSession? owner;
            lock (_lifecycleLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_arming?.IsCompletedSuccessfully != true)
                {
                    throw new InvalidOperationException("ArmAndCatchUpAsync must finish before WatchAsync.");
                }

                if (_watchClaimed)
                {
                    throw new InvalidOperationException("This source already has a watch reader.");
                }

                _watchClaimed = claimed = true;
                owner = Session;
            }
            var hasWatchableDrives = owner is not null && HasUsableDrives();
            if (!hasWatchableDrives)
            {
                var reason = Session?.ScanErrors.Values.FirstOrDefault() is { Length: > 0 } error
                    ? $"No requested drives could be watched: {error}"
                    : "No requested drives could be watched.";
                ReportDeath(reason);
                yield break;
            }
            await foreach (var batch in _output.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return batch;
            }
        }
        finally
        {
            if (claimed)
            {
                await StopOnceAsync().ConfigureAwait(false);
            }
        }
    }

    void OnChanged(FileChange change)
    {
        lock (_deliveryLock)
        {
            DeliverChange(change);
        }
    }

    bool IsOutermostChange(FileChange change, WatchPath path)
    {
        var participating = _watchedRootPaths
            .Where(candidate => path.IsUnderOrEqual(candidate.Path) ||
                change.PreviousPath is not null && WatchPath.Parse(change.PreviousPath).IsUnderOrEqual(candidate.Path))
            .ToArray();
        if (participating.Length < 2)
        {
            return true;
        }

        var outermost = participating.OrderBy(candidate => candidate.Path.Comparison.Length).First();
        return outermost.Root == change.Entry.Root;
    }

    void DeliverChange(FileChange change)
    {
        var location = change.Path ?? change.PreviousPath;
        if (location is null)
        {
            var drive = (Session ?? throw new InvalidOperationException("No index session available."))
                .VolumeFor(change.Entry.Root).Letter;
            GitWizardLog.Log($"Live watch on {drive}: change to '{change.Name}' has no resolvable path; ignoring it.",
                GitWizardLog.LogType.Verbose);
            return;
        }

        if (!IsOutermostChange(change, WatchPath.Parse(location)))
        {
            return;
        }

        // FileEntry.Root is the stable root key MFTLib assigns, unlike change.Path,
        // which renders the drive's real indexed root directory and only reads back as a
        // "<letter>:\" volume when that root directory happens to be the drive root (MFTLib #143).
        var letter = (Session ?? throw new InvalidOperationException("No index session available."))
            .VolumeFor(change.Entry.Root).Letter;
        var rewritten = _driveRealRoots.TryGetValue(letter, out var realRoot)
            ? change with
            {
                Path = change.Path is null ? null : RewriteToDriveLetterRoot(change.Path, realRoot, letter),
                PreviousPath = change.PreviousPath is null
                    ? null
                    : RewriteToDriveLetterRoot(change.PreviousPath, realRoot, letter)
            }
            : change;
        var entries = IndexChangeMapping.Map(rewritten);
        if (entries.Count == 0)
        {
            return;
        }

        Deliver(new VolumeChangeBatch(letter.ToString(), entries)
        {
            IsPairedDirectoryRename = entries is [{ Kind: VolumeEntryKind.Deleted }, { Kind: VolumeEntryKind.MovedIn }]
        });
    }

    // Startup buffers every batch until discovery has reconciled membership; afterwards batches
    // go straight to the reader.
    void Deliver(VolumeChangeBatch batch)
    {
        lock (_startupBufferLock)
        {
            if (_startupBuffering && _startupBuffer is not null)
            {
                _startupBuffer.Add(batch);
                return;
            }
        }
        _output.Writer.TryWrite(batch);
    }

    /// <summary>
    /// Rewrites a real path rooted at <paramref name="realRoot" /> back onto
    /// <paramref name="driveLetter" />'s own "&lt;letter&gt;:\" form, so every path this source
    /// hands to a consumer (<see cref="RepositoryWatchService" /> among them) stays in the
    /// drive-letter-rooted coordinate space those consumers expect. A no-op on a real Windows
    /// volume, where the indexed root directory already is "&lt;letter&gt;:\".
    /// </summary>
    static string RewriteToDriveLetterRoot(string realPath, string realRoot, char driveLetter)
    {
        if (!realPath.StartsWith(realRoot, StringComparison.OrdinalIgnoreCase) ||
            (realPath.Length > realRoot.Length &&
             !realRoot.EndsWith('/') && !realRoot.EndsWith('\\') &&
             realPath[realRoot.Length] is not ('/' or '\\')))
        {
            return realPath;
        }
        var relative = realPath[realRoot.Length..].TrimStart('\\', '/').Replace('/', '\\');
        return relative.Length == 0 ? $"{driveLetter}:\\" : $"{driveLetter}:\\{relative}";
    }
}
