using System.Text.Json;
using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;
using LibGit2Sharp;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests;

/// <summary>
/// Read-only machine-wide inventory commands and <c>--scan-only</c> scan the repositories discovered by a partial
/// discovery, mark the output and exit 5; machine-wide <c>prune --apply</c> and unusable discoveries still refuse.
/// </summary>
[TestFixture]
[NonParallelizable]
public class PartialDiscoveryCommandTests
{
    const int PartialExitCode = 5;

    LocalFilesSandbox _sandbox = null!;
    GitScenarioRepo _discovered = null!;
    MemoryCacheDirectory _cache = null!;
    string _missingSearchPath = null!;

    [SetUp]
    public void SetUp()
    {
        _sandbox = new LocalFilesSandbox();
        _cache = new MemoryCacheDirectory(new FrozenCacheClock());
        _discovered = GitScenarioRepo.Create();
        _missingSearchPath = Path.Combine(_sandbox.Path, "missing-drive", "repositories");
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.SilentMode = true;
        _discovered.Dispose();
        _cache.Dispose();
        _sandbox.Dispose();
    }

    static GitWizardConfiguration Configuration(params string[] searchPaths)
    {
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        foreach (var searchPath in searchPaths)
        {
            configuration.SearchPaths.Add(searchPath);
        }

        return configuration;
    }

    static Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        GitWizardConfiguration configuration, params string[] arguments) =>
        RunWithCoordinatorAsync(configuration, null, arguments);

    static async Task<(int ExitCode, string Stdout, string Stderr)> RunWithCoordinatorAsync(
        GitWizardConfiguration configuration, RepositoryDiscoveryCoordinator? coordinator, params string[] arguments)
    {
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await Program.RunCommandCoreAsync(
            CliParser.Parse([.. arguments, "--no-mft"]), configuration, coordinator, stdout, stderr);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    RepositoryDiscoveryCoordinator CreateWalkCoordinator(
        bool windowsIndexedWalk, IProgress<IndexScanProgress>? scanProgress)
    {
        if (!windowsIndexedWalk)
        {
            var defaults = RepositoryDiscoveryDependencies.CreateDefault(
                options => _cache.Apply(options with { ScanProgress = scanProgress }));
            return new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
            {
                IsWindows = false,
                IsLinux = defaults.IsLinux,
                CrawlRootAsync = defaults.CrawlRootAsync,
                ConfigureOptions = defaults.ConfigureOptions,
                ReadListAsync = defaults.ReadListAsync,
                WriteListAsync = defaults.WriteListAsync,
                CandidateExists = defaults.CandidateExists,
                CreateLinuxSource = defaults.CreateLinuxSource
            });
        }

        return new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows --no-mft uses index walk."),
            OpenIndexAsync = async (roots, cacheMode, _, token) =>
            {
                Assert.That(cacheMode, Is.EqualTo(CacheMode.Disabled));
                var indices = await MftIndexSession.OpenIndicesAsync(
                    RootKeyProjection.ParseRootKeys(roots),
                    root =>
                    {
                        var path = root.TryGetVolume(out var volume) ? $"{volume}:\\" : root.ToString();
                        var options = EnumerationDiscovery.CreateIndexOptions(
                            new GitWizardConfiguration { IncludeTempDirectories = true }, path, []) with
                        {
                            ScanProgress = scanProgress
                        };
                        return FileIndex.OpenAsync(_cache.Apply(options), token);
                    });
                return new MftIndexSession(indices, null, roots, new Dictionary<string, string>());
            },
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });
    }

    static (string WalkRoot, IProgress<IndexScanProgress> Progress) CreateWalkRootWithDeniedSubtree(
        string parentDirectory, out string? readableRepositoryPath, bool includeReadableRepository)
    {
        var walkRoot = Directory.CreateDirectory(Path.Combine(parentDirectory, "walk-root")).FullName;
        readableRepositoryPath = null;
        if (includeReadableRepository)
        {
            var repoPath = Directory.CreateDirectory(Path.Combine(walkRoot, "readable-repo")).FullName;
            Repository.Init(repoPath);
            readableRepositoryPath = SearchPaths.ResolveOnDiskPath(repoPath);
        }

        var deniedParent = Directory.CreateDirectory(Path.Combine(walkRoot, "restricted")).FullName;
        var vanishingChild = Directory.CreateDirectory(Path.Combine(deniedParent, "denied-child")).FullName;
        File.WriteAllText(Path.Combine(vanishingChild, "secret.txt"), "blocked");
        return (walkRoot, new DeleteSubtreeOnReport(walkRoot, deniedParent, vanishingChild));
    }

    static void SeedMergedBranch(GitScenarioRepo repository, string branchName = "merged")
    {
        repository.NewBranch(branchName);
        repository.Commit($"{branchName}.txt", branchName, "merged work");
        repository.Checkout("main");
        repository.SquashMerge(branchName);
    }

    sealed class DeleteSubtreeOnReport(string walkRoot, string deniedParent, string directoryToDelete)
        : IProgress<IndexScanProgress>
    {
        readonly string _resolvedWalkRoot = SearchPaths.ResolveOnDiskPath(walkRoot);
        readonly string _resolvedDeniedParent = SearchPaths.ResolveOnDiskPath(deniedParent);

        public void Report(IndexScanProgress value)
        {
            if (Matches(value.CurrentDirectory, walkRoot, _resolvedWalkRoot))
            {
                Directory.CreateDirectory(directoryToDelete);
                File.WriteAllText(Path.Combine(directoryToDelete, "secret.txt"), "blocked");
            }
            else if (Matches(value.CurrentDirectory, deniedParent, _resolvedDeniedParent) &&
                     Directory.Exists(directoryToDelete))
            {
                Directory.Delete(directoryToDelete, recursive: true);
            }
        }

        static bool Matches(string? current, string raw, string resolved) =>
            string.Equals(current, raw, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(current, resolved, StringComparison.OrdinalIgnoreCase);
    }

    [TestCase("--sweep", null)]
    [TestCase("tags", null)]
    [TestCase("branches", null)]
    [TestCase("prune", null)]
    [TestCase("remotes", null)]
    [TestCase("contains", "HEAD")]
    public async Task InventoryCommand_PartialDiscovery_ScansDiscoveredRepositoriesAndMarksReport(
        string command, string? revision)
    {
        string[] arguments = revision is null ? [command] : [command, revision];
        var (exitCode, stdout, stderr) = await RunAsync(
            Configuration(_discovered.Path, _missingSearchPath), arguments);

        using var document = JsonDocument.Parse(stdout);
        var discovery = document.RootElement.GetProperty("Discovery");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(PartialExitCode), stderr);
            Assert.That(discovery.GetProperty("Complete").GetBoolean(), Is.False);
            Assert.That(discovery.GetProperty("MissingSearchPaths").EnumerateArray().Select(item => item.GetString()),
                Is.EqualTo([_missingSearchPath]));
            Assert.That(stderr, Does.Contain(_missingSearchPath));
            Assert.That(stderr, Does.Contain($"exit {PartialExitCode}"));
        }
    }

    [Test]
    public async Task Sweep_PartialDiscovery_ListsTheDiscoveredRepository()
    {
        var (_, stdout, _) = await RunAsync(Configuration(_discovered.Path, _missingSearchPath), "--sweep");

        using var document = JsonDocument.Parse(stdout);
        var paths = document.RootElement.GetProperty("Repositories").EnumerateArray()
            .Select(item => item.GetProperty("Path").GetString()).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(paths, Has.Length.EqualTo(1));
            Assert.That(Path.GetFullPath(paths[0]!), Is.EqualTo(Path.GetFullPath(_discovered.Path)).IgnoreCase);
        }
    }

    [TestCase(true, false, TestName = "Sweep_DeniedSiblingWithoutHealthyRoot_WindowsWalkIndex_ListsReadableRepoAndExits5_Issue778")]
    [TestCase(true, true, TestName = "Sweep_DeniedSiblingWithHealthyRoot_WindowsWalkIndex_ListsBothReposAndExits5_Issue778")]
    [TestCase(false, false, TestName = "Sweep_DeniedSiblingWithoutHealthyRoot_RecursiveWalk_ListsReadableRepoAndExits5_Issue778")]
    public async Task Sweep_DeniedSiblingOnWalkRoot_ListsReadableRepositoriesAndMarksFailedRoot(
        bool windowsIndexedWalk, bool includeHealthyRoot)
    {
        var (walkRoot, progress) = CreateWalkRootWithDeniedSubtree(
            _sandbox.Path, out var readablePath, includeReadableRepository: true);
        var roots = includeHealthyRoot ? new[] { walkRoot, _discovered.Path } : [walkRoot];
        var expectedPaths = includeHealthyRoot
            ? new[] { readablePath!, SearchPaths.ResolveOnDiskPath(_discovered.Path) }
            : [readablePath!];

        var (exitCode, stdout, stderr) = await RunWithCoordinatorAsync(
            Configuration(roots), CreateWalkCoordinator(windowsIndexedWalk, progress), "--sweep");

        using var document = JsonDocument.Parse(stdout);
        var discoveredPaths = document.RootElement.GetProperty("Repositories").EnumerateArray()
            .Select(item => Path.GetFullPath(item.GetProperty("Path").GetString()!)).ToArray();
        var failedRoots = document.RootElement.GetProperty("Discovery").GetProperty("FailedRoots")
            .EnumerateArray().ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(PartialExitCode), stderr);
            Assert.That(discoveredPaths,
                Is.EquivalentTo(expectedPaths.Select(Path.GetFullPath)).IgnoreCase);
            Assert.That(failedRoots, Has.Length.EqualTo(1));
            Assert.That(failedRoots[0].GetProperty("AccessDeniedSubtreeCount").GetInt32(), Is.EqualTo(1));
            Assert.That(stderr, Does.Contain("1 subtree(s) were access-denied"));
        }
    }

    [Test]
    public async Task ScanOnly_DeniedSiblingWithoutHealthyRoot_WindowsWalkIndex_ListsReadableRepoAndExits5()
    {
        var (walkRoot, progress) = CreateWalkRootWithDeniedSubtree(
            _sandbox.Path, out var readablePath, includeReadableRepository: true);

        var (exitCode, stdout, stderr) = await RunWithCoordinatorAsync(
            Configuration(walkRoot), CreateWalkCoordinator(windowsIndexedWalk: true, progress), "--scan-only");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(PartialExitCode), stderr);
            Assert.That(Path.GetFullPath(stdout.Trim()), Is.EqualTo(Path.GetFullPath(readablePath!)).IgnoreCase);
            Assert.That(stderr, Does.Contain("1 subtree(s) were access-denied"));
        }
    }

    [Category("Slow")]
    [TestCase("--sweep", 3)]
    [TestCase("--scan-only", 1)]
    public async Task DeniedSubtreeWalkWithoutConfirmedRepositoriesOrHealthyRoot_RemainsUnusable(
        string command, int expectedExitCode)
    {
        var (walkRoot, progress) = CreateWalkRootWithDeniedSubtree(
            _sandbox.Path, out _, includeReadableRepository: false);

        var (exitCode, stdout, stderr) = await RunWithCoordinatorAsync(
            Configuration(walkRoot), CreateWalkCoordinator(windowsIndexedWalk: true, progress), command);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(expectedExitCode), stderr);
            Assert.That(stdout, Is.Empty);
            Assert.That(stderr, Does.Contain("1 subtree(s) under"));
        }
    }

    [Test]
    public async Task ScanOnly_PartialDiscovery_ListsPathsNamesMissingSearchPathAndExits5()
    {
        var (exitCode, stdout, stderr) = await RunAsync(Configuration(_discovered.Path, _missingSearchPath), "--scan-only");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(PartialExitCode), stderr);
            Assert.That(stdout.Trim(), Is.EqualTo(_discovered.Path).IgnoreCase.Or.EqualTo(Path.GetFullPath(_discovered.Path)).IgnoreCase);
            Assert.That(stderr, Does.Contain(_missingSearchPath));
        }
    }

    [Test]
    public async Task ScanOnly_OnlyInvalidSearchPath_RetainsExit1()
    {
        var (exitCode, stdout, _) = await RunAsync(Configuration(_missingSearchPath), "--scan-only");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(stdout, Is.Empty);
        }
    }

    [TestCase("--sweep", null)]
    [TestCase("tags", null)]
    [TestCase("branches", null)]
    [TestCase("prune", null)]
    [TestCase("remotes", null)]
    [TestCase("contains", "HEAD")]
    public async Task InventoryCommand_CompleteDiscovery_OmitsDiscoveryAndExitsZero(string command, string? revision)
    {
        string[] arguments = revision is null ? [command] : [command, revision];
        var (exitCode, stdout, stderr) = await RunAsync(Configuration(_discovered.Path), arguments);

        using var document = JsonDocument.Parse(stdout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, stderr);
            Assert.That(document.RootElement.TryGetProperty("Discovery", out _), Is.False);
        }
    }

    [TestCase("--sweep", null)]
    [TestCase("tags", null)]
    [TestCase("branches", null)]
    [TestCase("prune", null)]
    [TestCase("remotes", null)]
    [TestCase("contains", "HEAD")]
    public async Task InventoryCommand_NothingUsableDiscovered_StillRefusesWithExit3(string command, string? revision)
    {
        string[] arguments = revision is null ? [command] : [command, revision];
        var (exitCode, stdout, stderr) = await RunAsync(Configuration(_missingSearchPath), arguments);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(3));
            Assert.That(stdout, Is.Empty);
            Assert.That(stderr, Does.Contain(_missingSearchPath));
        }
    }

    [Test]
    public async Task ReportCommand_PartialDiscovery_StillRefusesWithExit3()
    {
        var (exitCode, _, _) = await RunAsync(Configuration(_discovered.Path, _missingSearchPath), "--json");

        Assert.That(exitCode, Is.EqualTo(3));
    }

    [TestCase(false, TestName = "ReportCommand_DeniedSiblingWithoutHealthyRoot_RefusesBothRunsWithoutWritingCache_Issue778")]
    [TestCase(true, TestName = "ReportCommand_IndexedDeniedSiblingWithEmptyRoot_RefusesBothRunsWithoutWritingCache_Issue778")]
    public async Task ReportCommand_DeniedSibling_RefusesBothRunsWithoutWritingCache(bool includeEmptyRoot)
    {
        var (walkRoot, progress) = CreateWalkRootWithDeniedSubtree(
            _sandbox.Path, out _, includeReadableRepository: true);
        var configuration = includeEmptyRoot
            ? Configuration(walkRoot, Directory.CreateDirectory(Path.Combine(_sandbox.Path, "empty-root")).FullName)
            : Configuration(walkRoot);
        var coordinator = CreateWalkCoordinator(windowsIndexedWalk: includeEmptyRoot, progress);

        using (Assert.EnterMultipleScope())
        {
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                var (exitCode, _, stderr) = await RunWithCoordinatorAsync(configuration, coordinator, "--json");

                Assert.That(exitCode, Is.EqualTo(3), $"Run {attempt}: {stderr}");
                Assert.That(File.Exists(LocalFiles.GetCachedRepositoryListPath()), Is.False, $"Run {attempt}");
                Assert.That(File.Exists(GitWizardReport.GetCachedReportPath()), Is.False, $"Run {attempt}");
            }
        }
    }

    [Test]
    public async Task PruneApply_PartialDiscovery_RefusesWithExit3BeforeDeletingMergedBranch()
    {
        SeedMergedBranch(_discovered);

        var (exitCode, stdout, stderr) = await RunAsync(
            Configuration(_discovered.Path, _missingSearchPath), "prune", "--apply");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(3), stderr);
            Assert.That(stdout, Is.Empty);
            Assert.That(stderr, Does.Contain(_missingSearchPath));
            Assert.That(_discovered.HasBranch("merged"), Is.True);
        }
    }

    [Category("Slow")]
    [Test]
    public async Task PruneDryRun_PartialDiscovery_ReportsCandidateWithoutDeletingAndExits5()
    {
        SeedMergedBranch(_discovered);

        var (exitCode, stdout, stderr) = await RunAsync(
            Configuration(_discovered.Path, _missingSearchPath), "prune");

        using var document = JsonDocument.Parse(stdout);
        var wouldDelete = document.RootElement.GetProperty("Candidates").EnumerateArray()
            .Where(item => item.GetProperty("Action").GetString() == "would-delete")
            .Select(item => item.GetProperty("Name").GetString())
            .ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(PartialExitCode), stderr);
            Assert.That(wouldDelete, Is.EqualTo(["merged"]));
            Assert.That(_discovered.HasBranch("merged"), Is.True);
        }
    }

    [Category("Slow")]
    [Test]
    public async Task PruneApply_ExplicitPathsWithMissingConfiguredSearchPath_DeletesMergedBranchAndExitsZero()
    {
        SeedMergedBranch(_discovered);

        var (exitCode, stdout, stderr) = await RunAsync(
            Configuration(_missingSearchPath), "prune", "--apply", "--paths", _discovered.Path);

        using var document = JsonDocument.Parse(stdout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, stderr);
            Assert.That(document.RootElement.TryGetProperty("Discovery", out _), Is.False);
            Assert.That(_discovered.HasBranch("merged"), Is.False);
        }
    }
}
