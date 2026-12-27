using System.Collections.Concurrent;
using System.Text.Json;
using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;
using LibGit2Sharp;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests;

/// <summary>
/// Pins issue 1284: <c>branches</c>, <c>tags</c>, <c>remotes</c>, <c>contains</c> and <c>prune</c>
/// bring a warm-started cached index current via journal catch-up (or rescan when catch-up cannot
/// run) so repositories cloned after the cached block was written appear in the answer.
/// </summary>
[TestFixture]
[NonParallelizable]
public class InventoryCurrentCacheTests
{
    static readonly SyntheticJournalWindow Healthy = new(PackedIndexFixture.JournalIdentifier, 0, 5_000, 64, 8_192);
    static readonly SyntheticJournalWindow Lost = new(PackedIndexFixture.JournalIdentifier, 1_500, 5_000, 64, 8_192);

    LocalFilesSandbox _sandbox = null!;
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
        _sandbox = new LocalFilesSandbox();
        _files = new PackedIndexFixture();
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
        GitWizardLog.SilentMode = true;
        _journalScope.Dispose();
        _files.Dispose();
        _sandbox.Dispose();
    }

    static string SeedGitRepo(string path, string uniqueName, out string commitSha)
    {
        Repository.Init(path);
        using var repo = new Repository(path);
        var author = new Signature("Test", "test@example.com", new DateTimeOffset(2026, 9, 12, 0, 0, 0, TimeSpan.Zero));
        File.WriteAllText(Path.Combine(path, $"{uniqueName}.txt"), uniqueName);
        Commands.Stage(repo, $"{uniqueName}.txt");
        var commit = repo.Commit($"initial {uniqueName}", author, author);
        commitSha = commit.Sha;
        repo.Branches.Add($"merged-{uniqueName}", commit);
        repo.Tags.Add($"tag-{uniqueName}", commit);
        repo.Network.Remotes.Add($"remote-{uniqueName}", $"https://example.com/{uniqueName}.git");
        return path;
    }

    FileIndexOptions CreateOptions(string rootPath, bool cacheOnly, ScriptedWatchSource? watchSource = null) =>
        _files.ConfigureOptions(new FileIndexOptions
        {
            Root = RootKey.FromDirectory(rootPath),
            CacheMode = cacheOnly ? CacheMode.ExistingOnly : CacheMode.Persistent,
            MftSource = SyntheticIndexSource.Create(_files.Producer, watchSource)
        });

    async Task<(string OldRepoPath, string NewRepoPath, string NewCommitSha)> SeedOlderCacheThenCloneAsync()
    {
        var oldRepo = SeedGitRepo(Path.Combine(_files.TreePath, "repo-old"), "old", out _);
        await using (await FileIndex.OpenAsync(CreateOptions(_files.TreePath, cacheOnly: false), CancellationToken.None))
        {
            Assert.That(_productions, Is.EqualTo(1));
        }

        var newRepo = SeedGitRepo(Path.Combine(_files.TreePath, "repo-new"), "new", out var newCommitSha);

        // Confirm the seeded cached block itself does not yet contain repo-new.
        await using (var staleCheck = await FileIndex.OpenAsync(CreateOptions(_files.TreePath, cacheOnly: true), CancellationToken.None))
        {
            var entries = staleCheck.Search(new SearchQuery(".git", NameMatchMode.Exact), CancellationToken.None)
                .Select(entry => entry.Path)
                .ToArray();
            Assert.That(entries.Any(path => path.Contains("repo-new", StringComparison.OrdinalIgnoreCase)), Is.False,
                "Seeded cached block must predate repo-new.");
        }

        return (oldRepo, newRepo, newCommitSha);
    }

    RepositoryDiscoveryCoordinator CreateCoordinator(ScriptedWatchSource? watchSource) =>
        new(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows MFT test must not crawl."),
            OpenIndexAsync = async (roots, cacheMode, _, token) =>
            {
                var indices = await MftIndexSession.OpenIndicesAsync(
                    RootKeyProjection.ParseRootKeys(roots),
                    root => FileIndex.OpenAsync(CreateOptions(root.ToString(), cacheMode == CacheMode.ExistingOnly, watchSource), token));
                return new MftIndexSession(indices, null, roots, new Dictionary<string, string>());
            },
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

    static string[] BuildCommandArguments(string command, string commitSha, bool apply = false) => command switch
    {
        "contains" => [command, commitSha],
        "prune" when apply => [command, "--apply"],
        _ => [command]
    };

    static void AssertJsonIncludesRepoNew(string command, string stdout, string newRepoPath)
    {
        using var document = JsonDocument.Parse(stdout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.RootElement.TryGetProperty("Discovery", out _), Is.False);
            Assert.That(stdout, Does.Contain(Path.GetFileName(newRepoPath)));
            switch (command)
            {
                case "branches":
                    Assert.That(stdout, Does.Contain("merged-new"));
                    break;
                case "tags":
                    Assert.That(stdout, Does.Contain("tag-new"));
                    break;
                case "remotes":
                    Assert.That(stdout, Does.Contain("remote-new"));
                    break;
                case "prune":
                    Assert.That(stdout, Does.Contain("merged-new"));
                    break;
                case "contains":
                    Assert.That(stdout, Does.Contain("repo-new"));
                    break;
            }
        }
    }

    [TestCase("branches")]
    [TestCase("tags")]
    [TestCase("remotes")]
    [TestCase("contains")]
    [TestCase("prune")]
    public async Task InventoryCommand_WarmCacheOlderThanClone_BringsCurrentViaJournalCatchUp(string command)
    {
        var (_, newRepo, newCommitSha) = await SeedOlderCacheThenCloneAsync();
        var watchSource = new ScriptedWatchSource();
        var coordinator = CreateCoordinator(watchSource);
        var configuration = new GitWizardConfiguration
        {
            IncludeTempDirectories = true,
            SearchPaths = { _files.TreePath }
        };

        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var runTask = Program.RunCommandCoreAsync(
            CliParser.Parse(BuildCommandArguments(command, newCommitSha)),
            configuration,
            coordinator,
            stdout,
            stderr,
            TestContext.CurrentContext.CancellationToken);

        var watch = await watchSource.WaitForStartAsync('X', 1, TestContext.CurrentContext.CancellationToken);
        await watch.PublishBatchAsync([
            PackedIndexFixture.Entry(500, 5, "repo-new", SyntheticJournalReason.FileCreate, directory: true),
            PackedIndexFixture.Entry(501, 500, ".git", SyntheticJournalReason.FileCreate, directory: true)
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
        await watch.PublishCaughtUpAsync(TestContext.CurrentContext.CancellationToken);

        var exitCode = await runTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, stderr.ToString());
            Assert.That(stderr.ToString(), Is.Empty);
            Assert.That(_productions, Is.EqualTo(1), "Journal catch-up must not trigger a full rescan.");
        }

        AssertJsonIncludesRepoNew(command, stdout.ToString(), newRepo);
    }

    [TestCase("branches")]
    [TestCase("tags")]
    [TestCase("remotes")]
    [TestCase("contains")]
    [TestCase("prune")]
    public async Task InventoryCommand_WarmCacheWithLostCheckpoint_BringsCurrentViaRescan(string command)
    {
        var (_, newRepo, newCommitSha) = await SeedOlderCacheThenCloneAsync();
        _windows['X'] = Lost;
        var watchSource = new ScriptedWatchSource();
        var coordinator = CreateCoordinator(watchSource);
        var configuration = new GitWizardConfiguration
        {
            IncludeTempDirectories = true,
            SearchPaths = { _files.TreePath }
        };

        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await Program.RunCommandCoreAsync(
            CliParser.Parse(BuildCommandArguments(command, newCommitSha)),
            configuration,
            coordinator,
            stdout,
            stderr,
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, stderr.ToString());
            Assert.That(stderr.ToString(), Is.Empty);
            Assert.That(_productions, Is.EqualTo(2), "Lost checkpoint must fall back to a full rescan.");
            Assert.That(watchSource.Starts, Is.Empty, "Lost checkpoint at open should rescan directly without starting watch.");
        }

        AssertJsonIncludesRepoNew(command, stdout.ToString(), newRepo);
    }

    [TestCase("branches", false)]
    [TestCase("tags", false)]
    [TestCase("remotes", false)]
    [TestCase("contains", false)]
    [TestCase("prune", false)]
    [TestCase("prune", true)]
    public async Task InventoryCommand_CatchUpAndRescanBothFail_RefusesWithExit3AndNeverAnswersStale(
        string command, bool apply)
    {
        var (_, _, newCommitSha) = await SeedOlderCacheThenCloneAsync();
        _failNextProduction = true;
        var watchSource = new ScriptedWatchSource
        {
            StartFailure = _ => new IOException("Watch start failed.")
        };
        var coordinator = CreateCoordinator(watchSource);
        var configuration = new GitWizardConfiguration
        {
            IncludeTempDirectories = true,
            SearchPaths = { _files.TreePath }
        };

        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await Program.RunCommandCoreAsync(
            CliParser.Parse(BuildCommandArguments(command, newCommitSha, apply)),
            configuration,
            coordinator,
            stdout,
            stderr,
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(3));
            Assert.That(stdout.ToString(), Is.Empty);
            Assert.That(stderr.ToString(), Does.Contain("Synthetic rescan failure."));
        }
    }

    [TestCase("branches", false, 5)]
    [TestCase("tags", false, 5)]
    [TestCase("remotes", false, 5)]
    [TestCase("contains", false, 5)]
    [TestCase("prune", false, 5)]
    [TestCase("prune", true, 3)]
    public async Task InventoryCommand_FailedRootWithHealthySibling_UsesPartialExitAndExcludesStaleRoot(
        string command, bool apply, int expectedExitCode)
    {
        _ = await SeedOlderCacheThenCloneAsync();
        using var healthyDir = new TempDirectory("gw-healthy-sibling-");
        var healthyRepo = SeedGitRepo(Path.Combine(healthyDir.Path, "repo-healthy"), "healthy", out var healthyCommitSha);
        _failNextProduction = true;
        var watchSource = new ScriptedWatchSource
        {
            StartFailure = _ => new IOException("Watch start failed.")
        };
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows test must not crawl."),
            OpenIndexAsync = async (roots, cacheMode, _, token) =>
            {
                var indices = await MftIndexSession.OpenIndicesAsync(
                    RootKeyProjection.ParseRootKeys(roots),
                    root =>
                    {
                        var rootPath = root.ToString();
                        if (string.Equals(rootPath, _files.TreePath, StringComparison.OrdinalIgnoreCase))
                        {
                            return FileIndex.OpenAsync(CreateOptions(rootPath, cacheMode == CacheMode.ExistingOnly, watchSource), token);
                        }

                        var walkOptions = _files.WithCache(new FileIndexOptions
                        {
                            Root = root,
                            CacheMode = CacheMode.Disabled,
                            Producer = ProducerSelection.WalkOnly
                        });
                        return FileIndex.OpenAsync(walkOptions, token);
                    });
                return new MftIndexSession(indices, null, roots, new Dictionary<string, string>());
            },
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });
        var configuration = new GitWizardConfiguration
        {
            IncludeTempDirectories = true,
            SearchPaths = { _files.TreePath, healthyDir.Path }
        };

        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await Program.RunCommandCoreAsync(
            CliParser.Parse(BuildCommandArguments(command, healthyCommitSha, apply)),
            configuration,
            coordinator,
            stdout,
            stderr,
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(expectedExitCode), stderr.ToString());
            if (expectedExitCode == 5)
            {
                using var document = JsonDocument.Parse(stdout.ToString());
                Assert.That(document.RootElement.TryGetProperty("Discovery", out _), Is.True);
                Assert.That(stdout.ToString(), Does.Contain(Path.GetFileName(healthyRepo)));
                Assert.That(stdout.ToString(), Does.Not.Contain("repo-old"),
                    "Stale cached block from failed root must not leak into partial output.");
            }
            else
            {
                Assert.That(stdout.ToString(), Is.Empty);
            }
        }
    }
}
