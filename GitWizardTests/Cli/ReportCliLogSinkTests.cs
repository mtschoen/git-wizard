using System.Runtime.Versioning;
using System.Text.Json;
using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

// Where report runs send diagnostics, and restoration of the log sink afterwards.
[NonParallelizable]
public class ReportCliLogSinkTests : ReportCliOutputFixture
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void ReportDiagnostics_RetainWarningsWithoutStderrContamination(bool json, bool silent)
    {
        GitWizardLog.SilentMode = silent;
        var handler = new UpdateHandler();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using (new ReportLogScope(handler, new RunConfiguration { Json = json, Silent = silent }, stdout, stderr))
        {
            GitWizardLog.Log("visible warning", GitWizardLog.LogType.Warning);
            GitWizardLog.Log("visible error", GitWizardLog.LogType.Error);
            GitWizardLog.LogException(new InvalidOperationException("visible exception"), "visible context");
        }
        using (Assert.EnterMultipleScope())
        {
            var warnings = handler.CaptureRun().Warnings;
            Assert.That(warnings, Has.Some.Contains("visible warning"));
            Assert.That(warnings, Has.Some.Contains("visible error"));
            Assert.That(warnings, Has.Some.Contains("visible context"));
            Assert.That(warnings, Has.Some.Contains("visible exception"));
            Assert.That(stderr.ToString(), Is.Empty);
            Assert.That(stdout.ToString(), Is.Empty);
        }
    }

    [TestCase(false, "success")]
    [TestCase(true, "success")]
    [TestCase(false, "error")]
    [TestCase(true, "error")]
    [TestCase(false, "exception")]
    [TestCase(true, "exception")]
    public async Task Report_RestoresLogSinkAfterReturning(bool directReport, string outcome)
    {
        var searchPath = Path.Combine(_temporaryHome, "repositories");
        if (outcome != "error")
        {
            Directory.CreateDirectory(searchPath);
        }

        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { searchPath },
            IncludeTempDirectories = true
        };
        var runConfiguration = CliParser.Parse(["--rebuild-report", "--no-mft"]);
        var laterMessages = new List<string?>();
        Action<string?> originalSink = laterMessages.Add;
        var originalTypedSink = GitWizardLog.TypedLogMethod;
        GitWizardLog.LogMethod = originalSink;
        await using (var stdout = outcome == "exception" ? new FailingReportWriter() : new StringWriter())
        await using (var stderr = new StringWriter())
        {
            var reportTask = directReport
                ? Program.RunDefaultReportCoreAsync(runConfiguration, configuration, stdout: stdout, stderr: stderr)
                : Program.RunCommandCoreAsync(runConfiguration, configuration, stdout: stdout, stderr: stderr);

            if (outcome == "exception")
            {
                Assert.ThrowsAsync<IOException>(async () => await reportTask);
            }
            else
            {
                Assert.That(await reportTask, Is.EqualTo(outcome == "error" ? 1 : 0));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(GitWizardLog.LogMethod, Is.SameAs(originalSink));
                Assert.That(GitWizardLog.TypedLogMethod, Is.SameAs(originalTypedSink));
            }
        }
        GitWizardLog.Log("after report");
        Assert.That(laterMessages, Has.Count.EqualTo(1));
        Assert.That(laterMessages[0], Does.Contain("after report"));
    }

    [Test]
    public async Task ClearCacheFailure_WithRefresh_LogsDiagnosticToStderrAndStdoutStaysJson()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        LocalFiles.EnsureLocalFolderExists();
        var cachedReportPath = GitWizardReport.GetCachedReportPath();
        await File.WriteAllTextAsync(cachedReportPath, "{}");
        var localFilesPath = LocalFiles.GetLocalFilesPath();
        FileStream? lockedReport = null;
        UnixFileMode? originalDirectoryMode = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                lockedReport = new FileStream(cachedReportPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            else
            {
                originalDirectoryMode = MakeDirectoryReadOnly(localFilesPath);
                try
                {
                    File.Delete(cachedReportPath);
                    Assert.Inconclusive("The runner can delete from a read-only directory.");
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            var runConfiguration = CliParser.Parse(
                ["--clear-cache", "--no-mft", "--rebuild-report", "--no-local-commit-count", "--json"]);
            var configuration = new GitWizardConfiguration
            {
                SearchPaths = { repository.Path },
                IncludeTempDirectories = true
            };
            await using var stdout = new StringWriter();
            await using var stderr = new StringWriter();

            Action<string?> originalSink = _consoleOut.WriteLine;
            GitWizardLog.LogMethod = originalSink;
            var exitCode = await Program.RunCommandCoreAsync(runConfiguration with { RefreshReport = false },
                configuration, stdout: stdout, stderr: stderr);
            if (lockedReport != null)
            {
                await lockedReport.DisposeAsync();
            }

            lockedReport = null;
            if (originalDirectoryMode != null && !OperatingSystem.IsWindows())
            {
                RestoreDirectoryMode(localFilesPath, originalDirectoryMode.Value);
            }

            await Program.RunCommandCoreAsync(runConfiguration with { ClearCache = false },
                configuration, stdout: stdout, stderr: stderr);

            using var document = JsonDocument.Parse(stdout.ToString());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.Zero, "A clear-cache failure is diagnosed, not fatal.");
                Assert.That(document.RootElement.GetProperty("SchemaVersion").GetString(), Is.EqualTo("2.1"));
                Assert.That(stderr.ToString(), Does.Contain("Caught exception trying to clear cache"));
                Assert.That(_consoleOut.ToString(), Is.Empty);
                Assert.That(GitWizardLog.LogMethod, Is.SameAs(originalSink));
            }
        }
        finally
        {
            if (lockedReport != null)
            {
                await lockedReport.DisposeAsync();
            }

            if (originalDirectoryMode != null && !OperatingSystem.IsWindows())
            {
                RestoreDirectoryMode(localFilesPath, originalDirectoryMode.Value);
            }
        }
    }

    [UnsupportedOSPlatform("windows")]
    static void RestoreDirectoryMode(string path, UnixFileMode mode) => File.SetUnixFileMode(path, mode);

    [UnsupportedOSPlatform("windows")]
    static UnixFileMode MakeDirectoryReadOnly(string path)
    {
        var original = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return original;
    }

    sealed class FailingReportWriter : StringWriter
    {
        public override void WriteLine(string? value)
        {
            throw new IOException("Report output failed");
        }

        public override void Write(char[] buffer, int index, int count)
        {
            throw new IOException("Report output failed");
        }
    }

    [TestCase(false, false, TestName = "DefaultReport_MalformedCustomConfiguration_TextWritesPathToStderr")]
    [TestCase(true, false, TestName = "DefaultReport_MalformedCustomConfiguration_JsonWritesPathToStderrAndLeavesStdoutEmpty")]
    [TestCase(true, true, TestName = "DefaultReport_MalformedCustomConfiguration_SilentJsonSuppressesStreams")]
    public async Task DefaultReport_MalformedCustomConfiguration_ReportsPathOnStderrUnlessSilent(bool json, bool silent)
    {
        var malformedConfigPath = Path.Combine(_temporaryHome, "malformed-config.json");
        await File.WriteAllTextAsync(malformedConfigPath, "{");
        List<string> arguments = ["--no-mft", "--config-path", malformedConfigPath];
        if (json)
        {
            arguments.Add("--json");
        }

        if (silent)
        {
            arguments.Add("--silent");
        }

        var (exitCode, stdout, stderr) = await CliTestInvocation.RunCliInProcessAsync([.. arguments]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            if (silent)
            {
                Assert.That(stdout, Is.Empty);
                Assert.That(stderr, Is.Empty);
            }
            else
            {
                Assert.That(stderr, Does.Contain(malformedConfigPath));
                if (json)
                {
                    Assert.That(stdout, Is.Empty);
                }
                else
                {
                    Assert.That(stdout, Does.Contain("git-wizard Session Started"));
                }
            }
        }
    }
}
