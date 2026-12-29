using System.Collections.Concurrent;
using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Discovery;

/// <summary>
/// Pins <see cref="DiscoveryPurpose.Current" />: warm-started MFT roots catch up from the journal
/// without rescanning, uncatchable or failing roots fall back to a rescan, double failures never
/// answer from stale blocks, <c>--no-mft</c> walks once, and cancellation stops the watch cleanly.
/// </summary>
[TestFixture]
[NonParallelizable]
public class CurrentDiscoveryCatchUpTests
{
    static readonly SyntheticJournalWindow Healthy = new(PackedIndexFixture.JournalIdentifier, 0, 5_000, 64, 8_192);
    static readonly SyntheticJournalWindow Lost = new(PackedIndexFixture.JournalIdentifier, 1_500, 5_000, 64, 8_192);

    PackedIndexFixture _files = null!;
    ConcurrentDictionary<char, SyntheticJournalWindow> _windows = null!;
    IDisposable _journalScope = null!;
    int _productions;
    bool _failNextProduction;

    [SetUp]
    public void SetUp()
    {
        _productions = 0;
        _failNextProduction = false;
        _files = new PackedIndexFixture();
        _files.AddMarker("repo-old");
        _files.BeforeProduceAsync = (_, _) =>
        {
            if (_failNextProduction)
            {
                throw new IOException("Synthetic rescan failure.");
            }

            Interlocked.Increment(ref _productions);
            return Task.CompletedTask;
        };
        _windows = new ConcurrentDictionary<char, SyntheticJournalWindow> { ['X'] = Healthy };
        _journalScope = JournalIsolation.OverrideJournalWindow(
            drive => _windows.TryGetValue(drive.Letter, out var window) ? window : null);
    }

    [TearDown]
    public void TearDown()
    {
        _journalScope.Dispose();
        _files.Dispose();
    }

    FileIndexOptions MftOptions(bool cacheOnly, ScriptedWatchSource? source = null) =>
        _files.ConfigureOptions(new FileIndexOptions
        {
            Root = RootKey.FromDirectory(_files.TreePath),
            CacheMode = cacheOnly ? CacheMode.ExistingOnly : CacheMode.Persistent,
            MftSource = SyntheticIndexSource.Create(_files.Producer, source)
        });

    FileIndexOptions WalkOptions(CacheMode cacheMode) =>
        _files.ConfigureOptions(new FileIndexOptions
        {
            Root = RootKey.FromDirectory(_files.TreePath),
            CacheMode = cacheMode,
            Producer = ProducerSelection.WalkOnly
        });

    async Task SeedMftCacheAsync()
    {
        await using var seed = await FileIndex.OpenAsync(MftOptions(cacheOnly: false), CancellationToken.None);
        Assert.That(_productions, Is.EqualTo(1));
    }

    RepositoryDiscoveryCoordinator CreateMftCoordinator(ScriptedWatchSource? source,
        Func<FileIndex, CancellationToken, Task>? afterOpen = null) =>
        new(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows MFT test must not crawl."),
            OpenIndexAsync = async (roots, cacheMode, _, token) =>
            {
                var index = await FileIndex.OpenAsync(MftOptions(cacheMode == CacheMode.ExistingOnly, source), token);
                if (afterOpen is not null)
                {
                    await afterOpen(index, token);
                }

                return new MftIndexSession([index], new CountingOwner(), roots, new Dictionary<string, string>());
            },
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

    DiscoveryRequest CurrentRequest(bool noMft = false) =>
        new(new GitWizardConfiguration { IncludeTempDirectories = true, SearchPaths = { _files.TreePath } },
            DiscoveryPurpose.Current,
            false,
            noMft,
            []);

    [Test]
    public async Task JournalCatchUp_BringsCachedBlockCurrentWithoutRescanningAndStopsWatch()
    {
        await SeedMftCacheAsync();
        _files.AddMarker("repo-new");
        var source = new ScriptedWatchSource();
        var coordinator = CreateMftCoordinator(source);

        var discoverTask = coordinator.DiscoverAsync(CurrentRequest(), null, TestContext.CurrentContext.CancellationToken);
        var watch = await source.WaitForStartAsync('X', 1, TestContext.CurrentContext.CancellationToken);
        await watch.PublishBatchAsync([
            PackedIndexFixture.Entry(500, 5, "repo-new", SyntheticJournalReason.FileCreate, directory: true),
            PackedIndexFixture.Entry(501, 500, ".git", SyntheticJournalReason.FileCreate, directory: true)
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
        await watch.PublishCaughtUpAsync(TestContext.CurrentContext.CancellationToken);

        await using var result = await discoverTask;
        var index = result.DetachIndexSession()!.Indices.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty));
            Assert.That(result.Inventory.Paths, Does.Contain(Path.Combine(_files.TreePath, "repo-old")).IgnoreCase);
            Assert.That(result.Inventory.Paths, Does.Contain(Path.Combine(_files.TreePath, "repo-new")).IgnoreCase);
            Assert.That(_productions, Is.EqualTo(1), "Catch-up must not trigger a full rescan.");
            Assert.That(result.Inventory.Observations.Single().Source, Is.EqualTo(DiscoverySource.Replay));
            Assert.That(index.Status.Watch.IsRequested, Is.False);
            Assert.That(index.Status.Watch.State, Is.EqualTo(WatchState.NotStarted));
        }
    }

    [Test]
    public async Task LostCheckpointAtOpen_RescansDirectlyWithoutStartingWatch()
    {
        await SeedMftCacheAsync();
        _files.AddMarker("repo-new");
        _windows['X'] = Lost;
        var source = new ScriptedWatchSource();
        var coordinator = CreateMftCoordinator(source);

        await using var result = await coordinator.DiscoverAsync(CurrentRequest(), null, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty));
            Assert.That(result.Inventory.Paths, Does.Contain(Path.Combine(_files.TreePath, "repo-new")).IgnoreCase);
            Assert.That(_productions, Is.EqualTo(2));
            Assert.That(source.Starts, Is.Empty);
            Assert.That(result.Inventory.Observations.Single().Source, Is.EqualTo(DiscoverySource.Scan));
        }
    }

    /// <summary>
    /// A volume fault queues automatic recovery, which can replace the watch before the coordinator starts
    /// waiting on it. No test step catches a replacement up, so its start is refused: the coordinator's wait
    /// then ends in a failure whichever of the two gets there first.
    /// </summary>
    static void FailVolumeWithoutReplacement(ScriptedWatchSource source, ScriptedVolumeWatch watch)
    {
        source.StartFailure = _ => new IOException("Replacement watch start failed.");
        watch.FailVolume(new IOException("Journal read fault."));
    }

    public enum CatchUpFaultKind
    {
        StartFailure = 0,
        ChannelLoss = 1,
        VolumeFault = 2
    }

    [TestCase(CatchUpFaultKind.StartFailure)]
    [TestCase(CatchUpFaultKind.ChannelLoss)]
    [TestCase(CatchUpFaultKind.VolumeFault)]
    public async Task WatchOrCatchUpFailure_StopsWatchAndFallsBackToRescan(CatchUpFaultKind faultKind)
    {
        await SeedMftCacheAsync();
        _files.AddMarker("repo-new");
        var source = new ScriptedWatchSource();
        if (faultKind == CatchUpFaultKind.StartFailure)
        {
            source.StartFailure = _ => new IOException("Watch start failed.");
        }

        var coordinator = CreateMftCoordinator(source);
        var discoverTask = coordinator.DiscoverAsync(CurrentRequest(), null, TestContext.CurrentContext.CancellationToken);

        if (faultKind != CatchUpFaultKind.StartFailure)
        {
            var watch = await source.WaitForStartAsync('X', 1, TestContext.CurrentContext.CancellationToken);
            if (faultKind == CatchUpFaultKind.ChannelLoss)
            {
                watch.LoseChannel(new IOException("Watch channel closed."));
            }
            else
            {
                FailVolumeWithoutReplacement(source, watch);
            }
        }

        await using var result = await discoverTask;
        var index = result.DetachIndexSession()!.Indices.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty));
            Assert.That(result.Inventory.Paths, Does.Contain(Path.Combine(_files.TreePath, "repo-new")).IgnoreCase);
            if (faultKind == CatchUpFaultKind.VolumeFault)
            {
                // A Volume fault queues automatic recovery before StopWatchingAsync drains it, so
                // BeforeProduceAsync may have been entered by the cancelled recovery before fallback rescan.
                Assert.That(_productions, Is.GreaterThanOrEqualTo(2));
            }
            else
            {
                Assert.That(_productions, Is.EqualTo(2), "Fallback rescan must run once.");
            }
            Assert.That(result.Inventory.Observations.Single().Source, Is.EqualTo(DiscoverySource.Scan));
            Assert.That(index.Status.Watch.IsRequested, Is.False);
            Assert.That(index.Status.Watch.State, Is.EqualTo(WatchState.NotStarted));
        }
    }

    [Test]
    public async Task VolumeFaultRecoveredBeforeCoordinatorWaits_StillFallsBackToRescan()
    {
        await SeedMftCacheAsync();
        _files.AddMarker("repo-new");
        var source = new ScriptedWatchSource();
        // Running the fault and its whole recovery before the coordinator gets the session puts the recovery
        // ahead of the coordinator's catch-up wait, an order thread scheduling otherwise decides.
        var coordinator = CreateMftCoordinator(source, async (index, token) =>
        {
            var restartRefused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            index.WatchChanged += change =>
            {
                if (change.Fault?.Kind == WatchFaultKind.Recovery)
                {
                    restartRefused.TrySetResult();
                }
            };
            await index.StartWatchingAsync(token);
            FailVolumeWithoutReplacement(source, await source.WaitForStartAsync('X', 1, token));
            await await Task.WhenAny(restartRefused.Task, source.WaitForStartAsync('X', 2, token));
        });

        await using var result = await coordinator.DiscoverAsync(CurrentRequest(), null, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Paths, Does.Contain(Path.Combine(_files.TreePath, "repo-new")).IgnoreCase);
            Assert.That(result.Inventory.Observations.Single().Source, Is.EqualTo(DiscoverySource.Scan));
            Assert.That(_productions, Is.EqualTo(3), "The seed, the automatic recovery and the fallback rescan.");
        }
    }

    [Test]
    public async Task CachedWalkBlock_RescansToIncludeNewRepository()
    {
        await using (var seed = await FileIndex.OpenAsync(WalkOptions(CacheMode.Persistent), CancellationToken.None))
        {
            Assert.That(seed.Status.Producer, Is.EqualTo(ProducerKind.Walk));
        }

        _files.AddMarker("repo-new");
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows index walk must not call CrawlRootAsync."),
            OpenIndexAsync = async (roots, cacheMode, _, token) =>
            {
                var index = await FileIndex.OpenAsync(WalkOptions(cacheMode), token);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(index.Status.Block?.Origin, Is.EqualTo(BlockOrigin.WarmStartedFromCache));
                    Assert.That(index.Status.Watch.IsSupported, Is.False);
                }
                return new MftIndexSession([index], null, roots, new Dictionary<string, string>());
            },
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        await using var result = await coordinator.DiscoverAsync(CurrentRequest(), null, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty));
            Assert.That(result.Inventory.Paths, Does.Contain(Path.Combine(_files.TreePath, "repo-new")).IgnoreCase);
            Assert.That(result.Inventory.Observations.Single().Source, Is.EqualTo(DiscoverySource.Scan));
        }
    }

    [Test]
    public async Task CatchUpAndFallbackRescanBothFail_IsUnusableAndNeverAnswersStale()
    {
        await SeedMftCacheAsync();
        _files.AddMarker("repo-new");
        _failNextProduction = true;
        var source = new ScriptedWatchSource
        {
            StartFailure = _ => new IOException("Watch start failed.")
        };
        var coordinator = CreateMftCoordinator(source);

        await using var result = await coordinator.DiscoverAsync(CurrentRequest(), null, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(result.Inventory.Paths, Is.Empty);
            Assert.That(result.Inventory.Errors, Is.Not.Empty);
        }
    }

    [Test]
    public async Task NoMft_CurrentPurpose_WalksOnceWithoutSecondScan()
    {
        var opens = 0;
        var walkProgressCompletions = 0;
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows --no-mft uses index walk."),
            OpenIndexAsync = async (roots, cacheMode, _, token) =>
            {
                Interlocked.Increment(ref opens);
                Assert.That(cacheMode, Is.EqualTo(CacheMode.Disabled));
                var options = WalkOptions(cacheMode) with
                {
                    ScanProgress = new Progress<IndexScanProgress>(_ => Interlocked.Increment(ref walkProgressCompletions))
                };
                var index = await FileIndex.OpenAsync(options, token);
                return new MftIndexSession([index], null, roots, new Dictionary<string, string>());
            },
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        await using var result = await coordinator.DiscoverAsync(CurrentRequest(noMft: true), null, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty));
            Assert.That(opens, Is.EqualTo(1));
            Assert.That(result.Inventory.Observations.Single().Source, Is.EqualTo(DiscoverySource.Scan));
            Assert.That(result.Inventory.RootStatuses.Single().IndexStatus?.Block?.Origin, Is.EqualTo(BlockOrigin.ProducedByScan));
        }
    }

    [Test]
    public async Task CancellationDuringCatchUp_StopsWatchWithoutFallbackRescan()
    {
        await SeedMftCacheAsync();
        var source = new ScriptedWatchSource();
        var sawStoppedWatch = false;
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows MFT test must not crawl."),
            OpenIndexAsync = async (roots, cacheMode, _, token) =>
            {
                var openedIndex = await FileIndex.OpenAsync(MftOptions(cacheMode == CacheMode.ExistingOnly, source), token);
                openedIndex.WatchChanged += change =>
                {
                    if (!change.Watch.IsRequested && change.Watch.State == WatchState.NotStarted)
                    {
                        sawStoppedWatch = true;
                    }
                };
                return new MftIndexSession([openedIndex], new CountingOwner(), roots, new Dictionary<string, string>());
            },
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        using var cancellation = new CancellationTokenSource();
        var discoverTask = coordinator.DiscoverAsync(CurrentRequest(), null, cancellation.Token);
        var watch = await source.WaitForStartAsync('X', 1, TestContext.CurrentContext.CancellationToken);
        // The watch is handed out before the index starts reading it, and a watch cancelled in between is
        // disposed unread, so ReadEnded never completes. A consumed batch proves the read is running.
        await watch.PublishBatchAsync([], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1002),
            TestContext.CurrentContext.CancellationToken);
        await cancellation.CancelAsync();

        Assert.CatchAsync<OperationCanceledException>(async () => await discoverTask);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_productions, Is.EqualTo(1), "Cancellation during catch-up must not trigger a fallback rescan.");
            Assert.That(watch.ReadEnded.IsCompletedSuccessfully, Is.True);
            Assert.That(await watch.ReadEnded, Is.True);
            Assert.That(sawStoppedWatch, Is.True);
        }
    }
}
