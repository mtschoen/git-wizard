using GitWizard;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Watch.Linux;

// The armed session: watch streaming, disposal and stream faults, split from
// ElevatedHelperVolumeChangeSourceTests to keep each fixture under 500 lines.
[TestFixture]
[NonParallelizable]
public class ElevatedHelperVolumeChangeSourceSessionTests : ElevatedHelperSourceFixture
{
    sealed class FaultingInputStream(Stream inner, bool disposeFault = false, bool writeFault = true) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!writeFault)
            {
                return inner.WriteAsync(buffer, cancellationToken);
            }

            return ValueTask.FromException(new IOException("Synthetic input fault"));
        }

        public override async ValueTask DisposeAsync()
        {
            if (disposeFault)
            {
                await base.DisposeAsync();
                throw new IOException("Synthetic close fault");
            }

            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }

    sealed class FaultingReadStream : Stream
    {
        readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Disposed => _disposed.Task;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Synthetic read fault");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("Synthetic read fault"));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _disposed.TrySetResult();
            base.Dispose(disposing);
        }
    }

    [Test]
    public async Task Watch_RequestsTheWatch_AndReplaysPumpStartAndBatchesInOrder()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes);
        await arm;

        using var cancellation = new CancellationTokenSource();
        await using var enumerator = source.WatchAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        var first = enumerator.MoveNextAsync().AsTask();
        var request = await pipes.ReadRequestAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request, Is.TypeOf<WatchRequestFrame>());
            Assert.That(source.PumpStarted.IsCompleted, Is.False);
        }

        await pipes.SendFrameAsync(new PumpStartedFrame());
        var batches = new[]
        {
            new VolumeChangeBatch("/", [new VolumeChangeEntry("/repos/a/.git/index", VolumeEntryKind.Modified)]),
            new VolumeChangeBatch("/", [new VolumeChangeEntry("/repos/b", VolumeEntryKind.MovedIn)])
        };
        foreach (var batch in batches)
        {
            await pipes.SendFrameAsync(new BatchFrame(batch));
        }

        Assert.That(await first, Is.True);
        var received = new List<VolumeChangeBatch> { enumerator.Current };
        Assert.That(await enumerator.MoveNextAsync(), Is.True);
        received.Add(enumerator.Current);

        using (Assert.EnterMultipleScope())
        {
            await source.PumpStarted;
            Assert.That(received.Select(batch => batch.Entries), Is.EqualTo(batches.Select(batch => batch.Entries)));
        }
    }

    [Test]
    public async Task DriveFailure_IsForwarded()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var failures = new List<(string, string)>();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.DriveFailed += (volume, message) =>
        {
            failures.Add((volume, message));
            failed.TrySetResult();
        };
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes);
        await arm;

        await pipes.SendFrameAsync(new DriveFailedFrame("/repos", "watch failed"));
        await failed.Task;

        Assert.That(failures, Is.EqualTo([("/repos", "watch failed")]));
    }

    [Test]
    public async Task Dispose_ClosesStdinAndWaitsForTheHelper_WithoutReportingADeath()
    {
        await using var pipes = new HelperPipes { ExitWhenClientInputCloses = false };
        var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var deaths = new DeathLog();
        source.SourceDied += deaths.Record;
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes);
        await arm;

        var disposal = source.DisposeAsync().AsTask();
        var request = await pipes.ReadRequestAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request, Is.Null, "Disposal must close the helper's stdin.");
            Assert.That(disposal.IsCompleted, Is.False, "Disposal waits for the helper to exit.");
        }

        await pipes.ExitAsync(0);
        await disposal;

        Assert.That(deaths, Is.Empty);
    }

    [Test]
    public async Task WatchWithoutArm_IsRejected()
    {
        Assert.That(async () =>
        {
            await using var source = CreateSource(_ => throw new AssertionException("No process should start."));
            await source.WatchAsync(CancellationToken.None).GetAsyncEnumerator().MoveNextAsync();
        }, Throws.InvalidOperationException.With.Message.Contains("ArmAndCatchUpAsync"));
    }

    [Test]
    public async Task SecondArm_IsRejectedWithoutLaunchingAgain()
    {
        await using var pipes = new HelperPipes();
        var launcher = new RecordingLauncher(pipes);
        await using var source = CreateSource(launcher.Launch);
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes);
        await arm;

        var repeatedArm = source.ArmAndCatchUpAsync(["/other"], CancellationToken.None);
        Assert.That(async () => await repeatedArm,
            Throws.InvalidOperationException.With.Message.Contains("armed once"));
        Assert.That(launcher.Starts, Has.Count.EqualTo(1));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public async Task PkexecStartFailure_IsReportedInWords(int failure)
    {
        await using var source = CreateSource(_ => throw failure switch
        {
            0 => new InvalidOperationException("Synthetic invalid process"),
            1 => new IOException("Synthetic process I/O fault"),
            _ => new UnauthorizedAccessException("Synthetic process permission fault")
        });

        var result = await source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Errors["/repos"], Is.EqualTo(ElevatedHelperVolumeChangeSource.LaunchFailedMessage));
            Assert.That(source.Readiness.ExcludedVolumes.Single().ExclusionReason,
                Is.EqualTo(ElevatedHelperVolumeChangeSource.LaunchFailedMessage));
        }
    }

    [Test]
    public async Task MalformedHelperLine_IsIgnoredBeforeAValidResponse()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var warnings = new List<string?>();
        var previousSink = GitWizardLog.TypedLogMethod;
        GitWizardLog.TypedLogMethod = (message, type) =>
        {
            if (type == GitWizardLog.LogType.Warning)
            {
                warnings.Add(message);
            }
        };
        try
        {
            var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
            await pipes.SendLineAsync("not json");
            await AnswerArmAsync(pipes);
            var result = await arm;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Errors, Is.Empty);
                Assert.That(warnings, Has.Some.Contains("Ignored a malformed line"));
            }
        }
        finally
        {
            GitWizardLog.TypedLogMethod = previousSink;
        }
    }

    [Test]
    public async Task UnexpectedHelperFrame_IsIgnoredBeforeAValidResponse()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var warnings = new List<string?>();
        var previousSink = GitWizardLog.TypedLogMethod;
        GitWizardLog.TypedLogMethod = (message, type) =>
        {
            if (type == GitWizardLog.LogType.Warning)
            {
                warnings.Add(message);
            }
        };
        try
        {
            var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
            await pipes.SendFrameAsync(new WatchRequestFrame());
            await AnswerArmAsync(pipes);
            var result = await arm;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Errors, Is.Empty);
                Assert.That(warnings, Has.Some.Contains("Ignored an unexpected WatchRequestFrame"));
            }
        }
        finally
        {
            GitWizardLog.TypedLogMethod = previousSink;
        }
    }

    [Test]
    public async Task HelperErrorOutput_IsLoggedAndEmptyLinesAreIgnored()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var warnings = new List<string>();
        var diagnosticLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousSink = GitWizardLog.TypedLogMethod;
        GitWizardLog.TypedLogMethod = (message, type) =>
        {
            if (type == GitWizardLog.LogType.Warning)
            {
                warnings.Add(message!);
                diagnosticLogged.TrySetResult();
            }
        };
        try
        {
            var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
            await pipes.SendErrorLineAsync("   ");
            await pipes.SendErrorLineAsync("synthetic helper diagnostic");
            await AnswerArmAsync(pipes);
            await arm;
            await diagnosticLogged.Task;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(warnings, Has.Count.EqualTo(1));
                Assert.That(warnings[0], Does.Contain("Elevated Live helper: synthetic helper diagnostic"));
            }
        }
        finally
        {
            GitWizardLog.TypedLogMethod = previousSink;
        }
    }

    [Test]
    public async Task OutputEndWithoutAnExitCode_ReportsAnUnexpectedEndAfterTheBoundedWait()
    {
        await using var pipes = new HelperPipes();
        var clock = new ControlledDelayClock();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch, clock);
        var deaths = new DeathLog();
        source.SourceDied += deaths.Record;
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes);
        await arm;

        await pipes.EndOutputAsync();
        var timer = await clock.NextTimerAsync();
        Assert.That(deaths, Is.Empty);
        timer.Fire();
        await deaths.Died;

        Assert.That(deaths, Is.EqualTo(["The elevated Live helper ended unexpectedly."]));
    }

    [Test]
    public async Task DisposeTwice_ClosesHelperInputOnlyOnce()
    {
        await using var pipes = new HelperPipes { ExitWhenClientInputCloses = false };
        var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes);
        await arm;

        var firstDisposal = source.DisposeAsync().AsTask();
        await pipes.ExitAsync(0);
        await firstDisposal;
        await source.DisposeAsync();

        Assert.That(pipes.ClientInputCloseCount, Is.EqualTo(1));
    }

    [Test]
    public async Task ReadinessSubscriberFailure_DoesNotInterruptTheArmResult()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        source.ReadinessChanged += _ => throw new InvalidOperationException("Synthetic subscriber fault");
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));
        await pipes.ReadRequestAsync();

        await pipes.SendFrameAsync(new ReadinessFrame([VolumeWatchStatus.CaughtUp("/repos", VolumeBlockOrigin.Unknown)]));
        await pipes.SendFrameAsync(new ArmResultFrame(new Dictionary<string, string>()));
        var result = await arm;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(source.Readiness.CaughtUpVolumes, Is.EqualTo(["/repos"]));
        }
    }

    [Test]
    public async Task HelperProtocolMismatch_IsReportedAsAnArmError()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);

        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version + 1));
        await pipes.ExitAsync(1);
        var result = await arm;

        Assert.That(result.Errors["/repos"], Is.EqualTo("The elevated Live helper speaks protocol 2, not 1."));
    }

    [Test]
    public async Task AsynchronousInputWriteFailure_IsLeftToTheOutputReader()
    {
        await using var pipes = new HelperPipes();
        await using var input = new FaultingInputStream(pipes.ClientInput);
        var process = pipes.Process with { Input = input };
        await using var source = CreateSource(_ => process);
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));

        await pipes.ExitAsync(0);
        var result = await arm;

        Assert.That(result.Errors["/repos"], Does.Contain("ended unexpectedly"));
    }

    [Test]
    public async Task InputCloseFailure_DoesNotEscapeDisposal()
    {
        await using var pipes = new HelperPipes { ExitWhenClientInputCloses = false };
        var input = new FaultingInputStream(pipes.ClientInput, disposeFault: true, writeFault: false);
        var process = pipes.Process with { Input = input };
        var source = CreateSource(_ => process);
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes);
        await arm;

        var disposal = source.DisposeAsync().AsTask();
        await pipes.ExitAsync(0);
        await disposal;

        Assert.That(source.Readiness.ExcludedVolumes, Is.Empty);
    }

    [Test]
    public async Task OutputReadFailure_EndsTheArmWithTheProcessExitCode()
    {
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new LinuxWatchHelperProcess(Stream.Null, new FaultingReadStream(), Stream.Null, exited.Task, () => { });
        await using var source = CreateSource(_ => process);
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);

        exited.SetResult(7);
        var result = await arm;

        Assert.That(result.Errors["/repos"], Is.EqualTo("The elevated Live helper ended before it started (exit code 7)."));
    }

    [Test]
    public async Task Dispose_GivesUpOnAHelperThatDoesNotExit_AfterTheBoundedWait()
    {
        await using var pipes = new HelperPipes { ExitWhenClientInputCloses = false };
        var clock = new ControlledDelayClock();
        var source = CreateSource(new RecordingLauncher(pipes).Launch, clock);
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes);
        await arm;

        var disposal = source.DisposeAsync().AsTask();
        Assert.That(await pipes.ReadRequestAsync(), Is.Null);
        var timer = await clock.NextTimerAsync();
        Assert.That(disposal.IsCompleted, Is.False);
        timer.Fire();

        await disposal;
    }

    [Test]
    public async Task HelperErrorReadFailure_DoesNotInterruptTheArmResult()
    {
        await using var pipes = new HelperPipes();
        using var error = new FaultingReadStream();
        var process = pipes.Process with { Error = error };
        await using var source = CreateSource(_ => process);

        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes);
        var result = await arm;
        await error.Disposed;

        Assert.That(result.Errors, Is.Empty);
    }

    [Test]
    public async Task DisposeDuringHeldArmWrite_AbandonsTheWriteWithoutCancellingTheCaller()
    {
        await using var pipes = new HelperPipes(holdClientWrites: true);
        var clock = new ControlledDelayClock();
        var source = CreateSource(new RecordingLauncher(pipes).Launch, clock);

        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));
        await pipes.ClientWriteStarted;

        var disposal = source.DisposeAsync().AsTask();
        var timer = await clock.NextTimerAsync();
        timer.Fire();
        await disposal;
        var result = await arm;

        Assert.That(result.Errors["/repos"], Is.EqualTo("The Live watch was stopped."));
    }
}
