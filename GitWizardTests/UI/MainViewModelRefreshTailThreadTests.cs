using GitWizard;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

namespace GitWizardTests;

// Covers RepositoryListViewModel.cs (ApplyFilterAndGrouping thread ownership of AllRepositories and PendingGroups).
// RefreshAsync's ConfigureAwait(false) tail reaches ApplyFilterAndGrouping on a pool thread while
// the UI thread owns the plain collections the rebuild enumerates and clears (issue 773).
[NonParallelizable]
public class MainViewModelRefreshTailThreadTests
{
    [SetUp]
    public void SetUp() => GitWizardLog.SilentMode = true;

    static GitWizardRepository Repo(string workingDirectory) => new(workingDirectory);

    // Parks the UI thread until released, so work posted meanwhile is observably not yet run.
    static (Task Parked, ManualResetEventSlim Release) ParkUiThread(ThreadedUiDispatcher dispatcher)
    {
        var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() =>
        {
            entered.SetResult();
            release.Wait();
        });
        return (entered.Task, release);
    }

    [Test]
    public async Task ApplyFilterAndGrouping_ReachedOffUiThread_DoesNotRebuildUntilTheUiThreadRunsIt()
    {
        using var dispatcher = new ThreadedUiDispatcher();
        var vm = TestViewModels.Create(dispatcher: dispatcher);
        RepositoryNodeViewModel? node = null;
        var header = RepositoryNodeViewModel.CreateGroupHeader("group");
        await dispatcher.InvokeAsync(() =>
        {
            vm.RepositoryList.AddRepository(Repo("C:/repos/one"), streaming: false);
            node = vm.RepositoryList.AllRepositories.Single();
            node.AddParentHeader(header);
        });

        var (parked, release) = ParkUiThread(dispatcher);
        await parked;

        await Task.Run(() => vm.RepositoryList.ApplyFilterAndGrouping());

        // The rebuild clears every node's parent headers; with the UI thread parked it must not
        // have run on the calling pool thread.
        var parentHeadersBeforeUiThreadRan = node!.ParentHeaders.Count;
        release.Set();
        await dispatcher.InvokeAsync(() => { });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parentHeadersBeforeUiThreadRan, Is.EqualTo(1),
                "The rebuild must not touch AllRepositories off the UI thread.");
            Assert.That(node.ParentHeaders, Is.Empty, "The rebuild must still run once the UI thread is free.");
        }
    }

    [Test]
    public async Task ApplyFilterAndGrouping_AfterQueuedLiveAdd_RebuildSeesTheAddedNode()
    {
        using var dispatcher = new ThreadedUiDispatcher();
        var vm = TestViewModels.Create(dispatcher: dispatcher);
        var (parked, release) = ParkUiThread(dispatcher);
        await parked;

        // A Live arrival queued after the refresh drain wait and before the tail's rebuild.
        dispatcher.Post(() => vm.RepositoryList.AddRepository(Repo("C:/repos/live"), streaming: true));
        await Task.Run(() => vm.RepositoryList.ApplyFilterAndGrouping());

        release.Set();
        await dispatcher.InvokeAsync(() => { });

        var visiblePaths = await Task.Run(() => vm.RepositoryList.Repositories.Select(row => row.WorkingDirectory).ToList());
        Assert.That(visiblePaths, Is.EqualTo(["C:/repos/live"]),
            "A node added before the rebuild runs must survive the swap.");
    }
}
