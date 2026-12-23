using System.Text.Json;
using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests;

// Shares the report entry path's console and log state.
[NonParallelizable]
public class ReportFetchCliTests
{
    LocalFilesSandbox? _sandbox;
    Action<string?> _originalLogMethod = null!;

    [SetUp]
    public void SetUp()
    {
        _sandbox = new LocalFilesSandbox();
        _originalLogMethod = GitWizardLog.LogMethod;
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.LogMethod = _originalLogMethod;
        _sandbox?.Dispose();
        _sandbox = null;
    }

    static async Task<string> RunAsync(FetchScenario scenario, params string[] extraArguments) =>
        (await RunWithExitCodeAsync(scenario, extraArguments)).Output;

    static async Task<(int ExitCode, string Output)> RunWithExitCodeAsync(
        FetchScenario scenario, params string[] extraArguments)
    {
        var runConfiguration = CliParser.Parse(
            ["--no-mft", "--no-local-commit-count", "--paths", scenario.Superproject, .. extraArguments]);
        Assert.That(runConfiguration.HasParseError, Is.False);
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await Program.RunCommandCoreAsync(
            runConfiguration, configuration, stdout: stdout, stderr: stderr);
        return (exitCode, stdout.ToString());
    }

    [TestCase("super", TestName = "Fetch_UnreachableRepository_ExitsOneWithOneFetchFailedLine")]
    [TestCase("lib", TestName = "Fetch_UnreachableSubmodule_ExitsOneWithOneFetchFailedLine")]
    [Category("Slow")]
    public async Task Fetch_UnreachableRemote_PrintsTheFailureOnce(string remoteName)
    {
        using var scenario = FetchScenario.Create();
        scenario.RemoveRemote(remoteName);

        var (exitCode, output) = await RunWithExitCodeAsync(scenario, "--fetch");

        // The log mirrors a warning into stdout; only report lines carry the colon after "failed".
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output.Split("Fetch failed:").Length - 1, Is.EqualTo(1), output);
        }
    }

    [Test]
    [Category("Slow")]
    public async Task Fetch_SubmoduleBehindItsUpstream_ExitsOne()
    {
        using var scenario = FetchScenario.Create();
        scenario.Advance("lib");

        var (exitCodeBeforeFetch, _) = await RunWithExitCodeAsync(scenario);
        var (exitCodeAfterFetch, output) = await RunWithExitCodeAsync(scenario, "--fetch");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCodeBeforeFetch, Is.Zero);
            Assert.That(exitCodeAfterFetch, Is.EqualTo(1), output);
        }
    }

    [Test]
    [Category("Slow")]
    public async Task Fetch_Json_ReportsTheSubmoduleBehind()
    {
        using var scenario = FetchScenario.Create();
        scenario.Advance("lib");

        var output = await RunAsync(scenario, "--fetch", "--json");

        using var document = JsonDocument.Parse(output);
        var superproject = document.RootElement.GetProperty("Repositories").EnumerateObject().Single().Value;
        var library = superproject.GetProperty("Submodules").EnumerateObject().Single().Value;
        Assert.That(library.GetProperty("BehindRemoteCount").GetInt32(), Is.EqualTo(1));
    }

    [Test]
    [Category("Slow")]
    public async Task Fetch_Text_NamesTheSubmoduleBehindAndTheFetchAge()
    {
        using var scenario = FetchScenario.Create();
        scenario.Advance("lib");

        var output = await RunAsync(scenario, "--fetch");

        Assert.That(output, Does.Contain($"{scenario.Submodule}: submodule behind-remote by 1").IgnoreCase
            .And.Contain("Last fetch: oldest "));
    }

    [TestCase(0, 2, 2)]
    [TestCase(3, 2, 3)]
    public void TextReport_NamesSubmoduleBehindItsUpstream(int branchBehind, int gitlinkBehind, int expected)
    {
        const string parentPath = "super";
        const string relativePath = "vendor/lib";
        var childPath = Path.Combine(parentPath, relativePath);
        var parent = new GitWizardRepository(parentPath);
        parent.Submodules = new(StringComparer.Ordinal)
        {
            [childPath] = new GitWizardRepository(childPath) { BehindRemoteCount = branchBehind },
        };
        parent.SubmoduleHealth[relativePath] = new SubmoduleHealthInfo
        {
            Path = relativePath,
            Status = SubmoduleHealthStatus.StaleUpstream,
            BehindUpstreamCount = gitlinkBehind,
        };
        var report = new GitWizardReport(new GitWizardConfiguration());
        report.Repositories[parentPath] = parent;
        using var writer = new StringWriter();

        ReportTextFormatter.Write(writer, report, cached: true, timeProvider: new FakeTimeProvider(FixedTime.Offset));

        Assert.That(writer.ToString(), Does.Contain($"{childPath}: submodule behind-remote by {expected}"));
    }

    [Test]
    [Category("Slow")]
    public async Task Fetch_Text_NamesTheSubmoduleThatCouldNotBeFetched()
    {
        using var scenario = FetchScenario.Create();
        scenario.RemoveRemote("lib");

        var output = await RunAsync(scenario, "--fetch");

        Assert.That(output, Does.Contain($"{scenario.Superproject}: submodule lib: unknown (refresh failed: Fetch failed: ").IgnoreCase
            .And.Not.Contain($"{scenario.Submodule}: Fetch failed: ").IgnoreCase
            .And.Contain("unknown=1")
            .And.Contain("unknown for 1 of 2"));
    }

    [Test]
    [Category("Slow")]
    public async Task Merge_WithFetch_FindsTheRemoteAdvance()
    {
        using var scenario = FetchScenario.Create();
        scenario.Advance("super");
        var savePath = Path.Combine(_sandbox!.Path, "merged.json");

        await RunAsync(scenario, "--fetch", "--merge", "--save-path", savePath);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(savePath));
        var superproject = document.RootElement.GetProperty("Repositories").EnumerateObject().Single().Value;
        Assert.That(superproject.GetProperty("BehindRemoteCount").GetInt32(), Is.EqualTo(1));
    }

    [TestCase("--no-refresh")]
    [TestCase("--sweep")]
    [TestCase("--watch")]
    [TestCase("--scan-only")]
    public void Fetch_WithAModeThatCannotFetch_IsAParseError(string mode)
    {
        Assert.That(CliParser.Parse(["--fetch", mode]).HasParseError, Is.True);
    }

    [TestCase(30, "less than a minute ago")]
    [TestCase(60 * 5, "5 minutes ago")]
    [TestCase(60 * 60, "1 hour ago")]
    [TestCase(60 * 60 * 24 * 40, "40 days ago")]
    public void TextReport_StatesTheAgeOfTheOldestFetch(int ageInSeconds, string expected)
    {
        var clock = new FakeTimeProvider(FixedTime.Offset);
        var report = new GitWizardReport(new GitWizardConfiguration());
        var repository = new GitWizardRepository("surveyed") { LastFetchTime = clock.GetUtcNow() };
        repository.RefreshRemoteUrls(["https://example.com/surveyed.git"]);
        report.Repositories["surveyed"] = repository;
        clock.Advance(TimeSpan.FromSeconds(ageInSeconds));
        using var writer = new StringWriter();

        ReportTextFormatter.Write(writer, report, cached: true, timeProvider: clock);

        Assert.That(writer.ToString(), Does.Contain($"Last fetch: oldest {expected} (surveyed)"));
    }

    [TestCase("Fetch failed: git fetch --all exited with code 128", true, TestName = "Summary_FetchFailureOnly_StillListsNotPublishReady")]
    [TestCase("Not a git repository", false, TestName = "Summary_StatusFailure_OmitsNotPublishReady")]
    public void Summary_PublishReadinessGate_UsesHasStatusError(string refreshError, bool expectsNotPublishReady)
    {
        var report = new GitWizardReport(new GitWizardConfiguration());
        report.Repositories["surveyed"] = new GitWizardRepository("surveyed") { RefreshError = refreshError };

        var summary = GitWizardSummary.FromReport(report);

        var item = summary.NeedingAttention.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Reasons, expectsNotPublishReady
                ? Does.Contain("not-publish-ready")
                : Does.Not.Contain("not-publish-ready"));
            Assert.That(summary.Unknown, Is.EqualTo(1));
        }
    }
}
