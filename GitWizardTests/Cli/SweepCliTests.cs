using System.Text.Json;
using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[TestFixture]
[NonParallelizable]
public class SweepCliTests
{
    LocalFilesSandbox? _sandbox;
    string _temporaryHome = null!;

    [SetUp]
    public void SetUp()
    {
        _sandbox = new LocalFilesSandbox();
        _temporaryHome = _sandbox.Path;
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.SilentMode = true;
        _sandbox?.Dispose();
        _sandbox = null;
    }

    [Test]
    public async Task Sweep_RediscoversNewRepositoryAndReplacesStaleCachedList()
    {
        var searchPath = Path.Combine(_temporaryHome, "repositories");
        var removedPath = Path.Combine(searchPath, "removed");
        Directory.CreateDirectory(removedPath);
        await LocalFiles.SaveCachedRepositoryPathsAsync([removedPath]);
        Directory.Delete(removedPath);

        var newPath = Path.Combine(searchPath, "new-repository");
        Repository.Init(newPath);
        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { searchPath },
            IncludeTempDirectories = true
        };
        var runConfiguration = CliParser.Parse(["--sweep", "--no-mft"]);
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();

        var exitCode = await Program.RunCommandCoreAsync(runConfiguration, configuration,
            stdout: stdout, stderr: stderr);

        var report = JsonSerializer.Deserialize<RepositorySweepReport>(stdout.ToString());
        var cachedPaths = await LocalFiles.GetCachedRepositoryPathsAsync();
        var expectedPaths = new[] { newPath };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, stderr.ToString());
            Assert.That(report!.Repositories.Select(repository => repository.Path), Is.EqualTo(expectedPaths));
            Assert.That(cachedPaths, Is.EqualTo(expectedPaths));
        }
    }

    // A drive-root search yields main repositories only, so the sweep has to reach the other checkouts through them.
    [Test]
    public async Task Sweep_Discovered_CoversLinkedWorktreesAndSubmodules_Issue1283()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var submodulePath = fixture.AddInitializedSubmodule("library");
        fixture.AddOriginRemoteAndPush();
        var worktreePath = fixture.AddWorktree("topic");
        await File.WriteAllTextAsync(Path.Combine(worktreePath, "README.md"), "uncommitted");
        await File.WriteAllTextAsync(Path.Combine(submodulePath, "lib.txt"), "uncommitted");

        var report = await RunSweepAsync(CreateCoordinatorDiscovering(fixture.Path), [fixture.Path], "--sweep");

        var expected = new[] { fixture.Path, submodulePath, worktreePath }.Select(SearchPaths.ResolveOnDiskPath);
        var dirtyFiles = report.Repositories.ToDictionary(
            item => SearchPaths.ResolveOnDiskPath(item.Path), item => item.DirtyTrackedFiles, SearchPaths.PathComparer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Repositories.Select(item => SearchPaths.ResolveOnDiskPath(item.Path)).ToArray(),
                Is.EquivalentTo(expected));
            Assert.That(dirtyFiles.GetValueOrDefault(SearchPaths.ResolveOnDiskPath(worktreePath)),
                Is.EqualTo(["README.md"]));
            Assert.That(dirtyFiles.GetValueOrDefault(SearchPaths.ResolveOnDiskPath(submodulePath)),
                Is.EqualTo(["lib.txt"]));
        }
    }

    [Test]
    public async Task Sweep_FilterMatchingOnlyALinkedWorktree_ReportsIt_Issue1283()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var worktreePath = fixture.AddWorktree("topic");

        var report = await RunSweepAsync([fixture.Path], "--sweep", "--filter", Path.GetFileName(worktreePath));

        Assert.That(report.Repositories.Select(item => SearchPaths.ResolveOnDiskPath(item.Path)).ToArray(),
            Is.EqualTo([SearchPaths.ResolveOnDiskPath(worktreePath)]));
    }

    [Test]
    public async Task Sweep_CheckoutsThatDiscoveryAlsoLists_AppearOnce_Issue1283()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var worktreePath = fixture.AddWorktree("topic");

        var report = await RunSweepAsync([fixture.Path, worktreePath], "--sweep");

        Assert.That(report.Repositories.Select(item => SearchPaths.ResolveOnDiskPath(item.Path)).ToArray(),
            Is.EquivalentTo(new[] { fixture.Path, worktreePath }.Select(SearchPaths.ResolveOnDiskPath)));
    }

    [Test]
    public async Task Sweep_DiscoveredPathThatCannotBeOpened_StaysInTheReport_Issue1283()
    {
        var brokenPath = Path.Combine(_temporaryHome, "repositories", "broken");
        Directory.CreateDirectory(Path.Combine(brokenPath, ".git"));

        var report = await RunSweepAsync([Path.GetDirectoryName(brokenPath)!], "--sweep");

        var item = report.Repositories.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Path, Is.EqualTo(SearchPaths.ResolveOnDiskPath(brokenPath)).IgnoreCase);
            Assert.That(item.Error, Is.Not.Null);
        }
    }

    [Test]
    public async Task Sweep_ExplicitPaths_InspectsOnlyThoseRepositories()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddWorktree("topic");

        var report = await RunSweepAsync([], "--sweep", "--paths", fixture.Path);

        Assert.That(report.Repositories.Select(item => item.Path), Is.EqualTo([SearchPaths.ResolveOnDiskPath(fixture.Path)]));
    }

    static RepositoryDiscoveryCoordinator CreateCoordinatorDiscovering(string repositoryPath) =>
        new(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) =>
                Task.FromResult(new RecursiveDiscovery([repositoryPath], [], new Dictionary<string, string>())),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = (path, _) => Directory.Exists(path),
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

    static Task<RepositorySweepReport> RunSweepAsync(string[] searchPaths, params string[] arguments) =>
        RunSweepAsync(null, searchPaths, arguments);

    static async Task<RepositorySweepReport> RunSweepAsync(
        RepositoryDiscoveryCoordinator? coordinator, string[] searchPaths, params string[] arguments)
    {
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        foreach (var searchPath in searchPaths)
        {
            configuration.SearchPaths.Add(searchPath);
        }

        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await Program.RunCommandCoreAsync(CliParser.Parse([.. arguments, "--no-mft"]), configuration,
            coordinator, stdout, stderr);
        Assert.That(exitCode, Is.Zero, stderr.ToString());
        return JsonSerializer.Deserialize<RepositorySweepReport>(stdout.ToString())!;
    }
}
