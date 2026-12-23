using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// The exit code and text report of an explicit-path run cover submodule health and every state the
/// run could not determine, so a release script never reads them as healthy. Repositories are pushed
/// to a remote first: an unpushed commit alone already exits 1 and would hide a missing finding.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category("Slow")]
public class ReportHealthExitCodeTests
{
    LocalFilesSandbox? _sandbox;
    bool _originalSilentMode;

    [SetUp]
    public void SetUp()
    {
        _sandbox = new LocalFilesSandbox();
        _originalSilentMode = GitWizardLog.SilentMode;
        GitWizardLog.SilentMode = false;
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.SilentMode = _originalSilentMode;
        _sandbox?.Dispose();
        _sandbox = null;
    }

    [TestCase(null, TestName = "WrongRefSubmoduleHiddenByIgnore_Text_ExitsOneAndNamesIt")]
    [TestCase("--json", TestName = "WrongRefSubmoduleHiddenByIgnore_Json_ExitsOne")]
    [TestCase("--silent", TestName = "WrongRefSubmoduleHiddenByIgnore_Silent_ExitsOne")]
    public async Task WrongRefSubmodule_ExitsOne(string? format)
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        repository.AddSubmoduleAtWrongRef("lib");
        repository.AddOriginRemoteAndPush();
        TempRepoFixture.RunGit(repository.Path, "config", "submodule.lib.ignore", "all");

        var (exitCode, output, error) = await RunReportAsync(repository.Path, format);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), output + error);
            if (format is null)
            {
                Assert.That(output, Does.Contain($"{repository.Path}: submodule lib: WrongRef (")
                    .And.Contain("unhealthy-submodules=1").And.Not.Contain("dirty,"));
            }
        }
    }

    [Test]
    public async Task UninitializedSubmodule_ExitsOneAndNamesIt()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        repository.AddUninitializedSubmodule("lib");
        repository.AddOriginRemoteAndPush();

        var (exitCode, output, _) = await RunReportAsync(repository.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain($"{repository.Path}: submodule lib: Uninitialized ("));
        }
    }

    [Test]
    public async Task StaleUpstreamSubmodule_ExitsOneAndNamesIt()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        repository.AddSubmoduleBehindUpstream("lib", commitsBehind: 2);
        repository.AddOriginRemoteAndPush();

        var (exitCode, output, error) = await RunReportAsync(repository.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), output + error);
            Assert.That(output, Does.Contain($"{repository.Path}: submodule lib: StaleUpstream (")
                .And.Contain("unhealthy-submodules=1 unknown=0"));
        }
    }

    [Test]
    public async Task SubmoduleWithNoRemoteDefaultBranch_ExitsOneAsUnknown()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var library = repository.AddSubmoduleBehindUpstream("lib", commitsBehind: 0);
        TempRepoFixture.RunGit(library, "remote", "remove", "origin");
        repository.AddOriginRemoteAndPush();

        var (exitCode, output, error) = await RunReportAsync(repository.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), output + error);
            Assert.That(output, Does.Contain($"{repository.Path}: submodule lib: unknown (")
                .And.Contain("unhealthy-submodules=0 unknown=1"));
        }
    }

    [Test]
    public async Task NestedSubmodule_IsNamedByItsPathFromTheRepository()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var library = repository.AddInitializedSubmodule("lib");
        repository.AddOriginRemoteAndPush();
        TempRepoFixture.RunGit(repository.Path, "config", "submodule.lib.ignore", "all");
        await File.WriteAllTextAsync(Path.Combine(library, ".gitmodules"),
            "[submodule \"inner\"]\n\tpath = inner\n\turl = https://example.com/inner.git\n");

        var (exitCode, output, _) = await RunReportAsync(repository.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain($"{repository.Path}: submodule lib/inner: MissingFromIndex ("));
        }
    }

    [Test]
    public async Task LinkedWorktreeSubmodule_ExitsOneAndNamesTheWorktree()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        repository.AddInitializedSubmodule("lib");
        repository.AddOriginRemoteAndPush();
        repository.AddWorktree("side");

        var (exitCode, output, _) = await RunReportAsync(repository.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain($"{repository.Path}: worktree ")
                .And.Contain(": submodule lib: Uninitialized ("));
        }
    }

    [TestCase(false, TestName = "RepositoryRefreshError_ExitsOneAsUnknown")]
    [TestCase(true, TestName = "SubmoduleRefreshError_ExitsOneAsUnknown")]
    public async Task RefreshError_ExitsOneAsUnknown(bool inSubmodule)
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var gitDirectory = Path.Combine(repository.Path, ".git");
        if (inSubmodule)
        {
            repository.AddInitializedSubmodule("lib");
            gitDirectory = Path.Combine(gitDirectory, "modules", "lib");
        }

        repository.AddOriginRemoteAndPush();
        await File.WriteAllTextAsync(Path.Combine(gitDirectory, "index"), "not an index");

        var (exitCode, output, _) = await RunReportAsync(repository.Path);

        var subject = inSubmodule ? "submodule lib: " : string.Empty;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain($"{repository.Path}: {subject}unknown (refresh failed: ")
                .And.Contain("unknown=1"));
        }
    }

    // The second run takes the remembered non-repository probe instead of opening the folder.
    [Test]
    public async Task FolderThatIsNotARepository_ExitsOneAsUnknownOnEveryRun()
    {
        using var folder = new TempDirectory("gw-not-a-repository-");

        var first = await RunReportAsync(folder.Path);
        var second = await RunReportAsync(folder.Path);

        using (Assert.EnterMultipleScope())
        {
            foreach (var (exitCode, output, _) in new[] { first, second })
            {
                Assert.That(exitCode, Is.EqualTo(1));
                Assert.That(output, Does.Contain($"{folder.Path}: unknown (not a git repository)")
                    .And.Contain("unknown=1"));
            }
        }
    }

    [Test]
    public async Task PathThatDoesNotExist_ExitsOneAsUnknown()
    {
        using var folder = new TempDirectory("gw-missing-");
        var missing = Path.Combine(folder.Path, "missing");

        var (exitCode, output, _) = await RunReportAsync(missing);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain($"{missing}: unknown (path does not exist)"));
        }
    }

    [Test]
    public async Task FilteredOutPath_DoesNotAffectTheExitCode()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        repository.AddOriginRemoteAndPush();
        using var folder = new TempDirectory("gw-filtered-");
        var missing = Path.Combine(folder.Path, "missing");

        var (exitCode, output, _) = await CliTestInvocation.RunCliInProcessAsync(
            "--paths", $"{repository.Path},{missing}", "--filter", Path.GetFileName(repository.Path));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero);
            Assert.That(output, Does.Not.Contain("unknown ("));
        }
    }

    [TestCase(false, "stale, not-publish-ready", TestName = "FeatureBranch_IsListedButExitsZero")]
    [TestCase(true, "stale, detached-head", TestName = "DetachedHead_IsListedButExitsZero")]
    public async Task DetachedHeadAndPublishReadiness_AreTextOnly(bool detached, string reasons)
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        if (detached)
        {
            repository.AddOriginRemoteAndPush();
            repository.DetachHead();
        }
        else
        {
            TempRepoFixture.RunGit(repository.Path, "checkout", "-b", "topic");
            repository.AddOriginRemoteAndPush();
        }

        var (exitCode, output, _) = await RunReportAsync(repository.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero);
            Assert.That(output, Does.Contain($"{repository.Path}: {reasons}{Environment.NewLine}"));
        }
    }

    [TestCase(false, TestName = "CachedReport_UnhealthySubmodule_ExitsOneAndNamesIt")]
    [TestCase(true, TestName = "CachedReport_RefreshError_ExitsOneAsUnknown")]
    public async Task CachedReport_KeepsTheFinding(bool refreshError)
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        if (!refreshError)
        {
            repository.AddUninitializedSubmodule("lib");
        }

        repository.AddOriginRemoteAndPush();
        if (refreshError)
        {
            await File.WriteAllTextAsync(Path.Combine(repository.Path, ".git", "index"), "not an index");
        }

        await RunReportAsync(repository.Path);
        TestUtilities.ResetStaticCaches();

        var (exitCode, output, error) = await CliTestInvocation.RunCliInProcessAsync("--no-refresh");

        var finding = refreshError ? "unknown (refresh failed: " : "submodule lib: Uninitialized (";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1), output + error);
            Assert.That(output, Does.Contain("Cached report: ").And.Contain($"{repository.Path}: {finding}"));
        }
    }

    [Test]
    public async Task HealthyRepository_ExitsZeroWithNoFinding()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        repository.AddInitializedSubmodule("lib");
        repository.AddOriginRemoteAndPush();

        var (exitCode, output, _) = await RunReportAsync(repository.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, output);
            Assert.That(output, Does.Contain($"{repository.Path}: stale{Environment.NewLine}")
                .And.Contain("unhealthy-submodules=0 unknown=0"));
        }
    }

    static Task<(int ExitCode, string StandardOutput, string StandardError)> RunReportAsync(
        string path, string? format = null) =>
        CliTestInvocation.RunCliInProcessAsync(format is null ? ["--paths", path] : ["--paths", path, format]);
}
