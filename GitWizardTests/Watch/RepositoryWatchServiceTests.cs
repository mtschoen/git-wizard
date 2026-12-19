using System.Reflection;
using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using static GitWizardTests.TestSupport.WatchEventDrain;

namespace GitWizardTests.Watch;

// Watch tests are split by concern because the combined fixture exceeds 500 lines.
// Covers RepositoryWatchService (core event loop, batching, and debounce).
[TestFixture]
public class RepositoryWatchServiceTests
{
    [Test]
    public async Task RunAsync_StartupBatches_DeliveredInOrderBeforeLiveBatches()
    {
        // Batches buffered while discovery armed and reconciled membership are classified first,
        // in journal order, through the same path as live batches.
        var startupBatches = new[]
        {
            new VolumeChangeBatch("C", [new VolumeChangeEntry(@"C:\repo\a\buffered.txt", VolumeEntryKind.Modified)])
        };
        var source = new ScriptedVolumeChangeSource([
            new VolumeChangeBatch("C", [new VolumeChangeEntry(@"C:\repo\b\live.txt", VolumeEntryKind.Modified)])
        ]);
        var request = new DiscoveryRequest(
            new GitWizardConfiguration(), DiscoveryPurpose.Watch, false, false, []);
        await using var startup = await FakeLiveStartup.FromSourceArmedAsync(
            source, request, CancellationToken.None,
            inventoryPaths: [@"C:\repo\a", @"C:\repo\b"],
            startupBatches: startupBatches);
        var service = new RepositoryWatchService(startup, debounce: TimeSpan.Zero);
        var events = new List<RepositoryChangeEvent>();
        using var cancellation = new CancellationTokenSource();
        await foreach (var changeEvent in service.RunAsync(cancellation.Token))
        {
            events.Add(changeEvent);
        }

        Assert.That(events, Is.EqualTo([
                new RepositoryChangeEvent(@"C:\repo\a", RepositoryChangeKind.Changed),
                new RepositoryChangeEvent(@"C:\repo\b", RepositoryChangeKind.Changed)
            ]));
    }

    [Test]
    public async Task ModifiedUnderTrackedRoot_CoalescesToSingleChanged()
    {
        var batch = new VolumeChangeBatch("C", [
                new VolumeChangeEntry(@"C:\repo\a\one.txt", VolumeEntryKind.Modified),
                new VolumeChangeEntry(@"C:\repo\a\two.txt", VolumeEntryKind.Modified),
            ]);
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource([batch]),
            trackedRoots: [@"C:\repo\a"],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events[0], Is.EqualTo(new RepositoryChangeEvent(@"C:\repo\a", RepositoryChangeKind.Changed)));
    }

    [Test]
    public async Task FileCreatedUnderTrackedRoot_EmitsChanged()
    {
        var batch = new VolumeChangeBatch("C", [
                new VolumeChangeEntry(@"C:\repo\a\test.txt", VolumeEntryKind.Created),
            ]);
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource([batch]),
            trackedRoots: [@"C:\repo\a"],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Is.EqualTo([
                new RepositoryChangeEvent(@"C:\repo\a", RepositoryChangeKind.Changed),
            ]));
    }

    [Test]
    public async Task DotGitCreatedUnderSearchRoot_EmitsCreated()
    {
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource(
                [ new VolumeChangeBatch("C",
                [
                    new VolumeChangeEntry(@"C:\repo\newrepo\.git", VolumeEntryKind.Created)
                    ]) ]),
            trackedRoots: [],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Does.Contain(
            new RepositoryChangeEvent(@"C:\repo\newrepo", RepositoryChangeKind.Created)));
    }

    [Test]
    public async Task TrackedRootDotGitDeleted_EmitsDeleted()
    {
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource(
                [ new VolumeChangeBatch("C",
                [
                    new VolumeChangeEntry(@"C:\repo\gone\.git", VolumeEntryKind.Deleted)
                    ]) ]),
            trackedRoots: [@"C:\repo\gone"],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Does.Contain(
            new RepositoryChangeEvent(@"C:\repo\gone", RepositoryChangeKind.Deleted)));
    }

    [Test]
    public async Task NoDebounceSpecified_UsesDefaultAndCompletesOnEmptyStream()
    {
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource([]),
            trackedRoots: [],
            searchRoots: []);


        var events = await DrainAsync(svc);

        Assert.That(events, Is.Empty);
    }

    [Test]
    public async Task TrackedRootWithNoSearchRootsOnVolume_StillClassifiesChanges()
    {
        var batch = new VolumeChangeBatch("C", [
                new VolumeChangeEntry(@"C:\repo\a\file.txt", VolumeEntryKind.Modified)
            ]);
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource([batch]),
            trackedRoots: [@"C:\repo\a"],
            searchRoots: [],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events[0], Is.EqualTo(new RepositoryChangeEvent(@"C:\repo\a", RepositoryChangeKind.Changed)));
    }

    [Test]
    public async Task ContinuousUnrelatedDriveActivity_DoesNotStarveRelevantChange()
    {
        // One relevant change, then unrelated drive activity throughout the window. A global
        // idle-based debounce would restart its window on every batch and never flush; the fixed
        // relevant-change window starts once and expires on schedule.
        var token = TestContext.CurrentContext.CancellationToken;
        var clock = new TimerSignalingClock();
        var source = new PacedVolumeChangeSource();
        var svc = new RepositoryWatchService(
            source,
            trackedRoots: [@"C:\repo\a"],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(20))
        {
            DebounceClock = clock
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var enumerator = svc.RunAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        var nextEvent = enumerator.MoveNextAsync().AsTask();
        var noise = new VolumeChangeBatch("C",
            [new VolumeChangeEntry(@"C:\unrelated\noise.tmp", VolumeEntryKind.Modified)]);

        await source.Batches.WriteAsync(new VolumeChangeBatch("C",
            [new VolumeChangeEntry(@"C:\repo\a\test.txt", VolumeEntryKind.Created)]), token);
        _ = await source.NextConsumedAsync(token);
        var window = await clock.NextTimerAsync(token);
        for (var step = 0; step < 4; step++)
        {
            await source.Batches.WriteAsync(noise, token);
            _ = await source.NextConsumedAsync(token);
            clock.Advance(window / 4);
        }

        // Checked before awaiting the event: a restarted window never flushes, so awaiting first
        // would leave a regression to the test host's hang bound.
        Assert.That(clock.CreatedTimerCount, Is.EqualTo(1), "Unrelated batches restarted the debounce window.");
        var hasEvent = await nextEvent;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasEvent, Is.True);
            Assert.That(enumerator.Current, Is.EqualTo(new RepositoryChangeEvent(@"C:\repo\a", RepositoryChangeKind.Changed)));
        }
        await cts.CancelAsync();
    }

    [Test]
    public async Task ReadyBacklog_DoesNotPostponeExpiredDebounceWindow()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var clock = new TimerSignalingClock();
        var batch1 = new VolumeChangeBatch("C",
            [new VolumeChangeEntry(@"C:\repo\a\one.txt", VolumeEntryKind.Modified)]);
        var batch2 = new VolumeChangeBatch("C",
            [new VolumeChangeEntry(@"C:\repo\a\two.txt", VolumeEntryKind.Modified)]);
        var backlogBatch = new VolumeChangeBatch("C",
            [new VolumeChangeEntry(@"C:\repo\b\backlog.txt", VolumeEntryKind.Modified)]);
        var noiseBatch = new VolumeChangeBatch("C",
            [new VolumeChangeEntry(@"C:\unrelated\noise.tmp", VolumeEntryKind.Modified)]);
        var source = new ReadyBacklogVolumeChangeSource(clock, batch1, batch2, backlogBatch, noiseBatch);
        var svc = new RepositoryWatchService(
            source,
            trackedRoots: [@"C:\repo\a", @"C:\repo\b"],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(20))
        {
            DebounceClock = clock
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var enumerator = svc.RunAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        var nextEvent = enumerator.MoveNextAsync().AsTask();

        // Batch 1 arms the first debounce window; Batch 2 advances the clock inside MoveNextAsync
        // for Batch 3 so both the expired timer and the ready backlog batch are already completed
        // before PumpLoopAsync reaches Task.WhenAny.
        var firstWindow = await clock.NextTimerAsync(token);
        source.ReleaseBatch2(firstWindow);
        await source.BacklogApplied;

        // With timer priority, Window 1 flushes only repo a before Batch 3 starts Window 2.
        // Without it, Batch 3 is folded into Window 1 and no second timer is created.
        Assert.That(clock.CreatedTimerCount, Is.EqualTo(2),
            "The pump folded the ready backlog into the expired debounce window instead of flushing first.");
        var secondWindow = await clock.NextTimerAsync(token);
        var hasFirstEvent = await nextEvent;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasFirstEvent, Is.True, "The expired debounce window did not flush.");
            Assert.That(enumerator.Current, Is.EqualTo(
                new RepositoryChangeEvent(@"C:\repo\a", RepositoryChangeKind.Changed)));
        }

        var secondEvent = enumerator.MoveNextAsync().AsTask();
        Assert.That(secondEvent.IsCompleted, Is.False,
            "The backlog batch flushed before its own debounce window expired.");
        clock.Advance(secondWindow);
        var hasSecondEvent = await secondEvent;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasSecondEvent, Is.True, "The second debounce window did not flush.");
            Assert.That(enumerator.Current, Is.EqualTo(
                new RepositoryChangeEvent(@"C:\repo\b", RepositoryChangeKind.Changed)));
        }
        await cts.CancelAsync();
    }

    [Test]
    public async Task BatchesAcrossDebounceWindow_EmitSeparateChangedEvents()
    {
        var batches = new[]
        {
                (Batch: new VolumeChangeBatch("C", [
                    new VolumeChangeEntry(@"C:\repo\a\one.txt", VolumeEntryKind.Modified)
                ]), EventCount: 1),
                (Batch: new VolumeChangeBatch("C", [
                    new VolumeChangeEntry(@"C:\repo\a\two.txt", VolumeEntryKind.Modified)
                ]), EventCount: 1),
            };
        var clock = new TimerSignalingClock();
        var source = new PacedVolumeChangeSource();
        var svc = new RepositoryWatchService(
            source,
            trackedRoots: [@"C:\repo\a"],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(10))
        {
            DebounceClock = clock
        };

        var token = TestContext.CurrentContext.CancellationToken;
        var events = await source.DeliverEachInItsOwnWindowAsync(
            clock, svc.RunAsync(token), batches, token);

        Assert.That(events, Has.Count.EqualTo(2));
        Assert.That(events, Has.All.EqualTo(new RepositoryChangeEvent(@"C:\repo\a", RepositoryChangeKind.Changed)));
    }

    [Test]
    public async Task RepeatedDebounceWindows_DoNotAccumulateCancellationRegistrations()
    {
        const int windowCount = 8;
        var registrationCounts = new List<int>();
        var clock = new TimerSignalingClock();
        var source = new PacedVolumeChangeSource(token =>
            registrationCounts.Add(CountActiveCancellationRegistrations(token)));
        var service = new RepositoryWatchService(
            source, trackedRoots: [@"C:\repo\a"], searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(10))
        {
            DebounceClock = clock
        };
        var batch = new VolumeChangeBatch("C", [
            new VolumeChangeEntry(@"C:\repo\a\file.txt", VolumeEntryKind.Modified)
        ]);

        var token = TestContext.CurrentContext.CancellationToken;
        await source.DeliverEachInItsOwnWindowAsync(
            clock, service.RunAsync(token), Enumerable.Repeat((batch, 1), windowCount), token);

        await TestContext.Out.WriteLineAsync(
            $"Active cancellation registrations by window: {string.Join(", ", registrationCounts)}");
        Assert.That(registrationCounts, Is.EqualTo(Enumerable.Repeat(registrationCounts[0], windowCount)),
            "Active cancellation registrations grew across windows on the same watch run.");
    }

    // Sample on the pump thread, after it applies a batch and before it registers the next
    // source read or debounce timer. The runtime's active list is what roots abandoned waits.
    static int CountActiveCancellationRegistrations(CancellationToken token)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var source = typeof(CancellationToken).GetField("_source", fields)!.GetValue(token);
        var registrations = typeof(CancellationTokenSource).GetField("_registrations", fields)!.GetValue(source);
        var callback = registrations?.GetType().GetField("Callbacks", fields)!.GetValue(registrations);
        var count = 0;
        while (callback is not null)
        {
            count++;
            callback = callback.GetType().GetField("Next", fields)!.GetValue(callback);
        }
        return count;
    }

    // IVolumeChangeSource preserves ordered batches. FileIndex owns replay and live changes;
    // starting its pump is not a startup catch-up fence (MFTLib#139).
    // The service classifies an initial replay batch exactly as it does a later live batch.
    [Test]
    public async Task CatchUpStyleLeadingBatch_ClassifiesTheSameAsLiveBatch()
    {
        var catchUpStyleBatch = new VolumeChangeBatch("C", [
                new VolumeChangeEntry(@"C:\repo\a\during-cold-scan.txt", VolumeEntryKind.Modified)
            ]);
        var liveBatch = new VolumeChangeBatch("C", [
                new VolumeChangeEntry(@"C:\repo\b\newrepo\.git", VolumeEntryKind.Created)
            ]);
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource(
                [catchUpStyleBatch, liveBatch]),
            trackedRoots: [@"C:\repo\a"],
            searchRoots: [@"C:\repo\b"],
        debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Does.Contain(
            new RepositoryChangeEvent(@"C:\repo\a", RepositoryChangeKind.Changed)));
        Assert.That(events, Does.Contain(
            new RepositoryChangeEvent(@"C:\repo\b\newrepo", RepositoryChangeKind.Created)));
    }

    sealed class ReadyBacklogVolumeChangeSource(
        TimerSignalingClock clock,
        VolumeChangeBatch batch1,
        VolumeChangeBatch batch2,
        VolumeChangeBatch backlogBatch,
        VolumeChangeBatch noiseBatch) : IVolumeChangeSource
    {
        readonly TimerSignalingClock _clock = clock;
        readonly VolumeChangeBatch _batch1 = batch1;
        readonly VolumeChangeBatch _batch2 = batch2;
        readonly VolumeChangeBatch _backlogBatch = backlogBatch;
        readonly VolumeChangeBatch _noiseBatch = noiseBatch;
        readonly TaskCompletionSource<TimeSpan> _releaseBatch2 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _backlogApplied = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task BacklogApplied => _backlogApplied.Task;

        public void ReleaseBatch2(TimeSpan firstWindow) => _releaseBatch2.TrySetResult(firstWindow);

        // Explicit, empty-bodied implementation: this double never dies, so it never raises the
        // event, but a plain field-like `event` declaration that's never invoked triggers CS0067.
        event Action<string>? IVolumeChangeSource.SourceDied
        {
            add { }
            remove { }
        }

        public Task<VolumeArmResult> ArmAndCatchUpAsync(
            IReadOnlyCollection<string> volumes, CancellationToken ct) =>
            Task.FromResult(new VolumeArmResult(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []));

        public IAsyncEnumerable<VolumeChangeBatch> WatchAsync(CancellationToken ct) =>
            new WatchEnumerable(this, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        sealed class WatchEnumerable(ReadyBacklogVolumeChangeSource owner, CancellationToken ct)
            : IAsyncEnumerable<VolumeChangeBatch>
        {
            public IAsyncEnumerator<VolumeChangeBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
                new WatchEnumerator(owner, ct);
        }

        sealed class WatchEnumerator(ReadyBacklogVolumeChangeSource owner, CancellationToken ct)
            : IAsyncEnumerator<VolumeChangeBatch>
        {
            int _step;
            TimeSpan _firstWindow;

            public VolumeChangeBatch Current { get; private set; } = null!;

            public ValueTask<bool> MoveNextAsync()
            {
                ct.ThrowIfCancellationRequested();
                switch (_step++)
                {
                    case 0:
                        Current = owner._batch1;
                        return new ValueTask<bool>(true);
                    case 1:
                        return WaitForBatch2Async();
                    case 2:
                        owner._clock.Advance(_firstWindow);
                        Current = owner._backlogBatch;
                        return new ValueTask<bool>(true);
                    case 3:
                        Current = owner._noiseBatch;
                        return new ValueTask<bool>(true);
                    default:
                        owner._backlogApplied.TrySetResult();
                        return WaitUntilCancelledAsync();
                }
            }

            async ValueTask<bool> WaitForBatch2Async()
            {
                _firstWindow = await owner._releaseBatch2.Task.WaitAsync(ct).ConfigureAwait(false);
                Current = owner._batch2;
                return true;
            }

            ValueTask<bool> WaitUntilCancelledAsync() =>
                new(new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
                    .Task.WaitAsync(ct));

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
