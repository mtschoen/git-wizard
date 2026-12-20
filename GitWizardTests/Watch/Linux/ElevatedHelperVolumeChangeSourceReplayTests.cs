using System.Diagnostics;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Watch.Linux;

// Death reporting of the helper client over the in-memory pipes; none of it touches a platform API, so it holds on every OS.
[TestFixture]
public class ElevatedHelperVolumeChangeSourceReplayTests
{
    sealed class DeathLog : List<string>
    {
        readonly TaskCompletionSource _died = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Died => _died.Task;

        public void Record(string reason)
        {
            Add(reason);
            _died.TrySetResult();
        }
    }

    static ElevatedHelperVolumeChangeSource CreateSource(HelperPipes pipes, TimeProvider clock) =>
        new(LinuxWatchHelperLaunch.CreatePkexecStartInfo("/opt/git-wizard/GitWizardUI"), (ProcessStartInfo _) => pipes.Process,
            clock, TestTimeouts.ShortHangGuard, _ => false);

    [Test]
    public async Task HelloWithAnotherProtocolVersion_EndsTheHelperWithAReason()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(pipes, new ControlledDelayClock());
        var deaths = new DeathLog();
        source.SourceDied += deaths.Record;
        var expected = $"The elevated Live helper speaks protocol {LinuxWatchHelperProtocol.Version + 1}, not {LinuxWatchHelperProtocol.Version}.";

        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version + 1));
        var result = await arm;
        await deaths.Died;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Errors, Is.EqualTo(new Dictionary<string, string> { ["/repos"] = expected }));
            Assert.That(deaths, Is.EqualTo([expected]));
        }
    }

    [Test]
    public async Task OutputEndBeforeHelloWithoutAnExitCode_ReportsTheHelperEndedBeforeItStarted()
    {
        await using var pipes = new HelperPipes();
        var clock = new ControlledDelayClock();
        await using var source = CreateSource(pipes, clock);
        var deaths = new DeathLog();
        source.SourceDied += deaths.Record;

        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await pipes.EndOutputAsync();
        var timer = await clock.NextTimerAsync();
        timer.Fire();
        await arm;
        await deaths.Died;

        Assert.That(deaths, Is.EqualTo(["The elevated Live helper ended before it started."]));
    }
}
