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
}
