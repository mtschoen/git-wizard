using GitWizard;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests.UI;

// Covers the unelevated Linux Live path end to end below the pkexec process boundary: the real
// coordinator arms an ElevatedHelperVolumeChangeSource whose helper process is in-memory pipes.
[NonParallelizable]
public class MainViewModelLiveElevationTests
{
    readonly List<HelperPipes> _helpers = [];
    int _launches;

    [SetUp]
    public void SetUp() => _launches = 0;

    [TearDown]
    public async Task TearDown()
    {
        foreach (var helper in _helpers)
        {
            await helper.DisposeAsync();
        }

        _helpers.Clear();
    }

    LinuxWatchHelperProcess Launch(Action<HelperPipes> playHelper)
    {
        _launches++;
        var helper = new HelperPipes();
        _helpers.Add(helper);
        playHelper(helper);
        return helper.Process;
    }

    RepositoryDiscoveryCoordinator CreateCoordinator(Action<HelperPipes> playHelper) => new(new RepositoryDiscoveryDependencies
    {
        IsWindows = false,
        IsLinux = true,
        CrawlRootAsync = (_, _, _) => Task.FromResult(new RecursiveDiscovery([], [], new Dictionary<string, string>())),
        OpenIndexAsync = (_, _, _, _) => throw new PlatformNotSupportedException(),
        ReadListAsync = _ => Task.FromResult<string[]?>([]),
        WriteListAsync = (_, _) => Task.CompletedTask,
        CandidateExists = (_, _) => false,
        CreateLinuxSource = () => new ElevatedHelperVolumeChangeSource(
            LinuxWatchHelperLaunch.CreatePkexecStartInfo("/opt/git-wizard/GitWizardUI"),
            _ => Launch(playHelper), new FakeTimeProvider(), TestTimeouts.ShortHangGuard, _ => false)
    });

    static DiscoveryRequest WatchRequest(string root) =>
        new(new GitWizardConfiguration { SearchPaths = { root } }, DiscoveryPurpose.Watch, false, false, []);

    [Test]
    [Platform("Win,Linux")]
    [Category("OsSpecific")]
    public async Task DefaultWatchPreparation_WithAMissingSearchRoot_PreservesCachedMembership()
    {
        using var home = new LocalFilesSandbox();
        var missing = Path.Combine(home.Path, "missing");
        var cached = Path.Combine(home.Path, "previous-repository");
        await LocalFiles.SaveCachedRepositoryPathsAsync([cached]);

        var live = TestViewModels.Create().LiveWatch;
        await using var startup = await live.PrepareWatchAsync(WatchRequest(missing), null, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(startup.Inventory.Errors, Does.ContainKey(missing));
            Assert.That(startup.Source, Is.Null);
            Assert.That(await LocalFiles.GetCachedRepositoryPathsAsync(), Is.EqualTo([cached]));
        }
    }

    [Test]
    public async Task DeclinedAuthentication_LeavesLiveOffWithTheWordedMessage_AndPromptsOnce()
    {
        using var root = new TempDirectory("gw-live-elevation-");
        var rootPath = root.Path;
        var coordinator = CreateCoordinator(helper => _ = helper.ExitAsync(126));
        var viewModel = TestViewModels.Create();
        viewModel.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.RequiresElevation, 1);
        viewModel.LiveWatch.IsElevated = () => false;
        var prepareCalls = 0;
        viewModel.LiveWatch.PrepareWatchAsync = (_, prepared, progress, cancellationToken) =>
        {
            prepareCalls++;
            return coordinator.PrepareWatchAsync(WatchRequest(rootPath), prepared, progress, cancellationToken);
        };

        var couldNotStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.StatusHeader.PropertyChanged += (_, changed) =>
        {
            if (changed.PropertyName == nameof(StatusHeaderViewModel.HeaderText)
                && viewModel.StatusHeader.HeaderText.Contains("could not start"))
            {
                couldNotStart.TrySetResult();
            }
        };
        await viewModel.LiveWatch.ToggleLiveAsync();
        await couldNotStart.Task;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.StatusHeader.HeaderText,
                Is.EqualTo($"Live watch could not start: {ElevatedHelperVolumeChangeSource.AuthenticationCancelledMessage}"));
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(viewModel.LiveWatch.IsLiveStarting, Is.False);
            Assert.That(_launches, Is.EqualTo(1), "A declined prompt must not be followed by a second one.");
            Assert.That(prepareCalls, Is.EqualTo(1), "A declined prompt must not respawn the watch.");
        }
    }

    [Test]
    [Platform("Linux")]
    [Category("OsSpecific")]
    public async Task DeclinedAuthentication_WithRootsThatDifferOnlyInCase_IsUnusableAndNeverDiscovers()
    {
        using var parent = new TempDirectory("gw-live-elevation-case-");
        var upper = Path.Combine(parent.Path, "Repos");
        var lower = Path.Combine(parent.Path, "repos");
        Directory.CreateDirectory(upper);
        Directory.CreateDirectory(lower);
        var coordinator = CreateCoordinator(helper => _ = helper.ExitAsync(126));
        var phases = new List<WatchStartupPhase>();
        var request = new DiscoveryRequest(new GitWizardConfiguration { SearchPaths = { upper, lower } },
            DiscoveryPurpose.Watch, false, false, []);

        await using var startup = await coordinator.PrepareWatchAsync(request, null,
            new PhaseRecorder(phases), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(startup.ArmResult.Errors, Does.ContainKey(upper).And.ContainKey(lower));
            Assert.That(startup.Source, Is.Null);
            Assert.That(phases, Does.Not.Contain(WatchStartupPhase.Discovering));
        }
    }

    sealed class PhaseRecorder(List<WatchStartupPhase> phases) : IProgress<WatchStartupProgress>
    {
        public void Report(WatchStartupProgress value) => phases.Add(value.Phase);
    }

    [Test]
    public async Task StopWhilePromptIsOpen_ReplacesStartingHeaderWithStoppedStatus()
    {
        using var root = new TempDirectory("gw-live-elevation-");
        var rootPath = root.Path;
        var promptOpened = new TaskCompletionSource<HelperPipes>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = CreateCoordinator(promptOpened.SetResult);
        var viewModel = TestViewModels.Create();
        var live = viewModel.LiveWatch;
        live.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.RequiresElevation, 1);
        live.IsElevated = () => false;
        live.PrepareWatchAsync = (_, prepared, progress, cancellationToken) =>
            coordinator.PrepareWatchAsync(WatchRequest(rootPath), prepared, progress, cancellationToken);

        var starting = live.ToggleLiveAsync();
        var prompt = await promptOpened.Task;
        await live.ToggleLiveAsync();
        await starting;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(prompt.TerminateCount, Is.EqualTo(1));
            Assert.That(live.IsLiveStarting, Is.False);
            Assert.That(live.IsLive, Is.False);
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("Live watch stopped."));
        }
    }

    [Test]
    public async Task UnelevatedLinuxWatchStartup_ReportsTheElevationRequestBeforeDiscovery()
    {
        using var root = new TempDirectory("gw-live-elevation-");
        var coordinator = CreateCoordinator(helper => _ = PlayHelperAsync(helper));
        var phases = new List<WatchStartupPhase>();

        await using var startup = await coordinator.PrepareWatchAsync(WatchRequest(root.Path), null,
            new SynchronousProgress<WatchStartupProgress>(report => phases.Add(report.Phase)), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(phases, Is.EqualTo(
            [
                WatchStartupPhase.Opening, WatchStartupPhase.RequestingElevation, WatchStartupPhase.BrokerConnected,
                WatchStartupPhase.Discovering
            ]));
            Assert.That(_launches, Is.EqualTo(1));
        }

        static async Task PlayHelperAsync(HelperPipes helper)
        {
            await helper.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));
            var arm = (ArmRequestFrame)(await helper.ReadRequestAsync())!;
            await helper.SendFrameAsync(new ReadinessFrame([.. arm.Roots.Select(path => VolumeWatchStatus.CaughtUp(path, VolumeBlockOrigin.Unknown))]));
            await helper.SendFrameAsync(new ArmResultFrame(new Dictionary<string, string>()));
            while (await helper.ReadRequestAsync() is not null)
            {
                // The helper serves until its stdin closes, then exits.
            }

            await helper.ExitAsync(0);
        }
    }
}
