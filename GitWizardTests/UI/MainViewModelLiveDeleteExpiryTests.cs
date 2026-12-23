using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;

namespace GitWizardTests.UI;

// Delete correlation window expiry and delete/create ordering, split from MainViewModelLiveEventTests
// to keep each fixture under 500 lines.
[NonParallelizable]
public class MainViewModelLiveDeleteExpiryTests : MainViewModelLiveEventFixture
{
    [Test]
    public async Task ApplyLiveEvent_ExpiryAfterStop_Issue411_RetainsNode()
    {
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(Repo("/a"), streaming: false);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/a", RepositoryChangeKind.Deleted));
        dispatcher.Drain();
        clock.Timer!.Fire();
        await dispatcher.WhenQueuedAsync(1);
        var expire = dispatcher.TakeNext();
        await viewModel.LiveWatch.ToggleLiveAsync();

        expire();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task ApplyLiveEvent_ExpiryAfterStopAndRestart_Issue411_RetainsNode()
    {
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(Repo("/a"), streaming: false);
        viewModel.LiveWatch.IsElevated = () => false;
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(new ScriptedVolumeChangeSource { KeepWatching = true }, request, cancellationToken);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/a", RepositoryChangeKind.Deleted));
        dispatcher.Drain();
        clock.Timer!.Fire();
        await dispatcher.WhenQueuedAsync(1);
        var expire = dispatcher.TakeNext();
        await viewModel.LiveWatch.ToggleLiveAsync();
        var running = viewModel.LiveWatch.ToggleLiveAsync();
        try
        {
            await dispatcher.DrainUntilAsync(() => viewModel.LiveWatch.IsLive);

            expire();

            Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(1));
        }
        finally
        {
            await viewModel.LiveWatch.ToggleLiveAsync();
            await running;
        }
    }

    [Test]
    public async Task ApplyLiveEvent_SourceDeathWithPendingDelete_Issue411_LaterSameRemoteCreateRetainsOldRow()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        var refreshed = new GitWizardRepository(fixture.Path);
        refreshed.Refresh();
        var remoteUrl = refreshed.RemoteUrls.Single();
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.RepositoryList.AddRepository(Repo("/old", remoteUrl), streaming: false);
        var firstSource = new DiagnosticVolumeChangeSource();
        var secondSource = new DiagnosticVolumeChangeSource();
        var sources = new Queue<DiagnosticVolumeChangeSource>([firstSource, secondSource]);
        viewModel.LiveWatch.IsElevated = () => false;
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(sources.Dequeue(), request, cancellationToken);

        var firstRun = viewModel.LiveWatch.ToggleLiveAsync();
        await firstSource.Started;
        dispatcher.Drain();
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/old", RepositoryChangeKind.Deleted));
        dispatcher.Drain();
        clock.Timer!.Fire();
        await dispatcher.WhenQueuedAsync(1);
        var expire = dispatcher.TakeNext();
        firstSource.KillSource("watch source died");
        await firstRun;
        dispatcher.Drain();
        expire();
        Assert.That(viewModel.LiveWatch.IsLive, Is.False, "Precondition: source death ended the run.");

        // The old path was recreated while monitoring was off, so startup reconciliation retains it.
        var secondRun = viewModel.LiveWatch.ToggleLiveAsync();
        try
        {
            await secondSource.Started;
            await dispatcher.DrainUntilAsync(() => viewModel.LiveWatch.IsLive);

            await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Created));
            dispatcher.Drain();

            var paths = viewModel.RepositoryList.Repositories.Select(node => node.WorkingDirectory).ToList();
            Assert.That(paths, Is.EquivalentTo(["/old", fixture.Path]),
                "A pending delete from a terminated run must not correlate a later creation and remove the healthy old row.");
        }
        finally
        {
            await viewModel.LiveWatch.ToggleLiveAsync();
            await secondRun;
        }
    }

    [Test]
    public async Task ApplyLiveEvent_OldPostedExpiryAfterNewerDelete_Issue411_RetainsNewPendingNode()
    {
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(Repo("/a"), streaming: false);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/a", RepositoryChangeKind.Deleted));
        dispatcher.Drain();
        clock.Timer!.Fire();
        await dispatcher.WhenQueuedAsync(1);
        var expireOlder = dispatcher.TakeNext();
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/a", RepositoryChangeKind.Deleted));
        dispatcher.Drain();

        expireOlder();

        Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(1),
            "An already-posted expiry must not consume a newer deletion's pending entry.");
        clock.Timer!.Fire();
        await dispatcher.WhenQueuedAsync(1);
        dispatcher.Drain();
        Assert.That(viewModel.RepositoryList.Repositories, Is.Empty,
            "The newer deletion must retain its own ordinary expiry.");
    }

    [Test]
    public async Task ApplyLiveEvent_DeletedUncorrelated_RemovesNodeAfterCorrelationWindow()
    {
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(Repo("/a"), streaming: false);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/a", RepositoryChangeKind.Deleted));
        dispatcher.Drain();

        // Buffered, not removed immediately - a matching Created could still turn this into a rename.
        Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(1));

        clock.Timer!.Fire();
        await dispatcher.WhenQueuedAsync(1);
        dispatcher.Drain();
        Assert.That(viewModel.RepositoryList.Repositories, Is.Empty);
    }

    [Test]
    public async Task ApplyLiveEvent_Deleted_SecondDeleteOverwritesAndCancelsPreviousExpiry()
    {
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(Repo("/a"), streaming: false);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/a", RepositoryChangeKind.Deleted));
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/a", RepositoryChangeKind.Deleted));
        dispatcher.Drain();

        Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(1));
        clock.Timer!.Fire();
        await dispatcher.WhenQueuedAsync(1);
        dispatcher.Drain();
        Assert.That(viewModel.RepositoryList.Repositories, Is.Empty);
    }

    [Test]
    public async Task ApplyLiveEvent_DeletedThenCreatedSamePath_CancelsExpiryAndRetainsNode()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(new GitWizardRepository(fixture.Path), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo("/marker"), streaming: false);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Deleted));
        dispatcher.Drain();
        // Keep the recreated path's own deletion timer: the clock's Timer property is overwritten by the
        // marker's timer below, so only this reference can show that Created cancelled the first delete.
        var repositoryDeletionTimer = clock.Timer!;
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Created));
        dispatcher.Drain();
        await repositoryDeletionTimer.Disposed;
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/marker", RepositoryChangeKind.Deleted));
        dispatcher.Drain();
        var markerDeletionTimer = clock.Timer!;

        Assert.That(markerDeletionTimer, Is.Not.SameAs(repositoryDeletionTimer));

        // A cancelled timer must not run its expiry callback.
        repositoryDeletionTimer.Fire();
        Assert.That(dispatcher.QueuedCount, Is.Zero);

        // The expiry callback is queued on the dispatcher and runs only inside Drain on this thread, so the
        // collection is never read while a thread-pool timer continuation writes it (issue 583).
        markerDeletionTimer.Fire();
        await dispatcher.WhenQueuedAsync(1);
        dispatcher.Drain();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(1));
            Assert.That(viewModel.RepositoryList.Repositories.Single().WorkingDirectory, Is.EqualTo(fixture.Path));
        }
    }

    [Test]
    public async Task ApplyLiveEvent_DeletedThenCreatedThenDeletedSamePath_RemovesNode()
    {
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(Repo("/a"), streaming: false);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/a", RepositoryChangeKind.Deleted));
        var createdTask = viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/a", RepositoryChangeKind.Created));
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/a", RepositoryChangeKind.Deleted));
        await createdTask;

        dispatcher.Drain();
        clock.Timer!.Fire();
        await dispatcher.DrainUntilAsync(() => viewModel.RepositoryList.Repositories.Count == 0);

        Assert.That(viewModel.RepositoryList.Repositories, Is.Empty);
    }

    [Test]
    public async Task ApplyLiveEvent_DeletedThenCreatedThenDeletedSamePath_OnDiskRepository_RemovesNode()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(new GitWizardRepository(fixture.Path), streaming: false);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Deleted));
        var createdTask = viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Created));
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Deleted));
        await createdTask;
        dispatcher.Drain();

        clock.Timer!.Fire();
        await dispatcher.WhenQueuedAsync(1);
        dispatcher.Drain();
        Assert.That(viewModel.RepositoryList.Repositories, Is.Empty);
    }

    [Test]
    public async Task ApplyLiveEvent_CreatedApplicationAfterNewerDeleteExpires_DoesNotRestoreNode()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(Repo(fixture.Path), streaming: false);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Deleted));
        dispatcher.Drain();
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Created));
        // Hold the final UI application, the same boundary reached by a slow refresh.
        var applyCreated = dispatcher.TakeNext();
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Deleted));
        dispatcher.Drain();
        clock.Timer!.Fire();
        await dispatcher.DrainUntilAsync(() => viewModel.RepositoryList.Repositories.Count == 0);

        applyCreated();
        Assert.That(viewModel.RepositoryList.Repositories, Is.Empty);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Created));
        dispatcher.Drain();
        Assert.That(viewModel.RepositoryList.Repositories.Single().WorkingDirectory, Is.EqualTo(fixture.Path),
            "A later genuine recreation must still be accepted.");
    }

    [Test]
    public async Task ApplyLiveEvent_OlderCreatedApplication_DoesNotReplaceNewerCreation()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var dispatcher = new QueuedUiDispatcher();
        var viewModel = TestViewModels.Create(dispatcher: dispatcher);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Created));
        var applyOlderCreation = dispatcher.TakeNext();
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Created));

        applyOlderCreation();
        Assert.That(viewModel.RepositoryList.Repositories, Is.Empty);
        dispatcher.Drain();
        Assert.That(viewModel.RepositoryList.Repositories.Single().WorkingDirectory, Is.EqualTo(fixture.Path));
    }
}
