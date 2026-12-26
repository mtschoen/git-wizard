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
[Category("OsSpecific")]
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
            OpenWindowsSessionAsync(drives, arguments =>
            {
                launches++;
                return UiBrokerLauncher.LaunchUiBroker(arguments);
            }, progress, cancellationToken));
        var testToken = TestContext.CurrentContext.CancellationToken;
        var arm = await source.ArmAndCatchUpAsync([drive], testToken);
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
            drive[0], new UsnJournalSettings { MaximumSize = requested, AllocationDelta = before.AllocationDelta }, testToken);
        var after = grown.JournalSettings;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(grown.Outcome, Is.EqualTo(UsnJournalGrowthOutcome.GrewAsRequested));
            Assert.That(after.MaximumSize, Is.GreaterThan(before.MaximumSize));
        }
        var queriedAfterGrowth = source.QueryUsnJournalSettings(drive[0]);
        Assert.That(queriedAfterGrowth.MaximumSize, Is.EqualTo(after.MaximumSize));
        var unchanged = await source.GrowUsnJournalAsync(
            drive[0], before, testToken);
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
            session = await OpenWindowsSessionAsync(
                drives, UiBrokerLauncher.LaunchUiBroker, progress, cancellationToken);
            return session;
        });
        var armToken = TestContext.CurrentContext.CancellationToken;

        var armResult = await source.ArmAndCatchUpAsync([drive], armToken);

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
    public async Task WatchAsync_RealBroker_ObservesFileWrittenAfterArmBeforeReading()
    {
        if (!ElevationUtilities.DefaultProvider.IsElevated()) { Assert.Inconclusive("Requires admin"); return; }

        using var tempDir = new TempDirectory("gw-gap-");
        var temporaryPath = Path.Combine(tempDir.Path, "git-wizard-gap.tmp");
        var drive = GetFixtureDrive(temporaryPath);
        var (source, session) = CreateRealBrokerSource();
        await using var _ = source;
        var testToken = TestContext.CurrentContext.CancellationToken;
        var armResult = await source.ArmAndCatchUpAsync([drive], testToken);
        Assert.That(armResult.Errors, Does.Not.ContainKey(drive));

        await using var observation = new OwnWriteObservation(session(), temporaryPath);
        // The armed watch can buffer live changes before the output reader starts.
        await File.WriteAllTextAsync(temporaryPath, "buffered watch test", testToken);
        observation.StartReading(source);
        await observation.WaitForPathAsync(testToken);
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
        var testToken = TestContext.CurrentContext.CancellationToken;
        var armResult = await source.ArmAndCatchUpAsync([drive], testToken);
        Assert.That(armResult.Errors, Does.Not.ContainKey(drive));

        await using var observation = new OwnWriteObservation(session(), temporaryPath);
        // Start draining queued changes before writing the file.
        observation.StartReading(source);
        await File.WriteAllTextAsync(temporaryPath, "watch test", testToken);
        await observation.WaitForPathAsync(testToken);
    }

    // The session is created by the source's own arm, so it is read back through the returned accessor.
    [SupportedOSPlatform("windows")]
    static (IndexVolumeChangeSource Source, Func<GitWizard.MftIndexSession> Session) CreateRealBrokerSource()
    {
        GitWizard.MftIndexSession? opened = null;
        var source = new IndexVolumeChangeSource(async (drives, progress, cancellationToken) =>
        {
            opened = await OpenWindowsSessionAsync(
                drives, UiBrokerLauncher.LaunchUiBroker, progress, cancellationToken);
            return opened;
        });
        return (source, () => opened ?? throw new InvalidOperationException("The broker session was not opened."));
    }

    [SupportedOSPlatform("windows")]
    static Task<GitWizard.MftIndexSession> OpenWindowsSessionAsync(
        IReadOnlyList<string> drives,
        Func<string, bool> brokerLauncher,
        IProgress<IndexScanProgress>? progress,
        CancellationToken cancellationToken) =>
        GitWizard.MftIndexSession.OpenSelectedVolumesAsync(
            drives,
            new BrokerSession(brokerLauncher),
            GitWizard.MftIndexCachePolicy.GetCacheDirectory(GitWizard.LocalFiles.GetLocalFilesPath()),
            progress,
            cancellationToken);

    static string GetFixtureDrive(string fixturePath)
    {
        var root = Path.GetPathRoot(fixturePath)
            ?? throw new InvalidOperationException("Could not determine the fixture drive.");
        return root.TrimEnd(':', '\\', '/').ToUpperInvariant();
    }
}
