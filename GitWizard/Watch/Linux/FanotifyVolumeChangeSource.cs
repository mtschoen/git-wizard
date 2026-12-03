using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Threading.Channels;

namespace GitWizard.Watch.Linux;

/// <summary>
/// Linux <see cref="IVolumeChangeSource"/> implementation backed by the kernel <c>fanotify</c>
/// subsystem with <c>FAN_REPORT_DFID_NAME</c>. Marks the specified volume filesystems, runs an
/// asynchronous file descriptor read loop, decodes incoming events into <see cref="VolumeChangeBatch"/>
/// instances, and resolves file paths via directory file handles and <c>/proc/self/fd/</c>.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed partial class FanotifyVolumeChangeSource : IVolumeChangeSource, IVolumeReadiness, IPumpLifecycle
{
    readonly IFanotifyNative _native;
    readonly MountRootTable _mounts;
    readonly Lock _handleCacheLock = new();
    readonly Dictionary<FileHandleKey, string> _handleCache = [];
    readonly Lock _readinessGate = new();
    VolumeReadinessSnapshot _readiness = VolumeReadinessSnapshot.Empty;

    SafeUnixFileDescriptor? _descriptor;
    List<string> _watchedVolumes = [];
    CancellationTokenSource? _activePumpCts;
    Task? _activePumpTask;
    TaskCompletionSource _pumpStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public event Action<string>? SourceDied;
    public event Action<VolumeReadinessSnapshot>? ReadinessChanged;

    public WatchReadinessMode Mode => WatchReadinessMode.FilesystemMarks;
    public VolumeReadinessSnapshot Readiness
    {
        get
        {
            lock (_readinessGate)
            {
                return _readiness;
            }
        }
    }

    /// <summary>Completes once <see cref="PumpEventsAsync"/> has actually begun executing on its pool thread.</summary>
    public Task PumpStarted => Volatile.Read(ref _pumpStarted).Task;

    // A transition over several roots is one snapshot and one event, however many roots there are:
    // a per-root loop would publish N snapshots that each carry all N roots.
    void PublishVolumeStates(List<VolumeWatchStatus> statuses)
    {
        if (statuses.Count == 0)
        {
            return;
        }

        lock (_readinessGate)
        {
            var snapshot = _readiness = _readiness.WithAll(statuses);
            try { ReadinessChanged?.Invoke(snapshot); }
            catch (Exception exception) { GitWizardLog.LogException(exception, "A Live readiness subscriber failed."); }
        }
    }

    void ReportSourceDeath(string reason)
    {
        PublishVolumeStates([.. _watchedVolumes.Select(volume => VolumeWatchStatus.Excluded(volume, VolumeBlockOrigin.Unknown, reason))]);

        SourceDied?.Invoke(reason);
    }

    public FanotifyVolumeChangeSource()
        : this(FanotifyNative.Instance)
    {
    }

    internal FanotifyVolumeChangeSource(IFanotifyNative native)
    {
        _native = native;
        _mounts = new MountRootTable(native);
    }

    public async Task<VolumeArmResult> ArmAndCatchUpAsync(
        IReadOnlyCollection<string> volumes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        ct.ThrowIfCancellationRequested();

        await StopActivePumpAsync().ConfigureAwait(false);

        _descriptor?.Dispose();
        _descriptor = null;
        _watchedVolumes = [];
        lock (_handleCacheLock)
        {
            _handleCache.Clear();
        }
        _mounts.Clear();

        lock (_readinessGate)
        {
            _readiness = VolumeReadinessSnapshot.Empty;
        }

        var errors = new Dictionary<string, string>(WatchKeyComparer.Instance);
        if (volumes.Count == 0)
        {
            return new VolumeArmResult(errors, []);
        }

        var initializeResult = _native.Initialize(
            FanotifyConstants.CloseOnExecute | FanotifyConstants.ReportDirectoryFileIdAndName,
            FanotifyConstants.ReadOnly);

        if (initializeResult.Value < 0)
        {
            var message = $"fanotify_init failed (errno {initializeResult.ErrorNumber}).";
            foreach (var volume in volumes)
            {
                errors[volume] = message;
            }

            PublishVolumeStates([.. volumes.Select(volume => VolumeWatchStatus.Excluded(volume, VolumeBlockOrigin.Unknown, message))]);

            return new VolumeArmResult(errors, []);
        }

        _descriptor = new SafeUnixFileDescriptor(initializeResult.Value, _native);

        var statuses = new List<VolumeWatchStatus>();
        var filesystemByRoot = new Dictionary<string, long>(WatchPath.StringComparer);
        MarkVolumes(volumes, errors, _descriptor.Value, statuses, filesystemByRoot);
        var reported = MountRootTable.CollapseNestedRoots(statuses, filesystemByRoot);
        PublishVolumeStates(reported);
        _watchedVolumes = [.. reported.Where(status => status.State == VolumeWatchState.CaughtUp)
            .Select(status => status.Volume).OrderByDescending(volume => volume.Length)];
        return new VolumeArmResult(errors, []);
    }

    void MarkVolumes(IReadOnlyCollection<string> volumes, Dictionary<string, string> errors, int descriptor,
        List<VolumeWatchStatus> statuses, Dictionary<string, long> filesystemByRoot)
    {
        foreach (var volume in volumes)
        {
            if (string.IsNullOrWhiteSpace(volume))
            {
                errors[volume] = "Volume path cannot be null or whitespace.";
                statuses.Add(VolumeWatchStatus.Excluded(volume, VolumeBlockOrigin.Unknown, errors[volume]));
            }
            else if (!Directory.Exists(volume))
            {
                errors[volume] = $"Directory does not exist: {volume}";
                statuses.Add(VolumeWatchStatus.Excluded(volume, VolumeBlockOrigin.Unknown, errors[volume]));
            }
            else
            {
                var markResult = _native.Mark(
                    descriptor,
                    FanotifyConstants.MarkAdd | FanotifyConstants.MarkFilesystem,
                    FanotifyConstants.ProbeEventMask,
                    FanotifyConstants.CurrentWorkingDirectory,
                    volume);

                if (markResult.Value < 0)
                {
                    errors[volume] = $"fanotify_mark failed on {volume} (errno {markResult.ErrorNumber}).";
                    statuses.Add(VolumeWatchStatus.Excluded(volume, VolumeBlockOrigin.Unknown, errors[volume]));
                }
                else if (_mounts.TryAdd(volume, out var filesystemId) is { } mountFailure)
                {
                    errors[volume] = mountFailure;
                    statuses.Add(VolumeWatchStatus.Excluded(volume, VolumeBlockOrigin.Unknown, mountFailure));
                }
                else
                {
                    filesystemByRoot[volume] = filesystemId;
                    statuses.Add(VolumeWatchStatus.CaughtUp(volume, VolumeBlockOrigin.Unknown));
                }
            }
        }
    }

    public async IAsyncEnumerable<VolumeChangeBatch> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (_descriptor is null)
        {
            throw new InvalidOperationException("ArmAndCatchUpAsync must be called before WatchAsync.");
        }

        if (_watchedVolumes.Count == 0)
        {
            yield break;
        }

        var pumpStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _pumpStarted, pumpStarted);

        var channel = Channel.CreateUnbounded<VolumeChangeBatch>();
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pumpCancellationToken = linkedCts.Token;
        var pumpTask = Task.Run(() => PumpEventsAsync(channel.Writer, pumpStarted, pumpCancellationToken), CancellationToken.None);

        _activePumpCts = linkedCts;
        _activePumpTask = pumpTask;

        try
        {
            await foreach (var batch in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return batch;
            }
        }
        finally
        {
            try
            {
                await linkedCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Expected if CTS was already disposed.
            }

            try
            {
                await pumpTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when pump terminates on cancellation.
            }
            finally
            {
                if (ReferenceEquals(_activePumpTask, pumpTask))
                {
                    _activePumpTask = null;
                    _activePumpCts = null;
                }
                linkedCts.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopActivePumpAsync().ConfigureAwait(false);
        lock (_handleCacheLock)
        {
            _handleCache.Clear();
        }
        _mounts.Clear();
        _descriptor?.Dispose();
        _descriptor = null;
    }

    async Task StopActivePumpAsync()
    {
        using var pumpCts = Interlocked.Exchange(ref _activePumpCts, null);
        if (pumpCts is not null)
        {
            try
            {
                await pumpCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Expected if WatchAsync's finally already disposed the linked CTS.
            }
        }

        var pumpTask = Interlocked.Exchange(ref _activePumpTask, null);
        if (pumpTask is not null)
        {
            try
            {
                await pumpTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when pump task is cancelled during disposal or re-arm.
            }
        }
    }

    void ReportPumpFailure(string message, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        ReportSourceDeath(message);
    }

    async Task PumpEventsAsync(ChannelWriter<VolumeChangeBatch> writer, TaskCompletionSource pumpStarted, CancellationToken cancellationToken)
    {
        var descriptor = _descriptor;
        if (descriptor?.IsInvalid != false || descriptor.IsClosed)
        {
            // The pump never actually began reading; leave pumpStarted incomplete so a consumer
            // racing on it never mistakes a dead descriptor for an active pump.
            writer.TryComplete();
            return;
        }

        // The pump is now running on its own pool thread and about to read - this is the
        // earliest point that is both true and observable by a consumer waiting on PumpStarted.
        pumpStarted.TrySetResult();

        try
        {
            var buffer = new byte[8192];
            while (!cancellationToken.IsCancellationRequested)
            {
                if (descriptor.IsClosed || descriptor.IsInvalid)
                {
                    break;
                }

                var pollResult = _native.Poll(descriptor.Value, 250);
                if (pollResult < 0)
                {
                    ReportPumpFailure("fanotify poll failed.", cancellationToken);

                    break;
                }

                if (pollResult == 0)
                {
                    continue;
                }

                if (descriptor.IsClosed || descriptor.IsInvalid)
                {
                    break;
                }

                var bytesRead = _native.Read(descriptor.Value, buffer, buffer.Length);
                if (bytesRead <= 0)
                {
                    ReportPumpFailure("fanotify read returned no bytes.", cancellationToken);

                    break;
                }

                var (entries, queueOverflow) = DecodeEvents(buffer, bytesRead);
                if (entries.Count > 0)
                {
                    await writer.WriteAsync(new VolumeChangeBatch(LinuxWatchRouting.Volume, entries), cancellationToken).ConfigureAwait(false);
                }

                if (!queueOverflow)
                {
                    continue;
                }

                ReportPumpFailure("fanotify event queue overflowed.", cancellationToken);

                break;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation: the watch pump terminates cleanly.
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            ReportSourceDeath($"fanotify pump faulted: {exception.Message}");
        }
        finally
        {
            writer.TryComplete();
        }
    }

}
