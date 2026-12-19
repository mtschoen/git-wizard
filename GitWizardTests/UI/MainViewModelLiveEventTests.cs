using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

namespace GitWizardTests.UI;

// Live watch tests are split by concern because the combined fixture exceeds 500 lines.
// Covers LiveWatchViewModel.cs (ApplyLiveEventAsync), RepositoryListViewModel.Rows.cs, RepositoryListViewModel.Groups.cs, and RepositoryListViewModel.CachedRows.cs.
[NonParallelizable]
public class MainViewModelLiveEventTests
{
    static MainViewModel NewViewModel(TimeProvider? timeProvider = null)
    {
        var viewModel = TestViewModels.Create(timeProvider: timeProvider);
        viewModel.LiveWatch.IsLive = true;
        return viewModel;
    }

    static GitWizardRepository Repo(string workingDirectory, params string[] remotes)
    {
        var repository = new GitWizardRepository(workingDirectory);
        repository.RefreshRemoteUrls(remotes);
        return repository;
    }

    [Test]
    public async Task ApplyLiveEvent_Changed_RefreshesAndUpdatesTargetNode()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(repository, streaming: false);

        Assert.That(viewModel.RepositoryList.Repositories.Single().DisplayText, Does.Not.Contain("*"));

        fixture.AddUntrackedFile("untracked.txt");
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Changed));

        var node = viewModel.RepositoryList.Repositories.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Repository.HasPendingChanges, Is.True);
            Assert.That(node.DisplayText, Does.Contain("*"));
        }
    }

    [TestCase(true, 1, 0, TestName = "ApplyLiveEvent_Changed_GroupedWithStatusFilter_DirtyTargetCleanedLeavesGroup_Issue724")]
    [TestCase(false, 0, 1, TestName = "ApplyLiveEvent_Changed_GroupedWithStatusFilter_CleanTargetDirtiedEntersGroup_Issue724")]
    public async Task ApplyLiveEvent_Changed_GroupedWithStatusFilter_ReconcilesMembership(
        bool startsDirty, int initialOccurrences, int settledOccurrences)
    {
        using var targetFixture = TempRepoFixture.CreateWithInitialCommit();
        using var siblingFixture = TempRepoFixture.CreateWithInitialCommit();
        siblingFixture.AddUntrackedFile("sibling.txt");
        if (startsDirty)
        {
            targetFixture.AddUntrackedFile("untracked.txt");
        }

        var targetRepository = new GitWizardRepository(targetFixture.Path);
        targetRepository.Refresh();
        var siblingRepository = new GitWizardRepository(siblingFixture.Path);
        siblingRepository.Refresh();

        await using var viewModel = TestViewModels.Create();
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.ToggleGroupMode(GroupMode.Drive);
        viewModel.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        viewModel.RepositoryList.AddRepository(siblingRepository, streaming: false);
        viewModel.RepositoryList.AddRepository(targetRepository, streaming: false);
        viewModel.RepositoryList.UpdateCompletedRepository(siblingRepository, streaming: false);
        viewModel.RepositoryList.UpdateCompletedRepository(targetRepository, streaming: false);

        var header = viewModel.RepositoryList.Repositories.Single(row => row.IsGroupHeader);
        viewModel.RepositoryList.ToggleGroupExpand(header);
        var trackedNode = viewModel.RepositoryList.RepositoryMap[targetFixture.Path];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(header.Children.Count(row => ReferenceEquals(row, trackedNode)), Is.EqualTo(initialOccurrences));
            Assert.That(viewModel.RepositoryList.Repositories.Skip(1).Count(row => ReferenceEquals(row, trackedNode)),
                Is.EqualTo(initialOccurrences));
        }

        if (startsDirty)
        {
            File.Delete(Path.Combine(targetFixture.Path, "untracked.txt"));
        }
        else
        {
            targetFixture.AddUntrackedFile("untracked.txt");
        }

        await viewModel.LiveWatch.ApplyLiveEventAsync(
            new RepositoryChangeEvent(targetFixture.Path, RepositoryChangeKind.Changed));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.RepositoryMap[targetFixture.Path], Is.SameAs(trackedNode));
            Assert.That(trackedNode.Status, Is.EqualTo(RefreshStatus.Success));
            Assert.That(trackedNode.Repository.HasPendingChanges, Is.EqualTo(!startsDirty));
            Assert.That(header.Children.Count(row => ReferenceEquals(row, trackedNode)), Is.EqualTo(settledOccurrences));
            Assert.That(viewModel.RepositoryList.Repositories.Skip(1).Count(row => ReferenceEquals(row, trackedNode)),
                Is.EqualTo(settledOccurrences));
        }
    }

    [Test]
    public async Task ApplyLiveEvent_Changed_UnknownRepoRoot_NoOp()
    {
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo("/a"), streaming: false);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/unknown", RepositoryChangeKind.Changed));
        Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ApplyLiveEvent_Created_AddsNewRepositoryNode(bool streaming)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        await using var viewModel = TestViewModels.Create(timeProvider: new ControlledDelayClock());
        var laterPath = fixture.Path + "-zulu";
        viewModel.RepositoryList.AddRepository(Repo(laterPath), streaming: false);
        viewModel.Refresh.IsRefreshing = streaming;
        viewModel.Refresh.IsScanning = true;
        var inserts = new PositionalInsertRecorder(viewModel.RepositoryList.Repositories);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Created));

        var expectedPaths = streaming
            ? new[] { laterPath, fixture.Path }
            : new[] { fixture.Path, laterPath };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.Repositories.Select(node => node.WorkingDirectory), Is.EqualTo(expectedPaths));
            Assert.That(inserts.Count, Is.EqualTo(streaming ? 0 : 1));
            Assert.That(viewModel.Refresh.IsScanning, Is.True);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ApplyLiveEvent_Created_RowLeavesRefreshingStatus(bool matchesSearch)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddUntrackedFile("untracked.txt");
        await using var viewModel = TestViewModels.Create(timeProvider: new ControlledDelayClock());
        viewModel.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        viewModel.RepositoryList.SetSearchText(matchesSearch ? Path.GetFileName(fixture.Path) : "nonmatching-search-token");

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Created));

        var node = viewModel.RepositoryList.RepositoryMap[fixture.Path];
        string[] expectedPaths = matchesSearch ? [fixture.Path] : [];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Status, Is.EqualTo(RefreshStatus.Success));
            Assert.That(viewModel.RepositoryList.Repositories.Select(row => row.WorkingDirectory),
                Is.EqualTo(expectedPaths));
        }
    }

    [Test]
    public async Task ApplyLiveEvent_Created_VanishedRepo_IsDroppedQuietly()
    {
        var viewModel = NewViewModel();
        using var missing = new TempDirectory("gw-vanished-", create: false);
        var vanished = missing.Path;

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(vanished, RepositoryChangeKind.Created));


        Assert.That(viewModel.RepositoryList.Repositories, Is.Empty);
    }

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
    public async Task ApplyLiveEvent_Deleted_Issue736_DriveAndPendingChanges_RemovesEmptyGroup()
    {
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(new GitWizardRepository("/repos/clean"), streaming: false);
        viewModel.RepositoryList.AddRepository(
            new GitWizardRepository("/repos/dirty") { HasPendingChanges = true }, streaming: false);
        viewModel.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        viewModel.RepositoryList.ToggleGroupMode(GroupMode.Drive);

        var boundRepositories = viewModel.RepositoryList.Repositories;
        var header = boundRepositories.Single(node => node.IsGroupHeader);
        viewModel.RepositoryList.ToggleGroupExpand(header);

        await viewModel.LiveWatch.ApplyLiveEventAsync(
            new RepositoryChangeEvent("/repos/dirty", RepositoryChangeKind.Deleted));
        dispatcher.Drain();
        Assert.That(boundRepositories.Any(node => node.WorkingDirectory == "/repos/dirty"), Is.True,
            "Deletion stays buffered until the rename-correlation window expires.");

        clock.Timer!.Fire();
        await dispatcher.WhenQueuedAsync(1);
        dispatcher.Drain();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.Repositories, Is.SameAs(boundRepositories));
            Assert.That(boundRepositories, Is.Empty);
            Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey("/repos/dirty"), Is.False);
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("1 repositories in 0 groups"));
        }
    }

    [Test]
    public async Task ApplyLiveEvent_Deleted_Issue736_RemoteUrl_UnpublishesSingletonKeepsExpandedPeerAndRePromotes()
    {
        const string firstRemote = "https://github.com/org/first.git";
        const string secondRemote = "https://github.com/org/second.git";
        var dispatcher = new QueuedUiDispatcher();
        var clock = new ControlledDelayClock();
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(Repo("/repos/alpha-deleted", firstRemote), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo("/repos/beta-survivor", firstRemote, secondRemote), streaming: false);
        viewModel.RepositoryList.AddRepository(Repo("/repos/gamma-peer", secondRemote), streaming: false);
        viewModel.RepositoryList.ToggleGroupMode(GroupMode.RemoteUrl);

        var boundRepositories = viewModel.RepositoryList.Repositories;
        var firstHeader = boundRepositories.Single(node => node.IsGroupHeader && node.GroupKey == "github.com/org/first");
        var secondHeader = boundRepositories.Single(node => node.IsGroupHeader && node.GroupKey == "github.com/org/second");
        viewModel.RepositoryList.ToggleGroupExpand(firstHeader);
        viewModel.RepositoryList.ToggleGroupExpand(secondHeader);
        var survivorNode = viewModel.RepositoryList.RepositoryMap["/repos/beta-survivor"];
        var peerNode = viewModel.RepositoryList.RepositoryMap["/repos/gamma-peer"];

        await viewModel.LiveWatch.ApplyLiveEventAsync(
            new RepositoryChangeEvent("/repos/alpha-deleted", RepositoryChangeKind.Deleted));
        dispatcher.Drain();
        Assert.That(boundRepositories.Any(node => node.WorkingDirectory == "/repos/alpha-deleted"), Is.True);

        clock.Timer!.Fire();
        await dispatcher.WhenQueuedAsync(1);
        dispatcher.Drain();

        RepositoryNodeViewModel[] expectedAfterDelete = [secondHeader, survivorNode, peerNode];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.Repositories, Is.SameAs(boundRepositories));
            Assert.That(boundRepositories[0], Is.SameAs(secondHeader));
            Assert.That(secondHeader.IsExpanded, Is.True);
            Assert.That(boundRepositories, Is.EqualTo(expectedAfterDelete));
            Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey("/repos/alpha-deleted"), Is.False);
            Assert.That(viewModel.RepositoryList.AllRepositories.Any(node => node.WorkingDirectory == "/repos/alpha-deleted"), Is.False);
            Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey("/repos/beta-survivor"), Is.True);
            Assert.That(viewModel.RepositoryList.AllRepositories, Does.Contain(survivorNode));
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("2 repositories in 1 groups"));
        }

        viewModel.RepositoryList.AddRepository(Repo("/repos/delta-clone", firstRemote), streaming: false);
        var promotedHeader = boundRepositories.Single(node => node.IsGroupHeader && node.GroupKey == "github.com/org/first");
        Assert.That(promotedHeader.IsExpanded, Is.False);
        viewModel.RepositoryList.ToggleGroupExpand(promotedHeader);

        var newCloneNode = viewModel.RepositoryList.RepositoryMap["/repos/delta-clone"];
        RepositoryNodeViewModel[] expectedPromotedChildren = [survivorNode, newCloneNode];
        RepositoryNodeViewModel[] expectedFinalRows = [secondHeader, survivorNode, peerNode, promotedHeader, survivorNode, newCloneNode];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(promotedHeader.Children, Is.EqualTo(expectedPromotedChildren));
            Assert.That(boundRepositories, Is.EqualTo(expectedFinalRows));
        }
    }

    [Test]
    public async Task ApplyLiveEvent_Deleted_UnknownRepoRoot_NoOp()
    {
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo("/a"), streaming: false);

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/unknown", RepositoryChangeKind.Deleted));
        Assert.That(viewModel.RepositoryList.Repositories, Has.Count.EqualTo(1));
    }

    [TestCase(GroupMode.None)]
    [TestCase(GroupMode.Drive)]
    [TestCase(GroupMode.RemoteUrl)]
    public async Task ApplyLiveEvent_DeletedThenCreatedWithMatchingRemote_CorrelatesAsRename(GroupMode groupMode)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        var refreshed = new GitWizardRepository(fixture.Path);
        refreshed.Refresh();
        var remoteUrl = refreshed.RemoteUrls.Single();
        var parentDirectory = Path.GetDirectoryName(fixture.Path)!;
        var oldPath = Path.Combine(parentDirectory, "00-old-" + Path.GetFileName(fixture.Path));
        var peerPath = Path.Combine(parentDirectory, "zz-peer-" + Path.GetFileName(fixture.Path));

        // The controlled clock never fires the 300 ms expiry window, so the Created event always lands
        // while the old row is still pending, whatever the repository refresh's speed.
        var clock = new ControlledDelayClock();
        var viewModel = NewViewModel(clock);
        viewModel.RepositoryList.AddRepository(Repo(oldPath, remoteUrl), streaming: false);
        if (groupMode == GroupMode.RemoteUrl)
        {
            viewModel.RepositoryList.AddRepository(Repo(peerPath, remoteUrl), streaming: false);
        }

        RepositoryNodeViewModel? expandedHeader = null;
        if (groupMode != GroupMode.None)
        {
            viewModel.RepositoryList.ToggleGroupMode(groupMode);
            expandedHeader = viewModel.RepositoryList.Repositories.Single(node => node.IsGroupHeader);
            viewModel.RepositoryList.ToggleGroupExpand(expandedHeader);
        }

        var boundRepositories = viewModel.RepositoryList.Repositories;

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(oldPath, RepositoryChangeKind.Deleted));
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Created));

        var createdNode = viewModel.RepositoryList.RepositoryMap[fixture.Path];
        RepositoryNodeViewModel[] expectedRepositoryNodes = groupMode == GroupMode.RemoteUrl
            ? [createdNode, viewModel.RepositoryList.RepositoryMap[peerPath]]
            : [createdNode];
        var expectedVisibleRows = expandedHeader is null
            ? expectedRepositoryNodes
            : [expandedHeader, .. expectedRepositoryNodes];
        IReadOnlyList<RepositoryNodeViewModel> actualGroupChildren = expandedHeader is null
            ? expectedRepositoryNodes
            : expandedHeader.Children;
        var expectedHeaderText = groupMode == GroupMode.None
            ? "GitWizard"
            : $"{expectedRepositoryNodes.Length} repositories in 1 groups";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.Repositories, Is.SameAs(boundRepositories));
            Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey(oldPath), Is.False);
            Assert.That(viewModel.RepositoryList.AllRepositories, Is.EquivalentTo(expectedRepositoryNodes));
            Assert.That(expandedHeader?.IsExpanded ?? true, Is.True);
            Assert.That(actualGroupChildren, Is.EqualTo(expectedRepositoryNodes));
            Assert.That(boundRepositories, Is.EqualTo(expectedVisibleRows));
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo(expectedHeaderText));
            Assert.That(createdNode.Status, Is.EqualTo(RefreshStatus.Success));
        }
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

    [Test]
    public async Task ApplyLiveEvent_Changed_ConcurrentEvents_HandledCleanly()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();
        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(repository, streaming: false);

        fixture.AddUntrackedFile("untracked.txt");
        var event1 = viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Changed));
        var event2 = viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Changed));
        await Task.WhenAll(event1, event2);

        var node = viewModel.RepositoryList.Repositories.Single();
        Assert.That(node.Repository.HasPendingChanges, Is.True);
    }

    [Test]
    [Platform("Linux")]
    public async Task ApplyLiveEvent_Changed_RefreshesCaseDistinctPosixRepositoryWhileSiblingIsInFlight_Issue1104()
    {
        using var parent = new TempDirectory();
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var upperPath = Path.Combine(parent.Path, "Repo");
        var lowerPath = Path.Combine(parent.Path, "repo");
        LibGit2Sharp.Repository.Init(upperPath);
        Directory.Move(fixture.Path, lowerPath);
        await File.WriteAllTextAsync(Path.Combine(lowerPath, "untracked.txt"), "pending");

        using var releaseRefresh = new ManualResetEventSlim();
        var clock = new ParkedRefreshClock(releaseRefresh);
        var upperRepository = new GitWizardRepository(upperPath) { RefreshClock = clock };
        var lowerRepository = new GitWizardRepository(lowerPath);
        await using var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(upperRepository, streaming: false);
        viewModel.RepositoryList.AddRepository(lowerRepository, streaming: false);

        var upperRefresh = viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(upperPath, RepositoryChangeKind.Changed));
        try
        {
            await clock.Entered;
            await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(lowerPath, RepositoryChangeKind.Changed));
            Assert.That(viewModel.RepositoryList.RepositoryMap[lowerPath].DisplayText, Does.Contain("*"));
        }
        finally
        {
            releaseRefresh.Set();
            await upperRefresh;
        }
    }

    sealed class ParkedRefreshClock(ManualResetEventSlim release) : TimeProvider
    {
        readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public override DateTimeOffset GetUtcNow() => FixedTime.Offset;

        public override long GetTimestamp()
        {
            _entered.TrySetResult();
            release.Wait();
            return 0;
        }
    }

    [Test]
    public async Task ApplyLiveEvent_Renamed_IsNoOp()
    {
        var viewModel = NewViewModel();

        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent("/a", RepositoryChangeKind.Renamed, "/b"));
        Assert.That(viewModel.RepositoryList.Repositories, Is.Empty);
    }
}
