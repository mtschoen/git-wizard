using System.Text.Json;
using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

// Report entry-path output contracts share one isolated console/log fixture.
[NonParallelizable]
public class ReportCliOutputTests : ReportCliOutputFixture
{
    [Test]
    public async Task DefaultReport_PrintsAttentionAndOneRunSummary()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        await File.WriteAllTextAsync(Path.Combine(repository.Path, "pending.txt"), "pending change");
        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { repository.Path },
            IncludeTempDirectories = true
        };
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await Program.RunCommandCoreAsync(
            CliParser.Parse(["--no-mft", "--rebuild-report", "--no-local-commit-count"]),
            configuration, stdout: stdout, stderr: stderr);
        var output = stdout.ToString();
        var error = stderr.ToString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Does.Contain(repository.Path).And.Contain("dirty"));
            Assert.That(output.Split("Run: "), Has.Length.EqualTo(2));
            Assert.That(output, Does.Contain("Run: created=1 refreshed=1 skipped=0"));
            Assert.That(output, Does.Not.Contain("\"Repositories\""));
            Assert.That(error, Does.Contain("Scanning repositories")
                .And.Not.Contain("Session Started")
                .And.Not.Contain("Saving report")
                .And.Not.Contain("[SKIPPED]")
                .And.Not.Contain("[MISSING]")
                .And.Not.Contain("Warning:")
                .And.Not.Contain("Error:"));
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task JsonReport_StdoutMatchesFileAndCarriesRun(bool suppliedWriters, bool minified)
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        await File.WriteAllTextAsync(Path.Combine(repository.Path, "pending.txt"), "pending change");
        var arguments = new List<string> { "--no-mft", "--rebuild-report", "--no-local-commit-count", "--json" };
        if (minified)
        {
            arguments.Add("--minified");
        }

        var runConfiguration = CliParser.Parse([.. arguments]);
        Assert.That(runConfiguration.HasParseError, Is.False);
        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { repository.Path },
            IncludeTempDirectories = true
        };
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();

        var exitCode = await Program.RunCommandCoreAsync(runConfiguration, configuration,
            stdout: suppliedWriters ? stdout : null, stderr: suppliedWriters ? stderr : null);

        var output = suppliedWriters ? stdout.ToString() : _consoleOut.ToString();
        var diagnostics = suppliedWriters ? stderr.ToString() : _consoleError.ToString();
        using var document = JsonDocument.Parse(output);
        using var savedDocument = JsonDocument.Parse(await File.ReadAllTextAsync(GitWizardReport.GetCachedReportPath()));

        var run = document.RootElement.GetProperty("run");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(document.RootElement.GetProperty("SchemaVersion").GetString(), Is.EqualTo("2.1"));
            Assert.That(run.GetProperty("created").GetInt32(), Is.EqualTo(1));
            Assert.That(run.GetProperty("refreshed").GetInt32(), Is.EqualTo(1));
            Assert.That(run.GetProperty("skipped").GetInt32(), Is.Zero);
            Assert.That(run.GetProperty("warnings").GetArrayLength(), Is.Zero);
            Assert.That(JsonElement.DeepEquals(document.RootElement, savedDocument.RootElement), Is.True);
            var repositories = document.RootElement.GetProperty("Repositories");
            Assert.That(repositories.EnumerateObject().Count(), Is.EqualTo(1));
            Assert.That(repositories.GetProperty(repository.Path)
                .GetProperty("HasPendingChanges").GetBoolean(), Is.True);
            Assert.That(diagnostics, Does.Contain("Scanning repositories"));
            if (!suppliedWriters)
            {
                return;
            }

            Assert.That(_consoleOut.ToString(), Is.Empty);
            Assert.That(_consoleError.ToString(), Is.Empty);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReportOutput_PreservesOrderingWarnings(bool json)
    {
        var handler = new UpdateHandler();
        handler.OnSubmoduleCreated(new GitWizardRepository("parent"), new GitWizardRepository("child"));
        await using var report = new GitWizardReport();
        report.Run = handler.CaptureRun();
        await using var stdout = new StringWriter();
        Program.OutputReport(report, new RunConfiguration { Json = json }, stdout);
        var output = stdout.ToString();
        if (json)
        {
            using var document = JsonDocument.Parse(output);
            Assert.That(document.RootElement.GetProperty("run").GetProperty("warnings")[0].GetString(),
                Does.StartWith("[SKIPPED] Submodule parent not created yet:"));
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(output.IndexOf("Run:", StringComparison.Ordinal),
                            Is.LessThan(output.IndexOf("[SKIPPED]", StringComparison.Ordinal)));
                Assert.That(output, Does.Contain("skipped=1"));
            }
        }
    }

    [Test]
    public async Task NoRefreshReport_LabelsHeadingByActualCacheProvenance()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { repository.Path },
            IncludeTempDirectories = true
        };
        var arguments = new[] { "--no-mft", "--no-refresh", "--no-local-commit-count" };

        await using (var missStdout = new StringWriter())
        {
            var missExitCode = await Program.RunCommandCoreAsync(
                CliParser.Parse(arguments), configuration, stdout: missStdout, stderr: TextWriter.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(missExitCode, Is.Zero);
                Assert.That(missStdout.ToString(), Does.Contain("Repositories: 1;"));
            }
        }

        await using (var hitStdout = new StringWriter())
        {
            var hitExitCode = await Program.RunCommandCoreAsync(
                CliParser.Parse(arguments), configuration, stdout: hitStdout, stderr: TextWriter.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(hitExitCode, Is.Zero);
                Assert.That(hitStdout.ToString(), Does.Contain("Cached report: 1;"));
            }
        }
    }

    [Test]
    public async Task DefaultReport_InvalidSearchPath_LogsErrorOnlyToSuppliedStderr()
    {
        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { Path.Combine(_temporaryHome, "missing") }
        };
        var runConfiguration = CliParser.Parse(["--rebuild-report", "--no-mft"]);
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();

        var exitCode = await Program.RunCommandCoreAsync(runConfiguration, configuration, stdout: stdout, stderr: stderr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(stdout.ToString(), Does.Contain("Run: created=0 refreshed=0 skipped=0").And.Contain("0 of 1 configured search paths are usable"));
            Assert.That(stderr.ToString(), Is.Empty);
            Assert.That(_consoleOut.ToString(), Is.Empty);
            Assert.That(_consoleError.ToString(), Is.Empty);
        }
    }

    [Test]
    public async Task SavedReport_PreservesRunIncludingZeroCounts()
    {
        await using var report = new GitWizardReport();
        report.Run = new ReportRunSummary { Warnings = ["ordering warning"] };
        await report.SaveAsync(GitWizardReport.GetCachedReportPath());
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(GitWizardReport.GetCachedReportPath()));
        var run = saved.RootElement.GetProperty("run");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.GetProperty("created").GetInt32(), Is.Zero);
            Assert.That(run.GetProperty("refreshed").GetInt32(), Is.Zero);
            Assert.That(run.GetProperty("skipped").GetInt32(), Is.Zero);
            Assert.That(run.GetProperty("warnings")[0].GetString(), Is.EqualTo("ordering warning"));
        }
    }

    [TestCase(false, TestName = "JsonReport_WhenCacheTargetIsDirectory_WritesDiagnosticToStderrAndExits4_Issue772")]
    [TestCase(true, TestName = "JsonReport_WhenExplicitSavePathIsDirectory_WritesDiagnosticToStderrAndExits4_Issue772")]
    public async Task JsonReport_WhenSaveTargetIsDirectory_WritesDiagnosticToStderrLeavesStdoutEmptyAndExits4(
        bool explicitSavePath)
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        LocalFiles.EnsureLocalFolderExists();
        var failingTarget = explicitSavePath
            ? Path.Combine(_temporaryHome, "existing-directory")
            : GitWizardReport.GetCachedReportPath();
        Directory.CreateDirectory(failingTarget);
        string[] arguments = explicitSavePath
            ? ["--no-mft", "--paths", repository.Path, "--no-local-commit-count", "--json", "--save-path", failingTarget]
            : ["--no-mft", "--paths", repository.Path, "--no-local-commit-count", "--json"];
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();

        var exitCode = await Program.RunCommandCoreAsync(
            CliParser.Parse(arguments), new GitWizardConfiguration(), stdout: stdout, stderr: stderr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(4));
            Assert.That(stdout.ToString(), Is.Empty);
            Assert.That(stderr.ToString(), Does.Contain(failingTarget));
            Assert.That(Directory.Exists(failingTarget), Is.True);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CachedJson_PreservesGenerationMetadataWithoutRewriting(bool hasRun)
    {
        LocalFiles.EnsureLocalFolderExists();
        var cachePath = GitWizardReport.GetCachedReportPath();
        var original = hasRun
            ? """{"SchemaVersion":"2.1","Repositories":{},"run":{"created":7,"refreshed":6,"skipped":1,"warnings":["cached warning"]}}"""
            : """{"SchemaVersion":"2.1","Repositories":{}}""";
        await File.WriteAllTextAsync(cachePath, original);
        TestUtilities.ResetStaticCaches();
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var parsed = CliParser.Parse(["--no-refresh", "--json"]);
        Assert.That(parsed.HasParseError, Is.False);
        var exitCode = await Program.RunCommandCoreAsync(parsed, new GitWizardConfiguration(),
            stdout: stdout, stderr: stderr);
        using var document = JsonDocument.Parse(stdout.ToString());
        var run = document.RootElement.GetProperty("run");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero);
            Assert.That(run.GetProperty("created").GetInt32(), Is.EqualTo(hasRun ? 7 : 0));
            Assert.That(run.GetProperty("refreshed").GetInt32(), Is.EqualTo(hasRun ? 6 : 0));
            Assert.That(run.GetProperty("skipped").GetInt32(), Is.EqualTo(hasRun ? 1 : 0));
            Assert.That(run.GetProperty("warnings").GetArrayLength(), Is.EqualTo(hasRun ? 1 : 0));
            Assert.That(await File.ReadAllTextAsync(cachePath), Is.EqualTo(original));
            Assert.That(stderr.ToString(), Is.Empty);
        }
    }

    [Test]
    public async Task FilteredJson_KeepsFullRunAndUnfilteredSavedInventory()
    {
        using var first = TempRepoFixture.CreateWithInitialCommit();
        using var second = TempRepoFixture.CreateWithInitialCommit();
        var destination = Path.Combine(_temporaryHome, "filtered-save.json");
        var parsed = CliParser.Parse(["--json", "--minified", "--paths",
            string.Join(",", first.Path, second.Path), "--filter",
            SearchPaths.NormalizePath(first.Path), "--save-path", destination]);
        Assert.That(parsed.HasParseError, Is.False);
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        await Program.RunCommandCoreAsync(parsed, new GitWizardConfiguration(), stdout: stdout, stderr: stderr);
        using var output = JsonDocument.Parse(stdout.ToString());
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(destination));
        using var cached = JsonDocument.Parse(await File.ReadAllTextAsync(GitWizardReport.GetCachedReportPath()));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.RootElement.GetProperty("Repositories").EnumerateObject().Count(), Is.EqualTo(1));
            Assert.That(saved.RootElement.GetProperty("Repositories").EnumerateObject().Count(), Is.EqualTo(2));
            Assert.That(output.RootElement.GetProperty("run").GetProperty("created").GetInt32(), Is.EqualTo(2));
            Assert.That(JsonElement.DeepEquals(output.RootElement.GetProperty("run"), saved.RootElement.GetProperty("run")), Is.True);
            Assert.That(JsonElement.DeepEquals(output.RootElement.GetProperty("run"), cached.RootElement.GetProperty("run")), Is.True);
            Assert.That(stdout.ToString().TrimEnd(), Does.Not.Contain('\n'));
        }
    }
}
