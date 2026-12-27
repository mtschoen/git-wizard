using System.Runtime.Versioning;
using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;

namespace GitWizardTests.Discovery;

/// <summary>
/// Pins the owner ruling of issue 247: declined or unavailable elevation on a cold cache makes discovery
/// unusable. It never walks the folders, never launches a second broker within one pass, and never rewrites
/// the saved list. Every root reports the true cause.
/// </summary>
[Platform("Win")]
[Category("OsSpecific")]
[SupportedOSPlatform("windows")]
[NonParallelizable]
public class DeclinedElevationDiscoveryTests
{
    const int ManyVolumes = 16;

    sealed class Harness : IDisposable
    {
        readonly LocalFilesSandbox _sandbox = new();
        readonly PackedIndexFixture _files = new();

        public Harness(bool declines)
        {
            _files.AddMarker("repo");
            Dependencies = new RepositoryDiscoveryDependencies
            {
                IsWindows = true,
                IsLinux = false,
                CrawlRootAsync = (_, _, _) =>
                {
                    Interlocked.Increment(ref Crawls);
                    return Task.FromResult(new RecursiveDiscovery([], [], new Dictionary<string, string>()));
                },
                ConfigureOptions = _files.ConfigureOptions,
                BrokerLaunch = _ =>
                {
                    Interlocked.Increment(ref Launches);
                    return !declines;
                },
                BrokerConnectTimeout = TimeSpan.Zero,
                ReadListAsync = _ => Task.FromResult<string[]?>(["previous-repository"]),
                WriteListAsync = (_, _) => throw new AssertionException("An unusable discovery must not rewrite the saved list."),
                CandidateExists = (_, _) => true,
                CreateLinuxSource = () => throw new PlatformNotSupportedException()
            };
        }

        public int Launches;
        public int Crawls;
        public RepositoryDiscoveryDependencies Dependencies { get; }
        public RepositoryDiscoveryCoordinator Coordinator => new(Dependencies);

        public static DiscoveryRequest Request(DiscoveryPurpose purpose) =>
            new(new GitWizardConfiguration { IncludeTempDirectories = true }, purpose, false, false, []);

        public static DiscoveryScope Scope(DiscoveryRequest request, int volumes) => DiscoveryScope.CreateExpanded(
            request, [.. Enumerable.Range(0, volumes).Select(index => $"{(char)('D' + index)}:\\")], [], []);

        public void Dispose()
        {
            _files.Dispose();
            _sandbox.Dispose();
        }
    }

    static void AssertEveryRootReportsCause(DiscoveryInventory inventory, int volumes, bool declined)
    {
        var cause = declined ? "declined" : "never connected";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(inventory.Errors, Has.Count.EqualTo(volumes));
            Assert.That(inventory.Errors.Values, Has.All.Contain(cause));
            Assert.That(inventory.RootStatuses, Has.Count.EqualTo(volumes));
            Assert.That(inventory.RootStatuses.Select(status => status.IndexStatus!.MftUnavailable),
                Has.All.EqualTo(declined ? MftUnavailableReason.ElevationDeclined : MftUnavailableReason.BrokerUnavailable));
        }
    }

    [TestCase(DiscoveryPurpose.Ordinary, true, 1)]
    [TestCase(DiscoveryPurpose.Rebuild, true, 1)]
    [TestCase(DiscoveryPurpose.Current, true, 1)]
    [TestCase(DiscoveryPurpose.Ordinary, false, 1)]
    [TestCase(DiscoveryPurpose.Rebuild, false, 1)]
    [TestCase(DiscoveryPurpose.Current, false, 1)]
    [TestCase(DiscoveryPurpose.Ordinary, true, ManyVolumes)]
    [TestCase(DiscoveryPurpose.Rebuild, true, ManyVolumes)]
    [TestCase(DiscoveryPurpose.Current, true, ManyVolumes)]
    [TestCase(DiscoveryPurpose.Ordinary, false, ManyVolumes)]
    [TestCase(DiscoveryPurpose.Rebuild, false, ManyVolumes)]
    [TestCase(DiscoveryPurpose.Current, false, ManyVolumes)]
    public async Task ColdCache_DeclinedOrUnreachableBroker_IsUnusableWithOneLaunchAndNoWalk(
        DiscoveryPurpose purpose, bool declines, int volumes)
    {
        using var harness = new Harness(declines);
        var request = Harness.Request(purpose);

        await using var result = await harness.Coordinator.DiscoverScopeAsync(
            request, Harness.Scope(request, volumes), null, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(result.Inventory.Paths, Is.Empty);
            Assert.That(harness.Launches, Is.EqualTo(1));
            Assert.That(harness.Crawls, Is.Zero);
        }
        AssertEveryRootReportsCause(result.Inventory, volumes, declines);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ColdCache_WatchPurpose_LaunchesOnceAndEveryRootReportsTheCause(bool declines)
    {
        using var harness = new Harness(declines);
        var request = Harness.Request(DiscoveryPurpose.Watch);
        var scope = Harness.Scope(request, ManyVolumes);

        await using var startup = await harness.Coordinator.PrepareWatchAsync(
            new DiscoveryRequest(request.Configuration, DiscoveryPurpose.Watch, false, false, [.. scope.IndexRoots]),
            null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(harness.Launches, Is.EqualTo(1));
            Assert.That(harness.Crawls, Is.Zero);
        }
        AssertEveryRootReportsCause(startup.Inventory, ManyVolumes, declines);
    }

    [Test]
    public async Task UserActionAfterADeclinedPass_PromptsAgainExactlyOnce()
    {
        using var harness = new Harness(declines: true);
        var request = Harness.Request(DiscoveryPurpose.Ordinary);
        var scope = Harness.Scope(request, ManyVolumes);
        await using var first = await harness.Coordinator.DiscoverScopeAsync(request, scope, null, null, CancellationToken.None);
        Assert.That(harness.Launches, Is.EqualTo(1));
        var kept = first.DetachIndexSession()!;

        // The user rebuilds on the kept session: a new pass, so one more prompt and no more.
        var rebuild = Harness.Request(DiscoveryPurpose.Rebuild);
        await using var second = await harness.Coordinator.DiscoverScopeAsync(
            rebuild, Harness.Scope(rebuild, ManyVolumes), kept, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(harness.Launches, Is.EqualTo(2));
        }
    }

    [TestCase(ManyVolumes, true)]
    [TestCase(ManyVolumes - 1, true)]
    [TestCase(ManyVolumes, false)]
    [TestCase(ManyVolumes - 1, false)]
    public async Task WarmWatchStart_DeclinedOrUnreachableBroker_LaunchesOnceAcrossRescanAndArming(int warmVolumes, bool declines)
    {
        using var sandbox = new LocalFilesSandbox();
        await using var broker = new BlockBrokerFixture();
        Directory.CreateDirectory(Path.Combine(broker.TreePath, "repo", ".git"));
        var roots = Enumerable.Range(0, ManyVolumes).Select(index => $"{(char)('D' + index)}:\\").ToArray();
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        await using (var seedBroker = broker.CreateSession())
        await using (var seed = await MftIndexSession.OpenSelectedVolumesAsync([.. roots.Take(warmVolumes)], seedBroker,
            new MftIndexSession.CacheSelection(
                MftIndexCachePolicy.GetCacheDirectory(LocalFiles.GetLocalFilesPath()), CacheMode.Persistent),
            null, CancellationToken.None,
            options => broker.ConfigureOptions(EnumerationDiscovery.ConfigureWalk(options, configuration))))
        {
            Assert.That(seed.CaptureRootStatuses(), Has.All.Matches<MftRootStatus>(
                status => status.IndexStatus!.State == RootState.Ready));
        }

        var launches = 0;
        var dependencies = new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("A watch start must not walk."),
            ConfigureOptions = broker.ConfigureOptions,
            BrokerLaunch = _ =>
            {
                Interlocked.Increment(ref launches);
                return !declines;
            },
            BrokerConnectTimeout = TimeSpan.Zero,
            ReadListAsync = _ => Task.FromResult<string[]?>(null),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, [.. roots]);

        await using var startup = await new RepositoryDiscoveryCoordinator(dependencies)
            .PrepareWatchAsync(request, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(startup.Inventory.Errors, Has.Count.EqualTo(ManyVolumes));
            Assert.That(launches, Is.EqualTo(1));
        }
    }

    [TestCase(ManyVolumes, true)]
    [TestCase(ManyVolumes - 1, true)]
    [TestCase(ManyVolumes, false)]
    [TestCase(ManyVolumes - 1, false)]
    public async Task WarmCurrentDiscovery_DeclinedOrUnreachableBroker_LaunchesOnceAcrossRescanAndCatchUp(int warmVolumes, bool declines)
    {
        using var sandbox = new LocalFilesSandbox();
        await using var broker = new BlockBrokerFixture();
        Directory.CreateDirectory(Path.Combine(broker.TreePath, "repo", ".git"));
        var roots = Enumerable.Range(0, ManyVolumes).Select(index => $"{(char)('D' + index)}:\\").ToArray();
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        await using (var seedBroker = broker.CreateSession())
        await using (var seed = await MftIndexSession.OpenSelectedVolumesAsync([.. roots.Take(warmVolumes)], seedBroker,
            new MftIndexSession.CacheSelection(
                MftIndexCachePolicy.GetCacheDirectory(LocalFiles.GetLocalFilesPath()), CacheMode.Persistent),
            null, CancellationToken.None,
            options => broker.ConfigureOptions(EnumerationDiscovery.ConfigureWalk(options, configuration))))
        {
            Assert.That(seed.CaptureRootStatuses(), Has.All.Matches<MftRootStatus>(
                status => status.IndexStatus!.State == RootState.Ready));
        }

        var launches = 0;
        var dependencies = new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Current discovery must not fall back to a walk on declined elevation."),
            ConfigureOptions = broker.ConfigureOptions,
            BrokerLaunch = _ =>
            {
                Interlocked.Increment(ref launches);
                return !declines;
            },
            BrokerConnectTimeout = TimeSpan.Zero,
            ReadListAsync = _ => Task.FromResult<string[]?>(null),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Current, false, false, []);

        await using var result = await new RepositoryDiscoveryCoordinator(dependencies)
            .DiscoverScopeAsync(request, Harness.Scope(request, ManyVolumes), null, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(result.Inventory.Paths, Is.Empty);
            Assert.That(result.Inventory.Errors, Has.Count.EqualTo(ManyVolumes));
            Assert.That(launches, Is.EqualTo(1));
        }
    }
}
