using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

// Report tests exercise report generation, aggregation contracts, and refresh orchestration.
[NonParallelizable]
public class GitWizardReportTests
{
    [Test]
    public void Report_HasSchemaVersion()
    {
        var report = new GitWizardReport();
        Assert.That(report.SchemaVersion, Is.EqualTo("2.1"));
    }

    [Test]
    public void Report_SchemaVersionSerializesToJson()
    {
        var report = new GitWizardReport();
        var json = System.Text.Json.JsonSerializer.Serialize(report);
        var deserialized = System.Text.Json.JsonSerializer.Deserialize<GitWizardReport>(json);
        Assert.That(deserialized!.SchemaVersion, Is.EqualTo("2.1"));
    }

    [TestCase(null, "actionable")]
    [TestCase(false, "actionable")]
    [TestCase(true, "all")]
    public async Task GeneratedReport_SetsExpectedBranchScope(bool? allBranches, string expectedScope)
    {
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var options = allBranches.HasValue ? new GitWizardReportOptions { AllBranches = allBranches.Value } : null;
        var report = await GitWizardReport.GenerateReportAsync(configuration, new List<string>(), options: options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.BranchScope, Is.EqualTo(expectedScope));
            Assert.That(report.SchemaVersion, Is.EqualTo("2.1"));
            Assert.That(report.Repositories, Is.Empty);
        }
    }

    [Test]
    public void BranchScope_PropertySetters_Work()
    {
        var report = new GitWizardReport();
        Assert.That(report.BranchScope, Is.Null);
        report.BranchScope = "actionable";
        Assert.That(report.BranchScope, Is.EqualTo("actionable"));
        report.BranchScope = "all";
        Assert.That(report.BranchScope, Is.EqualTo("all"));
    }

    [Test]
    public void DefaultCtor_InitializesCollectionsAndProperties()
    {
        var report = new GitWizardReport();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.SearchPaths, Is.InstanceOf<SortedSet<string>>().And.Empty);
            Assert.That(report.IgnoredPaths, Is.InstanceOf<SortedSet<string>>().And.Empty);
            Assert.That(report.Repositories, Is.InstanceOf<SortedDictionary<string, GitWizardRepository>>().And.Empty);
            Assert.That(report.DeletedPaths, Is.InstanceOf<HashSet<string>>().And.Empty);
            Assert.That(report.NonRepositoryPaths, Is.InstanceOf<HashSet<string>>().And.Empty);
            Assert.That(report.BranchScope, Is.Null);
            Assert.That(report.SchemaVersion, Is.EqualTo("2.1"));
        }
    }

    [Test]
    public void Constructor_FromConfiguration_CopiesSearchAndIgnoredPaths()
    {
        var config = new GitWizardConfiguration
        {
            SearchPaths = { "/search1", "/search2" },
            IgnoredPaths = { "/ignore1" }
        };
        var report = new GitWizardReport(config);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.SearchPaths, Is.EqualTo(["/search1", "/search2"]));
            Assert.That(report.IgnoredPaths, Is.EqualTo(["/ignore1"]));
        }
    }

    [Test]
    public async Task GenerateReportAsync_WithRealRepo_PopulatesRepository()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var config = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = await GitWizardReport.GenerateReportAsync(config, new List<string> { fixture.Path });

        Assert.That(report.Repositories, Has.Count.EqualTo(1));
        Assert.That(report.Repositories.ContainsKey(fixture.Path), Is.True);
    }

    [Test]
    public async Task GenerateReportAsync_NullPaths_TriesDiscovery()
    {
        var config = new GitWizardConfiguration
        {
            SearchPaths = [],
            IgnoredPaths = []
        };
        var options = new GitWizardReportOptions { NoMft = true };
        var report = await GitWizardReport.GenerateReportAsync(config, options: options);

        Assert.That(report, Is.Not.Null);
        Assert.That(report.Repositories, Is.Empty);
    }

    [Test]
    public void Refresh_WithUpdateHandler_CallsStartProgressAndUpdateProgress()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var config = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(config);
        var handler = new RecordingUpdateHandler();

        report.Refresh(new SortedSet<string>(StringComparer.Ordinal) { fixture.Path }, handler);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.ProgressStarts, Is.Not.Empty);
            Assert.That(handler.ProgressCounts, Is.Not.Empty);
            Assert.That(handler.RepositoriesCreated, Is.Not.Empty);
        }
    }

    [Test]
    public void Refresh_EmptyPaths_DoesNotThrow()
    {
        var config = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(config);
        Assert.DoesNotThrow(() => report.Refresh(new SortedSet<string>(StringComparer.Ordinal)));
    }

    [Test]
    public void Refresh_MultipleNonRepoPaths_AllTracked()
    {
        using var directory1 = new TempDirectory("gw-nonrepo1-");
        using var directory2 = new TempDirectory("gw-nonrepo2-");
        var dir1 = directory1.Path;
        var dir2 = directory2.Path;

        var config = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(config);
        report.Refresh(new SortedSet<string>(StringComparer.Ordinal) { dir1, dir2 });

        Assert.That(report.NonRepositoryPaths, Has.Count.EqualTo(2));
    }

    [Test]
    public void Refresh_NonRepository_IsSkippedUntilLastWriteTimeChanges()
    {
        using var directory = new TempDirectory("gw-nonrepo-memory-");
        var initialWriteTimeUtc = new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(directory.Path, initialWriteTimeUtc);
        var report = new GitWizardReport();
        var handler = new RecordingUpdateHandler();

        report.Refresh([directory.Path], handler);
        report.Refresh([directory.Path], handler);

        Assert.That(handler.RepositoriesCreated, Has.Length.EqualTo(1),
            "An unchanged invalid candidate must not be probed again.");

        Directory.SetLastWriteTimeUtc(directory.Path, initialWriteTimeUtc.AddMinutes(1));
        report.Refresh([directory.Path], handler);

        Assert.That(handler.RepositoriesCreated, Has.Length.EqualTo(2),
            "A changed directory write time must force another probe.");
    }

    [Test]
    public async Task GenerateReportAsync_Rebuilds_SkipPersistedNonRepositories()
    {
        using var sandbox = new LocalFilesSandbox();
        using var firstDirectory = new TempDirectory("gw-nonrepo-rebuild-first-");
        using var secondDirectory = new TempDirectory("gw-nonrepo-rebuild-second-");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var initialReport = new GitWizardReport(configuration);
        initialReport.Refresh([firstDirectory.Path]);
        await initialReport.SaveAsync(GitWizardReport.GetCachedReportPath());
        TestUtilities.ResetStaticCaches();
        string[] candidatePaths = [firstDirectory.Path, secondDirectory.Path];
        var firstHandler = new RecordingUpdateHandler();

        await using var firstRebuiltReport = await GitWizardReport.GenerateReportAsync(
            configuration, candidatePaths, firstHandler);
        Assert.That(firstRebuiltReport.NonRepositoryProbes, Has.Count.EqualTo(2));
        await firstRebuiltReport.SaveAsync(GitWizardReport.GetCachedReportPath());
        var secondHandler = new RecordingUpdateHandler();

        await using var secondRebuiltReport = await GitWizardReport.GenerateReportAsync(
            configuration, candidatePaths, secondHandler);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondHandler.RepositoriesCreated, Is.Empty);
            Assert.That(secondRebuiltReport.NonRepositoryProbes, Has.Count.EqualTo(2));
        }
    }

    [Test]
    public void NonRepositoryProbes_UsePlatformCaseSemantics()
    {
        var report = new GitWizardReport();
        report.NonRepositoryProbes["/tmp/Candidate"] = new NonRepositoryProbeEntry();
        report.NonRepositoryProbes["/tmp/candidate"] = new NonRepositoryProbeEntry();

        var expectedCount = OperatingSystem.IsWindows() ? 1 : 2;
        Assert.That(report.NonRepositoryProbes, Has.Count.EqualTo(expectedCount));
    }

    [Test]
    public void Refresh_ProgrammingError_IsNotRememberedAsNonRepository()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var report = new GitWizardReport();
        var handler = new RecordingUpdateHandler
        {
            CreatingRepository = repository => repository.PhaseObserverForTesting =
                _ => throw new InvalidOperationException("programming error"),
        };

        report.Refresh([fixture.Path], handler);
        report.Refresh([fixture.Path], handler);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.RepositoriesCreated, Has.Length.EqualTo(2));
            Assert.That(report.NonRepositoryProbes, Is.Empty);
            Assert.That(report.Repositories.ContainsKey(fixture.Path), Is.True);
        }
    }

    [Test]
    public void RefreshSingleRepository_SetsRefreshTimeSeconds()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var config = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(config);

        report.Refresh(new SortedSet<string>(StringComparer.Ordinal) { fixture.Path });

        var repo = report.Repositories[fixture.Path];
        Assert.That(repo.RefreshTimeSeconds, Is.GreaterThanOrEqualTo(0));
    }

    [Category("Slow")]
    [Test]
    [Repeat(20)]
    public void Refresh_ConcurrentCallsOnOneReport_DoNotCorruptRepositories()
    {
        using var repoA = TempRepoFixture.CreateWithInitialCommit();
        using var repoB = TempRepoFixture.CreateWithInitialCommit();

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        // Seed paths directly from temp repos (like the sibling Refresh_* tests) instead of
        // running discovery - discovery would trigger MFT/UAC on Windows, and the subject under
        // test here is parallel Refresh, not discovery.
        var repositoryPaths = new SortedSet<string>(StringComparer.Ordinal) { repoA.Path, repoB.Path };
        Parallel.For(0, 10, _ => report.Refresh(repositoryPaths));

        // Ten concurrent full refreshes over the same two paths race unsynchronized
        // dictionary mutation (PruneDeletedRepositories, PruneNonRepositoryPaths) against
        // each other and against RefreshSingleRepository's own locked writes. A corrupted
        // SortedDictionary can end up missing entries, holding a stale null, or throwing
        // mid-enumeration; assert the dictionary settles into exactly the seeded paths with
        // every value populated.
        Assert.That(report.Repositories, Has.Count.EqualTo(repositoryPaths.Count));
        Assert.That(report.Repositories.Values, Has.All.Not.Null);
    }

    [Test]
    public void Refresh_DeletedRepo_TracksDeletedPath()
    {
        using var tempRepo = TempRepoFixture.CreateWithInitialCommit();

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { tempRepo.Path };
        report.Refresh(paths);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.DeletedPaths, Is.Empty);
            Assert.That(report.Repositories.ContainsKey(tempRepo.Path), Is.True);
        }

        // Delete the repo directory
        tempRepo.DeleteNow();

        // Refresh with the deleted path
        report.Repositories.Clear();
        report.Refresh(paths);

        Assert.That(report.DeletedPaths, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.DeletedPaths, Does.Contain(tempRepo.Path));
            Assert.That(report.Repositories.ContainsKey(tempRepo.Path), Is.False);
        }
    }

    [Test]
    public void Refresh_MixedDeletedAndValid_Repos()
    {
        using var validRepo = TempRepoFixture.CreateWithInitialCommit();
        using var deleted = new TempDirectory("nonexistent-repo-", create: false);
        var deletedPath = deleted.Path;

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { validRepo.Path, deletedPath };
        report.Refresh(paths);

        Assert.That(report.DeletedPaths, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.DeletedPaths, Does.Contain(deletedPath));
            Assert.That(report.Repositories.ContainsKey(validRepo.Path), Is.True);
        }
    }

    [Test]
    public void Refresh_NoDeletedRepos_EmptyDeletedPaths()
    {
        using var validRepo = TempRepoFixture.CreateWithInitialCommit();

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { validRepo.Path };
        report.Refresh(paths);

        Assert.That(report.DeletedPaths, Is.Empty);
    }

    [Test]
    public void Refresh_NonRepoPath_TracksAndPrunesNonRepositoryPath()
    {
        using var nonRepo = new TempDirectory("not-a-repo-");
        var nonRepoPath = nonRepo.Path;

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { nonRepoPath };
        report.Refresh(paths);

        Assert.That(report.NonRepositoryPaths, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.NonRepositoryPaths, Does.Contain(nonRepoPath));
            Assert.That(report.Repositories.ContainsKey(nonRepoPath), Is.False);

            // A merely-missing directory must NOT be mistaken for a stale non-repo path.
            Assert.That(report.DeletedPaths, Does.Not.Contain(nonRepoPath));
        }
    }

    [Test]
    public void Refresh_RecoveredPath_IsNotPrunedAsNonRepository()
    {
        using var directory = new TempDirectory("recovers-repo-");
        var path = directory.Path;

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);
        report.Repositories[path] = new GitWizardRepository(path)
        {
            RefreshError = GitWizardRepository.NotAGitRepositoryError
        };

        Repository.Init(path);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { path };
        report.Refresh(paths);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Repositories.ContainsKey(path), Is.True);
            Assert.That(report.NonRepositoryPaths, Does.Not.Contain(path));
        }
    }

    [Test]
    public void Refresh_ValidRepo_EmptyNonRepositoryPaths()
    {
        using var validRepo = TempRepoFixture.CreateWithInitialCommit();

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { validRepo.Path };
        report.Refresh(paths);

        Assert.That(report.NonRepositoryPaths, Is.Empty);
    }

    [Test]
    public void Refresh_DeletedRepos_RemovedFromReportDictionary()
    {
        using var tempRepo = TempRepoFixture.CreateWithInitialCommit();

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { tempRepo.Path };
        report.Refresh(paths);
        Assert.That(report.Repositories.ContainsKey(tempRepo.Path), Is.True);

        // Delete the repo
        tempRepo.DeleteNow();

        // Refresh again
        report.Refresh(paths);
        Assert.That(report.Repositories.ContainsKey(tempRepo.Path), Is.False);
    }

    [TestCase(true, false, TestName = "Refresh_WithFetchRemotes_DoesNotThrow")]
    [TestCase(false, true, TestName = "Refresh_WithDeepRefresh_DoesNotThrow")]
    public void Refresh_WithRemoteOptions_DoesNotThrow(bool fetchRemotes, bool deepRefresh)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { fixture.Path };
        report.Refresh(paths, fetchRemotes: fetchRemotes, deepRefresh: deepRefresh);

        Assert.That(report.Repositories.ContainsKey(fixture.Path), Is.True);
    }

    [Test]
    public void Refresh_WithAllBranches_PopulatesBranches()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { fixture.Path };
        report.Refresh(paths, allBranches: true);

        Assert.That(report.Repositories.ContainsKey(fixture.Path), Is.True);
    }

    [Test]
    public void Refresh_WithComputeLocalCommitCount_False_SkipsCommitCounting()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var report = new GitWizardReport(configuration);

        var paths = new SortedSet<string>(StringComparer.Ordinal) { fixture.Path };
        report.Refresh(paths, computeLocalCommitCount: false);

        var repo = report.Repositories[fixture.Path];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.LocalCommitCount, Is.Zero);
            Assert.That(repo.LocalOnlyCommits, Is.False);
        }
    }

    [Test]
    public async Task GenerateReport_Options_ComputeLocalCommitCount_False_SkipsCounting()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("second.txt");

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var options = new GitWizardReportOptions { ComputeLocalCommitCount = false };
        var report = await GitWizardReport.GenerateReportAsync(configuration, new List<string> { fixture.Path }, options: options);

        var repo = report.Repositories[fixture.Path];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.LocalCommitCount, Is.Zero);
            Assert.That(repo.LocalOnlyCommits, Is.False);
        }
    }
}
