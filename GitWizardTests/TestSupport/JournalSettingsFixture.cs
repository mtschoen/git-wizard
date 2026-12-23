using GitWizard.Watch.Linux;
using GitWizardUI.ViewModels;

namespace GitWizardTests.TestSupport;

// Shared Live Watch startup and teardown for the journal sizing and Settings integration fixtures.
public abstract class JournalSettingsFixture
{
    private protected LocalFilesSandbox? _sandbox;
    private protected readonly QueuedUiDispatcher _dispatcher = new();
    private protected FakeJournalSettingsSource _source = null!;
    private protected MainViewModel _main = null!;
    private protected Task _running = null!;
    private protected SettingsViewModel _settings = null!;
    private protected string HintText => string.Join(" ", _main.LiveWatch.JournalWarnings
        .Select(warning => warning.Warning.Message));

    [SetUp]
    public async Task SetUp()
    {
        _sandbox = new LocalFilesSandbox();
        _source = new FakeJournalSettingsSource();
        _main = TestViewModels.Create(dispatcher: _dispatcher);
        _main.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
        _main.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(_source, request, cancellationToken);
        _main.LiveWatch.IsElevated = () => false;
        _running = _main.LiveWatch.ToggleLiveAsync();
        await _source.Started;
        await DrainWithEnrichmentAsync();
        _settings = TestViewModels.CreateSettings(liveWatch: _main.LiveWatch, dispatcher: _dispatcher);
    }

    private protected async Task DrainWithEnrichmentAsync()
    {
        _dispatcher.Drain();
        await _main.LiveWatch.JournalWarningEnrichment;
        _dispatcher.Drain();
    }

    [TearDown]
    public async Task TearDown()
    {
        _source.GrowRelease?.TrySetResult();
        await _main.DisposeAsync();
        await _running;
        await _source.DisposeAsync();
        _dispatcher.Drain();
        _sandbox?.Dispose();
        _sandbox = null;
    }
}
