using GitWizard;

namespace GitWizardTests;

[NonParallelizable]
public class WindowsDefenderTests
{
    [TearDown]
    public void TearDown() => WindowsDefender.ResetToDefaults();

    [TestCase(0, """{"AMRunningMode":"Normal","AntivirusEnabled":true}""", true)]
    [TestCase(0, """{"AMRunningMode":"Passive Mode","AntivirusEnabled":true}""", false)]
    [TestCase(0, """{"AMRunningMode":"EDR Block Mode","AntivirusEnabled":true}""", false)]
    [TestCase(0, """{"AMRunningMode":"Not running","AntivirusEnabled":false}""", false)]
    [TestCase(0, """{"AMRunningMode":"Normal","AntivirusEnabled":false}""", false)]
    [TestCase(0, """{"AMRunningMode":"normal","AntivirusEnabled":true}""", false)]
    [TestCase(0, """{"AMRunningMode":"Normal"}""", false)]
    [TestCase(0, """{"AntivirusEnabled":true}""", false)]
    [TestCase(0, "{}", false)]
    [TestCase(1, """{"AMRunningMode":"Normal","AntivirusEnabled":true}""", false)]
    [TestCase(-1, "", false)]
    [TestCase(0, "", false)]
    [TestCase(0, "   ", false)]
    [TestCase(0, "not-json", false)]
    [TestCase(0, "null", false)]
    [TestCase(0, "[]", false)]
    public void IsActive_ParsesStatusAndFailsClosed(int exitCode, string output, bool expected)
    {
        var capturedScripts = new List<string>();
        WindowsDefender._isWindows = () => true;
        WindowsDefender._runPowerShellCapture = script =>
        {
            capturedScripts.Add(script);
            return (exitCode, output);
        };

        var active = WindowsDefender.IsActive();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(active, Is.EqualTo(expected));
            Assert.That(WindowsDefender.ParseActiveStatus(exitCode, output), Is.EqualTo(expected));
            Assert.That(capturedScripts, Is.EqualTo([WindowsDefender.ActiveStatusScript]));
            Assert.That(capturedScripts[0], Does.Not.Contain("Get-MpPreference"));
            Assert.That(capturedScripts[0], Does.Not.Contain("Add-MpPreference"));
        }
    }

    [Test]
    public void IsActive_OffWindows_ReturnsFalseWithoutLaunchingPowerShell()
    {
        var captureCalled = false;
        WindowsDefender._isWindows = () => false;
        WindowsDefender._runPowerShellCapture = _ =>
        {
            captureCalled = true;
            return (0, """{"AMRunningMode":"Normal","AntivirusEnabled":true}""");
        };

        var active = WindowsDefender.IsActive();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(active, Is.False);
            Assert.That(captureCalled, Is.False);
        }
    }
}
