using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Watch.Linux;

// End of input, output failures and shutdown deadlines, split from LinuxWatchHelperHostTests to keep
// each fixture under 500 lines.
[TestFixture]
[NonParallelizable]
public class LinuxWatchHelperHostShutdownTests
{
    sealed class FailingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new IOException("Broken pipe");
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Broken pipe");
    }

    /// <summary>Accepts writes until <see cref="BreakPipe"/>, then fails them like a closed stdout pipe.</summary>
    sealed class BreakableWriteStream : Stream
    {
        volatile bool _broken;
        int _writes;
        readonly TaskCompletionSource _firstWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the first frame (hello) has been written.</summary>
        public Task FirstWrite => _firstWrite.Task;

        public void BreakPipe() => _broken = true;

        /// <summary>Lets the hello frame through, then fails every later write.</summary>
        public bool FailWritesAfterTheFirst { get; init; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => ThrowWhenBroken();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (FailWritesAfterTheFirst && Interlocked.Increment(ref _writes) > 1)
            {
                throw new IOException("Broken pipe");
            }

            _firstWrite.TrySetResult();

            ThrowWhenBroken();
        }

        void ThrowWhenBroken()
        {
            if (_broken)
            {
                throw new IOException("Broken pipe");
            }
        }
    }

    [Test]
    public async Task EndOfInput_ExitsAndDisposesTheSource()
    {
        await using var pipes = new HelperPipes();
        var source = new ReadinessVolumeChangeSource { Mode = WatchReadinessMode.FilesystemMarks };
        var host = pipes.RunHost(source);
        await pipes.SendRequestAsync(new ArmRequestFrame(["/repos"]));
        await pipes.ReadFrameAsync<ArmResultFrame>();
        await pipes.SendRequestAsync(new WatchRequestFrame());
        await source.Started;

        await pipes.CloseClientInputAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.EndOfInput));
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        }
    }

    [TestCase(false, TestName = "EndOfInput_ExitsWhileNativeMarkIsStillHeld")]
    [TestCase(true, TestName = "EndOfInput_ExitsWhileNativePumpIsStillHeld")]
    [SupportedOSPlatform("linux")]
    public async Task EndOfInput_ExitsWhileNativeOperationIsStillHeld(bool holdPump)
    {
        using var root = new TempDirectory();
        await using var pipes = new HelperPipes();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expire = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Hold()
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        }

        const int descriptor = 9;
        var native = new FakeFanotifyNative
        {
            InitializeResult = new FanotifyNativeCallResult(descriptor, 0),
            OnMark = holdPump ? null : Hold,
            OnPoll = holdPump ? Hold : null,
            OnClose = value =>
            {
                if (value == descriptor)
                {
                    closed.SetResult();
                }
            }
        };
        var source = new FanotifyVolumeChangeSource(native);
        var host = LinuxWatchHelperHost.RunAsync(pipes.HelperInput, pipes.HelperOutput, TextWriter.Null,
            () => true, () => source, () =>
            {
                deadlineStarted.SetResult();
                return expire.Task;
            });
        try
        {
            await pipes.ReadFrameAsync<HelloFrame>();
            await pipes.SendRequestAsync(new ArmRequestFrame([root.Path]));
            if (holdPump)
            {
                var (arm, _) = await pipes.ReadFrameAsync<ArmResultFrame>();
                Assert.That(arm.Errors, Is.Empty);
                await pipes.SendRequestAsync(new WatchRequestFrame());
                await pipes.ReadFrameAsync<PumpStartedFrame>();
            }

            await entered.Task;
            Assert.That(deadlineStarted.Task.IsCompleted, Is.False);
            await pipes.CloseClientInputAsync();
            await deadlineStarted.Task;
            Assert.That(host.IsCompleted, Is.False);
            expire.SetResult();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.ShutdownTimedOut));
                Assert.That(closed.Task.IsCompleted, Is.False, "The native call still owns its descriptor.");
            }
        }
        finally
        {
            release.TrySetResult();
            expire.TrySetResult();
            if (entered.Task.IsCompleted)
            {
                await closed.Task;
            }
        }
    }

    [Test]
    public async Task EndOfInput_WithAnOpenStalledOutput_StillDisposesAndExits()
    {
        await using var pipes = new HelperPipes();
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var writer = output.Writer.AsStream();
        var source = new ReadinessVolumeChangeSource();
        var host = LinuxWatchHelperHost.RunAsync(pipes.HelperInput, writer, TextWriter.Null, () => true, () => source);
        try
        {
            // Observe hello without consuming it: the writer cannot finish flushing this frame.
            await output.Reader.ReadAsync().AsTask();
            await pipes.CloseClientInputAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.EndOfInput));
                Assert.That(source.DisposeCount, Is.EqualTo(1));
            }
        }
        finally
        {
            await output.Reader.CompleteAsync();
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task TerminalFrames_AfterInputCloses_DrainUntilTheShutdownDeadline(bool drain)
    {
        await using var pipes = new HelperPipes();
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var writer = output.Writer.AsStream();
        await using var reader = output.Reader.AsStream();
        using var lines = new StreamReader(reader);
        var deadlineStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expire = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ReadinessVolumeChangeSource();
        var host = LinuxWatchHelperHost.RunAsync(pipes.HelperInput, writer, TextWriter.Null, () => true, () => source,
            () =>
            {
                deadlineStarted.SetResult();
                return expire.Task;
            });
        await lines.ReadLineAsync();
        source.FailDrive("/repos", "drive failed");
        source.KillSource("source ended");
        await pipes.CloseClientInputAsync();
        await deadlineStarted.Task;

        if (drain)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await lines.ReadLineAsync(),
                    Is.EqualTo(LinuxWatchHelperProtocol.Serialize(new DriveFailedFrame("/repos", "drive failed"))));
                Assert.That(await lines.ReadLineAsync(),
                    Is.EqualTo(LinuxWatchHelperProtocol.Serialize(new DiedFrame("source ended"))));
                Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.SourceEnded));
            }
        }
        else
        {
            expire.SetResult();
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.ShutdownTimedOut));
        }
    }

    [Test]
    public async Task DefaultShutdownDeadline_ExpiresOnTheInjectedClock()
    {
        await using var pipes = new HelperPipes();
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var writer = output.Writer.AsStream();
        await using var reader = output.Reader.AsStream();
        using var lines = new StreamReader(reader);
        var clock = new TimerSignalingClock();
        var source = new ReadinessVolumeChangeSource();
        var host = LinuxWatchHelperHost.RunAsync(pipes.HelperInput, writer, TextWriter.Null, () => true, () => source,
            startShutdownDeadline: null, clock);
        await lines.ReadLineAsync();
        source.FailDrive("/repos", "drive failed");
        source.KillSource("source ended");
        await pipes.CloseClientInputAsync();

        var deadline = await clock.NextTimerAsync(TestContext.CurrentContext.CancellationToken);
        Assert.That(deadline, Is.EqualTo(TimeSpan.FromSeconds(1)));
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.That(host.IsCompleted, Is.False, "The deadline must not expire before the clock reaches it.");

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.ShutdownTimedOut));
    }

    [Test]
    public async Task OutputWriteFailure_Exits()
    {
        await using var pipes = new HelperPipes();
        var source = new ReadinessVolumeChangeSource();

        var exitCode = await LinuxWatchHelperHost.RunAsync(pipes.HelperInput, new FailingWriteStream(), TextWriter.Null,
            () => true, () => source);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(LinuxWatchHelperExitCodes.OutputFailed));
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    [SupportedOSPlatform("linux")]
    public async Task OutputWriteFailure_WithInputStillOpen_ExitsWhileNativeMarkIsStillHeld()
    {
        using var root = new TempDirectory();
        await using var pipes = new HelperPipes();
        await using var output = new BreakableWriteStream();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expire = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int descriptor = 9;
        var native = new FakeFanotifyNative
        {
            InitializeResult = new FanotifyNativeCallResult(descriptor, 0),
            OnMark = () =>
            {
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            },
            OnClose = value =>
            {
                if (value == descriptor)
                {
                    closed.TrySetResult();
                }
            }
        };
        var host = LinuxWatchHelperHost.RunAsync(pipes.HelperInput, output, TextWriter.Null,
            () => true, () => new FanotifyVolumeChangeSource(native), () =>
            {
                deadlineStarted.TrySetResult();
                return expire.Task;
            });
        try
        {
            await pipes.SendRequestAsync(new ArmRequestFrame([root.Path]));
            await entered.Task;
            Assert.That(deadlineStarted.Task.IsCompleted, Is.False);

            // Stdin stays open; a rejected request makes the writer try the broken pipe.
            output.BreakPipe();
            await pipes.SendRequestLineAsync("not json");
            await deadlineStarted.Task;
            Assert.That(host.IsCompleted, Is.False);
            expire.SetResult();
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.ShutdownTimedOut));
        }
        finally
        {
            release.TrySetResult();
            expire.TrySetResult();
            if (entered.Task.IsCompleted)
            {
                // Join the abandoned cleanup so nothing touches the scratch root after it is deleted.
                await closed.Task;
            }
        }
    }

    [Test]
    public async Task SourceDeath_WithInputStillOpen_ExitsWhileCleanupIsStillHeld()
    {
        await using var pipes = new HelperPipes();
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expire = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ReadinessVolumeChangeSource
        {
            DisposeGate = () =>
            {
                cleanupEntered.TrySetResult();
                return new ValueTask(release.Task);
            }
        };
        var host = LinuxWatchHelperHost.RunAsync(pipes.HelperInput, pipes.HelperOutput, TextWriter.Null,
            () => true, () => source, () =>
            {
                deadlineStarted.TrySetResult();
                return expire.Task;
            });
        try
        {
            await pipes.ReadFrameAsync<HelloFrame>();
            Assert.That(deadlineStarted.Task.IsCompleted, Is.False);

            source.KillSource("source ended");
            await cleanupEntered.Task;
            await deadlineStarted.Task;
            Assert.That(host.IsCompleted, Is.False);
            expire.SetResult();
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.ShutdownTimedOut));
        }
        finally
        {
            release.TrySetResult();
            expire.TrySetResult();
            if (cleanupEntered.Task.IsCompleted)
            {
                // Join the abandoned cleanup so no work outlives the test.
                await source.DisposeCompleted;
            }
        }
    }

    [Test]
    public async Task SourceDeath_WhenTheDiedFrameCannotBeDelivered_StillExitsWithTheSourceReason()
    {
        await using var pipes = new HelperPipes();
        var source = new ReadinessVolumeChangeSource();
        await using var output = new BreakableWriteStream { FailWritesAfterTheFirst = true };
        var host = LinuxWatchHelperHost.RunAsync(pipes.HelperInput, output, TextWriter.Null, () => true, () => source);
        await output.FirstWrite;

        source.KillSource("source ended");

        Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.SourceEnded));
    }

    [Test]
    public async Task UnexpectedInputFailure_ExitsAndDisposesTheSource()
    {
        var input = new Pipe();
        await using var reader = input.Reader.AsStream();
        await using var diagnostics = new StringWriter();
        var source = new ReadinessVolumeChangeSource();
        var host = LinuxWatchHelperHost.RunAsync(reader, Stream.Null, diagnostics, () => true, () => source);

        await input.Writer.CompleteAsync(new InvalidOperationException("Synthetic reader failure"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.EndOfInput));
            Assert.That(source.DisposeCount, Is.EqualTo(1));
            Assert.That(diagnostics.ToString(), Does.Contain("Synthetic reader failure"));
        }
    }

    // A watch that never suspends must not keep the stdin reader from seeing end of input.
    sealed class SynchronousBacklogSource : IVolumeChangeSource
    {
        readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        volatile bool _released;

        public event Action<string>? SourceDied { add { } remove { } }

        public Task Entered => _entered.Task;

        public void Release() => _released = true;

        public Task<VolumeArmResult> ArmAndCatchUpAsync(IReadOnlyCollection<string> volumes, CancellationToken ct) =>
            Task.FromResult(new VolumeArmResult(new Dictionary<string, string>(), []));

        public async IAsyncEnumerable<VolumeChangeBatch> WatchAsync([EnumeratorCancellation] CancellationToken ct)
        {
            VolumeChangeBatch outsideEveryRoot = new("/", [new VolumeChangeEntry("/elsewhere/file", VolumeEntryKind.Modified)]);
            while (!_released && !ct.IsCancellationRequested)
            {
                _entered.TrySetResult();
                await Task.CompletedTask.ConfigureAwait(false);
                yield return outsideEveryRoot;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Test]
    public async Task EndOfInput_WhileTheWatchYieldsSynchronousBacklog_StartsTheShutdownDeadline()
    {
        await using var pipes = new HelperPipes();
        var source = new SynchronousBacklogSource();
        var deadlineStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = LinuxWatchHelperHost.RunAsync(pipes.HelperInput, pipes.HelperOutput, TextWriter.Null,
            () => true, () => source, () =>
            {
                deadlineStarted.TrySetResult();
                return new TaskCompletionSource().Task;
            });
        try
        {
            await pipes.ReadFrameAsync<HelloFrame>();
            await pipes.SendRequestAsync(new ArmRequestFrame(["/repos"]));
            await pipes.ReadFrameAsync<ArmResultFrame>();
            await pipes.SendRequestAsync(new WatchRequestFrame());
            await source.Entered;
            Assert.That(deadlineStarted.Task.IsCompleted, Is.False);

            await pipes.CloseClientInputAsync();

            // The iterator has not been released: the stdin reader must observe end of input anyway.
            await deadlineStarted.Task;
        }
        finally
        {
            source.Release();
        }

        Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.EndOfInput));
    }
}
