using System.Text.Json;
using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[TestFixture, NonParallelizable]
public class CachedReportCliRoundTripTests
{
    LocalFilesSandbox? _sandbox;
    bool _originalSilentMode;
    bool _originalVerboseMode;

    [SetUp]
    public void SetUp()
    {
        _sandbox = new LocalFilesSandbox();
        _originalSilentMode = GitWizardLog.SilentMode;
        _originalVerboseMode = GitWizardLog.VerboseMode;
        GitWizardLog.SilentMode = false;
        GitWizardLog.VerboseMode = false;
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.SilentMode = _originalSilentMode;
        GitWizardLog.VerboseMode = _originalVerboseMode;
        _sandbox?.Dispose();
        _sandbox = null;
    }

    [TestCase(true, TestName = "FreshAndNoRefreshRuns_AgreeOnRepositoryStateAndExitCode_Json")]
    [TestCase(false, TestName = "FreshAndNoRefreshRuns_AgreeOnRepositoryStateAndExitCode_Text")]
    public async Task FreshAndNoRefreshRuns_AgreeOnRepositoryStateAndExitCode(bool json)
    {
        using var cleanRepository = TempRepoFixture.CreateWithInitialCommit();
        cleanRepository.AddOriginRemoteAndPush();

        using var dirtyRepository = TempRepoFixture.CreateWithInitialCommit();
        dirtyRepository.AddOriginRemoteAndPush();
        dirtyRepository.ModifyTrackedFile("README.md");

        using var aheadRepository = TempRepoFixture.CreateWithInitialCommit();
        aheadRepository.AddOriginRemoteAndPush();
        aheadRepository.AppendCommit("ahead.txt");

        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        var pathsArgument = string.Join(",", cleanRepository.Path, dirtyRepository.Path, aheadRepository.Path);
        string[] freshArguments = json
            ? ["--no-mft", "--paths", pathsArgument, "--json"]
            : ["--no-mft", "--paths", pathsArgument];
        string[] cachedArguments = json
            ? ["--no-refresh", "--json"]
            : ["--no-refresh"];

        await using var freshStdout = new StringWriter();
        var freshExitCode = await Program.RunCommandCoreAsync(
            CliParser.Parse(freshArguments), configuration, stdout: freshStdout, stderr: TextWriter.Null);

        TestUtilities.ResetStaticCaches();

        await using var cachedStdout = new StringWriter();
        var cachedExitCode = await Program.RunCommandCoreAsync(
            CliParser.Parse(cachedArguments), configuration, stdout: cachedStdout, stderr: TextWriter.Null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(freshExitCode, Is.EqualTo(1));
            Assert.That(cachedExitCode, Is.EqualTo(freshExitCode));
        }

        if (json)
        {
            AssertJsonOutputsAgree(freshStdout.ToString(), cachedStdout.ToString(),
                cleanRepository.Path, dirtyRepository.Path, aheadRepository.Path);
        }
        else
        {
            AssertTextOutputsAgree(freshStdout.ToString(), cachedStdout.ToString(),
                dirtyRepository.Path, aheadRepository.Path);
        }
    }

    static void AssertJsonOutputsAgree(string freshOutput, string cachedOutput,
        string cleanPath, string dirtyPath, string aheadPath)
    {
        using var freshDocument = JsonDocument.Parse(freshOutput);
        using var cachedDocument = JsonDocument.Parse(cachedOutput);
        var freshRepositories = freshDocument.RootElement.GetProperty("Repositories");
        var cachedRepositories = cachedDocument.RootElement.GetProperty("Repositories");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonElement.DeepEquals(freshRepositories, cachedRepositories), Is.True,
                $"Cached JSON Repositories differed from fresh run.\nFresh:\n{freshRepositories}\nCached:\n{cachedRepositories}");
            Assert.That(cachedRepositories.GetProperty(cleanPath).GetProperty("IsPublishReady").GetBoolean(), Is.True);
            Assert.That(cachedRepositories.GetProperty(dirtyPath).GetProperty("HasPendingChanges").GetBoolean(), Is.True);
            Assert.That(cachedRepositories.GetProperty(dirtyPath).GetProperty("NumberOfPendingChanges").GetInt32(), Is.EqualTo(1));
            Assert.That(cachedRepositories.GetProperty(aheadPath).GetProperty("LocalOnlyCommits").GetBoolean(), Is.True);
            Assert.That(cachedRepositories.GetProperty(aheadPath).GetProperty("AheadOfRemoteCount").GetInt32(), Is.EqualTo(1));
        }
    }

    static void AssertTextOutputsAgree(string freshOutput, string cachedOutput,
        string dirtyPath, string aheadPath)
    {
        var freshReportLines = ExtractReportLines(freshOutput, "Repositories: ");
        var cachedReportLines = ExtractReportLines(cachedOutput, "Cached report: ");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(freshReportLines, Is.Not.Empty);
            Assert.That(cachedReportLines, Is.Not.Empty);
            Assert.That(cachedReportLines[0]["Cached report: ".Length..],
                Is.EqualTo(freshReportLines[0]["Repositories: ".Length..]));
            Assert.That(cachedReportLines[1..], Is.EqualTo(freshReportLines[1..]));
            Assert.That(cachedOutput, Does.Contain(dirtyPath).And.Contain("dirty"));
            Assert.That(cachedOutput, Does.Contain(aheadPath).And.Contain("unpushed"));
        }
    }

    static string[] ExtractReportLines(string text, string headingPrefix)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        var headingIndex = Array.FindIndex(lines, line => line.StartsWith(headingPrefix, StringComparison.Ordinal));
        return headingIndex >= 0 ? lines[headingIndex..] : [];
    }
}
