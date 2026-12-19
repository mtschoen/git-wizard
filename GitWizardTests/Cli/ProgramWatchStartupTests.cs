using GitWizard;
using GitWizard.CLI;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using LibGit2Sharp;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests;

[TestFixture]
[NonParallelizable]
public class ProgramWatchStartupTests
{
    LocalFilesSandbox? _sandbox;
    MemoryCacheDirectory? _cache;
    string? _previousInvokingUser;
    string _root = null!;

    [SetUp]
    public void SetUp()
    {
        VolumeChangeSourceFactory._isElevatedOverride = () => true;
        _previousInvokingUser = Environment.GetEnvironmentVariable(ElevatedDataFolderOwnership.InvokingUserVariable);
        Environment.SetEnvironmentVariable(ElevatedDataFolderOwnership.InvokingUserVariable, null);
        _sandbox = new LocalFilesSandbox();
        _cache = new MemoryCacheDirectory(new FrozenCacheClock());
        _root = Path.Combine(_sandbox.Path, "search");
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            GitWizardLog.SilentMode = true;
            _cache?.Dispose();
            _cache = null;
            _sandbox?.Dispose();
            _sandbox = null;
        }
        finally
        {
            Environment.SetEnvironmentVariable(ElevatedDataFolderOwnership.InvokingUserVariable, _previousInvokingUser);
            VolumeChangeSourceFactory.ResetToDefaults();
        }
    }

    static RepositoryDiscoveryCoordinator CreateWindowsCoordinator(
        Func<IReadOnlyList<string>, CacheMode, IProgress<IndexScanProgress>?, CancellationToken, Task<MftIndexSession>> openIndexAsync,
        Func<string, RepositoryCandidateKind, bool>? candidateExists = null) =>
        new(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            OpenIndexAsync = openIndexAsync,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled"),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = candidateExists ?? RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

    static RepositoryDiscoveryCoordinator CreateCoordinator(PackedIndexFixture files) =>
        CreateWindowsCoordinator((roots, _, _, _) => files.OpenDirectorySessionAsync(roots), (path, _) => Directory.Exists(path));

    // Discover before arming so repositories created since the last cache write are tracked.
    static async Task<List<string>> LoadTrackedRepositoryPathsAsync(
        GitWizardConfiguration configuration, RepositoryDiscoveryCoordinator coordinator)
    {
        var retainedRoots = await LocalFiles.GetCachedRepositoryPathsAsync() ?? [];
        await using var startup = await coordinator.PrepareWatchAsync(
            new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, retainedRoots), null, CancellationToken.None);
        return [.. startup.Inventory.Paths];
    }

    static RepositoryDiscoveryCoordinator CreateLinuxCoordinator(
        Func<IVolumeChangeSource> createSource,
        Func<DiscoveryRequest, string, CancellationToken, Task<RecursiveDiscovery>> crawlRootAsync) =>
        new(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = crawlRootAsync,
            CreateLinuxSource = createSource,
            OpenIndexAsync = (_, _, _, _) => throw new PlatformNotSupportedException(),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists
        });

    sealed class CreationRepairRecorder
    {
        readonly Lock _gate = new();
        readonly HashSet<string> _repairedPaths = new(StringComparer.Ordinal);
        readonly List<(uint UserId, string[] NewlyRepaired)> _batches = [];
        readonly TaskCompletionSource _logFileRepaired = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task LogFileRepaired => _logFileRepaired.Task;

        public int Reassign(string folder, uint userId)
        {
            lock (_gate)
            {
                string[] existing = Directory.Exists(folder)
                    ? [folder, .. Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)]
                    : [];
                var newlyRepaired = existing.Where(_repairedPaths.Add).ToArray();
                _batches.Add((userId, newlyRepaired));
                if (newlyRepaired.Any(path => Path.GetFileName(path).StartsWith("GitWizardLog_", StringComparison.Ordinal)))
                {
                    _logFileRepaired.TrySetResult();
                }
                return 0;
            }
        }

        public (uint UserId, string[] NewlyRepaired)[] Snapshot()
        {
            lock (_gate)
            {
                return [.. _batches];
            }
        }
    }

    [Test]
    public async Task RunWatchCommandAsync_FreshDataFolder_RepairsEachEntryAtCreation_Issue624()
    {
        var freshHome = Path.Combine(_sandbox!.Path, "fresh-home");
        var repositoryPath = SearchPaths.NormalizePath(Directory.CreateDirectory(Path.Combine(_root, "watched-repository")).FullName);
        Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));
        var recorder = new CreationRepairRecorder();
        var source = new ScriptedVolumeChangeSource { KeepWatching = true };
        var coordinator = CreateLinuxCoordinator(
            () => source,
            async (_, _, cancellationToken) =>
            {
                await recorder.LogFileRepaired.WaitAsync(cancellationToken);
                return new RecursiveDiscovery([repositoryPath], [], new Dictionary<string, string>());
            });
        var originalLogMethod = GitWizardLog.LogMethod;
        GitWizardLog.CloseCurrentLogFile();
        Environment.SetEnvironmentVariable("GITWIZARD_HOME", freshHome);
        Environment.SetEnvironmentVariable(ElevatedDataFolderOwnership.InvokingUserVariable, "1000");
        GitWizardLog.LogMethod = _ => { };
        GitWizardLog.SilentMode = false;
        try
        {
            using var cancellation = new CancellationTokenSource();
            await using var stdout = new StringWriter();
            await using var stderr = new StringWriter();
            var configuration = new GitWizardConfiguration { SearchPaths = { _root }, IncludeTempDirectories = true };
            var watchTask = Program.RunWatchCommandAsync(CliParser.Parse(["--watch"]), configuration, coordinator,
                (stdout, stderr), () => Program.BeginDataFolderOwnership(recorder.Reassign, _ => new MemoryStream()), cancellation.Token);
            await source.WatchStarted;
            var whileWatching = recorder.Snapshot();
            var logFolderPath = LocalFiles.GetLogFolderPath();
            var logFilePath = Directory.GetFiles(logFolderPath, "GitWizardLog_*.log").Single();
            var listPath = LocalFiles.GetCachedRepositoryListPath();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(watchTask.IsCompleted, Is.False);
                Assert.That(whileWatching.Select(batch => batch.UserId), Is.EqualTo([1000u, 1000u, 1000u, 1000u, 1000u]));
                Assert.That(whileWatching.Select(batch => batch.NewlyRepaired),
                    Is.EqualTo((string[][])[[], [freshHome], [logFolderPath], [logFilePath], [listPath]]));
            }

            await cancellation.CancelAsync();
            var exitCode = await watchTask;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.Zero);
                Assert.That(LocalFiles.LocalEntryCreated, Is.Null);
                Assert.That(await File.ReadAllTextAsync(listPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(repositoryPath));
            }
        }
        finally
        {
            GitWizardLog.CloseCurrentLogFile();
            GitWizardLog.LogMethod = originalLogMethod;
            Environment.SetEnvironmentVariable("GITWIZARD_HOME", _sandbox.Path);
        }
    }

    [Test]
    public void BeginDataFolderOwnership_ReassignmentFailure_LogsError()
    {
        Environment.SetEnvironmentVariable(ElevatedDataFolderOwnership.InvokingUserVariable, "1000");
        var messages = new List<string>();
        var originalLogMethod = GitWizardLog.LogMethod;
        var originalTypedLogMethod = GitWizardLog.TypedLogMethod;
        GitWizardLog.LogMethod = message => messages.Add(message ?? string.Empty);
        GitWizardLog.TypedLogMethod = null;
        GitWizardLog.SilentMode = false;
        try
        {
            using var ownership = Program.BeginDataFolderOwnership((_, _) => 1, _ => new MemoryStream());

            Assert.That(messages, Has.All.Contains("Could not return 1 file(s)"));
            Assert.That(messages, Is.Not.Empty);
        }
        finally
        {
            GitWizardLog.LogMethod = originalLogMethod;
            GitWizardLog.TypedLogMethod = originalTypedLogMethod;
        }
    }

    [Test]
    public async Task LoadTrackedRepositoryPathsAsync_ColdPath_DiscoversRepositoryAndWritesList()
    {
        using var files = new PackedIndexFixture();
        var freshMarker = files.AddMarker("fresh");
        var fresh = SearchPaths.NormalizePath(Path.GetDirectoryName(freshMarker)!);
        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath }, IncludeTempDirectories = true };
        var coordinator = CreateCoordinator(files);

        var paths = await LoadTrackedRepositoryPathsAsync(config, coordinator);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paths, Does.Contain(fresh).IgnoreCase);
            Assert.That(cached, Does.Contain(fresh).IgnoreCase);
        }
    }

    [Test]
    public async Task LoadTrackedRepositoryPathsAsync_WarmReplay_DiscoversRepositoryCreatedAfterCacheWrite()
    {
        using var files = new PackedIndexFixture();
        var existingDir = Path.Combine(files.TreePath, "existing");
        Directory.CreateDirectory(Path.Combine(existingDir, ".git"));
        var existing = SearchPaths.NormalizePath(existingDir);
        await LocalFiles.SaveCachedRepositoryPathsAsync([existing]);

        var freshMarker = files.AddMarker("fresh");
        var fresh = SearchPaths.NormalizePath(Path.GetDirectoryName(freshMarker)!);

        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var session = await files.OpenDirectorySessionAsync([files.TreePath], scripted);

        var coordinator = CreateWindowsCoordinator((_, _, _, _) => Task.FromResult(session));

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath }, IncludeTempDirectories = true };
        var paths = await LoadTrackedRepositoryPathsAsync(config, coordinator);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paths, Is.EquivalentTo([existing, fresh]).IgnoreCase);
            Assert.That(cached, Is.EquivalentTo([existing, fresh]).IgnoreCase);
        }
    }

    [Test]
    public async Task LoadTrackedRepositoryPathsAsync_LinuxMarksFirst_DiscoversTempRepo()
    {
        var repoPath = Path.Combine(_root, "linux-repo");
        Repository.Init(repoPath);
        var normalized = SearchPaths.NormalizePath(repoPath);

        var source = new DiagnosticVolumeChangeSource();
        var marksInstalled = false;

        var coordinator = CreateLinuxCoordinator(
            () =>
            {
                marksInstalled = true;
                return source;
            },
            (_, _, _) =>
            {
                Assert.That(marksInstalled, Is.True, "Marks must be installed before recursive crawling.");
                return Task.FromResult(new RecursiveDiscovery([normalized], [], new Dictionary<string, string>()));
            });

        var config = new GitWizardConfiguration { SearchPaths = { _root } };
        var paths = await LoadTrackedRepositoryPathsAsync(config, coordinator);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paths, Is.EquivalentTo([normalized]));
            Assert.That(cached, Is.EquivalentTo([normalized]));
        }
    }

    // Issue 646: a repository deleted since the last run must leave the cached list without a startup error.
    [Test]
    public async Task LoadTrackedRepositoryPathsAsync_LinuxDeletedRetainedRepository_IsDroppedWithoutError()
    {
        var survivor = SearchPaths.NormalizePath(Path.Combine(_root, "survivor"));
        Repository.Init(survivor);
        var deleted = SearchPaths.NormalizePath(Path.Combine(_root, "deleted"));
        Repository.Init(deleted);
        await LocalFiles.SaveCachedRepositoryPathsAsync([survivor, deleted]);
        Directory.Delete(deleted, true);

        var retainedRoots = await LocalFiles.GetCachedRepositoryPathsAsync() ?? [];
        var request = new DiscoveryRequest(
            new GitWizardConfiguration { SearchPaths = { _root } }, DiscoveryPurpose.Watch, false, false, retainedRoots);

        var source = new DiagnosticVolumeChangeSource { ReportMissingDirectories = true };
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = (_, _, _) => Task.FromResult(new RecursiveDiscovery([], [], new Dictionary<string, string>())),
            OpenIndexAsync = (_, _, _, _) => throw new PlatformNotSupportedException(),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => source
        });

        await using var startup = await coordinator.PrepareWatchAsync(request, null, CancellationToken.None);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Errors, Is.Empty);
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty));
            Assert.That(startup.Inventory.Paths, Is.EquivalentTo([survivor]).IgnoreCase);
            Assert.That(cached, Is.EquivalentTo([survivor]).IgnoreCase);
        }
    }

    // A missing repository under a search root that failed expansion or failed to mark may sit on an
    // unmounted volume, so partial discovery keeps it cached while pruning a deleted repository under a healthy root.
    [Test]
    public async Task LoadTrackedRepositoryPathsAsync_LinuxMissingRepositoryUnderFailedSearchRoot_StaysCached()
    {
        var survivor = SearchPaths.NormalizePath(Path.Combine(_root, "survivor"));
        Repository.Init(survivor);
        var deletedUnderHealthy = SearchPaths.NormalizePath(Path.Combine(_root, "deleted"));
        var failedMarkRoot = Directory.CreateDirectory(Path.Combine(_sandbox!.Path, "failed-mark")).FullName;
        var missingUnderFailedMark = SearchPaths.NormalizePath(Path.Combine(failedMarkRoot, "missing-mark"));
        var offlineRoot = Path.Combine(_sandbox.Path, "offline");
        var missingUnderOffline = SearchPaths.NormalizePath(Path.Combine(offlineRoot, "missing-offline"));
        string[] initialCached = [survivor, deletedUnderHealthy, missingUnderFailedMark, missingUnderOffline];
        await LocalFiles.SaveCachedRepositoryPathsAsync(initialCached);

        var configuration = new GitWizardConfiguration
        {
            SearchPaths =
            {
                _root,
                failedMarkRoot,
                $"%GITWIZARD_HOME%{Path.DirectorySeparatorChar}offline{Path.DirectorySeparatorChar}"
            }
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, initialCached);
        var source = new DiagnosticVolumeChangeSource { ReportMissingDirectories = true };
        var expandedFailedMarkRoot = SearchPaths.ExpandSearchPath(failedMarkRoot)!;
        source.ArmErrors[expandedFailedMarkRoot] = "fanotify_mark failed (errno 1).";

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = (_, root, _) => WatchPath.StringComparer.Equals(root, expandedFailedMarkRoot)
                ? throw new AssertionException("A root that failed to mark must not be crawled.")
                : Task.FromResult(new RecursiveDiscovery([survivor], [], new Dictionary<string, string>())),
            OpenIndexAsync = (_, _, _, _) => throw new PlatformNotSupportedException(),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => source
        });

        await using var startup = await coordinator.PrepareWatchAsync(request, null, CancellationToken.None);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Source, Is.Not.Null);
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
            Assert.That(startup.Inventory.Paths, Is.EquivalentTo([survivor]).IgnoreCase);
            Assert.That(cached, Is.EquivalentTo([survivor, missingUnderFailedMark, missingUnderOffline]).IgnoreCase);
        }
    }

    [Test]
    public async Task PrepareWatchAsync_LinuxAllMarksFailWithUnrelatedDeletedRetainedRoot_StaysUnusable()
    {
        var existingRetained = Directory.CreateDirectory(Path.Combine(_sandbox!.Path, "retained-existing")).FullName;
        var staleRetained = SearchPaths.NormalizePath(Path.Combine(_sandbox.Path, "outside", "deleted-repository"));
        await LocalFiles.SaveCachedRepositoryPathsAsync([existingRetained, staleRetained]);

        var configuration = new GitWizardConfiguration { SearchPaths = { _root } };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, [existingRetained, staleRetained]);
        var source = new DiagnosticVolumeChangeSource();
        var expandedSearchRoot = SearchPaths.ExpandSearchPath(_root)!;
        var expandedExistingRetained = SearchPaths.ExpandIgnoredPath(existingRetained)!;
        source.ArmErrors[expandedSearchRoot] = "fanotify_mark failed (errno 1).";
        source.ArmErrors[expandedExistingRetained] = "fanotify_mark failed (errno 1).";

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("A root that failed to mark must not be crawled."),
            OpenIndexAsync = (_, _, _, _) => throw new PlatformNotSupportedException(),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => source
        });

        await using var startup = await coordinator.PrepareWatchAsync(request, null, CancellationToken.None);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Source, Is.Null);
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(startup.Inventory.Observations.Any(observation => observation.Complete), Is.False);
            Assert.That(cached, Is.EquivalentTo([existingRetained, staleRetained]).IgnoreCase);
        }
    }

    [TestCase("restored-repository", true)]
    [TestCase("restored-repository", false)]
    [TestCase("search/restored-repository", false)]
    [TestCase("search", false)]
    public async Task PrepareWatchAsync_LinuxRepositoryRestoredDuringArm_StaysCachedAndIsPublishedOnlyIfArmed(
        string relativePath, bool directoryExistsBeforeArm)
    {
        var restored = Path.GetFullPath(relativePath, _sandbox!.Path);
        var isSearchRoot = WatchPath.StringComparer.Equals(restored, _root);
        if (directoryExistsBeforeArm)
        {
            Directory.CreateDirectory(restored);
        }
        var expandedSearchRoot = SearchPaths.ExpandSearchPath(_root)!;
        var expandedRestored = SearchPaths.ExpandIgnoredPath(restored)!;
        await LocalFiles.SaveCachedRepositoryPathsAsync([expandedRestored]);

        var source = new DiagnosticVolumeChangeSource
        {
            ReportMissingDirectories = true,
            Arming = () => Repository.Init(restored)
        };
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = async (request, root, token) =>
            {
                var crawl = await EnumerationDiscovery.DiscoverAsync(request, root, token, configureOptions: _cache!.Apply);
                if (WatchPath.Parse(restored).IsUnderOrEqual(WatchPath.Parse(root)))
                {
                    Assert.That(crawl.Paths, Does.Contain(expandedRestored).IgnoreCase);
                }
                return crawl;
            },
            OpenIndexAsync = (_, _, _, _) => throw new PlatformNotSupportedException(),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => source
        });

        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { _root },
            IncludeTempDirectories = true
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, [expandedRestored]);
        var progress = new SynchronousProgress<WatchStartupProgress>(update =>
        {
            if (isSearchRoot && update.Phase == WatchStartupPhase.Opening)
            {
                Directory.Delete(restored);
            }
        });
        await using var startup = await coordinator.PrepareWatchAsync(request, null, progress, CancellationToken.None);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            string[] armed = directoryExistsBeforeArm ? [expandedSearchRoot, expandedRestored] : [expandedSearchRoot];
            var shouldPublish = directoryExistsBeforeArm || isSearchRoot;
            string[] published = shouldPublish ? [expandedRestored] : [];
            Assert.That(source.ArmedVolumes, Is.EquivalentTo(armed).IgnoreCase);
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(shouldPublish ? DiscoveryOutcome.CompleteNonempty : DiscoveryOutcome.Partial));
            Assert.That(startup.Inventory.Paths, Is.EquivalentTo(published).IgnoreCase);
            Assert.That(cached, Is.EquivalentTo([expandedRestored]).IgnoreCase);
        }
    }

    [TestCase(typeof(UnauthorizedAccessException))]
    [TestCase(typeof(IOException))]
    public async Task PrepareWatchAsync_LinuxRetainedPathWithIndeterminatePresence_IsSubmittedForArming(Type exceptionType)
    {
        var survivor = SearchPaths.NormalizePath(Path.Combine(_root, "survivor"));
        Repository.Init(survivor);
        var inaccessibleRetained = SearchPaths.ExpandIgnoredPath(Path.Combine(_sandbox!.Path, "restricted", "repository"))!;
        var expandedSearchRoot = SearchPaths.ExpandSearchPath(_root)!;
        await LocalFiles.SaveCachedRepositoryPathsAsync([survivor, inaccessibleRetained]);

        var source = new DiagnosticVolumeChangeSource();
        source.ArmErrors[inaccessibleRetained] = "fanotify_mark failed (errno 13).";

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = (_, _, _) => Task.FromResult(new RecursiveDiscovery([survivor], [], new Dictionary<string, string>())),
            OpenIndexAsync = (_, _, _, _) => throw new PlatformNotSupportedException(),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            GetFileAttributes = path => WatchPath.StringComparer.Equals(path, inaccessibleRetained)
                ? throw (Exception)Activator.CreateInstance(exceptionType, "Stat failed")!
                : File.GetAttributes(path),
            CreateLinuxSource = () => source
        });

        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { _root },
            IncludeTempDirectories = true
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, [survivor, inaccessibleRetained]);
        await using var startup = await coordinator.PrepareWatchAsync(request, null, CancellationToken.None);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.ArmedVolumes, Is.EquivalentTo([expandedSearchRoot, survivor, inaccessibleRetained]).IgnoreCase);
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
            Assert.That(cached, Is.EquivalentTo([survivor, inaccessibleRetained]).IgnoreCase);
        }
    }

    [Test]
    public async Task PrepareWatchAsync_Refusal_NoSecondSourceCreation()
    {
        using var files = new PackedIndexFixture();
        var openCount = 0;
        var coordinator = CreateWindowsCoordinator((_, _, _, _) =>
        {
            Interlocked.Increment(ref openCount);
            throw new InvalidOperationException("MFT access denied");
        });

        var request = new DiscoveryRequest(new GitWizardConfiguration { SearchPaths = { files.TreePath } }, DiscoveryPurpose.Watch, false, false, []);
        await using var startup = await coordinator.PrepareWatchAsync(request, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(openCount, Is.EqualTo(1));
            Assert.That(startup.Source, Is.Null);
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
        }
    }

    [Test]
    public async Task PrepareWatchAsync_PartialHealthyDrive_ArmsHealthyDriveOnly()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("c-repo");
        var dRoot = Directory.CreateDirectory(Path.Combine(files.DirectoryPath, "d-repos")).FullName;

        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var session = await StatusSessions.OpenRequestedAsync(files, [files.TreePath, dRoot],
            [('C', SyntheticDriveBehavior.Ready), ('D', SyntheticDriveBehavior.ProducerFails)], scripted);

        var coordinator = CreateWindowsCoordinator((_, _, _, _) => Task.FromResult(session));

        var request = new DiscoveryRequest(new GitWizardConfiguration { SearchPaths = { files.TreePath, dRoot } }, DiscoveryPurpose.Watch, false, false, []);
        await using var startup = await coordinator.PrepareWatchAsync(request, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
            Assert.That(startup.Source, Is.Not.Null);
            Assert.That(startup.WatchVolumes, Is.EquivalentTo(["C"]));
        }
    }

    [Test]
    public async Task RunWatchAsync_EmptySuccess_DoesNotConsumeWatchEvents()
    {
        using var files = new PackedIndexFixture();
        var coordinator = CreateCoordinator(files);
        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var runConfig = CliParser.Parse(["--watch"]);

        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await Program.RunCommandCoreAsync(runConfig, config, coordinator, stdout, stderr, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero);
            Assert.That(stdout.ToString(), Does.Contain("No tracked repositories found; nothing to watch."));
        }
    }

    [Test]
    public void GetUnsupportedPlatformMessage_UnsupportedPlatform_ReturnsExactMessage()
    {
        var message = Program.GetUnsupportedPlatformMessage(isWindows: false, isLinux: false);

        Assert.That(message, Is.EqualTo("--watch requires Windows or Linux."));
    }

    [Test]
    public void GetUnsupportedPlatformMessage_WindowsPlatform_ReturnsNull()
    {
        var message = Program.GetUnsupportedPlatformMessage(isWindows: true, isLinux: false);

        Assert.That(message, Is.Null);
    }

    [Test]
    public void GetUnsupportedPlatformMessage_LinuxPlatform_ReturnsNull()
    {
        var message = Program.GetUnsupportedPlatformMessage(isWindows: false, isLinux: true);

        Assert.That(message, Is.Null);
    }

    [Test]
    public async Task RunWatchAsync_CachedRepositoryOutsideSearchRoots_StaysInDriveSetAndList()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("search-repo");
        var retainedRoot = Path.Combine(files.DirectoryPath, "elsewhere", "cached-repo");
        Directory.CreateDirectory(Path.Combine(retainedRoot, ".git"));
        var normalizedRetained = SearchPaths.NormalizePath(retainedRoot);
        await LocalFiles.SaveCachedRepositoryPathsAsync([normalizedRetained]);

        var treePath = files.TreePath;
        IReadOnlyList<string>? requestedDrives = null;
        var coordinator = CreateWindowsCoordinator((drives, _, _, _) =>
        {
            requestedDrives = drives;
            throw new InvalidOperationException("MFT access denied");
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath }, IncludeTempDirectories = true };
        var runConfig = CliParser.Parse(["--watch"]);

        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await Program.RunWatchAsync(runConfig, config, coordinator, stdout, stderr, CancellationToken.None);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(requestedDrives, Is.EquivalentTo([treePath, retainedRoot]).IgnoreCase,
                "The retained directory must join the configured search roots.");
            Assert.That(exitCode, Is.EqualTo(1), "An unusable discovery exits nonzero.");
            Assert.That(cached, Is.Not.Null, "An unusable discovery preserves the previous repository list.");
            Assert.That(cached, Does.Contain(normalizedRetained).IgnoreCase);
        }
    }

    [Test]
    public async Task LoadTrackedRepositoryPathsAsync_EmptyDiscoveryClearsStaleCache()
    {
        using var files = new PackedIndexFixture();
        var missing = SearchPaths.NormalizePath(Path.Combine(files.TreePath, "missing"));
        await LocalFiles.SaveCachedRepositoryPathsAsync([missing]);

        var coordinator = CreateCoordinator(files);
        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var paths = await LoadTrackedRepositoryPathsAsync(config, coordinator);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paths, Is.Empty);
            Assert.That(cached, Is.Null);
        }
    }
}
