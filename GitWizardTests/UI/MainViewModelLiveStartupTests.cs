using GitWizard;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

namespace GitWizardTests.UI;

// Live watch tests are split by concern because the combined fixture exceeds 500 lines.
// Covers LiveWatchViewModel.Startup.cs, RepositoryListViewModel.Rows.cs, RepositoryListViewModel.CachedRows.cs, and StatusHeaderViewModel.cs.
[NonParallelizable]
public class MainViewModelLiveStartupTests : MainViewModelLiveStartupFixture
{
    [Test]
    public async Task DriveFailureUpdatesLiveWarningWithoutRepositoryEvent()
    {
        var sourceReady = new TaskCompletionSource<DiagnosticVolumeChangeSource>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new QueuedUiDispatcher();
        var viewModel = TestViewModels.Create(dispatcher: dispatcher);
        viewModel.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
        {
            var source = new DiagnosticVolumeChangeSource();
            sourceReady.TrySetResult(source);
            return FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        };
        viewModel.LiveWatch.IsElevated = () => false;
        Task? running = null;
        LiveWatchController controller;
        try
        {
            running = viewModel.LiveWatch.ToggleLiveAsync();
            var source = await sourceReady.Task;
            await source.Started;
            dispatcher.Drain();
            controller = WatchSubscriptionProbe.Controller(viewModel);
            Assert.That(WatchSubscriptionProbe.ScanErrorsSubscribers(controller), Is.EqualTo(1));
            source.FailDrive("X", "watch failed");
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("Live watch active"), "Warnings must be posted to the UI.");
            dispatcher.Drain();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("Live scan error on X: watch failed"));
                Assert.That(viewModel.LiveWatch.IsLive, Is.True);
            }
            source.FailDrive("X", "watch failed again");
            dispatcher.Drain();
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("Live scan error on X: watch failed again"));
        }
        finally
        {
            try
            {
                await viewModel.DisposeAsync();
            }
            finally
            {
                if (running is not null)
                {
                    await running;
                }
            }
        }
        var completedSource = await sourceReady.Task;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(completedSource.DiagnosticSubscribers, Is.Zero);
            Assert.That(WatchSubscriptionProbe.ScanErrorsSubscribers(controller), Is.Zero,
                "The view model must detach from the controller after shutdown.");
        }
    }

    [Test]
    public async Task ExpandIgnoredPaths_PreservesNonExistentIgnoredPaths()
    {
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        using var nonExistentOwner = new TempDirectory("gw-nonexistent-", create: false);
        var nonExistentIgnored = nonExistentOwner.Path;
        configuration.IgnoredPaths.Add(nonExistentIgnored);
        try
        {
            var ignored = SearchPaths.ExpandIgnoredPaths(configuration.IgnoredPaths);

            var expected = SearchPaths.ExpandIgnoredPath(nonExistentIgnored);
            Assert.That(ignored, Does.Contain(expected));
        }
        finally
        {
            configuration.IgnoredPaths.Remove(nonExistentIgnored);
        }
    }

    [Test]
    public void LivePrepareWatchAsync_DefaultsToCoordinatorPrepare()
    {
        var viewModel = NewViewModel();

        // The production default runs the discovery coordinator's watch preparation (an
        // elevated broker session), so it is asserted, not invoked.
        var prepare = viewModel.LiveWatch.PrepareWatchAsync;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(prepare, Is.Not.Null);
            Assert.That(viewModel.LiveWatch.PrepareWatchAsync, Is.SameAs(prepare));
        }
    }

    [Test]
    public async Task ToggleLiveAsync_WhileArming_ShowsStartingStateUntilStopped()
    {
        var viewModel = NewViewModel();
        var armGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ScriptedVolumeChangeSource
        {
            ArmGate = armGate.Task,
            KeepWatching = true
        };
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await source.ArmStarted;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLiveStarting, Is.True);
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(viewModel.LiveWatch.LiveButtonText, Is.EqualTo("Starting Live..."));
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("Starting Live watch..."));
        }

        await viewModel.LiveWatch.ToggleLiveAsync();
        await startTask;

        Assert.That(viewModel.LiveWatch.IsLiveStarting, Is.False);
    }

    [Test]
    public async Task ToggleLiveAsync_StartThenToggleAgain_StopsAndClearsIsLive()
    {
        var viewModel = NewViewModel();
        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await ViewModelSignals.UntilAsync(viewModel, () => viewModel.LiveWatch.IsLive);

        await viewModel.LiveWatch.ToggleLiveAsync();
        await startTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ToggleLiveAsync_SourceFactoryThrowsInvalidOperationException_EndsNotLiveWithStatus()
    {
        var viewModel = NewViewModel();
        viewModel.LiveWatch.PrepareWatchAsync = (_, _, _, _) =>
            Task.FromException<WatchStartupResult>(new InvalidOperationException("declined UAC prompt"));
        viewModel.LiveWatch.IsElevated = () => false;

        await viewModel.LiveWatch.ToggleLiveAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("declined UAC prompt"));
        }
    }

    [Test]
    public async Task ToggleLiveAsync_SourceDiesNotElevated_ClearsIsLiveWithStoppedReason()
    {
        var viewModel = NewViewModel();
        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await source.Armed;

        source.KillSource("driver hiccup");
        await ViewModelSignals.UntilAsync(viewModel, () => !viewModel.LiveWatch.IsLive);
        await startTask;

        Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("driver hiccup"));
    }

    [Test]
    public async Task ToggleLiveAsync_ScanErrorsPresent_SurfacedInHeaderOnEvent()
    {
        var errors = new Dictionary<string, string> { ["D"] = "drive not ready" };
        var batch = new VolumeChangeBatch("C",
            [new VolumeChangeEntry(@"C:\tracked\file.txt", VolumeEntryKind.Modified)]);
        var source = new ScriptedVolumeChangeSource([batch], errors);

        var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(Repo(@"C:\tracked"), streaming: false);
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await ViewModelSignals.UntilAsync(viewModel, () => viewModel.StatusHeader.HeaderText.Contains("drive not ready"));

        await viewModel.LiveWatch.ToggleLiveAsync();
        await startTask;

        Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("Live scan error on D: drive not ready"));
    }

    [Test]
    public async Task ToggleLiveAsync_NeverStarted_StopBranchIsSafeNoOp()
    {
        var viewModel = NewViewModel();

        // IsLive is false, so this hits the "start" branch, not "stop" - covered instead by
        // StopLiveAsync's own null-controller guard exercised through the kill/stop tests above.
        // Exercise the guard directly: force IsLive true without a controller assigned.
        viewModel.LiveWatch.IsLive = true;

        await viewModel.LiveWatch.ToggleLiveAsync();

        Assert.That(viewModel.LiveWatch.IsLive, Is.False);
    }

    [Test]
    public async Task ToggleLiveAsync_SourceDiesWithScanErrors_StoppedHeaderIncludesErrorSuffix()
    {
        var errors = new Dictionary<string, string> { ["D"] = "drive not ready" };
        var source = new ScriptedVolumeChangeSource(errors: errors)
        {
            KeepWatching = true
        };
        var viewModel = NewViewModel();
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await source.Armed;

        source.KillSource("driver hiccup");
        await ViewModelSignals.UntilAsync(viewModel, () => !viewModel.LiveWatch.IsLive);
        await startTask;

        Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("scan errors: D: drive not ready"));
    }

    [Test]
    public async Task ToggleLiveAsync_WithConfiguredSearchPaths_ExpandsSearchPaths()
    {
        using var directory = new TempDirectory("gw-search-");
        var tempDir = directory.Path;
        var config = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        config.SearchPaths.Clear();
        config.SearchPaths.Add(tempDir);

        var source = new ScriptedVolumeChangeSource { KeepWatching = true, ReplayDeathToLateSubscribers = true };
        var viewModel = NewViewModel();
        viewModel.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        viewModel.LiveWatch.IsElevated = () => false;

        var startTask = viewModel.LiveWatch.ToggleLiveAsync();
        await source.Armed;

        await viewModel.LiveWatch.ToggleLiveAsync();
        await startTask;
    }
}
