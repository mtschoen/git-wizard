using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Watch.Linux;

// Helper death and its terminal readiness, split from ElevatedHelperVolumeChangeSourceTests to keep
// each fixture under 500 lines.
[TestFixture]
[NonParallelizable]
public class ElevatedHelperVolumeChangeSourceDeathTests : ElevatedHelperSourceFixture
{
    [Test]
    public async Task HelperTerminalReadinessThenDied_KeepsAnEarlierExclusionAndRaisesOneReadinessEvent()
    {
        await using var pipes = new HelperPipes();
        var deaths = new DeathLog();
        await using var source = await ArmWithOneRootExcludedAsync(pipes, deaths);
        var snapshots = new List<VolumeReadinessSnapshot>();
        source.ReadinessChanged += snapshots.Add;

        // The host sends its whole snapshot: the root excluded at arming keeps its reason beside the watched roots.
        await pipes.SendFrameAsync(new ReadinessFrame(
        [
            VolumeWatchStatus.Excluded("/x/Repos", VolumeBlockOrigin.Unknown, "fanotify poll failed."),
            VolumeWatchStatus.Excluded("/x/repos", VolumeBlockOrigin.Unknown, "mark failed at startup"),
            VolumeWatchStatus.Excluded("/y/other", VolumeBlockOrigin.Unknown, "fanotify poll failed.")
        ]));
        await pipes.SendFrameAsync(new DiedFrame("fanotify poll failed."));
        await pipes.ExitAsync(LinuxWatchHelperExitCodes.SourceEnded);
        await deaths.Died;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshots, Has.Count.EqualTo(1));
            Assert.That(source.Readiness.Volumes.Select(volume => (volume.Volume, volume.State, volume.ExclusionReason)), Is.EquivalentTo(
            [
                ("/x/Repos", VolumeWatchState.Excluded, "fanotify poll failed."),
                ("/x/repos", VolumeWatchState.Excluded, "mark failed at startup"),
                ("/y/other", VolumeWatchState.Excluded, "fanotify poll failed.")
            ]));
            Assert.That(deaths, Is.EqualTo(["fanotify poll failed."]));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task HelperDeathWithoutTerminalReadiness_ExcludesOnlyTheActiveRootsInOneReadinessEvent(bool diedFrame)
    {
        await using var pipes = new HelperPipes();
        var deaths = new DeathLog();
        await using var source = await ArmWithOneRootExcludedAsync(pipes, deaths);
        var snapshots = new List<VolumeReadinessSnapshot>();
        source.ReadinessChanged += snapshots.Add;

        if (diedFrame)
        {
            await pipes.SendFrameAsync(new DiedFrame("fanotify poll failed."));
        }

        await pipes.ExitAsync(diedFrame ? LinuxWatchHelperExitCodes.SourceEnded : 0);
        await deaths.Died;
        var reason = deaths.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshots, Has.Count.EqualTo(1));
            Assert.That(source.Readiness.Volumes.Select(volume => (volume.Volume, volume.State, volume.ExclusionReason)), Is.EquivalentTo(
            [
                ("/x/Repos", VolumeWatchState.Excluded, reason),
                ("/x/repos", VolumeWatchState.Excluded, "mark failed at startup"),
                ("/y/other", VolumeWatchState.Excluded, reason)
            ]));
        }
    }

    // The watch service detaches its death handler when enumeration ends, so the death must be
    // published before the batch stream is allowed to complete. A readiness subscriber that blocks
    // holds the death mid-publication, which makes the interleaving observable without timing.
    [TestCase(true)]
    [TestCase(false)]
    public async Task HelperDeath_IsPublishedBeforeTheBatchStreamEnds(bool diedFrame)
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes, readiness: VolumeWatchStatus.CaughtUp("/repos", VolumeBlockOrigin.Unknown));
        await arm;
        var sequence = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ReadinessChanged += _ =>
        {
            entered.TrySetResult();
            hold.Task.Wait();
            sequence.Enqueue("readiness");
        };
        source.SourceDied += reason => sequence.Enqueue($"died: {reason}");
        await using var enumerator = source.WatchAsync(CancellationToken.None).GetAsyncEnumerator();
        var pending = enumerator.MoveNextAsync().AsTask();
        var streamEnded = pending.ContinueWith(_ => sequence.Enqueue("stream ended"), TaskScheduler.Default);
        Assert.That(await pipes.ReadRequestAsync(), Is.TypeOf<WatchRequestFrame>());

        try
        {
            if (diedFrame)
            {
                await pipes.SendFrameAsync(new DiedFrame("fanotify poll failed."));
            }

            await pipes.ExitAsync(diedFrame ? LinuxWatchHelperExitCodes.SourceEnded : 0);
            await entered.Task;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pending.IsCompleted, Is.False, "The batch stream must not end while the death is still being published.");
                Assert.That(sequence, Is.Empty);
            }
        }
        finally
        {
            hold.TrySetResult();
        }

        Assert.That(await pending, Is.False);
        await streamEnded;
        var expectedReason = diedFrame ? "fanotify poll failed." : "The elevated Live helper ended unexpectedly (exit code 0).";
        Assert.That(sequence, Is.EqualTo(["readiness", $"died: {expectedReason}", "stream ended"]));
    }

    [Test]
    public async Task HelperDeath_RaisesSourceDiedOnce_AndReplaysItToLateSubscribers()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var deaths = new DeathLog();
        source.SourceDied += deaths.Record;
        var detached = new List<string>();
        source.SourceDied += detached.Add;
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes, readiness: VolumeWatchStatus.CaughtUp("/repos", VolumeBlockOrigin.Unknown));
        await arm;

        source.SourceDied -= detached.Add;
        await pipes.SendFrameAsync(new DiedFrame("fanotify event queue overflowed."));
        await pipes.ExitAsync(LinuxWatchHelperExitCodes.SourceEnded);
        await deaths.Died;
        var late = new List<string>();
        source.SourceDied += late.Add;
        var batches = new List<VolumeChangeBatch>();
        await foreach (var batch in source.WatchAsync(CancellationToken.None))
        {
            batches.Add(batch);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deaths, Is.EqualTo(["fanotify event queue overflowed."]));
            Assert.That(detached, Is.Empty);
            Assert.That(late, Is.EqualTo(["fanotify event queue overflowed."]));
            Assert.That(batches, Is.Empty, "A dead helper's watch ends instead of hanging.");
            Assert.That(source.Readiness.ExcludedVolumes.Single().ExclusionReason, Is.EqualTo("fanotify event queue overflowed."));
        }
    }

    [Test]
    public async Task OutputEndAfterHello_IsAnUnexpectedEnd()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var deaths = new DeathLog();
        source.SourceDied += deaths.Record;
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes);
        await arm;

        await pipes.ExitAsync(0);
        await deaths.Died;

        Assert.That(deaths, Is.EqualTo(["The elevated Live helper ended unexpectedly (exit code 0)."]));
    }
}
