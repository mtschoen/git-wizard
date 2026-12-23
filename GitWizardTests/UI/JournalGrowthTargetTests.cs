using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.UI;

// Growth targets: missing sizes, the recommended maximum, shortfalls and requeries, split from
// JournalSettingsIntegrationTests to keep each fixture under 500 lines.
[NonParallelizable]
public class JournalGrowthTargetTests : JournalSettingsFixture
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task EnlargeWithoutValidTargetReportsReason(bool missingSize)
    {
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource();
        _source.CheckpointLosses.Clear();
        _source.CheckpointLosses.Add(SyntheticNotifications.CreateJournalCheckpointLoss('C', JournalCheckpointLossCause.CheckpointTrimmed, JournalCheckpointLossDetection.RootOpening, new UsnJournalSettings { MaximumSize = 32L * 1024 * 1024, AllocationDelta = missingSize ? 8 * 1024 * 1024 : 0 }) with { BytesBehind = 32L * 1024 * 1024, SizeThatWouldHaveRetained = missingSize ? null : 64L * 1024 * 1024 });
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();
        var warning = _settings.JournalWarnings[0];
        Assert.That(warning.HasGrowAction, Is.False);
        await _settings.EnlargeJournalAsync(warning);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.Zero);
            Assert.That(warning.StatusMessage, Does.Contain(missingSize ? "too large to represent" : "valid growth target"));
        }
    }

    [Test]
    public async Task SuggestedSizeAtOrBelowCurrentMaximumOffersNoGrowAction()
    {
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource();
        _source.CheckpointLosses.Clear();
        _source.CheckpointLosses.Add(FakeJournalSettingsSource.TrimmedLoss('C', 128L * 1024 * 1024, 128L * 1024 * 1024));
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();
        Assert.That(_settings.JournalWarnings, Has.Count.EqualTo(1));
        Assert.That(_settings.JournalWarnings[0].HasGrowAction, Is.False);
        await _settings.EnlargeJournalAsync(_settings.JournalWarnings[0]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.Zero);
            Assert.That(_settings.JournalWarnings[0].StatusMessage, Does.Contain("already at least as large"));
        }
    }

    [Test]
    public async Task EnlargeAboveMaximumRecommendedClampsByDefaultAndAllowsOverride()
    {
        const long eightGigabytes = 8L * 1024 * 1024 * 1024;
        const long tenGigabytes = 10L * 1024 * 1024 * 1024;
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource();
        _source.CheckpointLosses.Clear();
        _source.CheckpointLosses.Add(FakeJournalSettingsSource.TrimmedLoss('C', 32L * 1024 * 1024, tenGigabytes));
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();

        var warning = _settings.JournalWarnings.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning.HasGrowAction, Is.True);
            Assert.That(warning.CanGrowAboveMaximumRecommended, Is.True);
            Assert.That(warning.Warning.Message, Does.Contain("at least 10 GB")
                .And.Contain("recommended maximum is 8 GB")
                .And.Contain("Enlarge clamps to 8 GB unless overridden"));
        }

        await _settings.EnlargeJournalAsync(warning);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.EqualTo(1));
            Assert.That(_source.LastAllowAboveMaximumRecommendedSize, Is.False);
            Assert.That(_source.Settings['C'].MaximumSize, Is.EqualTo(eightGigabytes));
            Assert.That(warning.StatusMessage, Does.Contain($"After: {eightGigabytes:N0} bytes (8 GB)")
                .And.Contain($"Needed: {tenGigabytes:N0} bytes (10 GB)")
                .And.Contain($"Recommended maximum: {eightGigabytes:N0} bytes (8 GB)")
                .And.Contain("Clamped to the recommended maximum."));
            Assert.That(_settings.JournalWarnings, Does.Contain(warning));
            Assert.That(warning.HasGrowAction, Is.False);
            Assert.That(warning.CanGrowAboveMaximumRecommended, Is.True);
            Assert.That(warning.Warning.Loss.JournalSettings.MaximumSize, Is.EqualTo(32L * 1024 * 1024));
            Assert.That(warning.Warning.Message, Does.Contain("it was 32 MB when this was detected")
                .And.Contain("at least 10 GB")
                .And.Contain("recommended maximum is 8 GB")
                .And.Contain("applied 8 GB"));
        }

        await _settings.EnlargeJournalAsync(warning);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.EqualTo(1));
            Assert.That(warning.StatusMessage, Does.Not.StartWith("Failed:")
                .And.Contain($"Before: {eightGigabytes:N0} bytes (8 GB)")
                .And.Contain($"After: {eightGigabytes:N0} bytes (8 GB)")
                .And.Contain("Journal was already at or above the target size."));
        }

        await _settings.EnlargeJournalAsync(warning, allowAboveMaximumRecommendedSize: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.EqualTo(2));
            Assert.That(_source.LastAllowAboveMaximumRecommendedSize, Is.True);
            Assert.That(warning.StatusMessage, Does.Contain($"Before: {eightGigabytes:N0} bytes (8 GB)")
                .And.Contain($"Needed: {tenGigabytes:N0} bytes (10 GB)")
                .And.Contain($"Recommended maximum: {eightGigabytes:N0} bytes (8 GB)")
                .And.Contain("Enlarged above the recommended maximum by override."));
            Assert.That(_settings.JournalWarnings, Is.EqualTo([warning]));
            Assert.That(warning.IsResolved, Is.True);
        }
    }

    [Test]
    public async Task EnlargeWhenBrokerReportsAlreadyAtOrAboveTargetFormatsOutcome()
    {
        _source.ForcedGrowthOutcome = UsnJournalGrowthOutcome.AlreadyAtOrAboveTarget;
        var warning = _settings.JournalWarnings[0];

        await _settings.EnlargeJournalAsync(warning);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.EqualTo(1));
            Assert.That(warning.StatusMessage, Does.Contain("Before: 33,554,432 bytes (32 MB)")
                .And.Contain("After: 33,554,432 bytes (32 MB)")
                .And.Contain("Needed: 136,314,880 bytes (130 MB)")
                .And.Contain("Recommended maximum: 8,589,934,592 bytes (8 GB)")
                .And.Contain("Journal was already at or above the target size."));
        }
    }

    [Test]
    public async Task FailedRecommendedMaximumQueryLeavesCapNullAndGrowRequeries()
    {
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource
        {
            QueryMaximumRecommendedSizeFailure = new IOException("volume cap unavailable"),
            QueryMaximumRecommendedSizeFailureDrive = 'C'
        };
        var previousLogger = GitWizardLog.LogMethod;
        var messages = new List<string?>();
        GitWizardLog.LogMethod = messages.Add;
        try
        {
            _running = _main.LiveWatch.ToggleLiveAsync();
            await _source.Started;
            await DrainWithEnrichmentAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(messages, Has.Some.Contains("volume cap unavailable"));
                Assert.That(_settings.JournalWarnings.Select(row => row.DriveLetter), Is.EqualTo(["C", "D"]));
                Assert.That(_settings.JournalWarnings[0].Warning.MaximumRecommendedSize, Is.Null);
                Assert.That(_settings.JournalWarnings[0].HasGrowAction, Is.True);
                Assert.That(_settings.JournalWarnings[0].CanGrowAboveMaximumRecommended, Is.False);
                Assert.That(_settings.JournalWarnings[0].Warning.Message, Does.Not.Contain("recommended maximum"));
                Assert.That(_settings.JournalWarnings[1].Warning.MaximumRecommendedSize, Is.EqualTo(FakeJournalSettingsSource.DefaultMaximumRecommendedSize));
            }

            messages.Clear();
            var updatedLoss = FakeJournalSettingsSource.TrimmedLoss('C', 32L * 1024 * 1024, 160L * 1024 * 1024,
                detectedDuring: JournalCheckpointLossDetection.LiveWatch);
            _source.RaiseJournalWarning(new JournalWarning
            {
                DriveLetter = "C",
                VolumeSerial = 'C',
                Loss = updatedLoss,
                WatchState = WatchState.CaughtUp
            });
            await DrainWithEnrichmentAsync();

            var warning = _settings.JournalWarnings[0];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(messages, Has.Some.Contains("volume cap unavailable"));
                Assert.That(_settings.JournalWarnings.Select(row => row.DriveLetter), Is.EqualTo(["C", "D"]));
                Assert.That(warning.Warning.MaximumRecommendedSize, Is.Null);
                Assert.That(warning.Warning.Message, Does.Contain("160 MB").And.Not.Contain("recommended maximum"));
                Assert.That(_settings.JournalWarnings[1].Warning.MaximumRecommendedSize, Is.EqualTo(FakeJournalSettingsSource.DefaultMaximumRecommendedSize));
            }

            messages.Clear();
            await _settings.EnlargeJournalAsync(warning);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_source.GrowCalls, Is.Zero);
                Assert.That(messages, Has.Some.Contains("volume cap unavailable"));
                Assert.That(warning.StatusMessage, Is.EqualTo("Failed: Could not enlarge the change journal on C:. Check the log for details."));
                Assert.That(warning.StatusMessage, Does.Not.Contain("volume cap unavailable"));
            }

            _source.QueryMaximumRecommendedSizeFailure = null;
            await _settings.EnlargeJournalAsync(warning);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_source.GrowCalls, Is.EqualTo(1));
                Assert.That(warning.StatusMessage, Does.Contain("Enlarged to the needed size."));
            }
        }
        finally
        {
            GitWizardLog.LogMethod = previousLogger;
        }
    }

    [Test]
    public async Task ScanWarningsRebuildAfterGrowPreservesCurrentSizeAndDoesNotResurrectEnlarge()
    {
        const long eightGigabytes = 8L * 1024 * 1024 * 1024;
        const long tenGigabytes = 10L * 1024 * 1024 * 1024;
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource();
        _source.CheckpointLosses.Clear();
        var cLoss = FakeJournalSettingsSource.TrimmedLoss('C', 32L * 1024 * 1024, tenGigabytes,
            detectedDuring: JournalCheckpointLossDetection.LiveWatch);
        var dLoss = FakeJournalSettingsSource.TrimmedLoss('D', 64L * 1024 * 1024, 200L * 1024 * 1024,
            detectedDuring: JournalCheckpointLossDetection.LiveWatch);
        _source.CheckpointLosses.Add(cLoss);
        _source.CheckpointLosses.Add(dLoss);
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();

        await _settings.EnlargeJournalAsync(_settings.JournalWarnings.Single(row => row.DriveLetter == "C"));
        await _settings.EnlargeJournalAsync(_settings.JournalWarnings.Single(row => row.DriveLetter == "D"));

        _source.RaiseJournalWarning(new JournalWarning
        {
            DriveLetter = "C",
            VolumeSerial = 'C',
            Loss = cLoss,
            WatchState = WatchState.CaughtUp
        });
        await DrainWithEnrichmentAsync();

        var rebuiltC = _settings.JournalWarnings.Single(row => row.DriveLetter == "C");
        var rebuiltD = _settings.JournalWarnings.Single(row => row.DriveLetter == "D");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rebuiltC.HasGrowAction, Is.False);
            Assert.That(rebuiltC.CanGrowAboveMaximumRecommended, Is.True);
            Assert.That(rebuiltC.GrowUnavailableReason, Does.Contain("recommended maximum of 8 GB").And.Contain("needed 10 GB"));
            Assert.That(rebuiltC.Warning.Message, Does.Contain("it was 32 MB when this was detected")
                .And.Contain($"applied {ByteSizeFormatter.Format(eightGigabytes)}"));
            Assert.That(rebuiltD.HasGrowAction, Is.False);
            Assert.That(rebuiltD.CanGrowAboveMaximumRecommended, Is.False);
            Assert.That(rebuiltD.IsResolved, Is.True);
        }
    }

    [Test]
    public async Task EnlargeWhenWindowsKeepsJournalUnchangedReportsKeptSizeAndDisablesRetry()
    {
        const long currentSize = 32L * 1024 * 1024;
        const long neededSize = 130L * 1024 * 1024;
        _source.ReadBackMaximumSize = currentSize;
        var warning = _settings.JournalWarnings[0];

        await _settings.EnlargeJournalAsync(warning);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.EqualTo(1));
            Assert.That(_source.Settings['C'].MaximumSize, Is.EqualTo(currentSize));
            Assert.That(warning.StatusMessage, Is.EqualTo(
                $"Before: {currentSize:N0} bytes (32 MB). " +
                $"After: {currentSize:N0} bytes (32 MB). " +
                $"Needed: {neededSize:N0} bytes (130 MB). " +
                $"Recommended maximum: {FakeJournalSettingsSource.DefaultMaximumRecommendedSize:N0} bytes (8 GB). " +
                $"Windows accepted the request but kept the journal at {currentSize:N0} bytes (32 MB)."));
            Assert.That(warning.StatusMessage, Does.Not.Contain("Enlarged").And.Not.Contain("applied"));
            Assert.That(_settings.JournalWarnings, Does.Contain(warning));
            Assert.That(warning.HasGrowAction, Is.False);
            Assert.That(warning.CanGrowAboveMaximumRecommended, Is.False);
            Assert.That(warning.GrowUnavailableReason, Is.EqualTo("Windows accepted the request but kept the journal at 32 MB."));
            Assert.That(warning.Warning.Message, Does.Not.Contain("applied"));
        }

        await _settings.EnlargeJournalAsync(warning);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.EqualTo(1));
            Assert.That(warning.StatusMessage, Is.EqualTo("Failed: Windows accepted the request but kept the journal at 32 MB."));
        }
    }

    // The needed size is not a whole MiB, so MFTLib asks Windows for 205 MiB and reports anything less as a shortfall.
    [TestCase(214_433_792L, false)]
    [TestCase(214_700_032L, true)]
    public async Task EnlargeShortfallResolvesOnlyWhenTheKeptSizeReachesTheNeededSize(long keptBytes, bool resolved)
    {
        const long neededBytes = 214_643_302L;
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource
        {
            ReadBackMaximumSize = keptBytes
        };
        _source.CheckpointLosses.Clear();
        _source.CheckpointLosses.Add(FakeJournalSettingsSource.TrimmedLoss('C', 32L * 1024 * 1024, neededBytes));
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();

        var warning = _settings.JournalWarnings.Single();
        await _settings.EnlargeJournalAsync(warning);

        var keptSize = ByteSizeFormatter.Format(keptBytes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.EqualTo(1));
            Assert.That(warning.StatusMessage, Is.EqualTo(
                $"Before: {32L * 1024 * 1024:N0} bytes (32 MB). " +
                $"After: {keptBytes:N0} bytes ({keptSize}). " +
                $"Needed: {neededBytes:N0} bytes ({ByteSizeFormatter.Format(neededBytes)}). " +
                $"Recommended maximum: {FakeJournalSettingsSource.DefaultMaximumRecommendedSize:N0} bytes (8 GB). " +
                $"Windows grew the journal only to {keptBytes:N0} bytes ({keptSize}), less than the size requested."));
            Assert.That(warning.IsResolved, Is.EqualTo(resolved));
            Assert.That(warning.HasGrowAction, Is.False);
            Assert.That(warning.CanGrowAboveMaximumRecommended, Is.False);
        }

        await _settings.EnlargeJournalAsync(warning);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.EqualTo(1));
            if (!resolved)
            {
                Assert.That(warning.StatusMessage,
                    Is.EqualTo($"Failed: Windows grew the journal only to {keptSize}, less than the size requested."));
            }
        }
    }
}
