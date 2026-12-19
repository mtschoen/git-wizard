using System.Runtime.CompilerServices;
using System.Threading.Channels;
using GitWizard.Watch;

namespace GitWizardTests.TestSupport;

sealed class DiagnosticVolumeChangeSource : IVolumeChangeSource, IVolumeChangeDiagnostics
{
    readonly Channel<VolumeChangeBatch> _batches = Channel.CreateUnbounded<VolumeChangeBatch>();
    readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    readonly Lock _warningLock = new();

    public event Action<string>? SourceDied;
    public event Action<string, string>? DriveFailed;
    public event Action<JournalWarning>? JournalWarningDetected;
    public Task Started => _started.Task;
    public int DiagnosticSubscribers => (DriveFailed?.GetInvocationList().Length ?? 0)
        + (JournalWarningDetected?.GetInvocationList().Length ?? 0)
        + (CapacityWarningsChanged?.GetInvocationList().Length ?? 0);
    public Dictionary<string, string> ArmErrors { get; } = [];
    public List<JournalWarning> ArmWarnings { get; } = [];
    // What the source holds now; newer than ArmWarnings once a state change landed after the arm.
    public List<JournalWarning> CurrentWarnings { get; } = [];
    public Barrier? HandoffBarrier { get; set; }

    IReadOnlyList<JournalWarning> IVolumeChangeDiagnostics.CurrentJournalWarnings
    {
        get
        {
            HandoffBarrier?.SignalAndWait(TestContext.CurrentContext.CancellationToken);
            lock (_warningLock)
            {
                return (JournalWarning[])[.. CurrentWarnings];
            }
        }
    }
    public Action? Arming { get; set; }

    readonly List<CapacityWarning> _capacityWarnings = [];
    readonly Lock _capacityLock = new();
    event Action? CapacityWarningsChanged;

    event Action? IVolumeChangeDiagnostics.CapacityWarningsChanged
    {
        add => CapacityWarningsChanged += value;
        remove => CapacityWarningsChanged -= value;
    }

    IReadOnlyList<CapacityWarning> IVolumeChangeDiagnostics.CurrentCapacityWarnings
    {
        get
        {
            lock (_capacityLock)
            {
                return (CapacityWarning[])[.. _capacityWarnings];
            }
        }
    }

    /// <summary>Replaces the drives' capacity warnings, as the real source does on a fault, an arm or a rescan.</summary>
    public void SetCapacityWarnings(params CapacityWarning[] warnings)
    {
        lock (_capacityLock)
        {
            _capacityWarnings.Clear();
            _capacityWarnings.AddRange(warnings);
        }
        CapacityWarningsChanged?.Invoke();
    }

    /// <summary>Refuses each requested volume whose directory is gone, with the text FanotifyVolumeChangeSource gives it.</summary>
    public bool ReportMissingDirectories { get; set; }

    public IReadOnlyCollection<string> ArmedVolumes { get; private set; } = [];

    public Task<VolumeArmResult> ArmAndCatchUpAsync(IReadOnlyCollection<string> volumes, CancellationToken ct)
    {
        ArmedVolumes = [.. volumes];
        Arming?.Invoke();
        if (ReportMissingDirectories)
        {
            foreach (var volume in volumes.Where(volume => !Directory.Exists(volume)))
            {
                ArmErrors[volume] = $"Directory does not exist: {volume}";
            }
        }

        return Task.FromResult(new VolumeArmResult(ArmErrors, ArmWarnings));
    }

    public async IAsyncEnumerable<VolumeChangeBatch> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        _started.TrySetResult();
        await foreach (var batch in _batches.Reader.ReadAllAsync(ct))
        {
            yield return batch;
        }
    }

    public void FailDrive(string drive, string message) => DriveFailed?.Invoke(drive, message);
    public void RaiseJournalWarning(JournalWarning warning)
    {
        lock (_warningLock)
        {
            CurrentWarnings.RemoveAll(w => string.Equals(w.DriveLetter, warning.DriveLetter, StringComparison.OrdinalIgnoreCase));
            CurrentWarnings.Add(warning);
            HandoffBarrier?.SignalAndWait(TestContext.CurrentContext.CancellationToken);
            JournalWarningDetected?.Invoke(warning);
        }
    }
    public void KillSource(string message) => SourceDied?.Invoke(message);
    public void Publish(VolumeChangeBatch batch) => Assert.That(_batches.Writer.TryWrite(batch), Is.True);
    public void Complete() => _batches.Writer.TryComplete();
    public void Fail(Exception exception) => _batches.Writer.TryComplete(exception);
    public Exception? DisposeFailure { get; set; }
    public ValueTask DisposeAsync()
    {
        Complete();
        return DisposeFailure is { } failure ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
    }
}
