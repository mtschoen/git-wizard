using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Watch.Linux;

[TestFixture]
public class LinuxWatchHelperSessionTests
{
    [Test]
    public async Task EndOfInput_BeforeQueuedArmStarts_StillDisposesTheSource()
    {
        await using var pipes = new HelperPipes();
        var source = new ReadinessVolumeChangeSource();
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task RunAfterCancellation(Func<Task> operation, CancellationToken cancellationToken)
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = cancellationToken.Register(() => cancelled.SetResult());
            queued.SetResult();
            await cancelled.Task;
            await Task.Run(operation, cancellationToken);
        }

        using var session = new LinuxWatchHelperSession(Stream.Null, TextWriter.Null, source,
            LinuxWatchHelperLimits.Default, RunAfterCancellation);
        var run = session.RunAsync(pipes.HelperInput, () => { });
        await pipes.SendRequestAsync(new ArmRequestFrame(["/repos"]));
        await queued.Task;

        await pipes.CloseClientInputAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await run, Is.EqualTo(LinuxWatchHelperExitCodes.EndOfInput));
            Assert.That(source.ArmedVolumes, Is.Null, "The cancelled arm never reached the source.");
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        }
    }
}
