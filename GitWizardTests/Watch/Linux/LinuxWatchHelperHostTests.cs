using System.Runtime.Versioning;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Watch.Linux;

[TestFixture]
[NonParallelizable]
public class LinuxWatchHelperHostTests
{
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
    [Category("OsSpecific")]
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
    [Category("OsSpecific")]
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
    [Category("OsSpecific")]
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
}
