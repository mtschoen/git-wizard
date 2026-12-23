using GitWizard.Watch;
using GitWizardTests.TestSupport;

namespace GitWizardTests.UI;

// Controller tests exercise the desktop watch lifecycle, respawn harness, and background loop synchronization.
[TestFixture]
public class LiveWatchControllerTests : LiveWatchControllerFixture
{
    [Test]
    public async Task DriveFailureDoesNotRespawnController()
    {
        var sourceReady = new TaskCompletionSource<DiagnosticVolumeChangeSource>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var creations = 0;
        var stopped = new List<string>();
        var changed = new TaskCompletionSource<RepositoryChangeEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = NewController(() =>
        {
            creations++;
            var source = new DiagnosticVolumeChangeSource();
            sourceReady.TrySetResult(source);
            return source;
        },
            [@"X:\repo", @"Y:\repo"], [], change => changed.TrySetResult(change), stopped.Add, () => true);
        var errorUpdates = new List<IReadOnlyDictionary<string, string>>();
        controller.ScanErrorsChanged += () => errorUpdates.Add(controller.ScanErrors);
        using var cancellation = new CancellationTokenSource();
        var running = controller.StartAsync(cancellation.Token);
        RepositoryWatchService service;
        try
        {
            var source = await sourceReady.Task.WaitAsync(cancellation.Token);
            await source.Started;
            service = WatchSubscriptionProbe.Service(controller);
            Assert.That(WatchSubscriptionProbe.ScanErrorsSubscribers(service), Is.EqualTo(1));
            source.FailDrive("X", "watch failed");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(controller.ScanErrors, Does.ContainKey("X").WithValue("watch failed"));
                Assert.That(errorUpdates[^1], Does.ContainKey("X").WithValue("watch failed"));
            }
            source.Publish(new VolumeChangeBatch("Y",
                [new VolumeChangeEntry(@"Y:\repo\file", VolumeEntryKind.Modified)]));
            using (Assert.EnterMultipleScope())
            {
                Assert.That((await changed.Task.WaitAsync(cancellation.Token)).RepoRoot, Is.EqualTo(@"Y:\repo"));
                Assert.That(creations, Is.EqualTo(1));
                Assert.That(stopped, Is.Empty);
                Assert.That(running.IsCompleted, Is.False);
            }
        }
        finally
        {
            try
            {
                await controller.StopAsync();
            }
            finally
            {
                await running;
            }
        }
        var completedSource = await sourceReady.Task;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(completedSource.DiagnosticSubscribers, Is.Zero);
            Assert.That(WatchSubscriptionProbe.ScanErrorsSubscribers(service), Is.Zero,
                "The controller must detach from the service after shutdown.");
        }
    }

    [Test]
    public async Task SourceDies_ElevatedCancelledDuringRespawnBackoff_StopsWithoutRespawning()
    {
        using var cts = new CancellationTokenSource();
        var source = new ScriptedVolumeChangeSource
        {
            KeepWatching = true,
            ReplayDeathToLateSubscribers = true,
            OnDispose = cts.Cancel
        };
        var sourceFactoryCallCount = 0;
        var stoppedReasons = new List<string>();
        var controller = NewController(
            () =>
            {
                sourceFactoryCallCount++;
                return source;
            },
            trackedRoots: [],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: stoppedReasons.Add,
            isElevated: () => true);

        var startTask = controller.StartAsync(cts.Token);
        await source.Armed;
        source.KillSource("volume unmounted");
        await startTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sourceFactoryCallCount, Is.EqualTo(1));
            Assert.That(stoppedReasons, Is.Empty);
        }
    }

    [Test]
    public async Task SourceDies_NotElevated_CallsOnStoppedOnceWithNoRespawn()
    {
        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var sourceFactoryCallCount = 0;
        var stoppedReasons = new AwaitableLog<string>();
        var controller = NewController(
            Factory,
            trackedRoots: [],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: stoppedReasons.Add,
            isElevated: () => false);

        using var cts = new CancellationTokenSource();
        var startTask = controller.StartAsync(cts.Token);

        await source.Armed;
        source.KillSource("volume unmounted");

        await stoppedReasons.WhenAsync(_ => true);
        await startTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sourceFactoryCallCount, Is.EqualTo(1));
            Assert.That(stoppedReasons.ToList(), Is.EqualTo(["volume unmounted"]));
        }
        return;

        IVolumeChangeSource Factory()
        {
            sourceFactoryCallCount++;
            return source;
        }
    }

    [Test]
    public async Task SourceDies_Elevated_RespawnsWithoutCallingOnStopped()
    {
        var firstSource = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var secondSource = new ScriptedVolumeChangeSource([]);
        var sources = new Queue<IVolumeChangeSource>([firstSource, secondSource]);
        var sourceFactoryCallCount = 0;
        var respawned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppedReasons = new List<string>();
        var controller = NewController(
            Factory,
            trackedRoots: [],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: stoppedReasons.Add,
            isElevated: () => true);

        using var cts = new CancellationTokenSource();
        var startTask = controller.StartAsync(cts.Token);

        await firstSource.Armed;
        firstSource.KillSource("driver hiccup");

        await respawned.Task;
        await cts.CancelAsync();
        await startTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sourceFactoryCallCount, Is.EqualTo(2));
            Assert.That(stoppedReasons, Is.Empty);
            Assert.That(firstSource.DisposeCount, Is.EqualTo(1),
                "the dead source must be disposed before the elevated respawn");
        }
        return;

        IVolumeChangeSource Factory()
        {
            if (++sourceFactoryCallCount >= 2)
            {
                respawned.TrySetResult();
            }
            return sources.Dequeue();
        }
    }

    [Test]
    public async Task SourceDies_Elevated_RespawnsOnlyAfterTheBackoffElapsesOnTheInjectedClock()
    {
        var clock = new TimerSignalingClock();
        var firstSource = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var secondSource = new ScriptedVolumeChangeSource([]);
        var sources = new Queue<IVolumeChangeSource>([firstSource, secondSource]);
        var sourceFactoryCallCount = 0;
        var respawned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = NewController(
            Factory,
            trackedRoots: [],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: _ => { },
            isElevated: () => true,
            timeProvider: clock);
        var cancellationToken = TestContext.CurrentContext.CancellationToken;

        using var cts = new CancellationTokenSource();
        var startTask = controller.StartAsync(cts.Token);
        await firstSource.Armed;
        firstSource.KillSource("driver hiccup");

        var backoff = await clock.NextTimerAsync(cancellationToken);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(backoff, Is.EqualTo(TimeSpan.FromMilliseconds(250)));
            Assert.That(sourceFactoryCallCount, Is.EqualTo(1), "No respawn may start while the backoff is pending.");
        }

        clock.Advance(TimeSpan.FromMilliseconds(249));
        Assert.That(respawned.Task.IsCompleted, Is.False);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await respawned.Task;
        await cts.CancelAsync();
        await startTask;
        Assert.That(sourceFactoryCallCount, Is.EqualTo(2));
        return;

        IVolumeChangeSource Factory()
        {
            if (++sourceFactoryCallCount >= 2)
            {
                respawned.TrySetResult();
            }
            return sources.Dequeue();
        }
    }

    [Test]
    public Task SourceDies_Elevated_ExceedsMaxRespawns_CallsOnStopped() =>
        VerifyRespawnLimitAsync();

    static async Task VerifyRespawnLimitAsync()
    {
        var sources = Enumerable.Range(0, 5)
            .Select(_ => new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true }).ToArray();
        var sourceFactoryCallCount = 0;
        var stoppedReasons = new List<string>();
        var controller = NewController(
            () => sources[sourceFactoryCallCount++],
            trackedRoots: [],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: stoppedReasons.Add,
            isElevated: () => true);

        using var cancellation = new CancellationTokenSource();
        var running = controller.StartAsync(cancellation.Token);
        try
        {
            for (var iteration = 0; iteration < 4; iteration++)
            {
                await sources[iteration].Armed.WaitAsync(cancellation.Token);
                sources[iteration].KillSource($"journal invalidated #{iteration + 1}");
            }
            await running.WaitAsync(cancellation.Token);

            // Plain sequential asserts, not Assert.Multiple: this scenario also runs as up
            // to four concurrent workers from RespawnLimit_Stress below, and NUnit's
            // AssertionScope stack backing Assert.Multiple is not safe under concurrent use
            // within a single test (nunit/nunit#4814, fixed upstream in 4.5.0 but not yet
            // picked up here) - it throws "the assertion scope was disposed out of order"
            // instead of reporting the scenario's own failure. Losing multi-assert
            // aggregation only means a failing run reports its first violated assertion
            // rather than every violated one.
            Assert.That(sourceFactoryCallCount, Is.EqualTo(4));
            var stoppedReasonSnapshot = stoppedReasons.ToArray();
            Assert.That(stoppedReasonSnapshot, Is.EqualTo(["journal invalidated #4"]));
            var disposeCounts = sources.Take(4).Select(source => source.DisposeCount).ToArray();
            Assert.That(disposeCounts, Is.EqualTo([1, 1, 1, 1]));
            var fifthSource = sources[4];
            Assert.That(fifthSource.IsArmed, Is.False);
            var fifthSourceDisposeCount = fifthSource.DisposeCount;
            Assert.That(fifthSourceDisposeCount, Is.Zero);
        }
        finally
        {
            await cancellation.CancelAsync();
            try
            {
                await controller.StopAsync();
            }
            finally
            {
                await running;
            }
        }
    }

    [Test, Explicit("Runs 200 respawn-limit scenarios with four concurrent workers.")]
    [Category("Stress")]
    public Task RespawnLimit_Stress() =>
        Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            for (var iteration = 0; iteration < 50; iteration++)
            {
                await VerifyRespawnLimitAsync();
            }
        })));

    [Test]
    public async Task StopAsync_DoesNotCallOnStoppedOrRespawn()
    {
        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var sourceFactoryCallCount = 0;
        var stoppedReasons = new List<string>();
        var controller = NewController(
            Factory,
            trackedRoots: [],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: stoppedReasons.Add,
            isElevated: () => true);

        using var cts = new CancellationTokenSource();
        var startTask = controller.StartAsync(cts.Token);

        await source.Armed;
        await controller.StopAsync();
        await startTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stoppedReasons, Is.Empty);
            Assert.That(sourceFactoryCallCount, Is.EqualTo(1));
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        }
        return;

        IVolumeChangeSource Factory()
        {
            sourceFactoryCallCount++;
            return source;
        }
    }

    // Critical 2 (TOCTOU): a StopAsync landing while an elevated respawn is mid-flight must win -
    // no new source may be spun up after stop, and StartAsync must complete. The first source's
    // DisposeAsync (which the respawn path awaits *before* re-checking the stop flag) is used as a
    // deterministic barrier: we park in it, request stop, then release - forcing the loop's
    // atomic top-of-iteration re-check to observe the stop before it can call the factory again.
    [Test]
    public async Task StopAsync_DuringElevatedRespawn_CreatesNoNewSourceAndCompletes()
    {
        var firstSource = new GatedDisposeKillableSource();
        var secondSource = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var sources = new Queue<IVolumeChangeSource>([firstSource, secondSource]);
        var sourceFactoryCallCount = 0;
        var stoppedReasons = new List<string>();
        var controller = NewController(
            Factory,
            trackedRoots: [],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: stoppedReasons.Add,
            isElevated: () => true);

        using var cts = new CancellationTokenSource();
        var startTask = controller.StartAsync(cts.Token);

        await firstSource.Armed;
        firstSource.KillSource("driver hiccup");

        await firstSource.DisposeStartedSignal;
        await controller.StopAsync();
        firstSource.ReleaseDispose();

        await startTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sourceFactoryCallCount, Is.EqualTo(1),
                    "no new source may be created after a stop that raced an elevated respawn");
            Assert.That(stoppedReasons, Is.Empty);
        }
        return;

        IVolumeChangeSource Factory()
        {
            sourceFactoryCallCount++;
            return sources.Dequeue();
        }
    }

    // Minor: StopAsync force-disposes the source without awaiting the in-flight run to unwind, so
    // it can stop a source whose WatchAsync ignores its CancellationToken and only surfaces via
    // DisposeAsync. Without that force-dispose this would hang until the test-host hang guard.
    [Test]
    public async Task StopAsync_UnblocksSourceThatIgnoresCancellation()
    {
        var source = new DisposeToUnblockSource();
        var controller = NewController(
            () => source,
            trackedRoots: [],
            searchRoots: [],
            onEvent: _ => { },
            onStopped: _ => { },
            isElevated: () => false);

        using var cts = new CancellationTokenSource();
        var startTask = controller.StartAsync(cts.Token);

        await source.Armed;
        await controller.StopAsync();
        await startTask;

        Assert.That(source.DisposeCount, Is.EqualTo(1));
    }
}
