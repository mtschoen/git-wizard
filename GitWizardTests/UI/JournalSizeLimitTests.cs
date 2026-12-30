using GitWizardTests.TestSupport;
using MFTLib;

namespace GitWizardTests.UI;

// Windows keeps no USN journal larger than 4 GiB: nothing asks for or recommends more.
[NonParallelizable]
public class JournalSizeLimitTests : JournalSettingsFixture
{
    const long Gigabyte = 1024L * 1024 * 1024;
    const long Limit = 4 * Gigabyte;

    async Task<GitWizardUI.ViewModels.JournalWarningViewModel> ArmWithLossAsync(
        long journalSize, long neededSize, long recommendedMaximum = Limit)
    {
        await _main.LiveWatch.ToggleLiveAsync();
        await _running;
        await _source.DisposeAsync();
        _source = new FakeJournalSettingsSource();
        _source.Settings['C'] = new UsnJournalSettings { MaximumSize = journalSize, AllocationDelta = 8 * 1024 * 1024 };
        _source.MaximumRecommendedSizes['C'] = recommendedMaximum;
        _source.CheckpointLosses.Clear();
        _source.CheckpointLosses.Add(FakeJournalSettingsSource.TrimmedLoss('C', journalSize, neededSize));
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();
        _settings = TestViewModels.CreateSettings(liveWatch: _main.LiveWatch, dispatcher: _dispatcher);
        return _settings.JournalWarnings.Single();
    }

    static string CardText(GitWizardUI.ViewModels.JournalWarningViewModel warning) =>
        $"{warning.Warning.Message} {warning.GrowUnavailableReason} {warning.StatusMessage}";

    static int Occurrences(string text, string value) =>
        text.Split(value).Length - 1;

    [Test]
    public async Task NeededSizeAboveTheLimitIsNeverQuotedAndNoGrowthIsOffered()
    {
        var warning = await ArmWithLossAsync(32L * 1024 * 1024, 10 * Gigabyte);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning.Warning.Message, Does.EndWith(
                "Windows keeps at most 4 GB of journal, too little to have avoided this rescan (it was 32 MB)."));
            Assert.That(CardText(warning), Does.Not.Contain("10 GB"));
            Assert.That(warning.HasGrowAction, Is.False);
            Assert.That(warning.CanGrowAboveMaximumRecommended, Is.False);
            Assert.That(warning.GrowUnavailableReason, Is.EqualTo("Enlarging the journal cannot help."));
        }

        await _settings.EnlargeJournalAsync(warning, allowAboveMaximumRecommendedSize: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.GrowCalls, Is.Zero);
            Assert.That(warning.StatusMessage, Is.EqualTo("Failed: Enlarging the journal cannot help."));
        }
    }

    [Test]
    public async Task NeededSizeExactlyAtTheLimitIsOfferedAndRequested()
    {
        var warning = await ArmWithLossAsync(32L * 1024 * 1024, Limit);
        _source.ReadBackMaximumSize = Limit;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning.Warning.Message, Does.Contain("at least 4 GB"));
            Assert.That(warning.HasGrowAction, Is.True);
        }

        await _settings.EnlargeJournalAsync(warning);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_source.RequestedGrowthTarget?.MaximumSize, Is.EqualTo(Limit));
            Assert.That(warning.StatusMessage, Does.EndWith("Enlarged to the needed size."));
        }
    }

    [Test]
    public async Task NeededSizeOneByteAboveTheLimitIsNotOffered()
    {
        var warning = await ArmWithLossAsync(32L * 1024 * 1024, Limit + 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning.Warning.Message, Does.Contain("Windows keeps at most 4 GB of journal"));
            Assert.That(warning.HasGrowAction, Is.False);
            Assert.That(warning.CanGrowAboveMaximumRecommended, Is.False);
        }
    }

    [Test]
    public async Task JournalAlreadyAtTheLimitStatesTheLimitOnce()
    {
        var warning = await ArmWithLossAsync(Limit, 10 * Gigabyte);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning.HasGrowAction, Is.False);
            Assert.That(warning.CanGrowAboveMaximumRecommended, Is.False);
            Assert.That(warning.Warning.Message, Does.EndWith(
                "Windows keeps at most 4 GB of journal, too little to have avoided this rescan."));
            Assert.That(CardText(warning), Does.Not.Contain("10 GB"));
        }
    }

    [Test]
    public async Task OverrideOnASmallVolumeRequestsNoMoreThanTheNeededSize()
    {
        var warning = await ArmWithLossAsync(32L * 1024 * 1024, 3 * Gigabyte, recommendedMaximum: Gigabyte);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning.CanGrowAboveMaximumRecommended, Is.True);
            Assert.That(Occurrences(CardText(warning), "1 GB"), Is.EqualTo(1));
        }

        await _settings.EnlargeJournalAsync(warning);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning.GrowUnavailableReason, Is.EqualTo("The journal is already at the recommended maximum."));
            Assert.That(Occurrences(CardText(warning).Replace(warning.StatusMessage, string.Empty), "1 GB"), Is.EqualTo(2),
                "once as the recommended maximum, once as the applied size");
        }
    }
}
