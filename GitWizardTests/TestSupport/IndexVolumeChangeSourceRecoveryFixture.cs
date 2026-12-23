using GitWizard.Watch;
using MFTLib.Index;

namespace GitWizardTests.TestSupport;

// Recovery-rescan gating shared by the IndexVolumeChangeSource recovery fixtures.
public abstract class IndexVolumeChangeSourceRecoveryFixture
{
    private protected static Task HoldRecoveryScan(PackedIndexFixture files, Task release)
    {
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        files.BeforeProduceAsync = (_, token) =>
        {
            scanStarted.TrySetResult();
            return release.WaitAsync(token);
        };
        return scanStarted.Task;
    }

    private protected static async Task WaitForRecoveredWorkAsync(IndexVolumeChangeSource source, FileIndex index)
    {
        using var signals = new WatchSignals(source, [index]);
        await signals.WhenAsync(() => index.Status.Watch.State == WatchState.CaughtUp &&
            source.Readiness.TryGet("X", out var status) &&
            (status.State == VolumeWatchState.Excluded || status.WatchStateVersion == index.Status.Watch.StateVersion));
        await source.WaitForCatchUpWorkForTestAsync();
    }
}
