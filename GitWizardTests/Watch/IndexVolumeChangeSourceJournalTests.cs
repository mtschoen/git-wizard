using System.Runtime.Versioning;
using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Watch;

// USN journal sizing and checkpoint-loss warnings raised by the source.
[TestFixture]
[NonParallelizable]
public class IndexVolumeChangeSourceJournalTests
{
    [TestCase(true, 1024L, 12288L, 12288L, UsnJournalGrowthOutcome.GrewAboveMaximumRecommendedByOverride)]
    [TestCase(false, 2048L, 4096L, 2048L, UsnJournalGrowthOutcome.Unchanged)]
    [TestCase(false, 1024L, 4096L, 3584L, UsnJournalGrowthOutcome.GrewLessThanRequested)]
    public async Task GrowUsnJournalAsyncLaunchesBrokerOnFirstUseAndForwardsReadBackOutcome(
        bool allowAboveMaximumRecommendedSize,
        long currentMaximumSize,
        long requestedMaximumSize,
        long readBackMaximumSize,
        UsnJournalGrowthOutcome expectedOutcome)
    {
        await using var broker = new BlockBrokerFixture();
        var observedOverride = false;
        broker.GrowUsnJournal = (_, target, allowOverride) =>
        {
            observedOverride = allowOverride;
            return BlockBrokerFixture.SimulateGrow(
                target,
                allowOverride,
                currentMaximumSize: currentMaximumSize,
                maximumRecommendedSize: 8192,
                readBackMaximumSize: readBackMaximumSize);
        };
        // Opening no drives never launches the broker; the grow is the session's first use.
        // The source owns the prepared owner, so it is not using-declared here.
        var owner = await MftIndexSession.OpenAsync([], broker.CreateSession(),
            broker.CacheDirectory, null, CancellationToken.None, configureOptions: broker.ConfigureOptions);
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner), owner);
        Assert.That(broker.ConnectionCount, Is.Zero);
        var growth = await source.GrowUsnJournalAsync('X',
                new UsnJournalSettings { MaximumSize = requestedMaximumSize, AllocationDelta = 512 }, CancellationToken.None,
                allowAboveMaximumRecommendedSize: allowAboveMaximumRecommendedSize);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(growth.Outcome, Is.EqualTo(expectedOutcome));
            Assert.That(growth.RequestedMaximumSize, Is.EqualTo(requestedMaximumSize));
            Assert.That(growth.MaximumRecommendedSize, Is.EqualTo(8192));
            Assert.That(growth.JournalSettings.MaximumSize, Is.EqualTo(readBackMaximumSize));
            Assert.That(growth.JournalSettings.AllocationDelta, Is.EqualTo(512));
            Assert.That(observedOverride, Is.EqualTo(allowAboveMaximumRecommendedSize));
            Assert.That(broker.ConnectionCount, Is.EqualTo(1));
        }
    }

    [Test]
    [Platform("Win")]
    [Category("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task QueryMaximumRecommendedSizeReadsHostVolumeCap()
    {
        await using var source = new IndexVolumeChangeSource((_, _, _) =>
            throw new AssertionException("QueryMaximumRecommendedSize must not require or open a session."));
        var hostDrive = Path.GetPathRoot(TempDirectory.SystemTempPath)![0];

        var recommendedMaximum = source.QueryMaximumRecommendedSize(hostDrive);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recommendedMaximum,
                Is.Positive.And.LessThanOrEqualTo(new DriveInfo(hostDrive.ToString()).TotalSize / 20));
            Assert.That(recommendedMaximum % (1024L * 1024), Is.Zero);
            Assert.That(recommendedMaximum, Is.EqualTo(UsnJournalSettings.QueryMaximumRecommendedSize(hostDrive)));
        }
    }

    [Test]
    public async Task CacheDeclinedDriveSurfacesCheckpointLossHint()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var owner = new MftIndexSession([await files.OpenIndexAsync()], null, ["X"],
new Dictionary<string, string>());
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner), owner);
        var loss = SyntheticNotifications.CreateJournalCheckpointLoss('X', JournalCheckpointLossCause.CheckpointTrimmed, JournalCheckpointLossDetection.RootOpening, new UsnJournalSettings { MaximumSize = 32L * 1024 * 1024, AllocationDelta = 8 * 1024 * 1024 }) with { BytesBehind = 4_000_000, SizeThatWouldHaveRetained = 136L * 1024 * 1024 };
        var declined = RootStatuses.CreateRootStatus('X', RootState.Failed,
            failure: SyntheticNotifications.CreateRootFailure(RootFailureKind.CacheDeclined, "cache declined"));
        var status = declined with { VolumeSerial = 12345u, Watch = declined.Watch with { CheckpointLoss = loss } };
        var errors = new Dictionary<string, string>();
        var warnings = new List<JournalWarning>();

        source.ProcessArmedDrive(status, new GitWizardConfiguration(), errors, warnings, CancellationToken.None);

        Assert.That(errors, Does.ContainKey("X").WithValue("cache declined"));
        var warning = warnings.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning.DriveLetter, Is.EqualTo("X"));
            Assert.That(warning.Loss, Is.SameAs(loss));
            Assert.That(warning.VolumeSerial, Is.EqualTo(12345u));
        }
    }

    [Test]
    public async Task FaultedDriveWithLiveWatchLoss_RaisesJournalWarning()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var owner = new MftIndexSession([await files.OpenIndexAsync()], null, ["X"],
new Dictionary<string, string>());
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner), owner);
        var warnings = new List<JournalWarning>();
        source.JournalWarningDetected += warnings.Add;
        var liveLoss = FakeJournalSettingsSource.TrimmedLoss('X', 32L * 1024 * 1024, 136L * 1024 * 1024,
            detectedDuring: JournalCheckpointLossDetection.LiveWatch);
        var ready = RootStatuses.CreateRootStatus('X', RootState.Ready,
            SyntheticNotifications.CreateRootBlockStatus(BlockOrigin.ProducedByScan, 10, false, FixedTime.Utc),
            watchSupported: true);
        var status = ready with { VolumeSerial = 12345u, Watch = ready.Watch with { FailureMessage = "watch reached a position the journal no longer holds", CheckpointLoss = liveLoss, State = WatchState.Faulted, IsRecoveryStopped = true } };

        source.ProcessFaultedDrive(status, owner, new GitWizardConfiguration());

        var warning = warnings.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning.DriveLetter, Is.EqualTo("X"));
            Assert.That(warning.Loss, Is.SameAs(liveLoss));
            Assert.That(warning.WatchState, Is.EqualTo(WatchState.Faulted));
            Assert.That(warning.IsRecoveryStopped, Is.True);
            Assert.That(warning.VolumeSerial, Is.EqualTo(12345u));
        }

        // A fault the journal did not cause reports nothing: the open's standing report and a
        // missing report both stay out of the event.
        var openLoss = FakeJournalSettingsSource.TrimmedLoss('X', 32L * 1024 * 1024, 136L * 1024 * 1024);
        source.ProcessFaultedDrive(status with { Watch = status.Watch with { CheckpointLoss = openLoss } }, owner, new GitWizardConfiguration());
        source.ProcessFaultedDrive(status with { Watch = status.Watch with { CheckpointLoss = null } }, owner, new GitWizardConfiguration());
        source.ProcessFaultedDrive(status with { VolumeSerial = null, Watch = status.Watch with { CheckpointLoss = liveLoss with { } } }, owner, new GitWizardConfiguration());
        Assert.That(warnings, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task UnrelatedFaultAfterRecoveredLoss_DoesNotRaiseTheReportedLossAgain()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var owner = new MftIndexSession([await files.OpenIndexAsync()], null, ["X"],
new Dictionary<string, string>());
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner), owner);
        var warnings = new List<JournalWarning>();
        source.JournalWarningDetected += warnings.Add;
        var liveLoss = FakeJournalSettingsSource.TrimmedLoss('X', 32L * 1024 * 1024, 136L * 1024 * 1024,
            detectedDuring: JournalCheckpointLossDetection.LiveWatch);
        var recreated = RootStatuses.CreateRootStatus('X', RootState.Ready,
            SyntheticNotifications.CreateRootBlockStatus(BlockOrigin.ProducedByScan, 10, false, FixedTime.Utc),
            watchSupported: true);
        var status = recreated with { VolumeSerial = 12345u, Watch = recreated.Watch with { CheckpointLoss = liveLoss } };

        source.ProcessFaultedDrive(status, owner, new GitWizardConfiguration());
        // The library keeps the report after its recovery rescan, so a later fault of another
        // kind sees the same report; it explained the earlier episode, not this one.
        source.ProcessFaultedDrive(status, owner, new GitWizardConfiguration());
        Assert.That(warnings, Has.Count.EqualTo(1));

        // The recovery then fails for good: the same report, a newer watch state. The published
        // hint is updated in place and the report is still not raised as a new episode.
        var terminal = status with { Watch = status.Watch with { State = WatchState.Faulted, IsRecoveryStopped = true, StateVersion = status.Watch.StateVersion + 1 } };
        source.ProcessFaultedDrive(terminal, owner, new GitWizardConfiguration());
        source.ProcessFaultedDrive(terminal, owner, new GitWizardConfiguration());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warnings, Has.Count.EqualTo(2));
            Assert.That(warnings[^1].Loss, Is.SameAs(liveLoss));
            Assert.That(warnings[^1].IsRecoveryStopped, Is.True);
            Assert.That(warnings[^1].Message, Does.Contain("Automatic recovery stopped"));
        }

        // Two successive journal recreations produce distinct report instances with identical
        // record fields. ProcessFaultedDrive uses object identity to treat the second as a new episode.
        var recreationLoss2 = liveLoss with { };
        Assert.That(recreationLoss2, Is.EqualTo(liveLoss));
        Assert.That(recreationLoss2, Is.Not.SameAs(liveLoss));

        source.ProcessFaultedDrive(status with { Watch = status.Watch with { CheckpointLoss = recreationLoss2 } }, owner, new GitWizardConfiguration());
        source.ProcessFaultedDrive(status with { Watch = status.Watch with { CheckpointLoss = recreationLoss2 } }, owner, new GitWizardConfiguration());
        Assert.That(warnings.Select(warning => warning.Loss),
            Is.EqualTo([liveLoss, liveLoss, recreationLoss2]));
    }
}
