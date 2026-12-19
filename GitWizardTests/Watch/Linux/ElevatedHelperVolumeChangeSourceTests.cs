using System.ComponentModel;
using System.Diagnostics;
using GitWizard;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests.Watch.Linux;

[TestFixture]
[NonParallelizable]
public class ElevatedHelperVolumeChangeSourceTests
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

    sealed class RecordingLauncher(HelperPipes pipes)
    {
        public List<ProcessStartInfo> Starts { get; } = [];

        public LinuxWatchHelperProcess Launch(ProcessStartInfo startInfo)
        {
            Starts.Add(startInfo);
            return pipes.Process;
        }
    }

    static ElevatedHelperVolumeChangeSource CreateSource(LinuxWatchHelperLauncher launcher, TimeProvider? clock = null) =>
        new(LinuxWatchHelperLaunch.CreatePkexecStartInfo("/opt/git-wizard/GitWizardUI"), launcher,
            clock ?? new FakeTimeProvider(), TestTimeouts.ShortHangGuard, _ => false);

    // Plays the helper's side of a successful arm and returns the roots the client requested.
    static async Task<IReadOnlyList<string>> AnswerArmAsync(HelperPipes pipes, IReadOnlyDictionary<string, string>? errors = null,
        params VolumeWatchStatus[] readiness)
    {
        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));
        var request = (ArmRequestFrame)(await pipes.ReadRequestAsync())!;
        if (readiness.Length > 0)
        {
            await pipes.SendFrameAsync(new ReadinessFrame(readiness));
        }

        await pipes.SendFrameAsync(new ArmResultFrame(errors ?? new Dictionary<string, string>()));
        return request.Roots;
    }

    [Test]
    public async Task Arm_LaunchesPkexecOnce_AndMapsTheHelperArmResult()
    {
        await using var pipes = new HelperPipes();
        var launcher = new RecordingLauncher(pipes);
        await using var source = CreateSource(launcher.Launch);
        var events = new List<string>();
        source.Connecting += () => events.Add("connecting");
        source.Connected += () => events.Add("connected");
        source.JournalWarningDetected += _ => throw new AssertionException("fanotify has no journal warnings.");
        source.CapacityWarningsChanged += () => throw new AssertionException("fanotify has no capacity warnings.");

        var arm = source.ArmAndCatchUpAsync(["/repos", "/missing"], CancellationToken.None);
        var roots = await AnswerArmAsync(pipes, new Dictionary<string, string> { ["/missing"] = "Directory does not exist: /missing" },
            VolumeWatchStatus.CaughtUp("/repos", VolumeBlockOrigin.Unknown),
            VolumeWatchStatus.Excluded("/missing", VolumeBlockOrigin.Unknown, "Directory does not exist: /missing"));
        var result = await arm;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(launcher.Starts, Has.Count.EqualTo(1));
            Assert.That(launcher.Starts[0].FileName, Is.EqualTo("pkexec"));
            Assert.That(launcher.Starts[0].ArgumentList, Is.EqualTo(["--disable-internal-agent", "/opt/git-wizard/GitWizardUI", LinuxWatchHelperHost.Flag]));
            Assert.That(launcher.Starts[0].RedirectStandardInput && launcher.Starts[0].RedirectStandardOutput &&
                        launcher.Starts[0].RedirectStandardError, Is.True);
            Assert.That(roots, Is.EqualTo(["/repos", "/missing"]));
            Assert.That(result.Errors, Is.EqualTo(new Dictionary<string, string> { ["/missing"] = "Directory does not exist: /missing" }));
            Assert.That(events, Is.EqualTo(["connecting", "connected"]));
            Assert.That(source.Mode, Is.EqualTo(WatchReadinessMode.FilesystemMarks));
            Assert.That(source.Readiness.CaughtUpVolumes, Is.EqualTo(["/repos"]));
            Assert.That(source.Readiness.ExcludedVolumes.Select(volume => volume.Volume), Is.EqualTo(["/missing"]));
        }
    }

    [Test]
    public async Task Arm_WithoutAbsoluteRoots_RaisesNoPrompt()
    {
        var launches = 0;
        await using var source = CreateSource(_ =>
        {
            launches++;
            throw new AssertionException("Nothing to watch must not launch pkexec.");
        });

        var result = await source.ArmAndCatchUpAsync(["relative/path", " "], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(launches, Is.Zero);
            Assert.That(result.Errors.Values, Is.All.EqualTo(ElevatedHelperVolumeChangeSource.RelativeRootMessage));
            Assert.That(result.Errors.Keys, Is.EquivalentTo(["relative/path", " "]));
        }
    }

    [Test]
    public async Task Arm_WithOnlyConclusivelyMissingRoots_RaisesNoPrompt()
    {
        using var parent = new TempDirectory("gw-helper-missing-");
        var missing = Path.Combine(parent.Path, "absent");
        var file = Path.Combine(parent.Path, "file");
        await File.WriteAllTextAsync(file, "not a directory");
        await using var source = new ElevatedHelperVolumeChangeSource(
            LinuxWatchHelperLaunch.CreatePkexecStartInfo("/opt/git-wizard/GitWizardUI"),
            _ => throw new AssertionException("A watch that cannot start must not prompt."), new FakeTimeProvider(),
            TestTimeouts.ShortHangGuard);

        var result = await source.ArmAndCatchUpAsync([missing, file], CancellationToken.None);

        Assert.That(result.Errors, Is.EqualTo(new Dictionary<string, string>
        {
            [missing] = $"Directory does not exist: {missing}",
            [file] = $"Directory does not exist: {file}"
        }));
    }

    [TestCase(126, ElevatedHelperVolumeChangeSource.AuthenticationCancelledMessage)]
    [TestCase(127, "Live stays off. The dialog may have been cancelled, authorization may have failed, or no polkit authentication agent may be available.")]
    [TestCase(1, "The elevated Live helper ended before it started (exit code 1).")]
    public async Task PkexecEndsBeforeTheHelperStarts_ReportsItInWords(int exitCode, string expected)
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var deaths = new DeathLog();
        source.SourceDied += deaths.Record;

        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await pipes.ExitAsync(exitCode);
        var result = await arm;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Errors, Is.EqualTo(new Dictionary<string, string> { ["/repos"] = expected }));
            Assert.That(source.Readiness.ExcludedVolumes.Single().ExclusionReason, Is.EqualTo(expected));
            Assert.That(deaths, Is.EqualTo([expected]));
        }
    }

    [Test]
    [Platform("Linux")]
    public async Task PkexecEndsBeforeTheHelperStarts_KeepsAnErrorForRootsThatDifferOnlyInCase()
    {
        using var parent = new TempDirectory("gw-helper-case-");
        var upper = Path.Combine(parent.Path, "Repos");
        var lower = Path.Combine(parent.Path, "repos");
        Directory.CreateDirectory(upper);
        Directory.CreateDirectory(lower);
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);

        var arm = source.ArmAndCatchUpAsync([upper, lower], CancellationToken.None);
        await pipes.ExitAsync(126);
        var result = await arm;

        Assert.That(result.Errors, Is.EqualTo(new Dictionary<string, string>
        {
            [upper] = ElevatedHelperVolumeChangeSource.AuthenticationCancelledMessage,
            [lower] = ElevatedHelperVolumeChangeSource.AuthenticationCancelledMessage
        }));
    }

    [Test]
    [Platform("Linux")]
    public async Task HelperReadiness_ForRootsThatDifferOnlyInCase_KeepsTheHealthyRootBesideALocalExclusion()
    {
        using var parent = new TempDirectory("gw-helper-case-");
        var upper = Path.Combine(parent.Path, "Repos");
        var lower = Path.Combine(parent.Path, "repos");
        Directory.CreateDirectory(upper);
        Directory.CreateDirectory(lower);
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);

        var volumesApplied = ReadinessWithVolumeCount(source, 3);
        var arm = source.ArmAndCatchUpAsync([upper, lower, "relative/root"], CancellationToken.None);
        await AnswerArmAsync(pipes, new Dictionary<string, string> { [lower] = "mark failed" },
            VolumeWatchStatus.CaughtUp(upper, VolumeBlockOrigin.Unknown),
            VolumeWatchStatus.Excluded(lower, VolumeBlockOrigin.Unknown, "mark failed"));
        await arm;
        await volumesApplied;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.Readiness.CaughtUpVolumes, Is.EqualTo([upper]));
            Assert.That(source.Readiness.ExcludedVolumes.Select(volume => volume.Volume), Is.EquivalentTo([lower, "relative/root"]));
            Assert.That(source.Readiness.IsSettled, Is.True);
        }
    }

    [Test]
    public async Task HelperReadiness_WithManyStatuses_IsAppliedOnceWithEachExactRootSorted()
    {
        const string upper = "/x/Repos";
        const string lower = "/x/repos";
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var snapshots = new List<VolumeReadinessSnapshot>();
        source.ReadinessChanged += snapshots.Add;
        var volumesApplied = ReadinessWithVolumeCount(source, 5);

        var arm = source.ArmAndCatchUpAsync([upper, lower, "/b/two", "/a/one", "relative/root"], CancellationToken.None);
        await AnswerArmAsync(pipes, null,
            VolumeWatchStatus.CaughtUp(upper, VolumeBlockOrigin.Unknown),
            VolumeWatchStatus.Excluded(lower, VolumeBlockOrigin.Unknown, "mark failed"),
            VolumeWatchStatus.CaughtUp("/b/two", VolumeBlockOrigin.Unknown),
            VolumeWatchStatus.CaughtUp("/a/one", VolumeBlockOrigin.Unknown));
        await arm;
        await volumesApplied;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.Readiness.Volumes.Select(volume => volume.Volume),
                Is.EqualTo(["/a/one", "/b/two", upper, lower, "relative/root"]));
            Assert.That(snapshots[^1].Volumes, Is.EqualTo(source.Readiness.Volumes));
            Assert.That(source.Readiness.ExcludedVolumes.Select(volume => volume.Volume), Is.EquivalentTo([lower, "relative/root"]));
        }
    }

    [Test]
    public async Task LocalAndLaunchExclusions_OverManyRoots_RaiseOneReadinessEventEach()
    {
        await using var source = CreateSource(_ => throw new Win32Exception(2));
        var snapshots = new List<VolumeReadinessSnapshot>();
        source.ReadinessChanged += snapshots.Add;

        await source.ArmAndCatchUpAsync(["relative/a", "relative/b", "/x/Repos", "/x/repos", "/y/other"], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshots, Has.Count.EqualTo(2), "One event for the local exclusions and one for the launch failure.");
            Assert.That(snapshots[0].Volumes.Select(volume => volume.Volume), Is.EquivalentTo(["relative/a", "relative/b"]));
            Assert.That(snapshots[1].Volumes, Has.Count.EqualTo(5));
            Assert.That(snapshots[1].ExcludedVolumes, Has.Count.EqualTo(5));
        }
    }

    [Test]
    public async Task HelperDeath_OverManyRoots_RaisesOneReadinessEventWithEveryRootExcluded()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var deaths = new DeathLog();
        source.SourceDied += deaths.Record;
        var arm = source.ArmAndCatchUpAsync(["/x/Repos", "/x/repos", "/y/other"], CancellationToken.None);
        await AnswerArmAsync(pipes, readiness:
        [
            VolumeWatchStatus.CaughtUp("/x/Repos", VolumeBlockOrigin.Unknown),
            VolumeWatchStatus.CaughtUp("/x/repos", VolumeBlockOrigin.Unknown),
            VolumeWatchStatus.CaughtUp("/y/other", VolumeBlockOrigin.Unknown)
        ]);
        await arm;
        var snapshots = new List<VolumeReadinessSnapshot>();
        source.ReadinessChanged += snapshots.Add;

        await pipes.SendFrameAsync(new DiedFrame("fanotify poll failed."));
        await pipes.ExitAsync(LinuxWatchHelperExitCodes.SourceEnded);
        await deaths.Died;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshots, Has.Count.EqualTo(1));
            Assert.That(snapshots[0].Volumes.Select(volume => (volume.Volume, volume.State, volume.ExclusionReason)), Is.EquivalentTo(
            [
                ("/x/Repos", VolumeWatchState.Excluded, "fanotify poll failed."),
                ("/x/repos", VolumeWatchState.Excluded, "fanotify poll failed."),
                ("/y/other", VolumeWatchState.Excluded, "fanotify poll failed.")
            ]));
        }
    }

    // Completes when the source publishes a readiness snapshot holding the given number of volumes.
    static Task ReadinessWithVolumeCount(ElevatedHelperVolumeChangeSource source, int count)
    {
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ReadinessChanged += snapshot =>
        {
            if (snapshot.Volumes.Count == count)
            {
                applied.TrySetResult();
            }
        };
        return applied.Task;
    }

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

    static readonly string[] DeathRoots = ["/x/Repos", "/x/repos", "/y/other"];

    // Arms DeathRoots with /x/repos excluded at startup, as the helper's settled arm readiness reports it.
    static async Task<ElevatedHelperVolumeChangeSource> ArmWithOneRootExcludedAsync(HelperPipes pipes, DeathLog deaths)
    {
        var source = CreateSource(new RecordingLauncher(pipes).Launch);
        source.SourceDied += deaths.Record;
        var arm = source.ArmAndCatchUpAsync(DeathRoots, CancellationToken.None);
        await AnswerArmAsync(pipes, new Dictionary<string, string> { ["/x/repos"] = "mark failed at startup" }, readiness:
        [
            VolumeWatchStatus.CaughtUp("/x/Repos", VolumeBlockOrigin.Unknown),
            VolumeWatchStatus.Excluded("/x/repos", VolumeBlockOrigin.Unknown, "mark failed at startup"),
            VolumeWatchStatus.CaughtUp("/y/other", VolumeBlockOrigin.Unknown)
        ]);
        await arm;
        return source;
    }

    [Test]
    public async Task HelperTerminalReadinessThenDied_KeepsAnEarlierExclusionAndRaisesOneReadinessEvent()
    {
        await using var pipes = new HelperPipes();
        var deaths = new DeathLog();
        await using var source = await ArmWithOneRootExcludedAsync(pipes, deaths);
        var snapshots = new List<VolumeReadinessSnapshot>();
        source.ReadinessChanged += snapshots.Add;

        // The host sends its whole snapshot: the root excluded at arming keeps its reason beside the watched roots.
        await pipes.SendFrameAsync(new ReadinessFrame(
        [
            VolumeWatchStatus.Excluded("/x/Repos", VolumeBlockOrigin.Unknown, "fanotify poll failed."),
            VolumeWatchStatus.Excluded("/x/repos", VolumeBlockOrigin.Unknown, "mark failed at startup"),
            VolumeWatchStatus.Excluded("/y/other", VolumeBlockOrigin.Unknown, "fanotify poll failed.")
        ]));
        await pipes.SendFrameAsync(new DiedFrame("fanotify poll failed."));
        await pipes.ExitAsync(LinuxWatchHelperExitCodes.SourceEnded);
        await deaths.Died;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshots, Has.Count.EqualTo(1));
            Assert.That(source.Readiness.Volumes.Select(volume => (volume.Volume, volume.State, volume.ExclusionReason)), Is.EquivalentTo(
            [
                ("/x/Repos", VolumeWatchState.Excluded, "fanotify poll failed."),
                ("/x/repos", VolumeWatchState.Excluded, "mark failed at startup"),
                ("/y/other", VolumeWatchState.Excluded, "fanotify poll failed.")
            ]));
            Assert.That(deaths, Is.EqualTo(["fanotify poll failed."]));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task HelperDeathWithoutTerminalReadiness_ExcludesOnlyTheActiveRootsInOneReadinessEvent(bool diedFrame)
    {
        await using var pipes = new HelperPipes();
        var deaths = new DeathLog();
        await using var source = await ArmWithOneRootExcludedAsync(pipes, deaths);
        var snapshots = new List<VolumeReadinessSnapshot>();
        source.ReadinessChanged += snapshots.Add;

        if (diedFrame)
        {
            await pipes.SendFrameAsync(new DiedFrame("fanotify poll failed."));
        }

        await pipes.ExitAsync(diedFrame ? LinuxWatchHelperExitCodes.SourceEnded : 0);
        await deaths.Died;
        var reason = deaths.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshots, Has.Count.EqualTo(1));
            Assert.That(source.Readiness.Volumes.Select(volume => (volume.Volume, volume.State, volume.ExclusionReason)), Is.EquivalentTo(
            [
                ("/x/Repos", VolumeWatchState.Excluded, reason),
                ("/x/repos", VolumeWatchState.Excluded, "mark failed at startup"),
                ("/y/other", VolumeWatchState.Excluded, reason)
            ]));
        }
    }

    // The watch service detaches its death handler when enumeration ends, so the death must be
    // published before the batch stream is allowed to complete. A readiness subscriber that blocks
    // holds the death mid-publication, which makes the interleaving observable without timing.
    [TestCase(true)]
    [TestCase(false)]
    public async Task HelperDeath_IsPublishedBeforeTheBatchStreamEnds(bool diedFrame)
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes, readiness: VolumeWatchStatus.CaughtUp("/repos", VolumeBlockOrigin.Unknown));
        await arm;
        var sequence = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ReadinessChanged += _ =>
        {
            entered.TrySetResult();
            hold.Task.Wait();
            sequence.Enqueue("readiness");
        };
        source.SourceDied += reason => sequence.Enqueue($"died: {reason}");
        await using var enumerator = source.WatchAsync(CancellationToken.None).GetAsyncEnumerator();
        var pending = enumerator.MoveNextAsync().AsTask();
        var streamEnded = pending.ContinueWith(_ => sequence.Enqueue("stream ended"), TaskScheduler.Default);
        Assert.That(await pipes.ReadRequestAsync(), Is.TypeOf<WatchRequestFrame>());

        try
        {
            if (diedFrame)
            {
                await pipes.SendFrameAsync(new DiedFrame("fanotify poll failed."));
            }

            await pipes.ExitAsync(diedFrame ? LinuxWatchHelperExitCodes.SourceEnded : 0);
            await entered.Task;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pending.IsCompleted, Is.False, "The batch stream must not end while the death is still being published.");
                Assert.That(sequence, Is.Empty);
            }
        }
        finally
        {
            hold.TrySetResult();
        }

        Assert.That(await pending, Is.False);
        await streamEnded;
        var expectedReason = diedFrame ? "fanotify poll failed." : "The elevated Live helper ended unexpectedly (exit code 0).";
        Assert.That(sequence, Is.EqualTo(["readiness", $"died: {expectedReason}", "stream ended"]));
    }

    [TestCase(2, ElevatedHelperVolumeChangeSource.PkexecMissingMessage)]
    [TestCase(13, ElevatedHelperVolumeChangeSource.LaunchFailedMessage)]
    public async Task PkexecCannotStart_ReportsItInWords(int errorNumber, string expected)
    {
        await using var source = CreateSource(_ => throw new Win32Exception(errorNumber));

        var result = await source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);

        Assert.That(result.Errors, Is.EqualTo(new Dictionary<string, string> { ["/repos"] = expected }));
    }

    [Test]
    public async Task UnknownExecutable_ReportsItInWords()
    {
        await using var source = new ElevatedHelperVolumeChangeSource(LinuxWatchHelperLaunch.CreatePkexecStartInfo(null),
            _ => throw new AssertionException("No executable means no launch."), new FakeTimeProvider(), TestTimeouts.ShortHangGuard,
            _ => false);

        var result = await source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);

        Assert.That(result.Errors["/repos"], Is.EqualTo(ElevatedHelperVolumeChangeSource.UnknownExecutableMessage));
    }

    [Test]
    public async Task RejectedArm_DoesNotHang()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);

        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));
        await pipes.ReadRequestAsync();
        await pipes.SendFrameAsync(new ErrorFrame("Rejected request: no."));
        var result = await arm;

        Assert.That(result.Errors["/repos"], Is.EqualTo(ElevatedHelperVolumeChangeSource.RejectedRequestMessage));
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
    public async Task HelperDeath_RaisesSourceDiedOnce_AndReplaysItToLateSubscribers()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var deaths = new DeathLog();
        source.SourceDied += deaths.Record;
        var detached = new List<string>();
        source.SourceDied += detached.Add;
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes, readiness: VolumeWatchStatus.CaughtUp("/repos", VolumeBlockOrigin.Unknown));
        await arm;

        source.SourceDied -= detached.Add;
        await pipes.SendFrameAsync(new DiedFrame("fanotify event queue overflowed."));
        await pipes.ExitAsync(LinuxWatchHelperExitCodes.SourceEnded);
        await deaths.Died;
        var late = new List<string>();
        source.SourceDied += late.Add;
        var batches = new List<VolumeChangeBatch>();
        await foreach (var batch in source.WatchAsync(CancellationToken.None))
        {
            batches.Add(batch);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deaths, Is.EqualTo(["fanotify event queue overflowed."]));
            Assert.That(detached, Is.Empty);
            Assert.That(late, Is.EqualTo(["fanotify event queue overflowed."]));
            Assert.That(batches, Is.Empty, "A dead helper's watch ends instead of hanging.");
            Assert.That(source.Readiness.ExcludedVolumes.Single().ExclusionReason, Is.EqualTo("fanotify event queue overflowed."));
        }
    }

    [Test]
    public async Task OutputEndAfterHello_IsAnUnexpectedEnd()
    {
        await using var pipes = new HelperPipes();
        await using var source = CreateSource(new RecordingLauncher(pipes).Launch);
        var deaths = new DeathLog();
        source.SourceDied += deaths.Record;
        var arm = source.ArmAndCatchUpAsync(["/repos"], CancellationToken.None);
        await AnswerArmAsync(pipes);
        await arm;

        await pipes.ExitAsync(0);
        await deaths.Died;

        Assert.That(deaths, Is.EqualTo(["The elevated Live helper ended unexpectedly (exit code 0)."]));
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
