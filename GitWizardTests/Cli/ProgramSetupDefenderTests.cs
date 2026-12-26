using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib;
using MFTLibTestExtensions;
using static GitWizardTests.TestSupport.CliTestInvocation;

namespace GitWizardTests;

[NonParallelizable]
public class ProgramSetupDefenderTests
{
    const string ActiveDefenderJson = """{"AMRunningMode":"Normal","AntivirusEnabled":true}""";
    const string PassiveDefenderJson = """{"AMRunningMode":"Passive Mode","AntivirusEnabled":true}""";

    [SetUp]
    public void SetUp() => WindowsDefender.ResetToDefaults();

    [TearDown]
    public void TearDown()
    {
        WindowsDefender.ResetToDefaults();
        GitWizardLog.SilentMode = true;
    }

    sealed class FakeElevationProvider : IElevationProvider
    {
        public bool Elevated;
        public bool SelfElevatable = true;
        public bool RunElevatedResult = true;
        public readonly List<IReadOnlyList<string>> RunElevatedCalls = [];

        public bool IsElevated() => Elevated;
        public bool CanSelfElevate() => SelfElevatable;

        public bool TryRunElevated(IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            RunElevatedCalls.Add(arguments);
            return RunElevatedResult;
        }
    }

    [Test]
    [Platform("Win")]
    [Category("OsSpecific")]
    public async Task SetupDefender_WhenActive_ProbesOnceAndRunsExclusionSetup()
    {
        using var sandbox = new LocalFilesSandbox();
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        var probeCount = 0;
        var fakeElevation = new FakeElevationProvider { Elevated = false, SelfElevatable = true, RunElevatedResult = true };
        WindowsDefender._runPowerShellCapture = script =>
        {
            probeCount++;
            Assert.That(script, Is.EqualTo(WindowsDefender.ActiveStatusScript));
            return (0, ActiveDefenderJson);
        };
        WindowsDefender._defaultElevation = fakeElevation;
        using var powerShell = DefenderExclusionIsolation.ScriptPowerShell();

        var result = await RunCliInProcessAsync("--setup-defender", "--no-mft", "--paths", repo.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probeCount, Is.EqualTo(1));
            Assert.That(fakeElevation.RunElevatedCalls, Has.Count.EqualTo(1));
            Assert.That(fakeElevation.RunElevatedCalls[0], Is.EqualTo(["--elevated-defender"]));
            Assert.That(result.StandardOutput, Is.Not.Empty);
            Assert.That(result.StandardError, Does.Not.Contain(WindowsDefender.UnavailableMessage));
            Assert.That(powerShell.Launches, Is.Empty);
        }
    }

    [TestCase("--setup-defender")]
    [TestCase("--setup-defender", "--silent")]
    [TestCase("--setup-defender", "--json")]
    [TestCase("--setup-defender", "--scan-only")]
    [TestCase("--setup-defender", "--watch")]
    public async Task SetupDefender_WhenNotActive_RefusesBeforeCommandExecution(params string[] arguments)
    {
        using var sandbox = new LocalFilesSandbox();
        var fakeElevation = new FakeElevationProvider { Elevated = false, SelfElevatable = true, RunElevatedResult = true };
        WindowsDefender._isWindows = () => true;
        WindowsDefender._runPowerShellCapture = _ => (0, PassiveDefenderJson);
        WindowsDefender._defaultElevation = fakeElevation;
        using var powerShell = DefenderExclusionIsolation.ScriptPowerShell();

        var result = await RunCliInProcessAsync(arguments);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(1));
            Assert.That(result.StandardError, Does.Contain(WindowsDefender.UnavailableMessage));
            Assert.That(result.StandardError, Does.Not.Contain("Could not load custom configuration"));
            Assert.That(result.StandardError, Does.Not.Contain("Session Start Message"));
            Assert.That(result.StandardOutput, Is.Empty);
            Assert.That(fakeElevation.RunElevatedCalls, Is.Empty);
            Assert.That(powerShell.Launches, Is.Empty);
        }
    }

    [TestCase(1, ActiveDefenderJson)]
    [TestCase(-1, "")]
    [TestCase(0, "not-json")]
    public async Task SetupDefender_WhenQueryFails_RefusesWithoutElevatingOrPowerShell(
        int exitCode, string statusOutput)
    {
        using var sandbox = new LocalFilesSandbox();
        var fakeElevation = new FakeElevationProvider { Elevated = false, SelfElevatable = true, RunElevatedResult = true };
        WindowsDefender._isWindows = () => true;
        WindowsDefender._runPowerShellCapture = _ => (exitCode, statusOutput);
        WindowsDefender._defaultElevation = fakeElevation;
        using var powerShell = DefenderExclusionIsolation.ScriptPowerShell();

        var result = await RunCliInProcessAsync("--setup-defender", "--json");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(1));
            Assert.That(result.StandardError, Does.Contain(WindowsDefender.UnavailableMessage));
            Assert.That(result.StandardOutput, Is.Empty);
            Assert.That(fakeElevation.RunElevatedCalls, Is.Empty);
            Assert.That(powerShell.Launches, Is.Empty);
        }
    }
}
