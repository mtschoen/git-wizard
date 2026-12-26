using System.Collections.Concurrent;
using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Discovery;

// Covers DiscoveryScanProgress.cs, DiscoveryProgress.cs and the walk progress RepositoryDiscoveryCoordinator.cs subscribes.
[TestFixture]
public class DiscoveryWalkProgressTests
{
    static DiscoveryRequest CreateRequest(string root, bool noMft = false) => new(
        new GitWizardConfiguration { SearchPaths = { root }, IncludeTempDirectories = true },
        DiscoveryPurpose.Ordinary, false, noMft, []);

    static RepositoryDiscoveryCoordinator CreateCoordinator(
        Func<DiscoveryRequest, string, CancellationToken, Task<RecursiveDiscovery>> crawl) =>
        new(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = false,
            CrawlRootAsync = crawl,
            ReadListAsync = _ => Task.FromResult<string[]?>(null),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

    // Reports one sample while discovery runs, then cancels when given a source.
    static RepositoryDiscoveryCoordinator CreateReportingCoordinator(
        CancellationTokenSource? cancellation, Action<IProgress<IndexScanProgress>> subscribed) =>
        CreateCoordinator(async (request, root, token) =>
        {
            var progress = request.ScanProgress!;
            subscribed(progress);
            progress.Report(Sample(root, 5));
            if (cancellation is not null)
            {
                await cancellation.CancelAsync();
                token.ThrowIfCancellationRequested();
            }

            return new RecursiveDiscovery([], [], new Dictionary<string, string>());
        });

    static async Task DiscoverAndDisposeAsync(RepositoryDiscoveryCoordinator coordinator, DiscoveryRequest request,
        RecordingUpdateHandler handler, CancellationToken cancellationToken)
    {
        await using var result = await coordinator.DiscoverAsync(request, handler, cancellationToken);
    }

    static IndexScanProgress Sample(string root, uint rows, IndexScanPhase phase = IndexScanPhase.Enumerating) =>
        SyntheticNotifications.CreateIndexScanProgress(RootKey.FromDirectory(root), phase, rows,
            currentDirectory: Path.Combine(root, "directory-" + rows));

    [Test]
    public async Task Walk_ReportsEveryDirectoryBeforeItsRootCompletes()
    {
        using var temporary = new TempDirectory("gw-walk-progress-");
        foreach (var name in new[] { "first", "second", "third" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(temporary.Path, name)).FullName;
            await File.WriteAllTextAsync(Path.Combine(directory, "file.txt"), name);
        }

        var events = new ConcurrentQueue<string>();
        var handler = new RecordingUpdateHandler
        {
            ReportingDiscovery = _ => events.Enqueue("report"),
            UpdatingProgress = _ => events.Enqueue("root completed")
        };

        await using var result = await CreateCoordinator((request, root, token) => EnumerationDiscovery.DiscoverAsync(request, root, token))
            .DiscoverAsync(CreateRequest(temporary.Path), handler, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(events, Is.EqualTo(["report", "report", "report", "report", "root completed"]), "The root and each child report while the root is unfinished.");
            Assert.That(handler.ProgressCounts, Is.EqualTo([1]));
            Assert.That(handler.DiscoveryReports.Select(report => report.DirectoryCount), Is.EqualTo([1, 2, 3, 4]));
            Assert.That(handler.DiscoveryReports.Select(report => report.EntryCount), Is.Ordered);
            Assert.That(handler.DiscoveryReports.LastOrDefault()?.EntryCount, Is.EqualTo(7), "The root, three directories and three files.");
            Assert.That(handler.DiscoveryReports.Select(report => Path.GetFileName(report.CurrentDirectory)),
                Is.SupersetOf(["first", "second", "third"]));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Subscription_IsDetachedWhenDiscoveryEnds(bool cancelled)
    {
        using var temporary = new TempDirectory("gw-walk-progress-");
        using var cancellation = new CancellationTokenSource();
        var handler = new RecordingUpdateHandler();
        IProgress<IndexScanProgress>? subscribed = null;
        var coordinator = CreateReportingCoordinator(cancelled ? cancellation : null, progress => subscribed = progress);
        var request = CreateRequest(temporary.Path);
        var cancellationToken = cancellation.Token;

        if (cancelled)
        {
            Assert.That(() => DiscoverAndDisposeAsync(coordinator, request, handler, cancellationToken),
                Throws.InstanceOf<OperationCanceledException>());
        }
        else
        {
            await DiscoverAndDisposeAsync(coordinator, request, handler, cancellationToken);
        }

        subscribed!.Report(Sample(temporary.Path, 9));

        Assert.That(handler.DiscoveryReports.Select(report => report.EntryCount), Is.EqualTo([5]));
    }

    [Test]
    public void Samples_AreSummedOverRootsAndRepeatedScans()
    {
        using var temporary = new TempDirectory("gw-walk-progress-");
        var first = Path.Combine(temporary.Path, "first");
        var second = Path.Combine(temporary.Path, "second");
        var handler = new RecordingUpdateHandler();
        using var progress = new DiscoveryScanProgress(handler);

        progress.Report(Sample(first, 10));
        progress.Report(Sample(second, 4));
        progress.Report(Sample(first, 15));
        progress.Report(Sample(first, 15, IndexScanPhase.Finished));
        progress.Report(Sample(first, 3));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.DiscoveryReports.Select(report => report.EntryCount), Is.EqualTo([10, 14, 19, 22]));
            Assert.That(handler.DiscoveryReports.Select(report => report.DirectoryCount), Is.EqualTo([1, 2, 3, 4]));
        }
    }

    [Test]
    public void ThrowingHandler_IsDetachedWithoutFailingTheWalk()
    {
        using var temporary = new TempDirectory("gw-walk-progress-");
        var handler = new RecordingUpdateHandler { ReportingDiscovery = _ => throw new InvalidOperationException("display failed") };
        using var progress = new DiscoveryScanProgress(handler);

        // A throw from either report fails the test.
        progress.Report(Sample(temporary.Path, 1));
        progress.Report(Sample(temporary.Path, 2));

        Assert.That(handler.DiscoveryReports, Has.Length.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void WindowsIndex_ReceivesTheSubscriptionOnlyWhenItWalks(bool noMft)
    {
        using var temporary = new TempDirectory("gw-walk-progress-");
        IProgress<IndexScanProgress>? subscribed = null;
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows discovery uses the index session."),
            OpenIndexAsync = (_, _, progress, _) =>
            {
                subscribed = progress;
                throw new IOException("Stop after the open.");
            },
            ReadListAsync = _ => Task.FromResult<string[]?>(null),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var request = CreateRequest(temporary.Path, noMft);

        Assert.That(() => coordinator.DiscoverAsync(request, new RecordingUpdateHandler(), CancellationToken.None),
            Throws.InstanceOf<IOException>());
        Assert.That(subscribed, noMft ? Is.Not.Null : Is.Null);
    }

    [Test]
    public void Describe_PutsGroupedCountsBeforeThePath() =>
        Assert.That(new DiscoveryProgress(1_234_567, 8_910, "/srv/source").Describe(),
            Is.EqualTo("Scanned 1,234,567 entries in 8,910 directories, latest: /srv/source"));
}
