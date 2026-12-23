using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Watch.Linux;

// Rejected requests and source faults, split from LinuxWatchHelperHostTests to keep each fixture
// under 500 lines.
[TestFixture]
[NonParallelizable]
public class LinuxWatchHelperHostRequestTests
{
    [TestCase("not json")]
    [TestCase(LinuxWatchHelperProtocolTests.UndecodableFrame)]
    [TestCase("{\"type\":\"arm\",\"roots\":[\"relative/path\"]}")]
    [TestCase("{\"type\":\"arm\",\"roots\":[]}")]
    [TestCase("{\"type\":\"watch\"}")]
    [TestCase("{\"type\":\"hello\",\"protocol\":1}")]
    public async Task MalformedOrOutOfOrderRequest_IsRejectedAndTheHelperKeepsServing(string request)
    {
        await using var pipes = new HelperPipes();
        var source = new ReadinessVolumeChangeSource();
        var host = pipes.RunHost(source);
        await pipes.ReadFrameAsync<HelloFrame>();

        await pipes.SendRequestLineAsync(request);
        var rejection = await pipes.ReadFrameAsync();
        await pipes.SendRequestAsync(new ArmRequestFrame(["/repos"]));
        var (armResult, _) = await pipes.ReadFrameAsync<ArmResultFrame>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejection, Is.TypeOf<ErrorFrame>());
            Assert.That(((ErrorFrame)rejection!).Message, Does.StartWith("Rejected request:"));
            Assert.That(armResult.Errors, Is.Empty);
            Assert.That(source.ArmedVolumes, Is.EqualTo(["/repos"]));
        }

        await pipes.CloseClientInputAsync();
        Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.EndOfInput));
    }

    sealed class FaultingSource(Exception? armFailure = null, Exception? disposeFailure = null, bool armUntilCancelled = false) : IVolumeChangeSource
    {
        readonly TaskCompletionSource _armStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<string>? SourceDied { add { } remove { } }
        public Task ArmStarted => _armStarted.Task;

        public async Task<VolumeArmResult> ArmAndCatchUpAsync(IReadOnlyCollection<string> volumes, CancellationToken ct)
        {
            _armStarted.TrySetResult();
            if (armUntilCancelled)
            {
                await CancellationWaits.UntilCancelledAsync(ct);
            }

            if (armFailure is not null)
            {
                throw armFailure;
            }

            return new VolumeArmResult(new Dictionary<string, string>(), []);
        }

        public async IAsyncEnumerable<VolumeChangeBatch> WatchAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync() => disposeFailure is null ? ValueTask.CompletedTask : ValueTask.FromException(disposeFailure);
    }

    [Test]
    public async Task InputReadFailure_ExitsLikeEndOfInput()
    {
        var input = new Pipe();
        await using var reader = input.Reader.AsStream();
        var source = new ReadinessVolumeChangeSource();
        var host = LinuxWatchHelperHost.RunAsync(reader, Stream.Null, TextWriter.Null, () => true, () => source);

        await input.Writer.CompleteAsync(new IOException("Synthetic stdin fault"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.EndOfInput));
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ArmFailure_ReportsTheDiagnosticAndExitsAfterDied()
    {
        await using var pipes = new HelperPipes();
        await using var diagnostics = new StringWriter();
        var host = pipes.RunHost(new FaultingSource(new IOException("Synthetic arm fault")), diagnostics);
        await pipes.ReadFrameAsync<HelloFrame>();

        await pipes.SendRequestAsync(new ArmRequestFrame(["/repos"]));
        var (died, _) = await pipes.ReadFrameAsync<DiedFrame>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(died.Reason, Is.EqualTo("The elevated Live helper could not arm the watch."));
            Assert.That(diagnostics.ToString(), Does.Contain("Arming the watch failed").And.Contain("Synthetic arm fault"));
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.SourceEnded));
        }
    }

    [Test]
    public async Task ArmCancelledByEndOfInput_ExitsWithoutDied()
    {
        await using var pipes = new HelperPipes();
        await using var diagnostics = new StringWriter();
        var source = new FaultingSource(armUntilCancelled: true);
        var host = pipes.RunHost(source, diagnostics);
        await pipes.ReadFrameAsync<HelloFrame>();
        await pipes.SendRequestAsync(new ArmRequestFrame(["/repos"]));
        await source.ArmStarted;

        await pipes.CloseClientInputAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.EndOfInput));
            Assert.That(diagnostics.ToString(), Is.Empty);
        }
    }

    [Test]
    public async Task WatchFailure_ReportsTheDiagnosticAndExitsAfterDied()
    {
        await using var pipes = new HelperPipes();
        await using var diagnostics = new StringWriter();
        var source = new ReadinessVolumeChangeSource();
        var host = pipes.RunHost(source, diagnostics);
        await pipes.SendRequestAsync(new ArmRequestFrame(["/repos"]));
        await pipes.ReadFrameAsync<ArmResultFrame>();
        await pipes.SendRequestAsync(new WatchRequestFrame());
        await source.Started;

        source.Fail(new IOException("Synthetic watch fault"));
        var (died, _) = await pipes.ReadFrameAsync<DiedFrame>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(died.Reason, Is.EqualTo("The elevated watch failed."));
            Assert.That(diagnostics.ToString(), Does.Contain("The watch failed").And.Contain("Synthetic watch fault"));
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.SourceEnded));
        }
    }

    [Test]
    public async Task SecondWatch_IsRejectedWithoutStartingAnotherPump()
    {
        await using var pipes = new HelperPipes();
        var source = new ReadinessVolumeChangeSource();
        var host = pipes.RunHost(source);
        await pipes.SendRequestAsync(new ArmRequestFrame(["/repos"]));
        await pipes.ReadFrameAsync<ArmResultFrame>();
        await pipes.SendRequestAsync(new WatchRequestFrame());
        await source.Started;

        await pipes.SendRequestAsync(new WatchRequestFrame());
        var (rejection, _) = await pipes.ReadFrameAsync<ErrorFrame>();

        Assert.That(rejection.Message, Does.Contain("already running"));
        await pipes.CloseClientInputAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.EndOfInput));
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task SourceDisposeFailure_IsReportedWithoutChangingTheExitReason()
    {
        await using var pipes = new HelperPipes();
        await using var diagnostics = new StringWriter();
        var host = pipes.RunHost(new FaultingSource(disposeFailure: new IOException("Synthetic dispose fault")), diagnostics);
        await pipes.ReadFrameAsync<HelloFrame>();

        await pipes.CloseClientInputAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.EndOfInput));
            Assert.That(diagnostics.ToString(), Does.Contain("Disposing the watch source failed").And.Contain("Synthetic dispose fault"));
        }
    }

    [Test]
    public async Task SecondArm_IsRejected()
    {
        await using var pipes = new HelperPipes();
        var host = pipes.RunHost(new ReadinessVolumeChangeSource());
        await pipes.SendRequestAsync(new ArmRequestFrame(["/repos"]));
        await pipes.ReadFrameAsync<ArmResultFrame>();

        await pipes.SendRequestAsync(new ArmRequestFrame(["/other"]));
        var (rejection, _) = await pipes.ReadFrameAsync<ErrorFrame>();

        Assert.That(rejection.Message, Does.Contain("already armed"));
        await pipes.CloseClientInputAsync();
        await host;
    }
}
