using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;

namespace GitWizardTests;

public class BrokerDiscoveryTests
{
    [Test]
    public async Task Discovery_FindsRepositoryParentsAndTransfersOwner()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var owner = new CountingOwner();
        var session = new MftIndexSession(
            [await files.OpenIndexAsync(root: RootKey.FromDirectory(files.TreePath))],
            owner,
            [files.TreePath],
            new Dictionary<string, string>());
        var coordinator = new RepositoryDiscoveryCoordinator(CreateDependencies((_, _, _, _) => Task.FromResult(session)));
        var configuration = new GitWizardConfiguration { SearchPaths = { files.TreePath }, IncludeTempDirectories = true };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, false, []);

        await using var result = await coordinator.DiscoverAsync(request, null, CancellationToken.None);
        await using var detached = result.DetachIndexSession();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty));
            Assert.That(result.Inventory.Paths, Is.EqualTo([Path.Combine(files.TreePath, "repo")]).IgnoreCase);
            Assert.That(detached, Is.SameAs(session));
        }
    }

    [Test]
    public async Task Discovery_DetachedOwnerSurvivesResultDisposal()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var owner = new CountingOwner();
        var session = new MftIndexSession(
            [await files.OpenIndexAsync(root: RootKey.FromDirectory(files.TreePath))],
            owner,
            [files.TreePath],
            new Dictionary<string, string>());
        var coordinator = new RepositoryDiscoveryCoordinator(CreateDependencies((_, _, _, _) => Task.FromResult(session)));
        var configuration = new GitWizardConfiguration { SearchPaths = { files.TreePath }, IncludeTempDirectories = true };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, false, []);

        var result = await coordinator.DiscoverAsync(request, null, CancellationToken.None);
        var detached = result.DetachIndexSession();
        await result.DisposeAsync();

        Assert.That(detached, Is.SameAs(session));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(detached!.IndexSet.Search(new SearchQuery(".git", NameMatchMode.Exact)).Single().Parent!.Value.Name, Is.EqualTo("repo"));
            Assert.That(owner.Disposals, Is.Zero);
        }

        await detached.DisposeAsync();
        Assert.That(owner.Disposals, Is.EqualTo(1));
    }

    [Test]
    public async Task Discovery_UnexpandableSearchRoot_DoesNotInvokeOpenIndex()
    {
        var calls = 0;
        var configuration = new GitWizardConfiguration { SearchPaths = { "not a drive" } };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, false, []);
        var coordinator = new RepositoryDiscoveryCoordinator(CreateDependencies(
            (_, _, _, _) =>
            {
                calls++;
                throw new AssertionException("Unexpandable search roots must not open an index.");
            },
            (_, _) => throw new AssertionException("No candidates may be validated.")));

        await using var result = await coordinator.DiscoverAsync(request, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(calls, Is.Zero);
            Assert.That(result.Inventory.Paths, Is.Empty);
            Assert.That(result.DetachIndexSession(), Is.Null);
        }
    }

    [Test]
    public async Task Discovery_PartialFailureKeepsSuccessfulDriveAndReportsError()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var failedRoot = Path.Combine(files.DirectoryPath, "unavailable");
        var configuration = new GitWizardConfiguration { SearchPaths = { files.TreePath, failedRoot }, IncludeTempDirectories = true };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, false, []);
        var scope = DiscoveryScope.CreateExpanded(request, (string[])[.. configuration.SearchPaths], [], []);
        var coordinator = new RepositoryDiscoveryCoordinator(CreateDependencies(
            StatusSessions.Opener(files, ('X', SyntheticDriveBehavior.Ready), ('Y', SyntheticDriveBehavior.Offline))));

        await using var result = await coordinator.DiscoverScopeAsync(request, scope, null, null, CancellationToken.None);
        await using var detached = result.DetachIndexSession();

        Assert.That(detached, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
            Assert.That(result.Inventory.Paths, Is.EqualTo([Path.Combine(files.TreePath, "repo")]).IgnoreCase);
            Assert.That(result.Inventory.Errors.Keys, Does.Contain(RootKey.FromDirectory(failedRoot).ToString()).IgnoreCase);
            Assert.That(detached!.IndexSet.Search(new SearchQuery(".git", NameMatchMode.Exact)).Single().Parent!.Value.Name, Is.EqualTo("repo"));
        }
    }

    [Test]
    public async Task Discovery_CandidateProbeFailure_PropagatesAndDisposesOwner()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var owner = new CountingOwner();
        var session = new MftIndexSession(
            [await files.OpenIndexAsync(root: RootKey.FromDirectory(files.TreePath))],
            owner,
            [files.TreePath],
            new Dictionary<string, string>());
        var coordinator = new RepositoryDiscoveryCoordinator(CreateDependencies(
            (_, _, _, _) => Task.FromResult(session),
            (_, _) => throw new IOException("candidate probe failed")));
        var configuration = new GitWizardConfiguration { SearchPaths = { files.TreePath }, IncludeTempDirectories = true };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, false, []);

        Assert.ThrowsAsync<IOException>(async () =>
            await coordinator.DiscoverAsync(request, null, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(session.IsDisposed, Is.True);
            Assert.That(owner.Disposals, Is.EqualTo(1));
        }
    }

    [Test]
    public void IsBrokerConnectionFailure_DistinguishesConnectionFailureFromPostConnectionFailure()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TestUtilities.IsBrokerConnectionFailure(
                "Timed out waiting 30s for the elevated broker to connect to pipe 'mftlib-broker-1'. The broker process was launched, but never connected (headless session, unserviced UAC prompt, or broker crash before connect)."), Is.True);
            Assert.That(TestUtilities.IsBrokerConnectionFailure(
                "Failed to launch the elevated broker (the UAC prompt was declined?)"), Is.True);
            Assert.That(TestUtilities.IsBrokerConnectionFailure(
                "Timed out waiting for broker to connect"), Is.True);

            Assert.That(TestUtilities.IsBrokerConnectionFailure(
                "Broker disconnected before block scan and catch-up completed."), Is.False);
            Assert.That(TestUtilities.IsBrokerConnectionFailure(
                "Truncated broker frame on pipe"), Is.False);
            Assert.That(TestUtilities.IsBrokerConnectionFailure(
                "The broker control connection is no longer usable."), Is.False);
        }
    }

    static RepositoryDiscoveryDependencies CreateDependencies(
        Func<IReadOnlyList<string>, CacheMode, IProgress<IndexScanProgress>?, CancellationToken, Task<MftIndexSession>> openIndexAsync,
        Func<string, RepositoryCandidateKind, bool>? candidateExists = null) => new()
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows discovery uses the index session."),
            OpenIndexAsync = openIndexAsync,
            ReadListAsync = _ => Task.FromResult<string[]?>(null),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = candidateExists ?? ((_, _) => true),
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        };
}
