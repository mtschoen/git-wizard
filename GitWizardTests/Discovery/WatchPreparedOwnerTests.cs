using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib.Index;

namespace GitWizardTests.Discovery;

/// <summary>
/// Watch preparation receives ownership of the prepared discovery owner on every platform,
/// because the desktop hands it over without asking which platform the coordinator will pick.
/// A platform that cannot adopt an MFT index owner must dispose it rather than drop it.
/// </summary>
[TestFixture]
public class WatchPreparedOwnerTests
{

    static RepositoryDiscoveryCoordinator CreateCoordinator(bool isLinux) =>
        new(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = isLinux,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("No roots are configured to crawl."),
            OpenIndexAsync = (_, _, _, _) => throw new AssertionException("A non-Windows watch must not open an index."),
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => false,
            CreateLinuxSource = () => new DiagnosticVolumeChangeSource()
        });

    static DiscoveryRequest CreateRequest() =>
        new(new GitWizardConfiguration(), DiscoveryPurpose.Watch, false, false, []);

    [Test]
    public async Task PrepareWatchAsync_OnLinux_DisposesPreparedOwner()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();

        await using var startup = await CreateCoordinator(isLinux: true)
            .PrepareWatchAsync(CreateRequest(), fixture.Owner, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Owner.IsDisposed, Is.True);
            Assert.That(fixture.ConnectionDisposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task PrepareWatchAsync_OnUnsupportedPlatform_DisposesPreparedOwnerBeforeThrowing()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();

        Assert.ThrowsAsync<PlatformNotSupportedException>(() =>
            CreateCoordinator(isLinux: false).PrepareWatchAsync(CreateRequest(), fixture.Owner, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Owner.IsDisposed, Is.True);
            Assert.That(fixture.ConnectionDisposals, Is.EqualTo(1));
        }
    }

    static RepositoryDiscoveryCoordinator CreateWindowsCoordinator(
        Func<CancellationToken, Task<string[]?>>? readListAsync = null) =>
        new(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows watch must not crawl."),
            OpenIndexAsync = (_, _, _, _) => throw new AssertionException("Unexpected index open."),
            ReadListAsync = readListAsync ?? (_ => Task.FromResult<string[]?>([])),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => false,
            CreateLinuxSource = () => throw new AssertionException("Windows watch must not create a Linux source.")
        });

    [Test]
    public async Task PrepareWatchAsync_OnWindowsWhenReadListIsCancelled_DisposesPreparedOwner()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var coordinator = CreateWindowsCoordinator(token => Task.FromCanceled<string[]?>(token));

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await coordinator.PrepareWatchAsync(CreateRequest(), fixture.Owner, cancellation.Token));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Owner.IsDisposed, Is.True);
            Assert.That(fixture.ConnectionDisposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task PrepareWatchAsync_OnWindowsWhenReadListThrowsIoException_DisposesPreparedOwner()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();

        var coordinator = CreateWindowsCoordinator(_ =>
            Task.FromException<string[]?>(new IOException("Simulated repositories.txt read failure.")));

        Assert.ThrowsAsync<IOException>(() =>
            coordinator.PrepareWatchAsync(CreateRequest(), fixture.Owner, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Owner.IsDisposed, Is.True);
            Assert.That(fixture.ConnectionDisposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task PrepareWatchAsync_OnWindowsWhenRequestIsNull_DisposesPreparedOwner()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();

        Assert.ThrowsAsync<ArgumentNullException>(() =>
            CreateWindowsCoordinator().PrepareWatchAsync(null!, fixture.Owner, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Owner.IsDisposed, Is.True);
            Assert.That(fixture.ConnectionDisposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task PrepareWatchAsync_OnWindowsWhenScopeCreationThrows_DisposesPreparedOwner()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();
        var configuration = new GitWizardConfiguration { SearchPaths = { null! } };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, []);

        Assert.ThrowsAsync<ArgumentNullException>(() =>
            CreateWindowsCoordinator().PrepareWatchAsync(request, fixture.Owner, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Owner.IsDisposed, Is.True);
            Assert.That(fixture.ConnectionDisposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task PrepareWatchAsync_OnWindowsWhenOpeningProgressThrows_DisposesPreparedOwner()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();
        var retainedRoot = Path.Combine(TempDirectory.SystemTempPath, "git-wizard-watch-prepared-owner-opening");
        var request = new DiscoveryRequest(
            new GitWizardConfiguration(), DiscoveryPurpose.Watch, false, false, [retainedRoot]);
        var progress = new ThrowingProgress(WatchStartupPhase.Opening);

        Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateWindowsCoordinator().PrepareWatchAsync(request, fixture.Owner, progress, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Owner.IsDisposed, Is.True);
            Assert.That(fixture.ConnectionDisposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task OpenFailure_ReturnsUnusableWithoutASource()
    {
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows watch must not crawl."),
            OpenIndexAsync = (_, _, _, _) => Task.FromException<MftIndexSession>(new IOException("open refused")),
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => false,
            CreateLinuxSource = () => throw new AssertionException("Windows watch must not create a Linux source.")
        });
        var retainedRoot = Path.Combine(TempDirectory.SystemTempPath, "git-wizard-watch-prepared-owner-open-failure");
        var request = new DiscoveryRequest(
            new GitWizardConfiguration(), DiscoveryPurpose.Watch, false, false, [retainedRoot]);

        await using var startup = await coordinator.PrepareWatchAsync(request, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Source, Is.Null);
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(startup.Inventory.Errors.Values, Is.EqualTo(["open refused"]));
        }
    }

    [TestCase(WatchStartupPhase.CatchingUp)]
    [TestCase(WatchStartupPhase.Discovering)]
    public async Task ProgressFailure_DisposesPreparedOwnerAndSource(WatchStartupPhase failingPhase)
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var rootPath = PathAdmission.Evaluate(files.TreePath, PathAdmissionContext.SearchRoot).AdmittedPath!;
        var index = await files.OpenIndexAsync(root: RootKey.FromDirectory(rootPath));
        var connection = new CountingOwner();
        await using var owner = new MftIndexSession([index], connection, [rootPath], new Dictionary<string, string>());
        var request = new DiscoveryRequest(new GitWizardConfiguration { SearchPaths = { rootPath } },
            DiscoveryPurpose.Watch, false, false, []);
        var progress = new ThrowingProgress(failingPhase);

        Assert.ThrowsAsync<InvalidOperationException>(() => CreateWindowsCoordinator()
            .PrepareWatchAsync(request, owner, progress, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(owner.IsDisposed, Is.True);
            Assert.That(connection.Disposals, Is.EqualTo(1));
        }
    }

    sealed class ThrowingProgress(WatchStartupPhase failingPhase) : IProgress<WatchStartupProgress>
    {
        public void Report(WatchStartupProgress value)
        {
            if (value.Phase == failingPhase)
            {
                throw new InvalidOperationException($"Simulated progress failure at {failingPhase}.");
            }
        }
    }
}
