using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Watch.Linux;

[TestFixture]
[NonParallelizable]
public class LinuxWatchHelperHostTests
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
    public async Task NotRoot_RefusesBeforeCreatingTheSource()
    {
        await using var pipes = new HelperPipes();
        await using var diagnostics = new StringWriter();
        var created = 0;

        var exitCode = await LinuxWatchHelperHost.RunAsync(pipes.HelperInput, pipes.HelperOutput, diagnostics,
            () => false, () =>
            {
                created++;
                return new ReadinessVolumeChangeSource();
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(LinuxWatchHelperExitCodes.NotRoot));
            Assert.That(created, Is.Zero);
            Assert.That(diagnostics.ToString(), Does.Contain("must run as root"));
        }
    }

    [Test]
    public void RootFilter_ForwardsStrictAncestorDeletionsOnly()
    {
        var filter = new LinuxWatchHelperRootFilter(["/mnt/data/parent/watched", "/mnt/data/independent/other"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(filter.IsRelevant(new VolumeChangeEntry("/mnt/data/parent", VolumeEntryKind.Deleted)), Is.True);
            Assert.That(filter.IsRelevant(new VolumeChangeEntry("/mnt/data/parent/", VolumeEntryKind.Deleted)), Is.True);
            Assert.That(filter.IsRelevant(new VolumeChangeEntry("/mnt/data", VolumeEntryKind.Deleted)), Is.True);
            Assert.That(filter.IsRelevant(new VolumeChangeEntry("/", VolumeEntryKind.Deleted)), Is.True);
            Assert.That(filter.IsRelevant(new VolumeChangeEntry("/mnt/data/parent", VolumeEntryKind.Modified)), Is.False);
            Assert.That(filter.IsRelevant(new VolumeChangeEntry("/mnt/data/Parent", VolumeEntryKind.Deleted)), Is.False);
            Assert.That(filter.IsRelevant(new VolumeChangeEntry("/mnt/data/par", VolumeEntryKind.Deleted)), Is.False);
            Assert.That(filter.IsRelevant(new VolumeChangeEntry("/mnt/data/unrelated", VolumeEntryKind.Deleted)), Is.False);
        }
    }

    [Test]
    public void RootFilter_DeepDistinctRoots_MatchesStrictAncestorsWithoutPrefixFalsePositives()
    {
        var segments = Enumerable.Range(0, 64).Select(index => $"d{index}").ToArray();
        var rootA = "/treeA/" + string.Join('/', segments);
        var rootB = "/treeB/" + string.Join('/', segments);
        var filter = new LinuxWatchHelperRootFilter([rootA, rootB]);
        var midAncestorA = "/treeA/" + string.Join('/', segments.Take(32));
        var nearPrefixA = midAncestorA + "x";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(filter.IsRelevant(new VolumeChangeEntry(midAncestorA, VolumeEntryKind.Deleted)), Is.True);
            Assert.That(filter.IsRelevant(new VolumeChangeEntry(midAncestorA, VolumeEntryKind.Modified)), Is.False);
            Assert.That(filter.IsRelevant(new VolumeChangeEntry(nearPrefixA, VolumeEntryKind.Deleted)), Is.False);
            Assert.That(filter.IsRelevant(new VolumeChangeEntry("/treeB/d0", VolumeEntryKind.Deleted)), Is.True);
        }
    }

    [TestCase("/a//b/c", "/a/b", true)]
    [TestCase("/a//b/c", "/a//b", true)]
    [TestCase("/a//b/c", "//a", true)]
    [TestCase("/a/b/c", "/a//b", true)]
    [TestCase("/a/b/c", "/a/b/", true)]
    [TestCase("/a/b/c/", "/a/b", true)]
    [TestCase("/a/b/c", "/a/b//", true)]
    [TestCase("/a/b/c", "/a/b/c", true)]
    [TestCase("/a/b/c", "/a/b/c/", true)]
    [TestCase("/a/./b", "/a/.", true)]
    [TestCase("/a/./b", "/a", true)]
    [TestCase("/a/./b", "/a/b", false)]
    [TestCase("/a/../b", "/a/..", true)]
    [TestCase("/a/../b", "/a", true)]
    [TestCase("/a/b", "", false)]
    [TestCase("/a/b", ".", false)]
    [TestCase("/a/b", "a", false)]
    [TestCase("/", "/", true)]
    [TestCase("/a", "/", true)]
    [TestCase("/a/b", "/", true)]
    [TestCase("//a", "/", true)]
    [TestCase("//a/b/c", "/a/b", true)]
    [TestCase("//a/b/c", "/a/b2", false)]
    [TestCase("/a/b", "//", false)]
    [TestCase("/a//b", "///a", true)]
    [TestCase("/a/b", "/a/b/.", true)]
    public void RootFilter_DeletedEntry_ComparesPathsByComponentWhateverTheSeparatorSpelling(string root, string deletedPath, bool expected)
    {
        var filter = new LinuxWatchHelperRootFilter([root]);

        Assert.That(filter.IsRelevant(new VolumeChangeEntry(deletedPath, VolumeEntryKind.Deleted)), Is.EqualTo(expected));
    }

    [Test]
    public void TryRun_WithoutTheFlag_LeavesNormalStartupAlone()
    {
        Assert.That(LinuxWatchHelperHost.TryRun(["--broker", "-v"]), Is.Null);
        if (!OperatingSystem.IsLinux())
        {
            Assert.That(LinuxWatchHelperHost.TryRun([LinuxWatchHelperHost.Flag]), Is.EqualTo(LinuxWatchHelperExitCodes.NotRoot));
        }
    }

    [Test]
    public async Task Arm_ReportsHelloReadinessAndArmResult()
    {
        await using var pipes = new HelperPipes();
        var source = new ReadinessVolumeChangeSource
        {
            Mode = WatchReadinessMode.FilesystemMarks,
            ArmErrors = new Dictionary<string, string> { ["/missing"] = "Directory does not exist: /missing" }
        };
        var host = pipes.RunHost(source);

        Assert.That(await pipes.ReadFrameAsync(), Is.EqualTo(new HelloFrame(LinuxWatchHelperProtocol.Version)));
        await pipes.SendRequestAsync(new ArmRequestFrame(["/repos", "/missing"]));
        var (armResult, _) = await pipes.ReadFrameAsync<ArmResultFrame>();
        source.SetVolume(VolumeWatchStatus.CaughtUp("/repos", VolumeBlockOrigin.Unknown));
        var (readiness, _) = await pipes.ReadFrameAsync<ReadinessFrame>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.ArmedVolumes, Is.EqualTo(["/repos", "/missing"]));
            Assert.That(armResult.Errors, Is.EqualTo(source.ArmErrors));
            Assert.That(readiness.Volumes, Is.EqualTo([VolumeWatchStatus.CaughtUp("/repos", VolumeBlockOrigin.Unknown)]));
        }

        await pipes.CloseClientInputAsync();
        Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.EndOfInput));
    }

    [Test]
    [Platform("Linux")]
    [SupportedOSPlatform("linux")]
    public async Task Arm_WithRootsThatDifferOnlyInCaseAndBothMarksFailing_ReportsEachExactRoot()
    {
        using var parent = new TempDirectory("gw-helper-host-case-");
        var upper = Path.Combine(parent.Path, "Repos");
        var lower = Path.Combine(parent.Path, "repos");
        Directory.CreateDirectory(upper);
        Directory.CreateDirectory(lower);
        await using var pipes = new HelperPipes();
        var native = new FakeFanotifyNative(1, new FanotifyNativeCallResult(-1, FanotifyError.NotPermitted),
            new FanotifyNativeCallResult(-1, FanotifyError.NotPermitted));
        await using var source = new FanotifyVolumeChangeSource(native);
        var host = pipes.RunHost(source);

        Assert.That(await pipes.ReadFrameAsync(), Is.EqualTo(new HelloFrame(LinuxWatchHelperProtocol.Version)));
        await pipes.SendRequestAsync(new ArmRequestFrame([upper, lower]));
        var (armResult, _) = await pipes.ReadFrameAsync<ArmResultFrame>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(armResult.Errors.Keys, Is.EquivalentTo([upper, lower]));
            Assert.That(armResult.Errors[upper], Does.Contain(upper));
            Assert.That(armResult.Errors[lower], Does.Contain(lower));
        }

        await pipes.CloseClientInputAsync();
        await host;
    }

    [Test]
    public async Task Arm_PublishesOneSettledReadinessFrameBeforeTheArmResult()
    {
        const string upper = "/x/Repos";
        const string lower = "/x/repos";
        var statuses = (VolumeWatchStatus[])
        [
            VolumeWatchStatus.CaughtUp(upper, VolumeBlockOrigin.Unknown),
            VolumeWatchStatus.Excluded(lower, VolumeBlockOrigin.Unknown, "mark failed"),
            VolumeWatchStatus.CaughtUp("/x/other", VolumeBlockOrigin.Unknown),
            VolumeWatchStatus.CaughtUp("/y/third", VolumeBlockOrigin.Unknown)
        ];
        await using var pipes = new HelperPipes();
        var source = new ReadinessVolumeChangeSource { Mode = WatchReadinessMode.FilesystemMarks, ArmStatuses = statuses };
        var host = pipes.RunHost(source);

        Assert.That(await pipes.ReadFrameAsync(), Is.EqualTo(new HelloFrame(LinuxWatchHelperProtocol.Version)));
        await pipes.SendRequestAsync(new ArmRequestFrame([upper, lower, "/x/other", "/y/third"]));
        var (_, before) = await pipes.ReadFrameAsync<ArmResultFrame>();

        var readiness = before.OfType<ReadinessFrame>().Single();
        Assert.That(readiness.Volumes, Is.EquivalentTo(statuses));

        await pipes.CloseClientInputAsync();
        await host;
    }

    [Test]
    [Platform("Linux")]
    [SupportedOSPlatform("linux")]
    public async Task Arm_WithRootsThatDifferOnlyInCase_KeepsTheHealthyRootsReadinessBesideTheFailedOne()
    {
        using var parent = new TempDirectory("gw-helper-host-case-");
        var upper = Path.Combine(parent.Path, "Repos");
        var lower = Path.Combine(parent.Path, "repos");
        Directory.CreateDirectory(upper);
        Directory.CreateDirectory(lower);
        await using var pipes = new HelperPipes();
        var native = new FakeFanotifyNative(1, new FanotifyNativeCallResult(0, 0),
            new FanotifyNativeCallResult(-1, FanotifyError.NotPermitted));
        await using var source = new FanotifyVolumeChangeSource(native);
        var host = pipes.RunHost(source);

        Assert.That(await pipes.ReadFrameAsync(), Is.EqualTo(new HelloFrame(LinuxWatchHelperProtocol.Version)));
        await pipes.SendRequestAsync(new ArmRequestFrame([upper, lower]));
        var (armResult, before) = await pipes.ReadFrameAsync<ArmResultFrame>();
        var finalReadiness = before.OfType<ReadinessFrame>().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(armResult.Errors.Keys, Is.EqualTo([lower]));
            Assert.That(finalReadiness.Volumes.Select(volume => (volume.Volume, volume.State)), Is.EquivalentTo(
            [
                (upper, VolumeWatchState.CaughtUp),
                (lower, VolumeWatchState.Excluded)
            ]));
        }

        await pipes.CloseClientInputAsync();
        await host;
    }

    [Test]
    [Platform("Linux")]
    [SupportedOSPlatform("linux")]
    public async Task TerminalPollFailure_OverManyRoots_SendsOneReadinessFrameThenDiedAndExits3()
    {
        using var parent = new TempDirectory("gw-helper-host-death-");
        var parentPath = parent.Path;
        string[] roots = [.. new[] { "Repos", "repos", "other", "third" }.Select(name => Path.Combine(parentPath, name))];
        foreach (var root in roots)
        {
            Directory.CreateDirectory(root);
        }

        await using var pipes = new HelperPipes();
        var native = new FakeFanotifyNative { InitializeResult = new FanotifyNativeCallResult(7, 0), PollResult = -1 };
        await using var source = new FanotifyVolumeChangeSource(native);
        var host = pipes.RunHost(source);
        Assert.That(await pipes.ReadFrameAsync(), Is.EqualTo(new HelloFrame(LinuxWatchHelperProtocol.Version)));
        await pipes.SendRequestAsync(new ArmRequestFrame(roots));
        await pipes.ReadFrameAsync<ArmResultFrame>();

        await pipes.SendRequestAsync(new WatchRequestFrame());
        var (died, before) = await pipes.ReadFrameAsync<DiedFrame>();
        var readiness = before.OfType<ReadinessFrame>().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.OfType<ReadinessFrame>(), Has.Exactly(1).Items);
            Assert.That(readiness.Volumes.Select(volume => (volume.Volume, volume.State, volume.ExclusionReason)), Is.EquivalentTo(
                roots.Select(root => (root, VolumeWatchState.Excluded, (string?)"fanotify poll failed."))));
            Assert.That(died, Is.EqualTo(new DiedFrame("fanotify poll failed.")));
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.SourceEnded));
        }
    }

    [Test]
    public async Task Watch_StreamsPumpStartAndBatchesInOrder_ThenDriveFailureAndDeath()
    {
        await using var pipes = new HelperPipes();
        var source = new ReadinessVolumeChangeSource(autoStartPump: false) { Mode = WatchReadinessMode.FilesystemMarks };
        var host = pipes.RunHost(source);
        await pipes.SendRequestAsync(new ArmRequestFrame(["/repos"]));
        await pipes.ReadFrameAsync<ArmResultFrame>();

        await pipes.SendRequestAsync(new WatchRequestFrame());
        await source.Started;
        source.SignalPumpStarted();
        await pipes.ReadFrameAsync<PumpStartedFrame>();
        var first = new VolumeChangeBatch("/", [new VolumeChangeEntry("/repos/a/file", VolumeEntryKind.Created)]);
        var second = new VolumeChangeBatch("/", [new VolumeChangeEntry("/repos/a/file", VolumeEntryKind.Deleted)]);
        source.Publish(first);
        source.Publish(second);
        var firstFrame = await pipes.ReadFrameAsync();
        var secondFrame = await pipes.ReadFrameAsync();
        source.FailDrive("/repos", "watch failed");
        var failure = await pipes.ReadFrameAsync();
        source.KillSource("fanotify event queue overflowed.");
        var died = await pipes.ReadFrameAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(((BatchFrame)firstFrame!).Batch.Entries, Is.EqualTo(first.Entries));
            Assert.That(((BatchFrame)secondFrame!).Batch.Entries, Is.EqualTo(second.Entries));
            Assert.That(failure, Is.EqualTo(new DriveFailedFrame("/repos", "watch failed")));
            Assert.That(died, Is.EqualTo(new DiedFrame("fanotify event queue overflowed.")));
            Assert.That(await host, Is.EqualTo(LinuxWatchHelperExitCodes.SourceEnded));
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Watch_ForwardsOnlyEntriesAtUnderOrBesideAnArmedRoot()
    {
        await using var pipes = new HelperPipes();
        var source = new ReadinessVolumeChangeSource { Mode = WatchReadinessMode.FilesystemMarks };
        var host = pipes.RunHost(source);
        await pipes.SendRequestAsync(new ArmRequestFrame(["/srv/data/repos"]));
        await pipes.ReadFrameAsync<ArmResultFrame>();
        await pipes.SendRequestAsync(new WatchRequestFrame());
        await pipes.ReadFrameAsync<PumpStartedFrame>();

        source.Publish(new VolumeChangeBatch("/", [new VolumeChangeEntry("/var/log/journal/system.journal", VolumeEntryKind.Modified)]));
        source.Publish(new VolumeChangeBatch("/",
        [
            new VolumeChangeEntry("/root/.bash_history", VolumeEntryKind.Modified),
            new VolumeChangeEntry("/srv/data/repos/a/.git/index", VolumeEntryKind.Modified),
            new VolumeChangeEntry("/srv/data/repos", VolumeEntryKind.Deleted),
            new VolumeChangeEntry("/srv/data/repos-moved", VolumeEntryKind.MovedIn),
            new VolumeChangeEntry("/srv/data/reposition/file", VolumeEntryKind.Created),
            new VolumeChangeEntry("/srv/data/.cache/x", VolumeEntryKind.Created)
        ]));
        var (batch, before) = await pipes.ReadFrameAsync<BatchFrame>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Is.Empty, "A batch with no relevant entry is not sent.");
            Assert.That(batch.Batch.Entries, Is.EqualTo(
            [
                new VolumeChangeEntry("/srv/data/repos/a/.git/index", VolumeEntryKind.Modified),
                new VolumeChangeEntry("/srv/data/repos", VolumeEntryKind.Deleted),
                new VolumeChangeEntry("/srv/data/repos-moved", VolumeEntryKind.MovedIn)
            ]));
        }

        await pipes.CloseClientInputAsync();
        await host;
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
