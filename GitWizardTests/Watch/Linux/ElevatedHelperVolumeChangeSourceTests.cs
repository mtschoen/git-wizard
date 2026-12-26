using System.ComponentModel;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests.Watch.Linux;

[TestFixture]
[NonParallelizable]
public class ElevatedHelperVolumeChangeSourceTests : ElevatedHelperSourceFixture
{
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
    [NUnit.Framework.Category("OsSpecific")]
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
    [NUnit.Framework.Category("OsSpecific")]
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
}
