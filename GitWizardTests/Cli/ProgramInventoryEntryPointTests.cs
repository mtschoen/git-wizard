using System.Text.Json;
using GitWizard;
using GitWizardTests.TestSupport;
using static GitWizardTests.CliProcess;
using static GitWizardTests.TestSupport.CliTestInvocation;

namespace GitWizardTests;

// Real repositories supply discovery and report data; the process boundary is tested separately.
[NonParallelizable]
public class ProgramInventoryEntryPointTests
{
    [Test]
    public async Task Main_Sweep_PrintsIndentedJsonToStandardOutputAndReturnsZero()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();

        var result = await RunCliInProcessAsync("--sweep", "--paths", fixture.Path);

        using var document = JsonDocument.Parse(result.StandardOutput);
        var repository = document.RootElement.GetProperty("Repositories")[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.StandardError, Is.Empty);
            Assert.That(result.StandardOutput.TrimEnd(), Does.Contain(Environment.NewLine));
            Assert.That(document.RootElement.GetProperty("SchemaVersion").GetString(), Is.EqualTo("1.0"));
            Assert.That(repository.GetProperty("Path").GetString(), Is.EqualTo(SearchPaths.ResolveOnDiskPath(fixture.Path)));
            Assert.That(repository.GetProperty("DirtyTrackedFiles").GetArrayLength(), Is.Zero);
            Assert.That(repository.GetProperty("UnpushedBranches").GetArrayLength(), Is.Zero);
            Assert.That(repository.GetProperty("StashCount").GetInt32(), Is.Zero);
        }
    }

    [Test]
    public async Task Main_SweepWithMinified_PrintsSingleLineJsonAndReturnsZero()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();

        var result = await RunCliInProcessAsync("--sweep", "--minified", "--paths", fixture.Path);

        using var document = JsonDocument.Parse(result.StandardOutput);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.StandardError, Is.Empty);
            Assert.That(result.StandardOutput.TrimEnd(), Does.Not.Contain('\n'));
            Assert.That(document.RootElement.GetProperty("Repositories").GetArrayLength(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Main_SweepWithUnknownOption_ReturnsParseErrorWithoutJson()
    {
        var result = await RunCliInProcessAsync("--sweep", "--unknown-sweep-option");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(2));
            Assert.That(result.StandardOutput, Does.Not.Contain("\"Repositories\""));
        }
    }

    [TestCase("-silent")]
    [TestCase("--sweep", "--print-minified")]
    public async Task Main_RemovedAliasSpelling_ReturnsParseError(params string[] arguments)
    {
        var result = await RunCliInProcessAsync(arguments);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(2));
            Assert.That(result.StandardOutput, Does.Not.Contain("\"Repositories\""));
        }
    }

    [Test]
    public async Task Main_ScanOnly_PrintsRepositoryPathsToStdoutAndDiagnosticsToStderr()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var configDirectory = new TempDirectory("gw-inventory-config-");
        var tempConfigFile = Path.Combine(configDirectory.Path, "config.json");
        var config = new GitWizardConfiguration
        {
            SearchPaths = { fixture.Path }
        };
        await config.SaveAsync(tempConfigFile);

        // Keep the executable boundary here to observe the actual stdout/stderr split.
        var result = await RunCliAsync("--config-path", tempConfigFile, "--scan-only", "--no-mft");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            // Stdout contains ONLY discovered repository paths, no session banner or log lines
            Assert.That(result.StandardOutput.Trim(), Is.EqualTo(fixture.Path).IgnoreCase);
            Assert.That(result.StandardOutput, Does.Not.Contain("Session Start Message"));
            Assert.That(result.StandardOutput, Does.Not.Contain("git-wizard Session Started"));
            // Stderr contains session banner / diagnostics
            Assert.That(result.StandardError, Does.Contain("Session Start Message"));
            Assert.That(result.StandardError, Does.Contain("git-wizard Session Started"));
        }
    }

    [Test]
    public async Task Main_ScanOnly_AllInvalidSearchPaths_ExitsNonZeroWithUsableSummary()
    {
        using var configDirectory = new TempDirectory("gw-inventory-config-");
        var tempConfigFile = Path.Combine(configDirectory.Path, "config.json");
        var config = new GitWizardConfiguration
        {
            SearchPaths = { "/nonexistent/search/one", "/nonexistent/search/two", "/nonexistent/search/three" }
        };
        await config.SaveAsync(tempConfigFile);

        var result = await RunCliInProcessAsync("--config-path", tempConfigFile, "--scan-only", "--no-mft");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(1));
            // Stdout is completely empty
            Assert.That(result.StandardOutput.Trim(), Is.Empty);
            // Stderr contains per-path errors and summary message
            Assert.That(result.StandardError, Does.Contain("0 of 3 configured search paths are usable"));
            Assert.That(result.StandardError, Does.Contain("Could not get repository paths at /nonexistent/search/one"));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Main_ScanOnly_ReportsWalkProgressOnStderrOnlyWhenVerbose(bool verbose)
    {
        using var directory = new TempDirectory("gw-inventory-progress-");
        var searchRoot = Directory.CreateDirectory(Path.Combine(directory.Path, "search")).FullName;
        var configurationFile = Path.Combine(directory.Path, "config.json");
        await new GitWizardConfiguration { SearchPaths = { searchRoot }, IncludeTempDirectories = true }.SaveAsync(configurationFile);

        var result = await RunCliInProcessAsync(
            [.. verbose ? ["--verbose"] : Array.Empty<string>(), "--config-path", configurationFile, "--scan-only", "--no-mft"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StandardOutput.Trim(), Is.Empty);
            Assert.That(result.StandardError.Contains("entries in 1 directories", StringComparison.Ordinal), Is.EqualTo(verbose));
        }
    }

    [Test]
    public async Task Main_DefaultReportMode_AllInvalidSearchPaths_ExitsNonZero()
    {
        using var configDirectory = new TempDirectory("gw-inventory-config-");
        var tempConfigFile = Path.Combine(configDirectory.Path, "config.json");
        var config = new GitWizardConfiguration
        {
            SearchPaths = { "/nonexistent/search/one", "/nonexistent/search/two" }
        };
        await config.SaveAsync(tempConfigFile);

        var result = await RunCliInProcessAsync("--config-path", tempConfigFile, "--rebuild-report", "--no-mft");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(1));
            Assert.That(result.StandardOutput, Does.Not.Contain("\"Repositories\""));
        }
    }

    [Test]
    public async Task Main_ScanOnly_WithFilter_FiltersStdout()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var configDirectory = new TempDirectory("gw-inventory-config-");
        var tempConfigFile = Path.Combine(configDirectory.Path, "config.json");
        var config = new GitWizardConfiguration
        {
            SearchPaths = { fixture.Path }
        };
        await config.SaveAsync(tempConfigFile);

        var result = await RunCliInProcessAsync("--config-path", tempConfigFile, "--scan-only", "--filter", "nonexistentfilterpattern", "--no-mft");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.StandardOutput.Trim(), Is.Empty);
            Assert.That(result.StandardError, Does.Contain("Session Start Message"));
        }
    }

    [Test]
    public async Task Main_Tags_PrintsIndentedJsonToStandardOutputAndReturnsZero()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddTag("archive/v1");

        var result = await RunCliInProcessAsync("tags", "-m", "archive/*", "-p", fixture.Path);

        using var document = JsonDocument.Parse(result.StandardOutput);
        var repository = document.RootElement.GetProperty("Repositories")[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.StandardError, Is.Empty);
            Assert.That(result.StandardOutput.TrimEnd(), Does.Contain(Environment.NewLine));
            Assert.That(document.RootElement.GetProperty("SchemaVersion").GetString(), Is.EqualTo("1.0"));
            Assert.That(document.RootElement.GetProperty("MatchPattern").GetString(), Is.EqualTo("archive/*"));
            Assert.That(repository.GetProperty("Path").GetString(), Is.EqualTo(SearchPaths.ResolveOnDiskPath(fixture.Path)));
            var tags = repository.GetProperty("Tags");
            Assert.That(tags.GetArrayLength(), Is.EqualTo(1));
            Assert.That(tags[0].GetProperty("Name").GetString(), Is.EqualTo("archive/v1"));
        }
    }

    [Test]
    public async Task Main_TagsWithMinifiedOption_PrintsSingleLineJson()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddTag("v1.0.0");

        var result = await RunCliInProcessAsync("tags", "--minified", "-p", fixture.Path);

        using var document = JsonDocument.Parse(result.StandardOutput);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.StandardError, Is.Empty);
            Assert.That(result.StandardOutput.TrimEnd(), Does.Not.Contain('\n'));
            Assert.That(document.RootElement.GetProperty("Repositories").GetArrayLength(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Main_Remotes_PrintsIndentedJsonToStandardOutputAndReturnsZero()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();

        var result = await RunCliInProcessAsync("remotes", "-p", fixture.Path);

        using var document = JsonDocument.Parse(result.StandardOutput);
        var repository = document.RootElement.GetProperty("Repositories")[0];
        var remote = repository.GetProperty("Remotes")[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.StandardError, Is.Empty);
            Assert.That(result.StandardOutput.TrimEnd(), Does.Contain(Environment.NewLine));
            Assert.That(document.RootElement.GetProperty("SchemaVersion").GetString(), Is.EqualTo("1.0"));
            Assert.That(repository.GetProperty("Path").GetString(), Is.EqualTo(SearchPaths.ResolveOnDiskPath(fixture.Path)));
            Assert.That(remote.GetProperty("Name").GetString(), Is.EqualTo("origin"));
            Assert.That(remote.GetProperty("Url").GetString(), Does.Contain("gw-origin-"));
        }
    }

    [Test]
    public async Task Main_Contains_PrintsIndentedJsonToStandardOutputAndReturnsZero()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        const string branchName = "inventory-topic";
        fixture.CommitOnNewBranch(branchName, "topic.txt");

        var result = await RunCliInProcessAsync("contains", branchName, "-p", fixture.Path);

        using var document = JsonDocument.Parse(result.StandardOutput);
        var item = document.RootElement.GetProperty("Results")[0].GetProperty("Repositories")[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.StandardError, Is.Empty);
            Assert.That(result.StandardOutput.TrimEnd(), Does.Contain(Environment.NewLine));
            Assert.That(document.RootElement.GetProperty("SchemaVersion").GetString(), Is.EqualTo("1.0"));
            Assert.That(document.RootElement.GetProperty("Requested")[0].GetString(), Is.EqualTo(branchName));
            Assert.That(item.GetProperty("Path").GetString(), Is.EqualTo(SearchPaths.ResolveOnDiskPath(fixture.Path)));
            Assert.That(item.GetProperty("Branches").EnumerateArray().Select(branch => branch.GetString()),
                Is.EqualTo([branchName]));
        }
    }

    [Test]
    public async Task Main_Branches_PrintsIndentedJsonToStandardOutputAndReturnsZero()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("feature-test", "f.txt");

        var result = await RunCliInProcessAsync("branches", "--not-merged", "main", "-p", fixture.Path);

        using var document = JsonDocument.Parse(result.StandardOutput);
        var repository = document.RootElement.GetProperty("Repositories")[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.StandardError, Is.Empty);
            Assert.That(result.StandardOutput.TrimEnd(), Does.Contain(Environment.NewLine));
            Assert.That(document.RootElement.GetProperty("SchemaVersion").GetString(), Is.EqualTo("1.1"));
            Assert.That(document.RootElement.GetProperty("BaseBranch").GetString(), Is.EqualTo("main"));
            Assert.That(repository.GetProperty("Path").GetString(), Is.EqualTo(SearchPaths.ResolveOnDiskPath(fixture.Path)));
            var branches = repository.GetProperty("Branches");
            Assert.That(branches.GetArrayLength(), Is.EqualTo(1));
            Assert.That(branches[0].GetProperty("Name").GetString(), Is.EqualTo("feature-test"));
            Assert.That(branches[0].GetProperty("UniqueCommitCount").GetInt32(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Main_BranchesWithMinifiedOption_PrintsSingleLineJson()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("feature-min", "f.txt");

        var result = await RunCliInProcessAsync("branches", "--minified", "-p", fixture.Path);

        using var document = JsonDocument.Parse(result.StandardOutput);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.StandardError, Is.Empty);
            Assert.That(result.StandardOutput.TrimEnd(), Does.Not.Contain('\n'));
            Assert.That(document.RootElement.GetProperty("Repositories").GetArrayLength(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Main_ProjectTrackerArguments_SaveJsonWithoutConsoleOutput()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var destination = Path.Combine(fixture.Path, "consumer-report.json");
        var result = await RunCliInProcessAsync("--paths", fixture.Path, "--save-path", destination, "--silent");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.AnyOf(0, 1));
            Assert.That(result.StandardOutput, Is.Empty);
            Assert.That(result.StandardError, Is.Empty);
        }
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(destination));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.RootElement.GetProperty("Repositories").EnumerateObject().Count(), Is.EqualTo(1));
            Assert.That(document.RootElement.GetProperty("run").GetProperty("created").GetInt32(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Main_DefaultReport_IsHumanReadable()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "pending.txt"), "dirty");
        var result = await RunCliInProcessAsync("--paths", fixture.Path);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(1));
            Assert.That(result.StandardOutput, Does.Contain("dirty").And.Contain("Run: created=1 refreshed=1 skipped=0"));
            Assert.That(result.StandardOutput, Does.Not.Contain("\"Repositories\""));
            Assert.That(result.StandardError, Does.Contain("Scanning repositories").And.Not.Contain("Session Started"));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Main_JsonReport_IsOneDocument(bool minified)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var arguments = new List<string> { "--paths", fixture.Path, "--json" };
        if (minified)
        {
            arguments.Add("--minified");
        }

        var result = await RunCliInProcessAsync([.. arguments]);
        using var document = JsonDocument.Parse(result.StandardOutput);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.AnyOf(0, 1));
            Assert.That(document.RootElement.GetProperty("run").GetProperty("created").GetInt32(), Is.EqualTo(1));
            Assert.That(document.RootElement.GetProperty("Repositories").EnumerateObject().Count(), Is.EqualTo(1));
            Assert.That(result.StandardOutput.TrimEnd().Contains('\n'), Is.EqualTo(!minified));
        }
    }

    [Test]
    public async Task Main_SubcommandHelp_WritesHelpToSuppliedStandardOutput()
    {
        var result = await RunCliInProcessAsync("tags", "--help");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.StandardOutput, Does.Contain("Usage:").And.Contain("tags"));
            Assert.That(result.StandardError, Is.Empty);
        }
    }

    [Test]
    public async Task Main_ScanOnly_MissingConfigPath_WritesDiagnosticsToSuppliedStandardError()
    {
        using var configDirectory = new TempDirectory("gw-missing-config-");
        var missingConfigPath = Path.Combine(configDirectory.Path, "missing-config.json");

        var result = await RunCliInProcessAsync("--scan-only", "--no-mft", "--config-path", missingConfigPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(2));
            Assert.That(result.StandardOutput, Is.Empty);
            Assert.That(result.StandardError, Does.Contain(missingConfigPath));
        }
    }
}
