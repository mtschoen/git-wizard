using System.Text.Json;
using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;
using LibGit2Sharp;
using MFTLibTestExtensions;
using static GitWizardTests.TestSupport.CliTestInvocation;

namespace GitWizardTests;

[Platform("Win")]
[Category("OsSpecific")]
[NonParallelizable]
public class WindowsDiscoveryNamingTests
{
    [TestCase(true, false, TestName = "Main_ScanOnly_TrailingPeriodParent_PreservesSavedLiteralLeaf")]
    [TestCase(false, false, TestName = "Main_ScanOnly_NamingSkips_SeedsFreshList")]
    [TestCase(false, true, TestName = "Main_ScanOnly_NamingSkipsAndMissingRoot_DoesNotSeedFreshList")]
    public async Task Main_ScanOnly_TrailingPeriodParent_ReportsSkippedFolders(bool seedList, bool includeMissingRoot)
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var period = Path.Combine(tree, "work.");
        var emptyPeriod = Path.Combine(tree, "empty.");
        var dottedRepository = Path.Combine(tree, "repo.");
        var sibling = Path.Combine(tree, "work", "sib");
        var spaceRepository = Path.Combine(tree, "work ", "inside");
        var spaceLeaf = Path.Combine(tree, "leaf ");
        try
        {
            MoveRepository(directory.Path, sibling, "ordinary sibling");
            MoveRepository(directory.Path, Path.Combine(period, "inside"), "period ancestor");
            MoveRepository(directory.Path, dottedRepository, "period leaf");
            MoveRepository(directory.Path, spaceRepository, "space ancestor");
            MoveRepository(directory.Path, spaceLeaf, "space leaf");
            Directory.CreateDirectory(Literal(emptyPeriod));
            var config = await WriteConfigurationAsync(sandbox.Path,
                includeMissingRoot ? [tree, Path.Combine(tree, "missing")] : [tree]);
            var listPath = Path.Combine(sandbox.Path, "repositories.txt");
            if (seedList)
            {
                await File.WriteAllTextAsync(listPath, spaceLeaf + Environment.NewLine);
            }

            var result = await RunCliInProcessAsync("--scan-only", "--no-mft", "--config-path", config);

            var listExists = File.Exists(listPath);
            var savedPaths = listExists ? await File.ReadAllLinesAsync(listPath) : [];
            string[] expectedPaths = seedList ? [sibling, spaceRepository, spaceLeaf] : [sibling, spaceRepository];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.StandardOutput.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries),
                    Is.EquivalentTo([sibling, spaceRepository]).IgnoreCase);
                Assert.That(result.ExitCode, Is.EqualTo(5));
                Assert.That(result.StandardError, Does.Contain($"({period}): Skipped: folder name ends in a period").IgnoreCase);
                Assert.That(result.StandardError, Does.Contain($"({emptyPeriod}): Skipped: folder name ends in a period").IgnoreCase);
                Assert.That(result.StandardError, Does.Contain($"({dottedRepository}): Skipped: folder name ends in a period").IgnoreCase);
                Assert.That(result.StandardError, Does.Contain($"({spaceLeaf}): Skipped: repository folder name ends in a space").IgnoreCase);
                Assert.That(listExists, Is.EqualTo(!includeMissingRoot));
                Assert.That(savedPaths, Is.EquivalentTo(includeMissingRoot ? [] : expectedPaths).IgnoreCase);
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    [TestCase("work.", true, "folder name ends in a period")]
    [TestCase("work.", false, "folder name ends in a period")]
    [TestCase("leaf ", false, "use the extended path")]
    public async Task Main_ScanOnly_UnsupportedRoot_PreservesRepositoryList(string folder, bool literal, string reason)
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var root = Path.Combine(tree, folder);
        try
        {
            MoveRepository(directory.Path, Path.Combine(tree, folder.TrimEnd('.', ' ')), "ordinary sibling");
            MoveRepository(directory.Path, root, "literal repository");
            var config = await WriteConfigurationAsync(sandbox.Path, literal ? Literal(root) : root);
            var listPath = Path.Combine(sandbox.Path, "repositories.txt");
            await File.WriteAllTextAsync(listPath, root + Environment.NewLine);
            var previousList = await File.ReadAllBytesAsync(listPath);

            var result = await RunCliInProcessAsync("--scan-only", "--no-mft", "--config-path", config);

            var currentList = await File.ReadAllBytesAsync(listPath);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.StandardOutput, Is.Empty);
                Assert.That(result.ExitCode, Is.EqualTo(1));
                Assert.That(result.StandardError, Does.Contain($"({root}): Skipped:").IgnoreCase);
                Assert.That(result.StandardError, Does.Contain(reason).IgnoreCase);
                Assert.That(currentList, Is.EqualTo(previousList));
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    [TestCase(@"work.\..\work")]
    [TestCase("work")]
    [TestCase("work ", TestName = "Main_ScanOnly_TrailingSpaceWithoutLiteralRoot_Completes")]
    [TestCase("work.", TestName = "Main_ScanOnly_TrailingPeriodWithoutLiteralRoot_Completes")]
    public async Task Main_ScanOnly_OrdinaryRootWithEmptySpaceSuffixedGitfile_Completes(string relativeRoot)
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var work = Path.Combine(directory.Path, "work");
        var repository = Path.Combine(work, "repo");
        var emptyWorktree = Literal(Path.Combine(work, "empty "));
        try
        {
            MoveRepository(directory.Path, repository, "ordinary repository");
            Directory.CreateDirectory(emptyWorktree);
            await File.WriteAllBytesAsync(Path.Combine(emptyWorktree, ".git"), []);
            var config = await WriteConfigurationAsync(sandbox.Path, Path.Combine(directory.Path, relativeRoot));

            var result = await RunCliInProcessAsync("--scan-only", "--no-mft", "--config-path", config);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.StandardOutput.TrimEnd(), Is.EqualTo(repository).IgnoreCase);
                Assert.That(result.ExitCode, Is.Zero);
                Assert.That(result.StandardError, Does.Not.Contain("Skipped:"));
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(emptyWorktree);
        }
    }

    [TestCase(true, TestName = "RunWatchAsync_RetainedSpaceSuffixedRepository_ReportsRepositorySkip")]
    [TestCase(false, TestName = "RunWatchAsync_PaddedRetainedRepository_OpensOrdinaryRoot")]
    public async Task RunWatchAsync_RetainedPathWithTrailingSpace_UsesLiteralDirectoryWhenPresent(bool literalExists)
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var ordinaryRoot = Path.Combine(directory.Path, "leaf");
        var savedRoot = ordinaryRoot + " ";
        var root = literalExists ? savedRoot : ordinaryRoot;
        try
        {
            MoveRepository(directory.Path, root, "retained repository");
            await LocalFiles.SaveCachedRepositoryPathsAsync([savedRoot]);
            var openedRoots = new List<string>();
            var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
            {
                IsWindows = true,
                IsLinux = false,
                CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows Live must not crawl recursively."),
                OpenIndexAsync = (roots, _, _, _) =>
                {
                    openedRoots.AddRange(roots);
                    throw new IOException("End watch test at index open.");
                },
                ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
                WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
                CandidateExists = RepositoryCandidateProbe.Exists,
                CreateLinuxSource = () => throw new AssertionException("Windows Live must not start a Linux source.")
            });
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            var exitCode = await Program.RunWatchAsync(CliParser.Parse(["--watch"]), new GitWizardConfiguration(),
                coordinator, stdout, stderr, TestContext.CurrentContext.CancellationToken);

            string[] expectedRoots = literalExists ? [] : [ordinaryRoot];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.EqualTo(1));
                Assert.That(openedRoots, Is.EqualTo(expectedRoots).IgnoreCase);
                Assert.That(stderr.ToString(), Does.Contain(literalExists
                    ? $"({savedRoot}): Skipped: repository folder name ends in a space"
                    : "End watch test at index open."));
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(root));
        }
    }

    [Test]
    public async Task PrepareWatchAsync_PartialOutcomeWithPaddedRetainedPath_WritesSingleEntry()
    {
        using var sandbox = new LocalFilesSandbox();
        using var files = new PackedIndexFixture();
        var ordinaryRepo = Path.Combine(files.TreePath, "other", "repo");
        var savedPadded = ordinaryRepo + " ";
        var dottedRoot = Path.Combine(files.DirectoryPath, "work.");
        try
        {
            files.AddMarker(Path.Combine("other", "repo"));
            Directory.CreateDirectory(Literal(dottedRoot));
            await LocalFiles.SaveCachedRepositoryPathsAsync([savedPadded]);

            var scripted = new ScriptedWatchSource();
            var session = await files.OpenDirectorySessionAsync([ordinaryRepo], scripted);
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
            var configuration = new GitWizardConfiguration
            {
                SearchPaths = [dottedRoot],
                IncludeTempDirectories = true
            };
            var ct = TestContext.CurrentContext.CancellationToken;
            var startupTask = coordinator.PrepareWatchAsync(
                new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, [savedPadded]),
                null, null, ct);

            await scripted.WaitForStartAsync('X', 1, ct);
            await scripted.WatchFor('X').PublishCaughtUpAsync(ct);
            await using var startup = await startupTask;

            var savedLines = await File.ReadAllLinesAsync(LocalFiles.GetCachedRepositoryListPath(), ct);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
                Assert.That(savedLines, Is.EqualTo([ordinaryRepo]).IgnoreCase);
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(dottedRoot));
        }
    }

    [TestCase(true, TestName = "Main_DefaultReport_LiteralAndOrdinarySaved_ListsOrdinaryAndSkipsLiteral")]
    [TestCase(false, TestName = "Main_DefaultReport_OnlyLiteralSavedBesideOrdinarySibling_DoesNotProbeSibling")]
    public async Task Main_DefaultReport_SavedLiteralSpaceSuffixedPath_SkipsLiteralWithoutAliasingSibling(bool saveOrdinary)
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var searchRoot = Path.Combine(tree, "search");
        var ordinaryLeaf = Path.Combine(tree, "other", "leaf");
        var literalLeaf = ordinaryLeaf + " ";
        try
        {
            Directory.CreateDirectory(searchRoot);
            MoveRepository(directory.Path, ordinaryLeaf, "ordinary leaf");
            MoveRepository(directory.Path, literalLeaf, "literal leaf");
            var config = await WriteConfigurationAsync(sandbox.Path, searchRoot);
            var listPath = Path.Combine(sandbox.Path, "repositories.txt");
            string[] seeded = saveOrdinary ? [literalLeaf, ordinaryLeaf] : [literalLeaf];
            await File.WriteAllLinesAsync(listPath, seeded);

            var result = await RunCliInProcessAsync("--json", "--no-local-commit-count", "--config-path", config);

            using var document = JsonDocument.Parse(result.StandardOutput);
            var repositoryPaths = document.RootElement.GetProperty("Repositories").EnumerateObject()
                .Select(entry => entry.Name).ToArray();
            var warnings = document.RootElement.GetProperty("run").GetProperty("warnings").EnumerateArray()
                .Select(entry => entry.GetString() ?? string.Empty).ToArray();
            var savedLines = await File.ReadAllLinesAsync(listPath);
            string[] expectedRepositories = saveOrdinary ? [ordinaryLeaf] : [];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ExitCode, Is.Zero);
                Assert.That(repositoryPaths, Is.EqualTo(expectedRepositories).IgnoreCase);
                Assert.That(warnings, Has.Some.Contains($"({literalLeaf}): {CandidateAdmissionPolicy.TrailingSpaceReason}").IgnoreCase);
                Assert.That(savedLines, Is.EqualTo(seeded));
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    [Test]
    public async Task Main_DefaultReport_PaddedSavedLineWithoutLiteralDirectory_ReportsOrdinaryRepository()
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var searchRoot = Path.Combine(tree, "search");
        var ordinaryRepo = Path.Combine(tree, "other", "padded");
        var savedPadded = ordinaryRepo + " ";
        try
        {
            Directory.CreateDirectory(searchRoot);
            MoveRepository(directory.Path, ordinaryRepo, "padded ordinary");
            var config = await WriteConfigurationAsync(sandbox.Path, searchRoot);
            var listPath = Path.Combine(sandbox.Path, "repositories.txt");
            await File.WriteAllLinesAsync(listPath, [savedPadded]);

            var result = await RunCliInProcessAsync("--json", "--no-local-commit-count", "--config-path", config);

            using var document = JsonDocument.Parse(result.StandardOutput);
            var repositoryPaths = document.RootElement.GetProperty("Repositories").EnumerateObject()
                .Select(entry => entry.Name).ToArray();
            var warnings = document.RootElement.GetProperty("run").GetProperty("warnings").EnumerateArray()
                .Select(entry => entry.GetString() ?? string.Empty).ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ExitCode, Is.Zero);
                Assert.That(repositoryPaths, Is.EqualTo([ordinaryRepo]).IgnoreCase);
                Assert.That(warnings, Has.None.Contains(CandidateAdmissionPolicy.TrailingSpaceReason).IgnoreCase);
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    [TestCase("prune")]
    [TestCase("remotes")]
    [TestCase("contains")]
    [TestCase("branches")]
    [TestCase("tags")]
    public async Task Main_Inventory_SavedLiteralSpaceSuffixedPath_WarnsOnStderr(string verb)
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var ordinaryLeaf = Path.Combine(tree, "leaf");
        var literalLeaf = ordinaryLeaf + " ";
        var otherLiteral = Path.Combine(tree, "other ");
        var paddedLine = ordinaryLeaf + "  ";
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        try
        {
            MoveRepository(directory.Path, ordinaryLeaf, "ordinary leaf");
            var literalTip = MoveRepository(directory.Path, literalLeaf, "literal leaf");
            MoveRepository(directory.Path, otherLiteral, "other literal leaf");
            var config = await WriteConfigurationAsync(sandbox.Path, ordinaryLeaf);
            string[] arguments = [verb, "--no-mft", "--config-path", config];
            if (verb == "contains")
            {
                arguments = [.. arguments, literalTip];
            }

            var listPath = Path.Combine(sandbox.Path, "repositories.txt");
            await File.WriteAllLinesAsync(listPath, [ordinaryLeaf], cancellationToken);
            var control = await RunCliInProcessAsync(arguments);
            await File.WriteAllLinesAsync(listPath, [ordinaryLeaf, literalLeaf, otherLiteral, paddedLine], cancellationToken);
            var seeded = await RunCliInProcessAsync(arguments);

            using var document = JsonDocument.Parse(seeded.StandardOutput);
            var reason = CandidateAdmissionPolicy.TrailingSpaceReason;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(control.ExitCode, Is.Zero);
                Assert.That(seeded.ExitCode, Is.EqualTo(control.ExitCode));
                Assert.That(seeded.StandardOutput, Is.EqualTo(control.StandardOutput));
                Assert.That(document.RootElement.TryGetProperty("Discovery", out _), Is.False);
                Assert.That(control.StandardError, Does.Not.Contain(reason));
                Assert.That(seeded.StandardError, Does.Not.Contain($"({paddedLine})"));
                Assert.That(CountOccurrences(seeded.StandardError, $"({literalLeaf}): {reason}"), Is.EqualTo(1));
                Assert.That(CountOccurrences(seeded.StandardError, $"({otherLiteral}): {reason}"), Is.EqualTo(1));
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Main_Inventory_InScopeSavedLiteralSpaceSuffixedPath_EmitsSkipDiagnosticOnce(bool useExtendedSavedPath)
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var searchRoot = Path.Combine(tree, "scope");
        var ordinaryLeaf = Path.Combine(searchRoot, "leaf");
        var inScopeLiteral = ordinaryLeaf + " ";
        var outOfScopeLiteral = Path.Combine(tree, "other ");
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        try
        {
            MoveRepository(directory.Path, ordinaryLeaf, "ordinary leaf");
            MoveRepository(directory.Path, inScopeLiteral, "in-scope literal leaf");
            MoveRepository(directory.Path, outOfScopeLiteral, "out-of-scope literal leaf");
            var config = await WriteConfigurationAsync(sandbox.Path, searchRoot);
            var listPath = Path.Combine(sandbox.Path, "repositories.txt");
            var savedInScopePath = useExtendedSavedPath ? Literal(inScopeLiteral) : inScopeLiteral;
            await File.WriteAllLinesAsync(listPath, [ordinaryLeaf, savedInScopePath, outOfScopeLiteral], cancellationToken);

            var result = await RunCliInProcessAsync("remotes", "--no-mft", "--config-path", config);

            var reason = CandidateAdmissionPolicy.TrailingSpaceReason;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ExitCode, Is.EqualTo(5));
                Assert.That(result.StandardError, Does.Contain($"Discovery error ({inScopeLiteral}): {reason}"));
                var ordinaryCount = CountOccurrences(result.StandardError, $"({inScopeLiteral}): {reason}");
                var extendedCount = CountOccurrences(result.StandardError, $"({Literal(inScopeLiteral)}): {reason}");
                Assert.That(ordinaryCount + extendedCount, Is.EqualTo(1), result.StandardError);
                Assert.That(CountOccurrences(result.StandardError, $"({outOfScopeLiteral}): {reason}"), Is.EqualTo(1));
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    [TestCase("leaf", "leaf.", false)]
    [TestCase("leaf", "leaf.", true)]
    [TestCase(@"work\inside", @"work.\inside", false)]
    public async Task Main_DefaultReport_SavedTrailingPeriodPath_SkipsWithoutAliasingSibling(
        string ordinaryRelativePath, string dottedRelativePath, bool saveOrdinary)
    {
        using var sandbox = new LocalFilesSandbox();
        using var directory = new TempDirectory();
        var tree = Path.Combine(directory.Path, "tree");
        var searchRoot = Path.Combine(tree, "search");
        var ordinaryPath = Path.Combine(tree, ordinaryRelativePath);
        var dottedPath = Path.Combine(tree, dottedRelativePath);
        const string ordinaryBranch = "ordinary-only";
        const string literalBranch = "literal-only";
        try
        {
            Directory.CreateDirectory(searchRoot);
            MoveRepository(directory.Path, ordinaryPath, "ordinary repository", ordinaryBranch);
            MoveRepository(directory.Path, dottedPath, "literal repository", literalBranch);
            var config = await WriteConfigurationAsync(sandbox.Path, searchRoot);
            var listPath = Path.Combine(sandbox.Path, "repositories.txt");
            string[] seeded = saveOrdinary ? [dottedPath, ordinaryPath] : [dottedPath];
            await File.WriteAllLinesAsync(listPath, seeded);
            var previousList = await File.ReadAllBytesAsync(listPath);

            var result = await RunCliInProcessAsync("--json", "--all-branches", "--no-local-commit-count", "--config-path", config);

            using var document = JsonDocument.Parse(result.StandardOutput);
            var repositories = document.RootElement.GetProperty("Repositories");
            var repositoryPaths = repositories.EnumerateObject().Select(entry => entry.Name).ToArray();
            var run = document.RootElement.GetProperty("run");
            var warnings = run.GetProperty("warnings").EnumerateArray().Select(entry => entry.GetString()).ToArray();
            var currentList = await File.ReadAllBytesAsync(listPath);
            string[] expectedRepositories = saveOrdinary ? [ordinaryPath] : [];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ExitCode, Is.Zero);
                Assert.That(repositoryPaths, Is.EqualTo(expectedRepositories).IgnoreCase);
                Assert.That(warnings, Has.Exactly(1).Contains($"({dottedPath}): Skipped: folder name ends in a period").IgnoreCase);
                Assert.That(currentList, Is.EqualTo(previousList));
                if (saveOrdinary)
                {
                    var branches = repositories.GetProperty(ordinaryPath).GetProperty("Branches").EnumerateArray()
                        .Select(branch => branch.GetProperty("Name").GetString()).ToArray();
                    Assert.That(branches, Does.Contain(ordinaryBranch).And.Not.Contain(literalBranch));
                }
                else
                {
                    Assert.That(run.GetProperty("created").GetInt32(), Is.Zero);
                    Assert.That(run.GetProperty("refreshed").GetInt32(), Is.Zero);
                    Assert.That(run.GetProperty("skipped").GetInt32(), Is.Zero);
                }
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(Literal(tree));
        }
    }

    static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    static string MoveRepository(string stagingParent, string destination, string identity, string? branchName = null)
    {
        var staging = Path.Combine(stagingParent, "staging");
        Repository.Init(staging);
        var signature = new Signature("Test", "test@example.com", FixedTime.Offset);
        string tip;
        using (var repository = new Repository(staging))
        {
            tip = repository.Commit(identity, signature, signature, new CommitOptions { AllowEmptyCommit = true }).Sha;
            if (branchName is not null)
            {
                repository.CreateBranch(branchName);
            }
        }

        Directory.CreateDirectory(Literal(Path.GetDirectoryName(destination)!));
        Directory.Move(Literal(staging), Literal(destination));
        Assert.That(File.Exists(Literal(Path.Combine(destination, ".git", "objects", tip[..2], tip[2..]))), Is.True);
        if (branchName is not null)
        {
            Assert.That(File.Exists(Literal(Path.Combine(destination, ".git", "refs", "heads", branchName))), Is.True);
        }

        return tip;
    }

    static async Task<string> WriteConfigurationAsync(string directory, params string[] roots)
    {
        var path = Path.Combine(directory, "config.json");
        await new GitWizardConfiguration { SearchPaths = [.. roots], IncludeTempDirectories = true }.SaveAsync(path);
        return path;
    }

    static string Literal(string path) => @"\\?\" + path;
}
