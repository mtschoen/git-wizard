using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Discovery;

[TestFixture]
public class WindowsWatchStartupTests : WindowsWatchStartupFixture
{
    [Test]
    public async Task WarmReplay_WithholdsCatchUp_ReconcilesMembershipAfterCatchUp()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource();
        var index = await files.OpenMftIndexAsync(scripted, 'X', RootKey.FromDirectory(files.TreePath));
        var connection = new CountingOwner();
        var session = new MftIndexSession([index], connection, [files.TreePath], new Dictionary<string, string>());

        var listWrites = new List<IReadOnlyList<string>>();
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled."),
            OpenIndexAsync = (_, _, _, _) => Task.FromResult(session),
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (paths, _) => { listWrites.Add(paths); return Task.CompletedTask; },
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var request = new DiscoveryRequest(config, DiscoveryPurpose.Watch, false, false, []);
        using var cts = new CancellationTokenSource();

        var startupTask = coordinator.PrepareWatchAsync(request, null, cts.Token);

        await scripted.WaitForStartAsync('X', 1, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(startupTask.IsCompleted, Is.False, "Startup must withhold completion until catch-up drains.");
            Assert.That(listWrites, Is.Empty, "List writes must not happen before catch-up.");
        }

        // Publish journal changes and caught up marker
        await scripted.WatchFor('X').PublishBatchAsync([
            Entry(50, 6, "ordinary.txt", SyntheticJournalReason.FileCreate)
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
        await scripted.WatchFor('X').PublishCaughtUpAsync(TestContext.CurrentContext.CancellationToken);

        await using var startup = await startupTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty));
            Assert.That(startup.Inventory.Paths, Does.Contain(Path.Combine(files.TreePath, "repo")).IgnoreCase);
            Assert.That(startup.Source, Is.Not.Null);
            Assert.That(startup.WatchVolumes, Is.EquivalentTo(["X"]));
            Assert.That(listWrites, Is.Not.Empty);
        }
    }

    [Test]
    public async Task WatchStartup_DoesNotStartRepositorySizePass()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var index = await files.OpenMftIndexAsync(scripted, 'X', RootKey.FromDirectory(files.TreePath));
        var connection = new CountingOwner();
        var session = new MftIndexSession([index], connection, [files.TreePath], new Dictionary<string, string>());
        var sizeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSize = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled."),
            OpenIndexAsync = (_, _, _, _) => Task.FromResult(session),
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException(),
            ComputeRepositorySizes = (_, _, _) =>
            {
                sizeStarted.TrySetResult();
                releaseSize.Task.GetAwaiter().GetResult();
                return new Dictionary<string, long>();
            }
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var request = new DiscoveryRequest(config, DiscoveryPurpose.Watch, false, false, []);
        using var cts = new CancellationTokenSource();

        try
        {
            await using (var startup = await coordinator.PrepareWatchAsync(request, null, cts.Token))
            {
                Assert.That(startup.Inventory.Errors, Is.Empty);
            }

            Assert.That(sizeStarted.Task.IsCompleted, Is.False);
        }
        finally
        {
            releaseSize.TrySetResult();
        }
    }

    [Test]
    public async Task ReadableOldList_DoesNotSkipIndexOpenOrCatchUp()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var index = await files.OpenMftIndexAsync(scripted, 'X', RootKey.FromDirectory(files.TreePath));
        var connection = new CountingOwner();
        var session = new MftIndexSession([index], connection, [files.TreePath], new Dictionary<string, string>());
        var openCalled = false;

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled."),
            OpenIndexAsync = (_, _, _, _) => { openCalled = true; return Task.FromResult(session); },
            ReadListAsync = _ => Task.FromResult<string[]?>([@"X:\old\repo"]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var request = new DiscoveryRequest(config, DiscoveryPurpose.Watch, true, false, []);
        using var cts = new CancellationTokenSource();

        await using var startup = await coordinator.PrepareWatchAsync(request, null, cts.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(openCalled, Is.True, "Watch preparation must open index even when a cached list exists.");
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty));
        }
    }

    [Test]
    public async Task EmptyOldSnapshot_WithNoReplay_ProducesCompleteEmptyAndDisposedSource()
    {
        using var files = new PackedIndexFixture();
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var index = await files.OpenMftIndexAsync(scripted, 'X', RootKey.FromDirectory(files.TreePath));
        var connection = new CountingOwner();
        var session = new MftIndexSession([index], connection, [files.TreePath], new Dictionary<string, string>());

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled."),
            OpenIndexAsync = (_, _, _, _) => Task.FromResult(session),
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var request = new DiscoveryRequest(config, DiscoveryPurpose.Watch, false, false, []);
        using var cts = new CancellationTokenSource();

        await using var startup = await coordinator.PrepareWatchAsync(request, null, cts.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteEmpty));
            Assert.That(startup.Source, Is.Null, "Clean complete empty must dispose and clear the source.");
        }
    }

    [Test]
    public async Task RetainedRootOutsideConfiguredScope_IsArmed()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var retainedBase = Path.Combine(files.DirectoryPath, "retained");
        IReadOnlyList<string>? armedDrives = null;
        var treePath = files.TreePath;
        var cache = files.Cache;

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled."),
            OpenIndexAsync = async (drives, _, _, _) =>
            {
                armedDrives = drives;
                return new MftIndexSession([await OpenDefaultIndexAsync(cache, treePath)], new CountingOwner(), drives, new Dictionary<string, string>());
            },
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var request = new DiscoveryRequest(config, DiscoveryPurpose.Watch, false, false, [Path.Combine(retainedBase, "repo")]);
        using var cts = new CancellationTokenSource();

        await using var startup = await coordinator.PrepareWatchAsync(request, null, cts.Token);

        Assert.That(armedDrives, Is.EquivalentTo([files.TreePath, Path.Combine(retainedBase, "repo")]).IgnoreCase);
    }

    [Test]
    public async Task NonNtfsRoot_ExcludedFromJournalWatch_AppearsInExcludedRoots()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var nonNtfsDir = Directory.CreateDirectory(Path.Combine(files.DirectoryPath, "shared")).FullName;
        var mftIndex = await files.OpenMftIndexAsync(new ScriptedWatchSource { CatchUpOnStart = true }, 'X',
            RootKey.FromDirectory(files.TreePath));
        var walkedIndex = await OpenDefaultIndexAsync(files.Cache, nonNtfsDir);
        var session = new MftIndexSession([mftIndex, walkedIndex], null, [files.TreePath, nonNtfsDir], new Dictionary<string, string>());
        IReadOnlyList<string>? openedDrives = null;

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, root, _) => Task.FromResult(new RecursiveDiscovery([Path.Combine(root, "repo")], [], new Dictionary<string, string>())),
            OpenIndexAsync = (drives, _, _, _) =>
            {
                openedDrives = drives;
                return Task.FromResult(session);
            },
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath, nonNtfsDir } };
        var request = new DiscoveryRequest(config, DiscoveryPurpose.Watch, false, false, []);
        using var cts = new CancellationTokenSource();

        await using var startup = await coordinator.PrepareWatchAsync(request, null, cts.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(openedDrives, Is.EquivalentTo([files.TreePath, nonNtfsDir]).IgnoreCase,
                "Every requested root is opened; the library selects its producer.");
            Assert.That(startup.Inventory.WatchExcludedRoots, Is.EquivalentTo([nonNtfsDir]).IgnoreCase);
        }
    }

    [Test]
    public async Task FailedDrive_DoesNotTakeDownHealthyDrive_ProducesPartial()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var yDir = Directory.CreateDirectory(Path.Combine(files.DirectoryPath, "Y")).FullName;
        var scripted = new ScriptedWatchSource();
        var indices = await Task.WhenAll(
            files.OpenMftIndexAsync(scripted, 'X', RootKey.FromDirectory(files.TreePath)),
            files.OpenMftIndexAsync(scripted, 'Y', RootKey.FromDirectory(yDir)));
        var connection = new CountingOwner();
        var session = new MftIndexSession(indices, connection, [files.TreePath, yDir], new Dictionary<string, string>());

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled."),
            OpenIndexAsync = (_, _, _, _) => Task.FromResult(session),
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath, yDir } };
        var request = new DiscoveryRequest(config, DiscoveryPurpose.Watch, false, false, []);
        using var cts = new CancellationTokenSource();

        var startupTask = coordinator.PrepareWatchAsync(request, null, cts.Token);
        await Task.WhenAll(scripted.WaitForStartAsync('X', 1, cts.Token),
            scripted.WaitForStartAsync('Y', 1, cts.Token));

        // Drive X catches up, Drive Y faults
        scripted.WatchFor('Y').LoseChannel(new IOException("Y journal corrupt"));
        await scripted.WatchFor('X').PublishCaughtUpAsync(TestContext.CurrentContext.CancellationToken);

        await using var startup = await startupTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
            Assert.That(startup.Source, Is.Not.Null, "Healthy drive X must keep source active.");
            Assert.That(startup.Inventory.Errors, Does.ContainKey("Y"));
            Assert.That(startup.Inventory.Observations.Single(observation =>
                string.Equals(observation.Root, yDir, StringComparison.OrdinalIgnoreCase)).Complete, Is.False);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task StrictMismatch_DisposesOldSessionAndCallsOpener(bool preparedSuperset)
    {
        using var files = new PackedIndexFixture();
        var connection = new CountingOwner();
        var extraRoot = Directory.CreateDirectory(Path.Combine(files.TreePath, "extra")).FullName;
        var oldSession = preparedSuperset
            ? new MftIndexSession([await files.OpenIndexAsync(root: RootKey.FromDirectory(files.TreePath)),
                    await files.OpenIndexAsync(root: RootKey.FromDirectory(extraRoot))], connection,
                [files.TreePath, extraRoot], new Dictionary<string, string>())
            : new MftIndexSession([await files.OpenIndexAsync()], connection, ["X"], new Dictionary<string, string>());
        var openerCalled = false;
        var treePath = files.TreePath;
        var cache = files.Cache;

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled."),
            OpenIndexAsync = async (drives, _, _, _) =>
            {
                openerCalled = true;
                return new MftIndexSession([await OpenDefaultIndexAsync(cache, treePath)], new CountingOwner(), drives, new Dictionary<string, string>());
            },
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var request = new DiscoveryRequest(config, DiscoveryPurpose.Watch, false, false, []);
        using var cts = new CancellationTokenSource();

        await using var startup = await coordinator.PrepareWatchAsync(request, oldSession, cts.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(oldSession.IsDisposed, Is.True, "Mismatched session must be disposed.");
            Assert.That(openerCalled, Is.True, "Fallback opener must be called for new drives.");
        }
    }

    static Task<FileIndex> OpenDefaultIndexAsync(MemoryCacheDirectory? cache, string treePath) =>
        FileIndex.OpenAsync(Cached(cache, SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = RootKey.FromDirectory(treePath),
            CacheMode = CacheMode.Disabled
        } with
        { Producer = ProducerSelection.WalkOnly }, 1, volume: new VolumeKey('X'), volumeRootDirectory: treePath)), CancellationToken.None);

    static FileIndexOptions Cached(MemoryCacheDirectory? cache, FileIndexOptions options) => cache?.Apply(options) ?? options;
}
