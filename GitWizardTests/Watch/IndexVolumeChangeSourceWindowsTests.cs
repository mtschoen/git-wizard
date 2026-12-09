using System.Runtime.Versioning;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib;
using MFTLib.Index;

namespace GitWizardTests.Watch;

// Requires a real elevated broker child process, so it can only run against the live OS -
// gated the same way as MFTLib's/GitWizard's other RequiresAdmin tests (Assert.Inconclusive
// guard first in the body; scripts/run-coverage.ps1 self-elevates to include it). Skipped in
// the non-interactive/CI run via --filter "Category!=RequiresAdmin".
//
// Mutating tests (such as journal enlargement) are marked [Explicit] and require explicit
// attended opt-in via GITWIZARD_TEST_GROW_JOURNAL=1 so that default, CI, and generic elevated
// coverage runs do not mutate persistent volume configuration.
[Category("RequiresAdmin")]
[Platform("Win")]
public class IndexVolumeChangeSourceWindowsTests
{
    [Test]
    [Explicit("Mutates persistent USN journal settings on the host volume; requires explicit selection and opt-in.")]
    [Category("Attended")]
    [SupportedOSPlatform("windows")]
    public async Task GrowJournal_RealBroker_GrowsAndRejectsShrinkOnSameSession()
    {
        if (!ElevationUtilities.DefaultProvider.IsElevated())
        {
            Assert.Inconclusive("Requires admin");
            return;
        }

        if (Environment.GetEnvironmentVariable("GITWIZARD_TEST_GROW_JOURNAL") != "1")
        {
            Assert.Inconclusive("Requires explicit opt-in via GITWIZARD_TEST_GROW_JOURNAL=1 because this test permanently mutates persistent host volume journal configuration.");
            return;
        }

        var drive = GetFixtureDrive(TempDirectory.SystemTempPath);
        var launches = 0;
        await using var source = new IndexVolumeChangeSource((drives, progress, cancellationToken) =>
            GitWizard.MftIndexSession.OpenWindowsAsync(drives, arguments =>
            {
                launches++;
                return UiBrokerLauncher.LaunchUiBroker(arguments);
            }, null, progress, cancellationToken));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var arm = await source.ArmAndCatchUpAsync([drive], cancellation.Token);
        Assert.That(arm.Errors, Does.Not.ContainKey(drive));
        var before = source.QueryUsnJournalSettings(drive[0]);
        Assert.That(before.MaximumSize, Is.Positive);
        var allocationDelta = before.AllocationDelta;
        Assert.That(allocationDelta, Is.Positive);
        if (before.MaximumSize >= 1024L * 1024 * 1024)
        {
            Assert.Inconclusive("Journal maximum is already at or above 1 GB");
            return;
        }

        var requested = checked(before.MaximumSize + before.AllocationDelta);

        var grown = await source.GrowUsnJournalAsync(
            drive[0], new UsnJournalSettings { MaximumSize = requested, AllocationDelta = before.AllocationDelta }, cancellation.Token);
        var after = grown.JournalSettings;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(grown.Outcome, Is.EqualTo(UsnJournalGrowthOutcome.GrewAsRequested));
            Assert.That(after.MaximumSize, Is.GreaterThan(before.MaximumSize));
        }
        var queriedAfterGrowth = source.QueryUsnJournalSettings(drive[0]);
        Assert.That(queriedAfterGrowth.MaximumSize, Is.EqualTo(after.MaximumSize));
        var unchanged = await source.GrowUsnJournalAsync(
            drive[0], before, cancellation.Token);
        Assert.That(unchanged.Outcome, Is.EqualTo(UsnJournalGrowthOutcome.AlreadyAtOrAboveTarget));
        var afterRejectedShrink = source.QueryUsnJournalSettings(drive[0]);
        Assert.That(afterRejectedShrink.MaximumSize, Is.EqualTo(after.MaximumSize));
        var launchCount = launches;
        Assert.That(launchCount, Is.EqualTo(1));
    }

    [Test]
    [SupportedOSPlatform("windows")]
    public async Task ArmAndCatchUpAsync_RealBroker_ReturnsUsableDriveStatus()
    {
        if (!ElevationUtilities.DefaultProvider.IsElevated()) { Assert.Inconclusive("Requires admin"); return; }

        var drive = GetFixtureDrive(TempDirectory.SystemTempPath);
        GitWizard.MftIndexSession? session = null;
        await using var source = new IndexVolumeChangeSource(async (drives, progress, cancellationToken) =>
        {
            session = await GitWizard.MftIndexSession.OpenWindowsAsync(
                drives, UiBrokerLauncher.LaunchUiBroker, null, progress, cancellationToken);
            return session;
        });
        using var armCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        var armResult = await source.ArmAndCatchUpAsync([drive], armCancellation.Token);

        Assert.That(armResult.Errors, Does.Not.ContainKey(drive));
        var capturedSession = session;
        Assert.That(capturedSession, Is.Not.Null);
        var status = capturedSession!.Indices.Select(owned => owned.Status).Single(candidate =>
            candidate.Root.ToString() == drive);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.State, Is.EqualTo(RootState.Ready));
            Assert.That(status.Watch.IsSupported, Is.True);
            Assert.That(status.Block!.LiveRowCount, Is.GreaterThan(0u));
            Assert.That(status.Watch.FailureMessage, Is.Null);
        }
    }

    [Test]
    [SupportedOSPlatform("windows")]
    public async Task WatchAsync_RealBroker_ReplaysFileCreatedBetweenScanAndWatch()
    {
        if (!ElevationUtilities.DefaultProvider.IsElevated()) { Assert.Inconclusive("Requires admin"); return; }

        using var tempDir = new TempDirectory("gw-gap-");
        var temporaryPath = Path.Combine(tempDir.Path, "git-wizard-gap.tmp");
        var drive = GetFixtureDrive(temporaryPath);
        var (source, session) = CreateRealBrokerSource();
        await using var _ = source;
        using var armCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var armResult = await source.ArmAndCatchUpAsync([drive], armCancellation.Token);
        Assert.That(armResult.Errors, Does.Not.ContainKey(drive));

        await using var observation = new OwnWriteObservation(session(), temporaryPath);
        // The output reader has not started, but the underlying watch is already caught up.
        await File.WriteAllTextAsync(temporaryPath, "gap replay test", TestContext.CurrentContext.CancellationToken);

        // The window starts after the write and includes draining any earlier queued changes.
        using var window = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        observation.StartReading(source);
        await observation.WaitForPathAsync(window.Token);
    }

    [Test]
    [SupportedOSPlatform("windows")]
    public async Task WatchAsync_RealBroker_DetectsCreatedFile()
    {
        if (!ElevationUtilities.DefaultProvider.IsElevated()) { Assert.Inconclusive("Requires admin"); return; }

        using var tempDir = new TempDirectory("gw-watch-");
        var temporaryPath = Path.Combine(tempDir.Path, "git-wizard-watch.tmp");
        var drive = GetFixtureDrive(temporaryPath);
        var (source, session) = CreateRealBrokerSource();
        await using var _ = source;
        using var armCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var armResult = await source.ArmAndCatchUpAsync([drive], armCancellation.Token);
        Assert.That(armResult.Errors, Does.Not.ContainKey(drive));

        await using var observation = new OwnWriteObservation(session(), temporaryPath);
        // Reading starts before the write so the volume's backlog drains ahead of it; replay covers
        // pump startup races, and starting observation is not a catch-up fence.
        observation.StartReading(source);
        await File.WriteAllTextAsync(temporaryPath, "watch test", TestContext.CurrentContext.CancellationToken);

        using var window = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await observation.WaitForPathAsync(window.Token);
    }

    // The session is created by the source's own arm, so it is read back through the returned accessor.
    [SupportedOSPlatform("windows")]
    static (IndexVolumeChangeSource Source, Func<GitWizard.MftIndexSession> Session) CreateRealBrokerSource()
    {
        GitWizard.MftIndexSession? opened = null;
        var source = new IndexVolumeChangeSource(async (drives, progress, cancellationToken) =>
        {
            opened = await GitWizard.MftIndexSession.OpenWindowsAsync(
                drives, UiBrokerLauncher.LaunchUiBroker, null, progress, cancellationToken);
            return opened;
        });
        return (source, () => opened ?? throw new InvalidOperationException("The broker session was not opened."));
    }

    static string GetFixtureDrive(string fixturePath)
    {
        var root = Path.GetPathRoot(fixturePath)
            ?? throw new InvalidOperationException("Could not determine the fixture drive.");
        return root.TrimEnd(':', '\\', '/').ToUpperInvariant();
    }
}
