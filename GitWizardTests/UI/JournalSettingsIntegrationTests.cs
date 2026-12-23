using GitWizard;
using GitWizard.CLI;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib.Index;

namespace GitWizardTests.UI;

// Journal hints, enlarge commands, ignore preferences, restarts and CLI hints.
[NonParallelizable]
public class JournalSettingsIntegrationTests : JournalSettingsFixture
{
    [Test]
    public void LiveShowsEachDriveHintWithSuggestedSize()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_main.LiveWatch.JournalWarnings.Select(warning => warning.DriveLetter), Is.EqualTo(["C", "D"]));
            Assert.That(HintText, Does.Contain("Hint on C:").And.Contain("Hint on D:"));
        }
        Assert.That(HintText, Does.Contain("32 MB").And.Contain("64 MB")
            .And.Contain("130 MB").And.Contain("200 MB")
            .And.Contain("recommended maximum is 8 GB")
            .And.Contain("full rescan was needed"));
    }

    [Test]
    public async Task EnlargeShowsActualBeforeAndAfterAndKeepsOtherDriveHint()
    {
        var warning = _settings.JournalWarnings[0];
        var neededSize = warning.Warning.Loss.SizeThatWouldHaveRetained!.Value;
        await _settings.EnlargeJournalAsync(warning);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.EqualTo(1));
            Assert.That(_source.RequestedGrowthTarget?.MaximumSize, Is.EqualTo(neededSize));
            Assert.That(_source.RequestedGrowthTarget?.AllocationDelta, Is.EqualTo(warning.Warning.Loss.JournalSettings.AllocationDelta));
            Assert.That(_source.LastAllowAboveMaximumRecommendedSize, Is.False);
            Assert.That(warning.StatusMessage, Is.EqualTo(
                $"Before: {32 * 1024 * 1024:N0} bytes (32 MB). " +
                $"After: {_source.Settings['C'].MaximumSize:N0} bytes (138 MB). " +
                $"Needed: {neededSize:N0} bytes (130 MB). " +
                $"Recommended maximum: {FakeJournalSettingsSource.DefaultMaximumRecommendedSize:N0} bytes (8 GB). " +
                "Enlarged to the needed size."));
            Assert.That(HintText, Does.Contain("Hint on D:"));
            Assert.That(warning.IsResolved, Is.True);
        }
    }

    [Test]
    public async Task EnrichmentQueryFailuresKeepTheOriginalWarning()
    {
        var messages = new List<string?>();
        var previousLogger = GitWizardLog.LogMethod;
        try
        {
            GitWizardLog.LogMethod = messages.Add;
            _source.OnQueryMaximumRecommendedSize = _ => throw new IOException("recommended size unavailable");
            _source.OnQueryUsnJournalSettings = _ => throw new IOException("current size unavailable");
            _source.RaiseJournalWarning(new JournalWarning
            {
                DriveLetter = "E",
                VolumeSerial = 'E',
                Loss = FakeJournalSettingsSource.TrimmedLoss('E', 16L * 1024 * 1024, 48L * 1024 * 1024),
                WatchState = WatchState.CaughtUp
            });

            await DrainWithEnrichmentAsync();
        }
        finally
        {
            GitWizardLog.LogMethod = previousLogger;
        }

        var row = _main.LiveWatch.JournalWarnings.Single(warning => warning.DriveLetter == "E");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.Warning.MaximumRecommendedSize, Is.Null);
            Assert.That(row.Warning.CurrentMaximumSize, Is.Null);
            Assert.That(messages, Does.Contain("recommended size unavailable"));
            Assert.That(messages, Does.Contain("current size unavailable"));
        }
    }

    [Test]
    public async Task EnlargeRefusesConcurrentCommands()
    {
        _source.GrowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _settings.EnlargeJournalAsync(_settings.JournalWarnings[0]);
        await _source.GrowEntered.Task;
        var duplicate = _settings.EnlargeJournalAsync(_settings.JournalWarnings[1]);
        try
        {
            await _settings.IgnoreJournalWarningAsync(_settings.JournalWarnings[1]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_source.GrowCalls, Is.EqualTo(1));
                Assert.That(_settings.JournalWarnings, Has.Count.EqualTo(2));
            }
        }
        finally
        {
            _source.GrowRelease.SetResult();
            await first;
            await duplicate;
        }
    }

    [Test]
    public async Task RestartRefreshesEachDriveAndKeepsSettingsCollectionCurrent()
    {
        var oldWarning = _settings.JournalWarnings[0];
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource();
        _source.CheckpointLosses.Clear();
        _source.CheckpointLosses.Add(FakeJournalSettingsSource.TrimmedLoss('D', 16L * 1024 * 1024, 48L * 1024 * 1024));
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();
        Assert.That(_settings.JournalWarnings, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_settings.JournalWarnings[0].DriveLetter, Is.EqualTo("D"));
            Assert.That(_settings.JournalWarnings[0].Warning.Message, Does.Contain("48 MB"));
        }
        await _settings.EnlargeJournalAsync(oldWarning);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(oldWarning.StatusMessage, Does.Contain("re-armed"));
            Assert.That(_source.GrowCalls, Is.Zero);
        }
    }

    [Test]
    public async Task RestartWithNoWarningsClearsPriorWarningStatus()
    {
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource();
        _source.CheckpointLosses.Clear();
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_main.StatusHeader.HeaderText, Is.EqualTo("Live watch active"));
            Assert.That(_settings.JournalWarnings, Is.Empty);
        }
    }

    [Test]
    public async Task EnlargeReportsBrokerFailure()
    {
        _source.GrowFailure = new InvalidOperationException("broker refused");
        var warning = _settings.JournalWarnings[0];
        var previousLogger = GitWizardLog.LogMethod;
        var messages = new List<string?>();
        GitWizardLog.LogMethod = messages.Add;
        try
        {
            await _settings.EnlargeJournalAsync(warning);
        }
        finally
        {
            GitWizardLog.LogMethod = previousLogger;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(messages, Has.Some.Contains("broker refused"));
            Assert.That(warning.StatusMessage, Is.EqualTo("Failed: Could not enlarge the change journal on C:. Check the log for details."));
            Assert.That(warning.StatusMessage, Does.Not.Contain("broker refused"));
        }
    }

    [TestCase(0)]
    [TestCase(1024)]
    public async Task EnlargeRequeriesAndRefusesEqualOrLargerJournal(long additionalBytes)
    {
        var warning = _settings.JournalWarnings[0];
        var suggestedSize = warning.Warning.Loss.SizeThatWouldHaveRetained!.Value;
        _source.Settings['C'] = _source.Settings['C'] with
        {
            MaximumSize = suggestedSize + additionalBytes
        };
        await _settings.EnlargeJournalAsync(warning);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.Zero);
            Assert.That(warning.StatusMessage, Does.Not.StartWith("Failed:")
                .And.Contain("Journal was already at or above the target size."));
        }
    }

    [Test]
    public async Task IgnorePersistsVolumeSerialAndPreservesOtherSettings()
    {
        _settings.ForkPath = "/custom/fork";
        await _settings.IgnoreJournalWarningAsync(_settings.JournalWarnings[0]);
        _settings.SearchPaths.Add("/repositories");
        await _settings.SaveAsync();
        var saved = await GitWizardConfiguration.GetConfigurationAtPathAsync(GitWizardConfiguration.GetGlobalConfigurationPath());
        Assert.That(saved, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved!.IgnoredJournalWarnings, Is.EquivalentTo(new uint[] { 'C' }));
            Assert.That(saved.ForkPath, Is.EqualTo("/custom/fork"));
            Assert.That(HintText, Does.Not.Contain("Hint on C:").And.Contain("Hint on D:"));
        }
    }

    [Test]
    public async Task IgnoredPreferenceFollowsSerialAfterDriveLetterChanges()
    {
        await _settings.IgnoreJournalWarningAsync(_settings.JournalWarnings[0]);
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource();
        _source.VolumeSerials['C'] = 999;
        _source.VolumeSerials['D'] = 'C';
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();
        Assert.That(_settings.JournalWarnings, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_settings.JournalWarnings[0].DriveLetter, Is.EqualTo("C"));
            Assert.That(_settings.JournalWarnings[0].Warning.VolumeSerial, Is.EqualTo(999));
        }
    }

    [Test]
    public async Task IgnoreSaveFailureKeepsWarningVisibleAndPreferenceUnchanged()
    {
        var configurationPath = GitWizardConfiguration.GetGlobalConfigurationPath();
        File.Delete(configurationPath);
        Directory.CreateDirectory(configurationPath);
        var warning = _settings.JournalWarnings[0];
        await _settings.IgnoreJournalWarningAsync(warning);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_settings.JournalWarnings, Does.Contain(warning));
            Assert.That((await GitWizardConfiguration.GetGlobalConfigurationAsync()).IgnoredJournalWarnings, Is.Empty);
            Assert.That(warning.StatusMessage, Does.StartWith("Failed:"));
        }
    }

    [Test]
    public async Task IgnoreClickMadeWhenTheRowDisappearsIsNotDropped()
    {
        var dispatcher = new ReentrantUiDispatcher();
        var settings = TestViewModels.CreateSettings(liveWatch: _main.LiveWatch, dispatcher: dispatcher);
        var first = settings.JournalWarnings[0];
        var second = settings.JournalWarnings[1];
        Task? secondIgnore = null;
        dispatcher.RunOnceWhen(
            () => !settings.JournalWarnings.Contains(first),
            () => secondIgnore = settings.IgnoreJournalWarningAsync(second));
        await settings.IgnoreJournalWarningAsync(first);
        Assert.That(secondIgnore, Is.Not.Null);
        await secondIgnore!;
        Assert.That(settings.JournalWarnings, Is.Empty);
    }

    [Test]
    public async Task IgnoreRetryMadeWhenTheFailureIsVisibleIsNotDropped()
    {
        var configurationPath = GitWizardConfiguration.GetGlobalConfigurationPath();
        File.Delete(configurationPath);
        Directory.CreateDirectory(configurationPath);
        var dispatcher = new ReentrantUiDispatcher();
        var settings = TestViewModels.CreateSettings(liveWatch: _main.LiveWatch, dispatcher: dispatcher);
        var first = settings.JournalWarnings[0];
        var second = settings.JournalWarnings[1];
        Task? secondIgnore = null;
        dispatcher.RunOnceWhen(
            () => first.StatusMessage.StartsWith("Failed:", StringComparison.Ordinal),
            () => secondIgnore = settings.IgnoreJournalWarningAsync(second));
        await settings.IgnoreJournalWarningAsync(first);
        Assert.That(secondIgnore, Is.Not.Null);
        await secondIgnore!;
        Assert.That(second.StatusMessage, Does.StartWith("Failed:"));
    }

    [Test]
    public async Task SettingsOpenedBeforeStopCannotReportSuccessfulEnlarge()
    {
        var warning = _settings.JournalWarnings[0];
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _settings.EnlargeJournalAsync(warning);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning.StatusMessage, Does.StartWith("Failed: Start Live"));
            Assert.That(_source.GrowCalls, Is.Zero);
        }
    }

    [Test]
    public async Task CommandButtonsUseClickHandlers()
    {
        var root = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));
        var markup = await File.ReadAllTextAsync(Path.Combine(root, "GitWizardUI", "Views", "SettingsWindow.axaml"));
        Assert.That(markup, Does.Contain("Click=\"EnlargeJournal_Click\"").And.Contain("Click=\"IgnoreJournalWarning_Click\""));
        Assert.That(markup, Does.Not.Contain("Command=\""));
    }

    [Test]
    public async Task EnlargeButtonStaysInLayoutDisabledWithReasonWhenNoGrowAction()
    {
        var root = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));
        var markup = await File.ReadAllTextAsync(Path.Combine(root, "GitWizardUI", "Views", "SettingsWindow.axaml"));
        Assert.That(markup, Does.Contain("IsEnabled=\"{Binding HasGrowAction}\""));
        Assert.That(markup, Does.Contain("{Binding GrowUnavailableReason}"));
        Assert.That(markup, Does.Not.Contain("IsVisible=\"{Binding HasGrowAction}\""));
    }

    [Test]
    public async Task CliPrintsOneHintPerDriveFromCheckpointLoss()
    {
        await using var source = new FakeJournalSettingsSource { CompleteAfterArm = true };
        var service = new RepositoryWatchService(source, [@"C:\repository", @"D:\repository"], []);
        var lines = new List<string>();
        var stopped = await Program.RunWatchLoopAsync(service, lines.Add, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped, Is.False);
            Assert.That(lines.Count(line => line.StartsWith("Hint on C:", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(lines.Count(line => line.StartsWith("Hint on D:", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(lines, Has.Some.Contains("130 MB"));
        }
    }

    [Test]
    public async Task RecreatedCauseShowsHintWithNoGrowAction()
    {
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource();
        _source.CheckpointLosses.Clear();
        _source.CheckpointLosses.Add(FakeJournalSettingsSource.RecreatedLoss('C', 64L * 1024 * 1024));
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();
        Assert.That(_settings.JournalWarnings, Has.Count.EqualTo(1));
        Assert.That(_settings.JournalWarnings[0].HasGrowAction, Is.False);
        await _settings.EnlargeJournalAsync(_settings.JournalWarnings[0]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.Zero);
            Assert.That(_settings.JournalWarnings[0].Warning.Message, Does.Contain("journal was recreated"));
        }
        Assert.That(_settings.JournalWarnings[0].Warning.Message, Does.Not.Contain("increase the journal size"));
    }

    [Test]
    public async Task EnlargeRecreatedCauseReportsNoSizeWouldHaveHelped()
    {
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource();
        _source.CheckpointLosses.Clear();
        _source.CheckpointLosses.Add(FakeJournalSettingsSource.RecreatedLoss('C', 64L * 1024 * 1024));
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();
        var warning = _settings.JournalWarnings[0];
        await _settings.EnlargeJournalAsync(warning);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.Zero);
            Assert.That(warning.StatusMessage, Does.Contain("no size that would have avoided the rescan"));
        }
    }

    [Test]
    public async Task NoCheckpointLossShowsNoHint()
    {
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource();
        _source.CheckpointLosses.Clear();
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_main.LiveWatch.JournalWarnings, Is.Empty);
            Assert.That(_main.StatusHeader.HeaderText, Is.EqualTo("Live watch active"));
        }
    }
}
