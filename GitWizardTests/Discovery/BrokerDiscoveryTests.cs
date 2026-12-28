using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;
using static GitWizardTests.TestSupport.PackedRepositoryRows;
using static GitWizardTests.TestSupport.WatchEventDrain;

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
    [Platform("Win")]
    [Category("OsSpecific")]
    public async Task Discovery_SkipsDottedPathsBeforeProbingAndSpaceLeavesAfterConfirmation()
    {
        using var files = new PackedIndexFixture();
        var overlap = System.IO.Directory.CreateDirectory(Path.Combine(files.TreePath, "overlap")).FullName;
        var blocked = Path.Combine(overlap, "work.");
        var sibling = Path.Combine(overlap, "work", "sib");
        var spaceAncestor = Path.Combine(overlap, "container ", "repo");
        var spaceLeaf = Path.Combine(overlap, "leaf ");
        var retained = Path.Combine(blocked, "ordinary");
        var stale = Path.Combine(overlap, "gone");
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ =>
        [
            Directory(5, ".", 5), Directory(6, "overlap", 5),
            Directory(7, "work.", 6), Directory(8, "ordinary", 7), Directory(9, ".git", 8),
            Directory(10, "gitfile", 7), File(11, ".git", 10),
            Directory(12, "bare", 7), File(13, "HEAD", 12), Directory(14, "objects", 12), Directory(15, "refs", 12),
            Directory(16, "work", 6), Directory(17, "sib", 16), Directory(18, ".git", 17),
            Directory(19, "leaf ", 6), Directory(20, ".git", 19),
            Directory(21, "container ", 6), Directory(22, "repo", 21), Directory(23, ".git", 22),
            Directory(24, "internal.", 18), File(25, "file.", 6),
            Directory(26, "empty.", 7)
        ]));
        string[] roots = [files.TreePath, overlap];
        var session = PackedIndexFixture.Owner(await Task.WhenAll(
            files.OpenMftIndexAsync(source, 'X', RootKey.FromDirectory(files.TreePath)),
            files.OpenMftIndexAsync(source, 'X', RootKey.FromDirectory(overlap))), roots);
        var probed = new List<string>();
        var coordinator = new RepositoryDiscoveryCoordinator(CreateDependencies(
            (_, _, _, _) => Task.FromResult(session), (path, _) =>
            {
                probed.Add(path);
                return true;
            }));
        var configuration = new GitWizardConfiguration
        {
            SearchPaths = [.. roots, @"\\?\" + Path.Combine(blocked, "ordinary")],
            IncludeTempDirectories = true
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Current, false, true, []);

        await using var result = await coordinator.DiscoverAsync(request, null, CancellationToken.None);
        var inventory = result.Inventory;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probed, Is.EquivalentTo([sibling, spaceAncestor, spaceLeaf]).IgnoreCase);
            Assert.That(inventory.Paths, Is.EquivalentTo([sibling, spaceAncestor]).IgnoreCase);
            Assert.That(inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
            Assert.That(inventory.Errors.Keys, Is.EquivalentTo([blocked, Path.Combine(blocked, "empty."), spaceLeaf]).IgnoreCase);
            Assert.That(inventory.MissingSearchPaths, Is.Empty);
            Assert.That(RepositoryDiscoveryCoordinator.ReconcilePaths([retained, stale], inventory),
                Is.EquivalentTo([retained, sibling, spaceAncestor]).IgnoreCase);
        }
    }

    [Test]
    [Platform("Win")]
    [Category("OsSpecific")]
    public async Task StartupReplay_SkipsUnsupportedWindowsPathsDuringReconciliationAndDelivery()
    {
        const string root = @"X:\tree";
        const string skipped = @"X:\tree\work.";
        const string spaceCreated = @"X:\tree\created ";
        const string spaceMoved = @"X:\tree\moved ";
        const string insideSpace = @"X:\tree\moved \inside";
        const string ordinary = @"X:\tree\work\repo";
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, []);
        var scope = DiscoveryScope.CreateExpanded(request, [root], [], []);
        var accumulator = new DiscoveryAccumulator(scope, new List<string>());
        var probed = new List<string>();
        var coordinator = new RepositoryDiscoveryCoordinator(CreateDependencies(
            (_, _, _, _) => throw new AssertionException("Replay must use the already open session."),
            (path, _) =>
            {
                probed.Add(path);
                return true;
            }));

        VolumeChangeBatch[] batches =
        [
            new("X", [
                new VolumeChangeEntry(skipped + @"\repo\.git", VolumeEntryKind.Created),
                new VolumeChangeEntry(spaceCreated + @"\.git", VolumeEntryKind.Created),
                new VolumeChangeEntry(spaceMoved, VolumeEntryKind.MovedIn),
                new VolumeChangeEntry(insideSpace, VolumeEntryKind.MovedIn),
                new VolumeChangeEntry(ordinary + @"\.git", VolumeEntryKind.Created)
            ])
        ];
        coordinator.ReconcileBatches(batches, null, accumulator, null, CancellationToken.None);

        await using var startup = new WatchStartupResult(
            accumulator.BuildInventory(DiscoveryRoute.Indexed, ["X"]),
            new VolumeArmResult(new Dictionary<string, string>(), []),
            new ScriptedVolumeChangeSource([]), ["X"], scope, batches);
        var moveInProbes = new List<string>();
        var service = new RepositoryWatchService(startup, debounce: TimeSpan.Zero)
        {
            CandidateExists = (path, _) =>
            {
                moveInProbes.Add(path);
                return true;
            }
        };
        var events = await DrainAsync(service);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probed, Is.EqualTo([spaceCreated, ordinary]));
            Assert.That(accumulator.Paths, Is.EqualTo([ordinary]));
            Assert.That(accumulator.Errors.Keys, Is.EquivalentTo([skipped, spaceCreated]));
            Assert.That(moveInProbes, Is.EqualTo([insideSpace]));
            Assert.That(events, Is.EqualTo([
                new RepositoryChangeEvent(ordinary, RepositoryChangeKind.Changed),
                new RepositoryChangeEvent(insideSpace, RepositoryChangeKind.Created)
            ]));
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
