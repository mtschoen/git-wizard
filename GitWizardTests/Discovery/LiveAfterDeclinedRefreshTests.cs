using System.Runtime.Versioning;
using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib;
using MFTLib.Index;

namespace GitWizardTests.Discovery;

/// <summary>
/// A refresh that was declined leaves its session in the prepared store, and the next Live start takes it.
/// The user's Live click must still be able to ask for elevation once.
/// </summary>
[Platform("Win")]
[Category("OsSpecific")]
[SupportedOSPlatform("windows")]
[NonParallelizable]
public class LiveAfterDeclinedRefreshTests
{
    const int Volumes = 4;

    sealed class Scenario : IAsyncDisposable
    {
        readonly LocalFilesSandbox _sandbox = new();
        readonly BlockBrokerFixture _broker = new();
        readonly GitWizardConfiguration _configuration = new() { IncludeTempDirectories = true };

        public Scenario()
        {
            Directory.CreateDirectory(Path.Combine(_broker.TreePath, "repo", ".git"));
            Roots = [.. Enumerable.Range(0, Volumes).Select(index => $"{(char)('D' + index)}:\\")];
            Dependencies = new RepositoryDiscoveryDependencies
            {
                IsWindows = true,
                IsLinux = false,
                CrawlRootAsync = (_, _, _) => throw new AssertionException("No walk."),
                ConfigureOptions = _broker.ConfigureOptions,
                BrokerLaunch = _ =>
                {
                    Interlocked.Increment(ref Prompts);
                    return false;
                },
                BrokerConnectTimeout = TimeSpan.Zero,
                BrokerSessionFactory = (gate, timeout) => AcceptNextOpen
                    ? _broker.CreateSession()
                    : new BrokerSession(gate.Launch, timeout),
                ReadListAsync = _ => Task.FromResult<string[]?>(null),
                WriteListAsync = (_, _) => Task.CompletedTask,
                CandidateExists = (_, _) => true,
                CreateLinuxSource = () => throw new PlatformNotSupportedException()
            };
        }

        public int Prompts;
        public bool AcceptNextOpen { get; set; }
        public string[] Roots { get; }
        public RepositoryDiscoveryDependencies Dependencies { get; }
        public int Connections => _broker.ConnectionCount;

        public async Task WarmAsync(int warmVolumes)
        {
            await using var seedBroker = _broker.CreateSession();
            await using var seed = await MftIndexSession.OpenSelectedVolumesAsync([.. Roots.Take(warmVolumes)], seedBroker,
                new MftIndexSession.CacheSelection(
                    MftIndexCachePolicy.GetCacheDirectory(LocalFiles.GetLocalFilesPath()), CacheMode.Persistent),
                null, CancellationToken.None,
                options => _broker.ConfigureOptions(EnumerationDiscovery.ConfigureWalk(options, _configuration)));
        }

        public async Task<MftIndexSession> DeclinedRefreshAsync()
        {
            var request = new DiscoveryRequest(_configuration, DiscoveryPurpose.Ordinary, false, false, []);
            var scope = DiscoveryScope.CreateExpanded(request, Roots, [], []);
            await using var refreshed = await new RepositoryDiscoveryCoordinator(Dependencies)
                .DiscoverScopeAsync(request, scope, null, null, CancellationToken.None);
            Assert.That(refreshed.Inventory.CanPublishFullInventory, Is.False);
            return refreshed.DetachIndexSession()!;
        }

        public Task<WatchStartupResult> LiveAsync(MftIndexSession kept) => new RepositoryDiscoveryCoordinator(Dependencies)
            .PrepareWatchAsync(new DiscoveryRequest(_configuration, DiscoveryPurpose.Watch, false, false, Roots),
                kept, CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await _broker.DisposeAsync();
            _sandbox.Dispose();
        }
    }

    [TestCase(0)]
    [TestCase(Volumes - 1)]
    public async Task LiveAfterADeclinedRefresh_PromptsOnceMoreAndReportsTheCause(int warmVolumes)
    {
        await using var scenario = new Scenario();
        await scenario.WarmAsync(warmVolumes);
        var kept = await scenario.DeclinedRefreshAsync();
        Assert.That(scenario.Prompts, Is.EqualTo(1));

        await using var live = await scenario.LiveAsync(kept);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scenario.Prompts, Is.EqualTo(2));
            Assert.That(live.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(live.Inventory.Errors, Has.Count.EqualTo(Volumes));
            Assert.That(live.Inventory.Errors.Values, Has.All.Contain("declined"));
        }
    }

    [Test]
    public async Task LiveAfterADeclinedRefresh_StartsWhenTheUserAcceptsThePrompt()
    {
        await using var scenario = new Scenario();
        var kept = await scenario.DeclinedRefreshAsync();
        scenario.AcceptNextOpen = true;

        await using var live = await scenario.LiveAsync(kept);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(live.Inventory.Errors, Is.Empty);
            Assert.That(live.Inventory.RootStatuses, Has.Count.EqualTo(Volumes));
            Assert.That(live.Inventory.RootStatuses, Has.All.Matches<MftRootStatus>(
                status => status.IndexStatus!.State == RootState.Ready));
            Assert.That(scenario.Connections, Is.GreaterThan(0));
            Assert.That(scenario.Prompts, Is.EqualTo(1), "The accepted prompt must not go through the declining launcher.");
        }
    }
}
