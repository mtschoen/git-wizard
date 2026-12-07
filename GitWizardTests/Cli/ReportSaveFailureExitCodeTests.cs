using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// A report that cannot be written exits 4 with the error on stderr (docs/report-schema.md, Exit codes).
/// The failure is injected by pointing the destination at an existing directory.
/// </summary>
[NonParallelizable]
public class ReportSaveFailureExitCodeTests
{
    [TearDown]
    public void TearDown() => GitWizardLog.SilentMode = true;

    [Test]
    public async Task Report_WhenSavePathIsADirectory_ExitsFourAndExplainsOnStderr()
    {
        using var sandbox = new LocalFilesSandbox();
        using var scanned = new TempDirectory("gw-scan-");
        var saveTarget = Path.Combine(sandbox.Path, "save-target");
        Directory.CreateDirectory(saveTarget);
        var runConfiguration = CliParser.Parse(["--paths", scanned.Path, "--save-path", saveTarget, "--no-mft"]);
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();

        var exitCode = await Program.RunDefaultReportCoreAsync(
            runConfiguration, new GitWizardConfiguration(), stdout: stdout, stderr: stderr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(4));
            Assert.That(stderr.ToString(), Does.Contain("Failed to save report to"));
            Assert.That(Directory.Exists(saveTarget), Is.True);
        }
    }

    [Test]
    public async Task Merge_WhenSavePathIsADirectory_ExitsFour()
    {
        using var sandbox = new LocalFilesSandbox();
        using var scanned = new TempDirectory("gw-scan-");
        var saveTarget = Path.Combine(sandbox.Path, "save-target");
        Directory.CreateDirectory(saveTarget);
        var runConfiguration = CliParser.Parse(["--merge", "--paths", scanned.Path, "--save-path", saveTarget, "--no-mft"]);
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();

        var exitCode = await Program.RunCommandCoreAsync(
            runConfiguration, new GitWizardConfiguration(), stdout: stdout, stderr: stderr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(4));
            Assert.That(stderr.ToString(), Does.Contain("Failed to save report to"));
        }
    }

    [Test]
    public async Task Merge_WhenSavePathIsWhitespace_ExitsFourAndExplainsOnStderr()
    {
        using var sandbox = new LocalFilesSandbox();
        using var scanned = new TempDirectory("gw-scan-");
        var runConfiguration = CliParser.Parse(["--merge", "--paths", scanned.Path, "--save-path", "   ", "--no-mft"]);
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();

        var exitCode = await Program.RunCommandCoreAsync(
            runConfiguration, new GitWizardConfiguration(), stdout: stdout, stderr: stderr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(4));
            Assert.That(stderr.ToString(), Does.Contain("Failed to save report to"));
            Assert.That(stdout.ToString(), Is.Empty);
        }
    }
}
