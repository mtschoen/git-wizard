using GitWizardTests.TestSupport;
using MFTLib.Index;

namespace GitWizardTests.UI;

// Superseded, resolved and dismissed warning rows around an enlarge, split from
// JournalSettingsIntegrationTests to keep each fixture under 500 lines.
[NonParallelizable]
public class JournalGrowthRowLifetimeTests : JournalSettingsFixture
{
    [Test]
    public async Task EnlargeRejectsStaleRowWhenControllerScanWarningSerialChangedBeforeUiDrain()
    {
        var staleRow = _settings.JournalWarnings[0];
        _source.RaiseJournalWarning(staleRow.Warning with { VolumeSerial = 999 });

        await _settings.EnlargeJournalAsync(staleRow);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.Zero);
            Assert.That(staleRow.StatusMessage, Does.Contain("re-armed"));
        }
    }

    [TestCase(JournalCheckpointLossCause.JournalRecreated, null)]
    [TestCase(JournalCheckpointLossCause.JournalAdvanced, null)]
    [TestCase(JournalCheckpointLossCause.CheckpointTrimmed, 160L * 1024 * 1024)]
    public async Task EnlargeRejectsSupersededLossOnSameVolumeBeforeUiDrain(
        JournalCheckpointLossCause cause, long? neededSize)
    {
        var staleRow = _settings.JournalWarnings[0];
        var before = _source.Settings['C'];
        var replacement = staleRow.Warning with
        {
            Loss = staleRow.Warning.Loss with { Cause = cause, SizeThatWouldHaveRetained = neededSize }
        };
        _source.RaiseJournalWarning(replacement);
        Assert.That(_main.LiveWatch.Controller!.ScanWarnings.Single(warning => warning.DriveLetter == "C").Loss,
            Is.EqualTo(replacement.Loss));

        await _settings.EnlargeJournalAsync(staleRow);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.Zero);
            Assert.That(_source.Settings['C'], Is.EqualTo(before));
            Assert.That(staleRow.StatusMessage, Does.StartWith("Failed:").And.Contain("Review its current journal warning"));
        }
        await DrainWithEnrichmentAsync();
        Assert.That(_settings.JournalWarnings.Single(row => row.DriveLetter == "C").Warning.Loss,
            Is.EqualTo(replacement.Loss));
    }

    [TestCase(JournalCheckpointLossCause.JournalRecreated, null)]
    [TestCase(JournalCheckpointLossCause.JournalAdvanced, null)]
    [TestCase(JournalCheckpointLossCause.CheckpointTrimmed, 160L * 1024 * 1024)]
    public async Task EnlargeCompletionLeavesSupersededLossOnSameVolumeUntouched(
        JournalCheckpointLossCause cause, long? neededSize)
    {
        var originalRow = _settings.JournalWarnings[0];
        _source.GrowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var growTask = _settings.EnlargeJournalAsync(originalRow);
        await _source.GrowEntered.Task;

        var replacement = originalRow.Warning with
        {
            Loss = originalRow.Warning.Loss with { Cause = cause, SizeThatWouldHaveRetained = neededSize }
        };
        _source.RaiseJournalWarning(replacement);
        await DrainWithEnrichmentAsync();
        var replacementRow = _settings.JournalWarnings.Single(row => row.DriveLetter == "C");
        var replacementWarningBeforeCompletion = replacementRow.Warning;

        _source.GrowRelease.SetResult();
        await growTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_settings.JournalWarnings.Select(row => (row.DriveLetter, row.Warning.Loss.Cause)),
                Is.EqualTo([("C", cause), ("D", JournalCheckpointLossCause.CheckpointTrimmed)]));
            Assert.That(_settings.JournalWarnings.Single(row => row.DriveLetter == "C"), Is.SameAs(replacementRow));
            Assert.That(replacementRow.Warning, Is.EqualTo(replacementWarningBeforeCompletion));
            Assert.That(replacementRow.Warning.LastGrowthOutcome, Is.Null);
            Assert.That(replacementRow.StatusMessage, Is.Empty);
        }
    }

    [Test]
    public async Task ResolvingEnlargeKeepsRowWithFinalStatusAndDisabledGrowActions()
    {
        var warning = _settings.JournalWarnings[0];
        await _settings.EnlargeJournalAsync(warning);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_settings.JournalWarnings, Does.Contain(warning));
            Assert.That(warning.IsResolved, Is.True);
            Assert.That(warning.StatusMessage, Does.StartWith("Before: ").And.EndWith("Enlarged to the needed size."));
            Assert.That(warning.HasGrowAction, Is.False);
            Assert.That(warning.CanGrowAboveMaximumRecommended, Is.False);
            Assert.That(_main.StatusHeader.HeaderText, Does.Contain("journal hints"));
        }
    }

    [Test]
    public async Task ResolvedRowCannotBeGrownAgainAndKeepsItsStatus()
    {
        var warning = _settings.JournalWarnings[0];
        await _settings.EnlargeJournalAsync(warning);
        var finalStatus = warning.StatusMessage;

        await _settings.EnlargeJournalAsync(warning);
        await _settings.EnlargeJournalAsync(warning, allowAboveMaximumRecommendedSize: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.EqualTo(1));
            Assert.That(warning.StatusMessage, Is.EqualTo(finalStatus));
        }
    }

    [Test]
    public async Task DoNotWarnAgainDismissesResolvedRow()
    {
        var warning = _settings.JournalWarnings[0];
        await _settings.EnlargeJournalAsync(warning);
        await _settings.IgnoreJournalWarningAsync(warning);

        Assert.That(_settings.JournalWarnings, Does.Not.Contain(warning));
    }

    [Test]
    public async Task ClosingSettingsClearsResolvedRowsOnly()
    {
        var resolved = _settings.JournalWarnings[0];
        var untouched = _settings.JournalWarnings[1];
        await _settings.EnlargeJournalAsync(resolved);

        _settings.CloseJournalWarnings();
        var reopened = TestViewModels.CreateSettings(liveWatch: _main.LiveWatch, dispatcher: _dispatcher);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_main.LiveWatch.JournalWarnings, Is.EqualTo([untouched]));
            Assert.That(reopened.JournalWarnings, Is.EqualTo([untouched]));
        }
    }

    [Test]
    public async Task ClosingSettingsDuringGrowClearsRowWhenResolutionCompletes()
    {
        var resolved = _settings.JournalWarnings[0];
        var untouched = _settings.JournalWarnings[1];
        _source.GrowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var growTask = _settings.EnlargeJournalAsync(resolved);
        await _source.GrowEntered.Task;

        _settings.CloseJournalWarnings();
        _source.GrowRelease.SetResult();
        await growTask;
        var reopened = TestViewModels.CreateSettings(liveWatch: _main.LiveWatch, dispatcher: _dispatcher);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_main.LiveWatch.JournalWarnings, Is.EqualTo([untouched]));
            Assert.That(reopened.JournalWarnings, Is.EqualTo([untouched]));
        }
    }

    [Test]
    public async Task RebuildingWarningsDuringGrowKeepsVisibleFinalStatus()
    {
        var warning = _settings.JournalWarnings[0];
        _source.GrowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var growTask = _settings.EnlargeJournalAsync(warning);
        await _source.GrowEntered.Task;

        var otherDrive = _settings.JournalWarnings[1];
        _source.RaiseJournalWarning(otherDrive.Warning with
        {
            Loss = otherDrive.Warning.Loss with { SizeThatWouldHaveRetained = 160L * 1024 * 1024 }
        });
        await DrainWithEnrichmentAsync();
        _source.GrowRelease.SetResult();
        await growTask;

        var visible = _settings.JournalWarnings.Single(row => row.DriveLetter == "C");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(visible, Is.SameAs(warning));
            Assert.That(visible.IsResolved, Is.True);
            Assert.That(visible.StatusMessage, Is.EqualTo(
                $"Before: {32L * 1024 * 1024:N0} bytes (32 MB). " +
                $"After: {138L * 1024 * 1024:N0} bytes (138 MB). " +
                $"Needed: {130L * 1024 * 1024:N0} bytes (130 MB). " +
                $"Recommended maximum: {FakeJournalSettingsSource.DefaultMaximumRecommendedSize:N0} bytes (8 GB). " +
                "Enlarged to the needed size."));
            Assert.That(visible.HasGrowAction, Is.False);
            Assert.That(visible.CanGrowAboveMaximumRecommended, Is.False);
        }
    }

    [Test]
    public async Task ClosingSettingsAfterRebuildDuringGrowClearsResolvedRow()
    {
        var warning = _settings.JournalWarnings[0];
        _source.GrowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var growTask = _settings.EnlargeJournalAsync(warning);
        await _source.GrowEntered.Task;

        var otherDrive = _settings.JournalWarnings[1];
        _source.RaiseJournalWarning(otherDrive.Warning with
        {
            Loss = otherDrive.Warning.Loss with { SizeThatWouldHaveRetained = 160L * 1024 * 1024 }
        });
        await DrainWithEnrichmentAsync();
        var unresolved = _settings.JournalWarnings.Single(row => row.DriveLetter == "D");
        _settings.CloseJournalWarnings();
        _source.GrowRelease.SetResult();
        await growTask;
        var reopened = TestViewModels.CreateSettings(liveWatch: _main.LiveWatch, dispatcher: _dispatcher);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_main.LiveWatch.JournalWarnings, Is.EqualTo([unresolved]));
            Assert.That(reopened.JournalWarnings, Is.EqualTo([unresolved]));
            Assert.That(unresolved.IsResolved, Is.False);
        }
    }

    [Test]
    public async Task RebuildingWarningsWhileSettingsStaysOpenKeepsResolvedRow()
    {
        var resolved = _settings.JournalWarnings[0];
        await _settings.EnlargeJournalAsync(resolved);
        var finalStatus = resolved.StatusMessage;

        var otherDrive = _settings.JournalWarnings[1];
        _source.RaiseJournalWarning(otherDrive.Warning with
        {
            Loss = otherDrive.Warning.Loss with { SizeThatWouldHaveRetained = 160L * 1024 * 1024 }
        });
        await DrainWithEnrichmentAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_settings.JournalWarnings.Select(row => row.DriveLetter).ToArray(), Is.EqualTo(["C", "D"]));
            Assert.That(_settings.JournalWarnings[0], Is.SameAs(resolved));
            Assert.That(_settings.JournalWarnings[1], Is.Not.SameAs(otherDrive));
            Assert.That(resolved.StatusMessage, Is.EqualTo(finalStatus));
            Assert.That(resolved.HasGrowAction, Is.False);
        }
    }

    [Test]
    public async Task EnlargeJournalAsync_WhenAlreadyInProgress_ThrowsInvalidOperationException()
    {
        var warning = _settings.JournalWarnings[0].Warning;
        _source.GrowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _main.LiveWatch.EnlargeJournalAsync(warning);
        await _source.GrowEntered.Task;
        try
        {
            Assert.That(
                async () => await _main.LiveWatch.EnlargeJournalAsync(warning),
                Throws.InvalidOperationException.With.Message.Contains("already in progress"));
        }
        finally
        {
            _source.GrowRelease.SetResult();
            await first;
        }
    }

    [Test]
    public async Task EnlargeJournalAsync_WhenControllerReplacedDuringGrow_SkipsRowUpdate()
    {
        var row = _settings.JournalWarnings[0];
        var oldSource = _source;
        oldSource.GrowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var grow = _main.LiveWatch.EnlargeJournalAsync(row.Warning);
        await oldSource.GrowEntered.Task;

        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        _source = new FakeJournalSettingsSource();
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();

        oldSource.GrowRelease.SetResult();
        await grow;
        await oldSource.DisposeAsync();
        _dispatcher.Drain();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.IsResolved, Is.False);
            Assert.That(_main.LiveWatch.JournalWarnings[0].IsResolved, Is.False);
        }
    }

    [Test]
    public async Task SurfaceWarnings_WhenResolvedRowIsNoLongerActive_RetainsResolvedRow()
    {
        var resolved = _settings.JournalWarnings[0];
        await _settings.EnlargeJournalAsync(resolved);

        _source.RaiseJournalWarning(resolved.Warning with { VolumeSerial = 999 });
        await DrainWithEnrichmentAsync();

        Assert.That(_main.LiveWatch.JournalWarnings, Does.Contain(resolved));
    }
}
