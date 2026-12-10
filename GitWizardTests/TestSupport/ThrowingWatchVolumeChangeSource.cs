using GitWizard.Watch;

namespace GitWizardTests;

// Yields one batch, then faults once faultAfter completes, so a test orders the fault after the
// batch's events were handled.
sealed class ThrowingWatchVolumeChangeSource(VolumeChangeBatch firstBatch, string faultMessage, Task faultAfter)
    : IVolumeChangeSource
{
    public event Action<string>? SourceDied;

    public Task<VolumeArmResult> ArmAndCatchUpAsync(IReadOnlyCollection<string> volumes, CancellationToken ct) =>
        Task.FromResult(new VolumeArmResult(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []));

    public async IAsyncEnumerable<VolumeChangeBatch> WatchAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        yield return firstBatch;
        await faultAfter.WaitAsync(ct);
        throw new InvalidOperationException(faultMessage);
    }

    public void RaiseSourceDied(string reason) => SourceDied?.Invoke(reason);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
