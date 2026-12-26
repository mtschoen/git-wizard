using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests;

// Covers the discovery-walk progress of RefreshCoordinator.cs and RefreshCoordinator.Progress.cs.
[NonParallelizable]
public class MainViewModelDiscoveryProgressTests
{
    const string InitialText = "Getting GitWizardRepository Paths 0 / 1";
    static readonly TimeSpan BatchingWindow = TimeSpan.FromMilliseconds(250);

    [Test]
    public async Task HardRefresh_WhileDiscoveryWalks_KeepsScanningAndPublishesCoalescedProgress()
    {
        using var sandbox = new LocalFilesSandbox();
        var searchRoot = Directory.CreateDirectory(Path.Combine(sandbox.Path, "search")).FullName;
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        configuration.SearchPaths.Clear();
        configuration.SearchPaths.Add(searchRoot);
        var walking = new TaskCompletionSource<IProgress<IndexScanProgress>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishWalk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new QueuedUiDispatcher();
        var clock = new FakeTimeProvider(FixedTime.Offset);
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        var refresh = viewModel.Refresh;
        refresh.DiscoveryCoordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = false,
            CrawlRootAsync = async (request, root, _) =>
            {
                walking.TrySetResult(request.ScanProgress);
                await finishWalk.Task;
                return new RecursiveDiscovery([], [root], new Dictionary<string, string> { [root] = "unreadable" });
            },
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var refreshing = refresh.HardRefreshAsync();
        try
        {
            var progress = await walking.Task;
            dispatcher.Drain();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(refresh.IsScanning, Is.True, "The walk is the scan the indicator announces.");
                Assert.That(refresh.IsProgressVisible, Is.True);
                Assert.That(refresh.IsProgressIndeterminate, Is.True);
                Assert.That(refresh.ProgressText, Is.EqualTo(InitialText));
            }

            ReportDirectories(progress, searchRoot, 1, 10_000);
            Assert.That(dispatcher.QueuedCount, Is.Zero, "Samples wait for the batching window.");
            clock.Advance(BatchingWindow);
            Assert.That(dispatcher.QueuedCount, Is.EqualTo(1), "One window posts one drain for the whole burst.");
            dispatcher.Drain();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(refresh.ProgressText, Does.StartWith("Scanned 10,000 entries in 10,000 directories").And.EndsWith("directory-10000"));
                Assert.That(refresh.IsScanning, Is.True);
                Assert.That(refresh.IsProgressVisible, Is.True);
            }

            ReportDirectories(progress, searchRoot, 10_001, 10_005);
            clock.Advance(BatchingWindow);
            dispatcher.Drain();
            Assert.That(refresh.ProgressText, Does.StartWith("Scanned 10,005 entries in 10,005 directories"));
        }
        finally
        {
            finishWalk.TrySetResult();
            await refreshing;
        }

        dispatcher.Drain();
        clock.Advance(BatchingWindow);
        dispatcher.Drain();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refresh.IsScanning, Is.False);
            Assert.That(refresh.IsProgressVisible, Is.False);
            Assert.That(refresh.IsProgressIndeterminate, Is.False);
        }
    }

    [Test]
    public async Task FinishedWalk_KeepsItsLineUntilRepositoryProgressReplacesIt()
    {
        var dispatcher = new QueuedUiDispatcher();
        var clock = new FakeTimeProvider(FixedTime.Offset);
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, timeProvider: clock);
        var refresh = viewModel.Refresh;
        refresh.IsScanning = true;
        refresh.StartDiscoveryWalk("Getting GitWizardRepository Paths", 1);
        refresh.ReportDiscoveryProgress(new DiscoveryProgress(7, 4, "last"));
        refresh.UpdateProgress(1);
        clock.Advance(BatchingWindow);
        dispatcher.Drain();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refresh.IsProgressVisible, Is.True);
            Assert.That(refresh.IsProgressIndeterminate, Is.False);
            Assert.That(refresh.ProgressText, Is.EqualTo("Scanned 7 entries in 4 directories, latest: last"));
            Assert.That(refresh.IsScanning, Is.True);
        }

        refresh.StartProgress("Scanning repositories", 2);
        refresh.ReportDiscoveryProgress(new DiscoveryProgress(8, 5, "late"));
        dispatcher.Drain();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refresh.IsProgressVisible, Is.True);
            Assert.That(refresh.ProgressText, Is.EqualTo("Scanning repositories 0 / 2"));
            Assert.That(refresh.IsScanning, Is.False);
        }
    }

    static void ReportDirectories(IProgress<IndexScanProgress>? progress, string root, uint first, uint last)
    {
        for (var row = first; row <= last; row++)
        {
            progress?.Report(SyntheticNotifications.CreateIndexScanProgress(RootKey.FromDirectory(root),
                IndexScanPhase.Enumerating, row, currentDirectory: Path.Combine(root, $"directory-{row}")));
        }
    }
}
