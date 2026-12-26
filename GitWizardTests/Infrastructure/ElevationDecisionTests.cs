using GitWizard;
using MFTLib;
using MFTLibTestExtensions;

namespace GitWizardTests;

/// <summary>
/// Validates that git-wizard's self-elevation decision logic is testable through
/// MFTLib's public <see cref="IElevationProvider"/> - including the already-elevated
/// branch - without triggering real UAC. The fake controls every elevation answer.
/// </summary>
[NonParallelizable]
public class ElevationDecisionTests
{
    const string ActiveDefenderJson = """{"AMRunningMode":"Normal","AntivirusEnabled":true}""";
    const string PassiveDefenderJson = """{"AMRunningMode":"Passive Mode","AntivirusEnabled":true}""";

    [SetUp]
    public void SetUp()
    {
        WindowsDefender.ResetToDefaults();
        WindowsDefender._isActive = () => true;
    }

    [TearDown]
    public void TearDown() => WindowsDefender.ResetToDefaults();

    sealed class FakeElevationProvider : IElevationProvider
    {
        public bool Elevated;
        public bool SelfElevatable = true;
        public bool RunElevatedResult;
        public readonly List<(IReadOnlyList<string> Arguments, TimeSpan Timeout)> RunElevatedCalls = [];

        public bool IsElevated() => Elevated;
        public bool CanSelfElevate() => SelfElevatable;

        public bool TryRunElevated(IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            RunElevatedCalls.Add((arguments, timeout));
            return RunElevatedResult;
        }
    }

    // --- Defender (the fake means no real process is ever spawned) ---

    [Test]
    [Platform("Win")]
    [Category("OsSpecific")]
    public void AddExclusions_NotElevatedButCanSelfElevate_RoutesThroughTryRunElevated()
    {
        var fake = new FakeElevationProvider { Elevated = false, SelfElevatable = true, RunElevatedResult = true };
        WindowsDefender._defaultElevation = fake;

        var result = WindowsDefender.AddExclusions();

        Assert.That(result, Is.True);
        var elevatedCallCount = fake.RunElevatedCalls.Count;
        Assert.That(elevatedCallCount, Is.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fake.RunElevatedCalls[0].Arguments, Is.EqualTo(["--elevated-defender"]));
            Assert.That(fake.RunElevatedCalls[0].Timeout, Is.EqualTo(TimeSpan.FromSeconds(60)));
        }
    }

    [Test]
    [Platform("Win")]
    [Category("OsSpecific")]
    public void AddExclusions_WhenActiveAndAlreadyElevated_RunsExclusionPowerShell()
    {
        WindowsDefender.ResetToDefaults();
        WindowsDefender._runPowerShellCapture = _ => (0, ActiveDefenderJson);
        var fake = new FakeElevationProvider { Elevated = true, SelfElevatable = true, RunElevatedResult = true };
        using var powerShell = DefenderExclusionIsolation.ScriptPowerShell();

        var result = WindowsDefender.AddExclusions(fake);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(fake.RunElevatedCalls, Is.Empty);
            Assert.That(powerShell.Launches, Has.Count.EqualTo(1));
            Assert.That(powerShell.Launches[0].IsElevated, Is.False);
        }
    }

    [Test]
    [Platform("Win")]
    [Category("OsSpecific")]
    [TestCase(false, 0, PassiveDefenderJson)]
    [TestCase(true, 0, PassiveDefenderJson)]
    [TestCase(false, 1, ActiveDefenderJson)]
    [TestCase(true, 1, ActiveDefenderJson)]
    [TestCase(false, -1, "")]
    [TestCase(true, -1, "")]
    [TestCase(false, 0, "not-json")]
    [TestCase(true, 0, "not-json")]
    public void AddExclusions_WhenInactiveOrQueryFails_RefusesWithoutElevatingOrPowerShell(
        bool elevated, int exitCode, string statusOutput)
    {
        WindowsDefender.ResetToDefaults();
        WindowsDefender._runPowerShellCapture = _ => (exitCode, statusOutput);
        var fake = new FakeElevationProvider { Elevated = elevated, SelfElevatable = true, RunElevatedResult = true };
        using var powerShell = DefenderExclusionIsolation.ScriptPowerShell();

        var result = WindowsDefender.AddExclusions(fake);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.False);
            Assert.That(fake.RunElevatedCalls, Is.Empty);
            Assert.That(powerShell.Launches, Is.Empty);
        }
    }

    [Test]
    [Platform("Unix")]
    [Category("OsSpecific")]
    public void AddExclusions_OffWindows_ReturnsFalseWithoutElevating()
    {
        var fake = new FakeElevationProvider { Elevated = false, SelfElevatable = true, RunElevatedResult = true };

        var result = WindowsDefender.AddExclusions(fake);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.False);
            Assert.That(fake.RunElevatedCalls, Is.Empty);
        }
    }

    [Test]
    public void TryRunElevatedHelper_WithoutHelperArgument_ReturnsNullWithoutProbingOrElevating()
    {
        var probed = false;
        WindowsDefender._isActive = () =>
        {
            probed = true;
            return true;
        };
        var fake = new FakeElevationProvider { Elevated = false, SelfElevatable = true, RunElevatedResult = true };

        var result = WindowsDefender.TryRunElevatedHelper(["git-wizard.exe", "-summary"], fake);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Null);
            Assert.That(probed, Is.False);
            Assert.That(fake.RunElevatedCalls, Is.Empty);
            Assert.That(WindowsDefender.TryRunElevatedHelper(["git-wizard.exe", "-summary"]), Is.Null);
        }
    }

    [Test]
    [Platform("Win")]
    [Category("OsSpecific")]
    [TestCase(true, 0)]
    [TestCase(false, 1)]
    public void TryRunElevatedHelper_WithHelperArgument_ReturnsExclusionOutcomeExitCode(bool succeeds, int expectedExitCode)
    {
        var fake = new FakeElevationProvider { Elevated = false, SelfElevatable = true, RunElevatedResult = succeeds };

        var result = WindowsDefender.TryRunElevatedHelper(["--elevated-defender"], fake);

        Assert.That(result, Is.EqualTo(expectedExitCode));
    }

    [Test]
    [Platform("Win")]
    [Category("OsSpecific")]
    [TestCase(0, PassiveDefenderJson)]
    [TestCase(1, ActiveDefenderJson)]
    [TestCase(-1, "")]
    [TestCase(0, "not-json")]
    public void TryRunElevatedHelper_WhenInactiveOrQueryFails_ReturnsOneWithoutPowerShell(
        int exitCode, string statusOutput)
    {
        WindowsDefender.ResetToDefaults();
        WindowsDefender._runPowerShellCapture = _ => (exitCode, statusOutput);
        var fake = new FakeElevationProvider { Elevated = true, SelfElevatable = true, RunElevatedResult = true };
        using var powerShell = DefenderExclusionIsolation.ScriptPowerShell();

        var result = WindowsDefender.TryRunElevatedHelper(["--elevated-defender"], fake);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(1));
            Assert.That(fake.RunElevatedCalls, Is.Empty);
            Assert.That(powerShell.Launches, Is.Empty);
        }
    }

    [Test]
    [Platform("Unix")]
    [Category("OsSpecific")]
    public void TryRunElevatedHelper_WithHelperArgumentOffWindows_ReturnsFailureExitCode()
    {
        var fake = new FakeElevationProvider { Elevated = false, SelfElevatable = true, RunElevatedResult = true };

        var result = WindowsDefender.TryRunElevatedHelper(["--elevated-defender"], fake);

        Assert.That(result, Is.EqualTo(1));
    }
}
