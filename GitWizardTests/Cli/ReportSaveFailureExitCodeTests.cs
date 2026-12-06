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
            Assert.That(stderr.ToString(), Does.Contain("The report could not be written"));
            Assert.That(Directory.Exists(saveTarget), Is.True);
        }
    }

    [Test]
    public async Task Report_WhenSavePathIsADirectoryAndSilent_ExitsFourWithoutOutput()
    {
        using var sandbox = new LocalFilesSandbox();
        using var scanned = new TempDirectory("gw-scan-");
        var saveTarget = Path.Combine(sandbox.Path, "save-target");
        Directory.CreateDirectory(saveTarget);
        var runConfiguration = CliParser.Parse(["--paths", scanned.Path, "--save-path", saveTarget, "--no-mft", "--silent"]);
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();

        var exitCode = await Program.RunDefaultReportCoreAsync(
            runConfiguration, new GitWizardConfiguration(), stdout: stdout, stderr: stderr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(4));
            Assert.That(stdout.ToString(), Is.Empty);
            Assert.That(stderr.ToString(), Is.Empty);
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
            Assert.That(stderr.ToString(), Does.Contain("The report could not be written"));
        }
    }
}
