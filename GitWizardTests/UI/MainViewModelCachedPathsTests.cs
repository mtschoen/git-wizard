using System.Text.Json;
using GitWizard;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;
using LibGit2Sharp;
using MFTLibTestExtensions;

namespace GitWizardTests;

// Refresh tests are split by concern because the combined fixture exceeds 500 lines.
// Covers RefreshCoordinator.cs cache publication and cleanup.
[NonParallelizable]
public class MainViewModelCachedPathsTests
{

    [Test]
    public async Task UpdateCachedPathsAfterScan_RemovesNonRepositoryPaths()
    {
        using var sandbox = new LocalFilesSandbox();
        const string validPath = "/valid/repo";
        const string stalePath = "/stale/not-a-repo";

        // Write a repositories.txt with both valid and stale paths.
        await LocalFiles.SaveCachedRepositoryPathsAsync([validPath, stalePath]);

        // Call UpdateCachedPathsAfterScan with the stale path in NonRepositoryPaths.
        await RefreshCoordinator.UpdateCachedPathsAfterScanAsync(
            deletedPaths: [],
            renamedOldPaths: [],
            nonRepositoryPaths: [stalePath]);

        // The stale path should be removed from the cache file.
        var cachedPaths = await LocalFiles.GetCachedRepositoryPathsAsync();
        Assert.That(cachedPaths, Is.Not.Null);
        Assert.That(cachedPaths, Does.Not.Contain(stalePath));
        Assert.That(cachedPaths, Does.Contain(validPath));

    }

    [Test]
    public async Task UpdateCachedPathsAfterScan_RemovesDeletedPaths()
    {
        using var sandbox = new LocalFilesSandbox();
        const string validPath = "/valid/repo";
        const string deletedPath = "/deleted/repo";

        await LocalFiles.SaveCachedRepositoryPathsAsync([validPath, deletedPath]);

        await RefreshCoordinator.UpdateCachedPathsAfterScanAsync(
            deletedPaths: [deletedPath],
            renamedOldPaths: [],
            nonRepositoryPaths: []);

        var cachedPaths = await LocalFiles.GetCachedRepositoryPathsAsync();
        Assert.That(cachedPaths, Is.Not.Null);
        Assert.That(cachedPaths, Does.Not.Contain(deletedPath));
        Assert.That(cachedPaths, Does.Contain(validPath));

    }

    [Test]
    public async Task UpdateCachedPathsAfterScan_RemovesAllThreeTypes()
    {
        using var sandbox = new LocalFilesSandbox();
        const string healthyPath = "/healthy/repo";
        const string deletedPath = "/deleted/repo";
        const string stalePath = "/stale/not-a-repo";
        const string renamedPath = "/old-name/repo";

        await LocalFiles.SaveCachedRepositoryPathsAsync([healthyPath, deletedPath, stalePath, renamedPath]);

        await RefreshCoordinator.UpdateCachedPathsAfterScanAsync(
            deletedPaths: [deletedPath],
            renamedOldPaths: [renamedPath],
            nonRepositoryPaths: [stalePath]);

        var cachedPaths = await LocalFiles.GetCachedRepositoryPathsAsync();
        Assert.That(cachedPaths, Is.Not.Null);
        Assert.That(cachedPaths!, Has.Length.EqualTo(1));
        Assert.That(cachedPaths[0], Is.EqualTo(healthyPath));

    }

    [Test]
    public async Task UpdateCachedPathsAfterScan_NoPathsToRemove_NoChange()
    {
        using var sandbox = new LocalFilesSandbox();
        const string path = "/valid/repo";
        await LocalFiles.SaveCachedRepositoryPathsAsync([path]);

        await RefreshCoordinator.UpdateCachedPathsAfterScanAsync([], [], []);

        var cachedPaths = await LocalFiles.GetCachedRepositoryPathsAsync();
        Assert.That(cachedPaths, Is.Not.Null);
        Assert.That(cachedPaths!, Has.Length.EqualTo(1));
        Assert.That(cachedPaths[0], Is.EqualTo(path));

    }

    [Test]
    public async Task UpdateCachedPathsAfterScan_NoCachedFile_IsNoOp()
    {
        using var sandbox = new LocalFilesSandbox();
        // No repositories.txt exists; the method must not throw or create the cache file.
        await RefreshCoordinator.UpdateCachedPathsAfterScanAsync(
            deletedPaths: ["/some/deleted"],
            renamedOldPaths: [],
            nonRepositoryPaths: []);

        Assert.That(File.Exists(LocalFiles.GetCachedRepositoryListPath()), Is.False);
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public async Task UpdateCachedPathsAfterScan_PreservesLiteralSpaceSuffixedPath()
    {
        using var sandbox = new LocalFilesSandbox();
        const string literalPath = @"C:\repos\leaf ";
        const string deletedPath = @"C:\repos\gone";
        await LocalFiles.SaveCachedRepositoryPathsAsync([literalPath, deletedPath]);

        await RefreshCoordinator.UpdateCachedPathsAfterScanAsync(
            deletedPaths: [deletedPath],
            renamedOldPaths: [],
            nonRepositoryPaths: []);

        var lines = await File.ReadAllLinesAsync(LocalFiles.GetCachedRepositoryListPath());
        Assert.That(lines, Is.EqualTo([literalPath]));
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public async Task RefreshAsync_LiteralSpaceSuffixedPath_PreservesEntryAndCleansStaleRow()
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var literalLeaf = Path.Combine(tree, "leaf ");
        var healthyRepo = Path.Combine(tree, "healthy");
        var stalePath = Path.Combine(tree, "deleted");
        try
        {
            CreateRepository(directory.Path, literalLeaf, "literal leaf");
            CreateRepository(directory.Path, healthyRepo, "healthy repo");
            await LocalFiles.SaveCachedRepositoryPathsAsync([literalLeaf, healthyRepo, stalePath]);

            var vm = TestViewModels.Create();
            await vm.Refresh.RefreshAsync();

            var lines = await File.ReadAllLinesAsync(LocalFiles.GetCachedRepositoryListPath());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(lines, Is.EqualTo([literalLeaf, healthyRepo]));
                Assert.That(vm.StatusHeader.LastRefreshMessage, Does.Contain("1 deleted"));
                Assert.That(vm.RepositoryList.AllRepositories.Select(node => node.WorkingDirectory),
                    Does.Contain(healthyRepo).IgnoreCase);
                Assert.That(vm.RepositoryList.AllRepositories.Select(node => node.WorkingDirectory),
                    Does.Not.Contain(literalLeaf).IgnoreCase);
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public async Task RefreshAsync_LiteralSpaceSuffixedPathWithOrdinaryNonRepoSibling_PreservesLiteralEntry()
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var literalLeaf = Path.Combine(tree, "leaf ");
        var ordinarySibling = Path.Combine(tree, "leaf");
        var healthyRepo = Path.Combine(tree, "healthy");
        try
        {
            CreateRepository(directory.Path, literalLeaf, "literal leaf");
            Directory.CreateDirectory(ordinarySibling);
            CreateRepository(directory.Path, healthyRepo, "healthy repo");
            await LocalFiles.SaveCachedRepositoryPathsAsync([literalLeaf, ordinarySibling, healthyRepo]);

            var vm = TestViewModels.Create();
            await vm.Refresh.RefreshAsync();

            var lines = await File.ReadAllLinesAsync(LocalFiles.GetCachedRepositoryListPath());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(lines, Is.EqualTo([literalLeaf, healthyRepo]));
                Assert.That(vm.StatusHeader.LastRefreshMessage, Does.Contain("1 stale"));
                Assert.That(vm.StatusHeader.LastRefreshMessage, Does.Not.Contain("deleted"));
                Assert.That(vm.RepositoryList.AllRepositories.Select(node => node.WorkingDirectory),
                    Does.Contain(healthyRepo).IgnoreCase);
                Assert.That(vm.RepositoryList.AllRepositories.Select(node => node.WorkingDirectory),
                    Does.Not.Contain(literalLeaf).IgnoreCase);
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    [TestCase(true), TestCase(false), Platform("Win")]
    [Category("OsSpecific")]
    public async Task HardRefreshAsync_PreservesLiteralOutsideSearchRoot(bool discoverHealthyRepository)
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var searchRoot = Path.Combine(tree, "search");
        var insideLiteral = Path.Combine(searchRoot, "markerless ");
        var outsideLiteral = Path.Combine(tree, "other", "leaf ");
        var missingOrdinary = Path.Combine(tree, "other", "deleted");
        var absentPadded = Path.Combine(tree, "other", "absent ");
        var healthyRepo = Path.Combine(searchRoot, "healthy");
        var originalNoMft = Environment.GetEnvironmentVariable("GITWIZARD_NO_MFT");
        try
        {
            Environment.SetEnvironmentVariable("GITWIZARD_NO_MFT", "1");
            Directory.CreateDirectory(Literal(insideLiteral));
            Directory.CreateDirectory(Literal(outsideLiteral));
            if (discoverHealthyRepository)
            {
                CreateRepository(directory.Path, healthyRepo, "healthy repo");
            }

            var configuration = new GitWizardConfiguration
            {
                SearchPaths = [searchRoot],
                IncludeTempDirectories = true
            };
            await configuration.SaveAsync(GitWizardConfiguration.GetGlobalConfigurationPath());
            await LocalFiles.SaveCachedRepositoryPathsAsync([outsideLiteral, missingOrdinary, absentPadded, insideLiteral]);

            await using var vm = TestViewModels.Create();
            await vm.Refresh.HardRefreshAsync();

            Assert.That(vm.StatusHeader.LastRefreshMessage, Does.StartWith("Refresh completed").And.Not.Contain("incomplete"));
            var lines = await File.ReadAllLinesAsync(LocalFiles.GetCachedRepositoryListPath());
            await using var report = JsonSerializer.Deserialize<GitWizardReport>(
                await File.ReadAllTextAsync(GitWizardReport.GetCachedReportPath()));
            Assert.That(report, Is.Not.Null);
            string[] healthyPaths = discoverHealthyRepository ? [healthyRepo] : [];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(report!.Repositories.Keys, Is.EquivalentTo(healthyPaths).IgnoreCase);
                Assert.That(vm.RepositoryList.AllRepositories.Select(node => node.WorkingDirectory),
                    Is.EquivalentTo(healthyPaths).IgnoreCase);
                Assert.That(lines.Where(path => path.EndsWith(' ')), Is.EqualTo([outsideLiteral]));
                Assert.That(lines.Where(path => !path.EndsWith(' ')), Is.EquivalentTo(healthyPaths).IgnoreCase);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITWIZARD_NO_MFT", originalNoMft);
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public async Task RefreshAsync_LiteralOnlySavedList_DoesNotTriggerDiscovery()
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var literalLeaf = Path.Combine(tree, "leaf ");
        try
        {
            CreateRepository(directory.Path, literalLeaf, "literal leaf");
            await LocalFiles.SaveCachedRepositoryPathsAsync([literalLeaf]);

            var vm = TestViewModels.Create();
            vm.Refresh.DiscoveryCoordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
            {
                IsWindows = true,
                IsLinux = false,
                CrawlRootAsync = (_, _, _) => throw new AssertionException("Ordinary refresh must not run discovery."),
                OpenIndexAsync = (_, _, _, _) => throw new AssertionException("Ordinary refresh must not run discovery."),
                ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
                WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
                CandidateExists = RepositoryCandidateProbe.Exists,
                CreateLinuxSource = () => throw new PlatformNotSupportedException()
            });

            await vm.Refresh.RefreshAsync();

            var lines = await File.ReadAllLinesAsync(LocalFiles.GetCachedRepositoryListPath());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(lines, Is.EqualTo([literalLeaf]));
                Assert.That(vm.RepositoryList.AllRepositories, Is.Empty);
                Assert.That(vm.StatusHeader.LastRefreshMessage, Does.Not.Contain("deleted"));
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public async Task RefreshAsync_PaddedSavedEntriesWithoutLiteralDirectory_RefreshesPresentAndRemovesAbsent()
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var presentOrdinary = Path.Combine(tree, "padded");
        var presentSaved = presentOrdinary + " ";
        var absentSaved = Path.Combine(tree, "gone") + " ";
        try
        {
            CreateRepository(directory.Path, presentOrdinary, "padded ordinary");
            await LocalFiles.SaveCachedRepositoryPathsAsync([presentSaved, absentSaved]);

            var vm = TestViewModels.Create();
            await vm.Refresh.RefreshAsync();

            var lines = await File.ReadAllLinesAsync(LocalFiles.GetCachedRepositoryListPath());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(lines, Is.EqualTo([presentSaved]));
                Assert.That(vm.StatusHeader.LastRefreshMessage, Does.Contain("1 deleted"));
                Assert.That(vm.RepositoryList.AllRepositories.Select(node => node.WorkingDirectory),
                    Is.EqualTo([presentOrdinary]).IgnoreCase);
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public async Task RefreshThenStartLive_PartialInventoryWithExistingLiteralSibling_PreservesBothLines()
    {
        using var sandbox = new LocalFilesSandbox();
        using var files = new PackedIndexFixture();
        var ordinaryLeaf = Path.Combine(files.TreePath, "other", "leaf");
        var literalLeaf = ordinaryLeaf + " ";
        var dottedRoot = Path.Combine(files.DirectoryPath, "work.");
        Task? liveTask = null;
        MainViewModel? vm = null;
        try
        {
            CreateRepository(files.DirectoryPath, ordinaryLeaf, "ordinary leaf");
            Directory.CreateDirectory(Literal(dottedRoot));
            files.AddMarker(Path.Combine("other", "leaf"));
            var configuration = new GitWizardConfiguration
            {
                SearchPaths = [dottedRoot],
                IncludeTempDirectories = true
            };
            await configuration.SaveAsync(GitWizardConfiguration.GetGlobalConfigurationPath());
            await LocalFiles.SaveCachedRepositoryPathsAsync([literalLeaf, ordinaryLeaf]);

            var scripted = new ScriptedWatchSource();
            var session = await files.OpenDirectorySessionAsync([ordinaryLeaf], scripted);
            Directory.CreateDirectory(Literal(literalLeaf));
            var defaults = RepositoryDiscoveryDependencies.CreateDefault();
            var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
            {
                IsWindows = true,
                IsLinux = false,
                CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows Live must not crawl recursively."),
                OpenIndexAsync = (_, _, _, _) => Task.FromResult(session),
                ReadListAsync = defaults.ReadListAsync,
                WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
                CandidateExists = (_, _) => true,
                CreateLinuxSource = () => throw new PlatformNotSupportedException()
            });

            var ct = TestContext.CurrentContext.CancellationToken;
            vm = TestViewModels.Create();
            vm.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
            vm.LiveWatch.IsElevated = () => false;
            var startupCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.LiveWatch.PrepareWatchAsync = async (request, prepared, progress, cancellationToken) =>
            {
                var result = await coordinator.PrepareWatchAsync(request, prepared, progress, cancellationToken);
                startupCompleted.TrySetResult();
                return result;
            };

            await vm.Refresh.RefreshAsync();
            liveTask = vm.LiveWatch.ToggleLiveAsync();
            var watchStartTask = scripted.WaitForStartAsync('X', 1, ct);
            if (await Task.WhenAny(watchStartTask, liveTask) == liveTask)
            {
                await liveTask;
                Assert.Fail($"Live watch exited before arming: {vm.StatusHeader.HeaderText}");
            }

            await watchStartTask;
            await scripted.WatchFor('X').PublishCaughtUpAsync(ct);
            await startupCompleted.Task.WaitAsync(ct);

            var lines = await File.ReadAllLinesAsync(LocalFiles.GetCachedRepositoryListPath(), ct);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(lines, Is.EquivalentTo([literalLeaf, ordinaryLeaf]).IgnoreCase);
                Assert.That(lines, Has.Length.EqualTo(2));
            }
        }
        finally
        {
            if (vm is not null)
            {
                await vm.DisposeAsync();
            }

            if (liveTask is not null)
            {
                await liveTask;
            }

            TempDirectoryCleanup.DeleteOrReport(Literal(dottedRoot));
            TempDirectoryCleanup.DeleteOrReport(Literal(literalLeaf));
        }
    }

    static void CreateRepository(string stagingParent, string destination, string identity)
    {
        var staging = Path.Combine(stagingParent, "staging-" + Guid.NewGuid().ToString("N"));
        Repository.Init(staging);
        var signature = new Signature("Test", "test@example.com", FixedTime.Offset);
        using (var repository = new Repository(staging))
        {
            repository.Commit(identity, signature, signature, new CommitOptions { AllowEmptyCommit = true });
        }

        Directory.CreateDirectory(Literal(Path.GetDirectoryName(destination)!));
        Directory.Move(Literal(staging), Literal(destination));
    }

    static string Literal(string path) => @"\\?\" + path;
}
