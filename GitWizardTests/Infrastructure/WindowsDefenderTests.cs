using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[NonParallelizable]
public class WindowsDefenderTests
{
    [SetUp]
    public void SetUp() => WindowsDefender.ResetToDefaults();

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

    sealed class ProcessLifetime
    {
        public bool KillCalled { get; set; }
        public bool Disposed { get; set; }
    }

    sealed class FakePowerShellProcess : WindowsDefender.IPowerShellProcess
    {
        readonly ProcessLifetime _lifetime;
        readonly string _output;
        readonly bool _completesOutput;

        public FakePowerShellProcess(ProcessLifetime lifetime, string output = "", bool waitForExit = true,
            bool completesOutput = true, Exception? killException = null)
        {
            _lifetime = lifetime;
            _output = output;
            WaitForExitResult = waitForExit;
            _completesOutput = completesOutput;
            KillException = killException;
        }

        public event EventHandler<WindowsDefender.PowerShellDataReceivedEventArgs>? OutputDataReceived;
        public event EventHandler<WindowsDefender.PowerShellDataReceivedEventArgs>? ErrorDataReceived;
        public int ExitCode => 0;
        public bool WaitForExitResult { get; }
        public Exception? KillException { get; }

        public void BeginOutputReadLine()
        {
            if (_output.Length > 0)
            {
                OutputDataReceived?.Invoke(this, CreateData(_output));
            }

            if (_completesOutput)
            {
                OutputDataReceived?.Invoke(this, CreateData(null));
            }
        }

        public void BeginErrorReadLine()
        {
            if (_completesOutput)
            {
                ErrorDataReceived?.Invoke(this, CreateData(null));
            }
        }

        public bool WaitForExit(int milliseconds) => WaitForExitResult;

        public void Kill()
        {
            _lifetime.KillCalled = true;
            if (KillException is not null)
            {
                throw KillException;
            }
        }

        public void Dispose() => _lifetime.Disposed = true;

        static WindowsDefender.PowerShellDataReceivedEventArgs CreateData(string? data) => new(data);
    }

    [Test]
    public void IsActive_CapturedPowerShellOutput_UsesExpectedArgumentsAndParsesStatus()
    {
        const string status = """{"AMRunningMode":"Normal","AntivirusEnabled":true}""";
        var lifetime = new ProcessLifetime();
        System.Diagnostics.ProcessStartInfo? startInfo = null;
        WindowsDefender._isWindows = () => true;
        WindowsDefender._startPowerShellProcess = value =>
        {
            startInfo = value;
            return new FakePowerShellProcess(lifetime, status);
        };

        var active = WindowsDefender.IsActive();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(active, Is.True);
            Assert.That(lifetime.Disposed, Is.True);
            Assert.That(startInfo, Is.Not.Null);
            Assert.That(startInfo!.FileName, Is.EqualTo("powershell.exe"));
            Assert.That(startInfo.UseShellExecute, Is.False);
            Assert.That(startInfo.CreateNoWindow, Is.True);
            Assert.That(startInfo.ArgumentList, Is.EqualTo([
                "-NoProfile", "-NonInteractive", "-Command", WindowsDefender.ActiveStatusScript
            ]));
        }
    }

    [TestCase(null)]
    [TestCase(typeof(System.ComponentModel.Win32Exception))]
    [TestCase(typeof(PlatformNotSupportedException))]
    [TestCase(typeof(InvalidOperationException))]
    public void IsActive_ProcessStartFailure_ReturnsFalse(Type? exceptionType)
    {
        WindowsDefender._isWindows = () => true;
        WindowsDefender._startPowerShellProcess = _ => exceptionType is null
            ? null
            : throw (Exception)Activator.CreateInstance(exceptionType)!;

        Assert.That(WindowsDefender.IsActive(), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void IsActive_ProcessTimesOut_KillsProcessAndReturnsFalse(bool killThrows)
    {
        var lifetime = new ProcessLifetime();
        WindowsDefender._isWindows = () => true;
        WindowsDefender._startPowerShellProcess = _ => new FakePowerShellProcess(lifetime, waitForExit: false,
            killException: killThrows ? new InvalidOperationException("Already exited.") : null);

        var active = WindowsDefender.IsActive();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(active, Is.False);
            Assert.That(lifetime.KillCalled, Is.True);
            Assert.That(lifetime.Disposed, Is.True);
        }
    }

    [Test]
    public void IsActive_OutputDoesNotComplete_ReturnsFalse()
    {
        var lifetime = new ProcessLifetime();
        WindowsDefender._isWindows = () => true;
        WindowsDefender._startPowerShellProcess = _ => new FakePowerShellProcess(lifetime, completesOutput: false);
        WindowsDefender._powerShellReadTimeoutMs = 0;

        var active = WindowsDefender.IsActive();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(active, Is.False);
            Assert.That(lifetime.Disposed, Is.True);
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
            Assert.That(WindowsDefender.CheckIsActiveCore(), Is.False);
            Assert.That(captureCalled, Is.False);
        }
    }

    [Test]
    public void PowerShellProcess_Kill_StopsChild()
    {
        using var process = IdleChildProcess.Start(TestContext.CurrentContext.CancellationToken);
        using var adapter = new WindowsDefender.PowerShellProcess(process);
        try
        {
            // The child announced it is blocked on the standard input this test still holds open, so only Kill() can end it.
            Assert.That(process.HasExited, Is.False);

            adapter.Kill();
            ChildProcessWaits.WaitForExit(process, TestContext.CurrentContext.CancellationToken);

            Assert.That(process.HasExited, Is.True);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    [Test]
    public void IdleChildProcess_EndsWhenItsStandardInputCloses()
    {
        using var process = IdleChildProcess.Start(TestContext.CurrentContext.CancellationToken);
        try
        {
            Assert.That(process.HasExited, Is.False);

            process.StandardInput.Close();
            ChildProcessWaits.WaitForExit(process, TestContext.CurrentContext.CancellationToken);

            Assert.That(process.ExitCode, Is.Zero);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    [Test]
    public void PowerShellCapture_SyntheticCommand_ReturnsItsOutput()
    {
        WindowsDefender._powerShellExecutable = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/echo";

        var (exitCode, output) = WindowsDefender._runPowerShellCapture(
            "[Console]::Out.Write('synthetic-capture-output')");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero);
            Assert.That(output, Does.Contain("synthetic-capture-output"));
        }
    }
}
