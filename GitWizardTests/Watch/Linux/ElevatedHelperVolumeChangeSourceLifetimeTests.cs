using System.Diagnostics;
using GitWizard;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests.Watch.Linux;

// The pkexec dialog window before the helper's hello, request writes, and local readiness, split
// from ElevatedHelperVolumeChangeSourceTests to keep each fixture under 500 lines.
[TestFixture]
public class ElevatedHelperVolumeChangeSourceLifetimeTests
{
    sealed class RecordingLauncher(HelperPipes pipes)
    {
        public int Starts { get; private set; }

        public LinuxWatchHelperProcess Launch(ProcessStartInfo startInfo)
        {
            Starts++;
            return pipes.Process;
        }
    }

    static ElevatedHelperVolumeChangeSource CreateSource(HelperPipes pipes, TimeProvider? clock = null) =>
        new(LinuxWatchHelperLaunch.CreatePkexecStartInfo("/opt/git-wizard/GitWizardUI"), new RecordingLauncher(pipes).Launch,
            clock ?? new FakeTimeProvider(), TestTimeouts.ShortHangGuard, _ => false);

    sealed class ClientInputStream : MemoryStream
    {
        public bool WriteAttemptedAfterClose { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteAttemptedAfterClose |= !CanWrite;
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    [Test]
    public async Task CancelDuringRootValidation_DoesNotLaunchAfterTheProbeReturns()
    {
        await using var pipes = new HelperPipes();
        var launcher = new RecordingLauncher(pipes);
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool Probe(string root)
        {
            probing.SetResult();
            return resume.Task.GetAwaiter().GetResult();
        }

        var arm = Task.Run(async () =>
        {
            await using var source = new ElevatedHelperVolumeChangeSource(LinuxWatchHelperLaunch.CreatePkexecStartInfo("/opt/git-wizard/GitWizardUI"),
                launcher.Launch, new FakeTimeProvider(), TestTimeouts.ShortHangGuard, Probe);
            await source.ArmAndCatchUpAsync(["/repos"], token);
        }, token);
        try
        {
            await probing.Task;
            await cancellation.CancelAsync();
        }
        finally
        {
            resume.SetResult(false);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(async () => await arm, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(launcher.Starts, Is.Zero);
        }
    }

    [Test]
    public async Task CancelWhileTheDialogIsOpen_TerminatesPkexec_WithoutAWrittenRequestOrADeath()
    {
        await using var pipes = new HelperPipes();
        var source = CreateSource(pipes);
        var deaths = new List<string>();
        source.SourceDied += deaths.Add;
        using var cancellation = new CancellationTokenSource();

        var arm = source.ArmAndCatchUpAsync(["/repos"], cancellation.Token);
        await cancellation.CancelAsync();

        Assert.That(async () => await arm, Throws.InstanceOf<OperationCanceledException>());
        await source.DisposeAsync().AsTask();
        var request = await pipes.ReadRequestAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pipes.TerminateCount, Is.GreaterThanOrEqualTo(1));
            Assert.That(request, Is.Null, "No request may be written before the helper's hello.");
            Assert.That(deaths, Is.Empty, "A termination this source caused is not a failure.");
        }
    }

    [Test]
    public async Task DisposeWhileTheDialogIsOpen_TerminatesPkexec_AndTheArmEndsWithoutAnAuthenticationError()
    {
        await using var pipes = new HelperPipes();
        var source = CreateSource(pipes);
        var deaths = new List<string>();
        source.SourceDied += deaths.Add;

        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await source.DisposeAsync().AsTask();
        var result = await arm;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pipes.TerminateCount, Is.EqualTo(1));
            Assert.That(result.Errors["/repos"], Is.EqualTo(ElevatedHelperVolumeChangeSource.StoppedMessage));
            Assert.That(deaths, Is.Empty);
        }
    }

    [Test]
    public async Task AfterHello_CancelAndDispose_NeverSignalTheHelper()
    {
        await using var pipes = new HelperPipes();
        var source = CreateSource(pipes);
        using var cancellation = new CancellationTokenSource();
        var arm = source.ArmAndCatchUpAsync(["/repos"], cancellation.Token);
        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));
        Assert.That(await pipes.ReadRequestAsync(), Is.TypeOf<ArmRequestFrame>());

        await cancellation.CancelAsync();
        Assert.That(async () => await arm, Throws.InstanceOf<OperationCanceledException>());
        var disposal = source.DisposeAsync().AsTask();
        Assert.That(await pipes.ReadRequestAsync(), Is.Null, "Disposal closes the root helper's stdin.");
        await pipes.ExitAsync(LinuxWatchHelperExitCodes.EndOfInput);
        await disposal;

        Assert.That(pipes.TerminateCount, Is.Zero);
    }

    [Test]
    public async Task AfterATerminatedDialog_ANewSourceArmsNormally()
    {
        await using (var first = new HelperPipes())
        {
            var source = CreateSource(first);
            var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
            await source.DisposeAsync();
            await arm;
            Assert.That(first.TerminateCount, Is.EqualTo(1));
        }

        await using var second = new HelperPipes();
        await using var next = CreateSource(second);
        var nextArm = next.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await second.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));
        await second.ReadRequestAsync();
        await second.SendFrameAsync(new ArmResultFrame(new Dictionary<string, string>()));

        Assert.That((await nextArm).Errors, Is.Empty);
    }

    [Test]
    public async Task AnArmWriteThatNeverCompletes_BlocksNeitherCancellationNorDisposal()
    {
        await using var pipes = new HelperPipes(holdClientWrites: true);
        var clock = new ControlledDelayClock();
        var source = CreateSource(pipes, clock);
        using var cancellation = new CancellationTokenSource();
        var roots = Enumerable.Range(0, 1200).Select(index => $"/srv/data/repositories/repository-{index:D5}").ToArray();
        var arm = source.ArmAndCatchUpAsync(roots, cancellation.Token);
        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));
        await pipes.ClientWriteStarted;

        await cancellation.CancelAsync();
        Assert.That(async () => await arm, Throws.InstanceOf<OperationCanceledException>());
        var disposal = source.DisposeAsync().AsTask();
        await pipes.ExitAsync(LinuxWatchHelperExitCodes.EndOfInput);
        while (!disposal.IsCompleted)
        {
            var nextTimer = clock.NextTimerAsync(TestContext.CurrentContext.CancellationToken).AsTask();
            if (await Task.WhenAny(disposal, nextTimer) == nextTimer)
            {
                (await nextTimer).Fire();
            }
        }

        await disposal;
        Assert.That(pipes.TerminateCount, Is.Zero, "After hello the helper is root and is never signalled.");
    }

    [Test]
    public async Task DisposeAfterSendAcquiresInputGate_SkipsTheWriteToClosedInput()
    {
        await using var pipes = new HelperPipes();
        await using var input = new ClientInputStream();
        var clock = new ControlledDelayClock();
        var resumeSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task WaitToResumeSendAsync(SemaphoreSlim gate, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            if (armCompleted.Task.IsCompleted)
            {
                gateAcquired.SetResult();
                await resumeSend.Task;
            }
        }

        var process = pipes.Process with { Input = input };
        var source = new ElevatedHelperVolumeChangeSource(
            LinuxWatchHelperLaunch.CreatePkexecStartInfo("/opt/git-wizard/GitWizardUI"),
            _ => process, clock, TestTimeouts.ShortHangGuard, _ => false)
        {
            EnterInputGateAsync = WaitToResumeSendAsync
        };
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));
        await pipes.SendFrameAsync(new ArmResultFrame(new Dictionary<string, string>()));
        Assert.That((await arm).Errors, Is.Empty);

        armCompleted.SetResult();
        await using var watch = source.WatchAsync(CancellationToken.None).GetAsyncEnumerator();
        var next = watch.MoveNextAsync().AsTask();
        bool hasBatch;
        try
        {
            await gateAcquired.Task;
            var disposal = source.DisposeAsync();
            var timer = await clock.NextTimerAsync();
            await pipes.ExitAsync(LinuxWatchHelperExitCodes.EndOfInput);
            timer.Fire();
            await disposal;
        }
        finally
        {
            resumeSend.SetResult();
            hasBatch = await next;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasBatch, Is.False, "The watch stream ends on disposal.");
            Assert.That(input.CanWrite, Is.False, "Disposal closes stdin even while the sender holds the gate.");
            Assert.That(input.WriteAttemptedAfterClose, Is.False, "The sender must not touch the closed pipe.");
        }
    }

    [Test]
    public async Task HelperReadiness_KeepsTheRootsExcludedLocally()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(pipes);
        var arm = source.ArmAndCatchUpAsync(["relative/path", "/repos"], CancellationToken.None);
        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));
        await pipes.ReadRequestAsync();
        await pipes.SendFrameAsync(new ReadinessFrame([VolumeWatchStatus.CaughtUp("/repos", VolumeBlockOrigin.Unknown)]));
        await pipes.SendFrameAsync(new ArmResultFrame(new Dictionary<string, string>()));
        await arm;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.Readiness.CaughtUpVolumes, Is.EqualTo(["/repos"]));
            Assert.That(source.Readiness.ExcludedVolumes, Is.EqualTo(
            [
                VolumeWatchStatus.Excluded("relative/path", VolumeBlockOrigin.Unknown, ElevatedHelperVolumeChangeSource.RelativeRootMessage)
            ]));
        }
    }

    [TestCase("/usr/share/dotnet/dotnet", ElevatedHelperVolumeChangeSource.DotnetHostMessage)]
    [TestCase(null, ElevatedHelperVolumeChangeSource.UnknownExecutableMessage)]
    public async Task UnusableExecutablePath_RaisesNoPrompt(string? executablePath, string expected)
    {
        await using var source = ElevatedHelperVolumeChangeSource.CreatePkexec(executablePath);

        var result = await source.ArmAndCatchUpAsync(["/"], CancellationToken.None);

        Assert.That(result.Errors["/"], Is.EqualTo(expected));
    }

    [TestCase("/usr/share/dotnet/dotnet", true)]
    [TestCase("/usr/bin/dotnet", true)]
    [TestCase("/opt/git-wizard/GitWizardUI", false)]
    public void IsDotnetHost_RecognizesTheHostByFileName(string path, bool expected) =>
        Assert.That(LinuxWatchHelperLaunch.IsDotnetHost(path), Is.EqualTo(expected));

    [Test]
    public async Task AlreadyExitedHelper_PreservesItsPipesAndExitCode()
    {
        var windows = OperatingSystem.IsWindows();
        var startInfo = LinuxWatchHelperLaunch.CreateRedirectedStartInfo(
            windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh");
        startInfo.Arguments = windows
            ? "/d /c \"(echo output)&(echo diagnostic) 1>&2&exit /b 127\""
            : "-c \"echo output; echo diagnostic >&2; exit 127\"";
        using var child = Process.Start(startInfo)!;
        await child.WaitForExitAsync();

        var helper = LinuxWatchHelperLaunch.Attach(child);
        await using var input = helper.Input;
        using var output = new StreamReader(helper.Output);
        using var error = new StreamReader(helper.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await helper.Exited, Is.EqualTo(127));
            Assert.That(await output.ReadLineAsync(), Is.EqualTo("output"));
            Assert.That(await error.ReadLineAsync(), Is.EqualTo("diagnostic"));
        }
    }

    [Test]
    [Platform("Linux")]
    [Category("OsSpecific")]
    public async Task RealTerminate_EndsAProcessStillRunningAsTheCaller()
    {
        var startInfo = LinuxWatchHelperLaunch.CreateRedirectedStartInfo("sleep");
        startInfo.ArgumentList.Add("30");
        var process = LinuxWatchHelperLaunch.Start(startInfo);
        try
        {
            process.Terminate();
            var exitCode = await process.Exited;
            // Terminating an exited process is a no-op and must not throw.
            process.Terminate();
            Assert.That(exitCode, Is.EqualTo(HelperPipes.TerminatedExitCode));
        }
        finally
        {
            await process.Input.DisposeAsync();
        }
    }

    [Test]
    [NonParallelizable]
    public async Task DisposeBeforeHello_WithAPkexecThatDoesNotEnd_ReturnsAndWarnsAboutTheOpenDialog()
    {
        await using var pipes = new HelperPipes { ExitOnTerminate = false, ExitWhenClientInputCloses = false };
        var clock = new ControlledDelayClock();
        var source = CreateSource(pipes, clock);
        var warnings = new List<string>();
        var previousSink = GitWizardLog.TypedLogMethod;
        GitWizardLog.TypedLogMethod = (message, type) =>
        {
            if (type == GitWizardLog.LogType.Warning && message?.Contains("has not exited yet", StringComparison.Ordinal) == true)
            {
                warnings.Add(message);
            }
        };
        try
        {
            _ = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
            var disposal = source.DisposeAsync().AsTask();
            var timer = await clock.NextTimerAsync();
            Assert.That(disposal.IsCompleted, Is.False);
            timer.Fire();
            await disposal;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(warnings, Has.Count.EqualTo(1));
                Assert.That(warnings[0], Does.Contain("a pkexec authentication dialog that could not be closed stays until it is dismissed"));
            }
        }
        finally
        {
            GitWizardLog.TypedLogMethod = previousSink;
        }
    }

    [TestCase("pkexec")]
    [TestCase("/usr/bin/pkexec")]
    public void ForbiddenPkexec_IsRefusedByFileName(string fileName) =>
        Assert.That(() => LinuxWatchHelperLaunch.Start(LinuxWatchHelperLaunch.CreateRedirectedStartInfo(fileName)),
            Throws.InvalidOperationException.With.Message.Contains("forbidden"));
}
