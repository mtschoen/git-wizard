using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

// Retained cached repositories across Linux watch startup, split from ProgramWatchStartupTests to keep
// each fixture under 500 lines.
[TestFixture]
[NonParallelizable]
public class ProgramWatchStartupRetainedRepositoryTests : ProgramWatchStartupFixture
{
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
        var expandedFailedMarkRoot = PathAdmission.Evaluate(failedMarkRoot, PathAdmissionContext.SearchRoot).AdmittedPath!;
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
        var expandedSearchRoot = PathAdmission.Evaluate(_root, PathAdmissionContext.SearchRoot).AdmittedPath!;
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
        var expandedSearchRoot = PathAdmission.Evaluate(_root, PathAdmissionContext.SearchRoot).AdmittedPath!;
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
        var expandedSearchRoot = PathAdmission.Evaluate(_root, PathAdmissionContext.SearchRoot).AdmittedPath!;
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
}
