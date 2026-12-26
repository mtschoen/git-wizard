using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;

namespace GitWizardTests.UI;

// Covers LiveWatchViewModel.cs: a Changed event that arrives while the same root is refreshing.
[NonParallelizable]
public class MainViewModelLiveRefreshFollowUpTests : MainViewModelLiveEventFixture
{
    // The phase right after pending-changes status in an ordinary checkout, so a change made while
    // the refresh is parked here is one that refresh can no longer see.
    const int PhaseAfterStatus = 5;

    [Test]
    public async Task ApplyLiveEvent_Changed_DuringRefresh_RunsExactlyOneMoreRefresh_Issue1288()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var parked = new ParkedRefresh(fixture.Path);
        await using var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(parked.Repository, streaming: false);
        var change = new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Changed);

        var refresh = viewModel.LiveWatch.ApplyLiveEventAsync(change);
        await parked.Entered;
        fixture.AddUntrackedFile("untracked.txt");
        await viewModel.LiveWatch.ApplyLiveEventAsync(change);
        await viewModel.LiveWatch.ApplyLiveEventAsync(change);
        await viewModel.LiveWatch.ApplyLiveEventAsync(change);
        parked.Release();
        await refresh;

        var node = viewModel.RepositoryList.Repositories.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parked.RefreshCount, Is.EqualTo(2));
            Assert.That(node.Repository.HasPendingChanges, Is.True);
            Assert.That(node.DisplayText, Does.Contain("*"));
        }

        // The root is released afterwards: a later change refreshes it again.
        await viewModel.LiveWatch.ApplyLiveEventAsync(change);
        Assert.That(parked.RefreshCount, Is.EqualTo(3));
    }

    [TestCase(true, TestName = "ApplyLiveEvent_Changed_DuringRefresh_LiveStopped_NoFollowUp_Issue1288")]
    [TestCase(false, TestName = "ApplyLiveEvent_Changed_DuringRefresh_RowRemoved_NoFollowUp_Issue1288")]
    public async Task ApplyLiveEvent_Changed_DuringRefresh_NoFollowUp(bool stopLive)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var parked = new ParkedRefresh(fixture.Path);
        await using var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(parked.Repository, streaming: false);
        var change = new RepositoryChangeEvent(fixture.Path, RepositoryChangeKind.Changed);

        var refresh = viewModel.LiveWatch.ApplyLiveEventAsync(change);
        await parked.Entered;
        await viewModel.LiveWatch.ApplyLiveEventAsync(change);
        if (stopLive)
        {
            viewModel.LiveWatch.IsLive = false;
        }
        else
        {
            viewModel.RepositoryList.RemoveRepositoryPathFromUi(fixture.Path);
        }

        parked.Release();
        await refresh;

        Assert.That(parked.RefreshCount, Is.EqualTo(1));
    }

    /// <summary>Holds the first refresh of a repository after its status step and counts refreshes.</summary>
    sealed class ParkedRefresh : IDisposable
    {
        readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly ManualResetEventSlim _release = new();
        int _refreshCount;

        public ParkedRefresh(string path)
        {
            Repository = new GitWizardRepository(path) { PhaseObserverForTesting = OnPhase };
        }

        public GitWizardRepository Repository { get; }

        public Task Entered => _entered.Task;

        public int RefreshCount => Volatile.Read(ref _refreshCount);

        public void Release() => _release.Set();

        public void Dispose() => _release.Dispose();

        void OnPhase(int phase)
        {
            if (phase == 0)
            {
                Interlocked.Increment(ref _refreshCount);
            }
            else if (phase == PhaseAfterStatus && RefreshCount == 1)
            {
                _entered.TrySetResult();
                _release.Wait();
            }
        }
    }
}
