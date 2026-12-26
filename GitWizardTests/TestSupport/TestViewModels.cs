using GitWizard.Watch.Linux;
using GitWizardUI.ViewModels;
using GitWizardUI.ViewModels.Services;

namespace GitWizardTests.TestSupport;

static class TestViewModels
{
    /// <summary>
    /// Capability probe of a host that supports Live, so a test with a fake watch source runs the same on every host.
    /// </summary>
    public static FanotifyCapabilityResult LiveAvailable() => new(FanotifyCapabilityStatus.Available, 0);

    public static MainViewModel Create(IUiDispatcher? dispatcher = null,
        IUserDialogs? dialogs = null, IClipboardService? clipboard = null,
        TimeProvider? timeProvider = null) =>
        new(dispatcher ?? new StubUiDispatcher(), dialogs ?? new StubUserDialogs(),
            clipboard ?? new StubClipboardService(), timeProvider)
        {
            LiveWatch = { CapabilityProbe = LiveAvailable }
        };

    public static SettingsViewModel CreateSettings(IFolderPicker? folderPicker = null,
        LiveWatchViewModel? liveWatch = null, IUiDispatcher? dispatcher = null) =>
        new(folderPicker ?? new StubFolderPicker(), liveWatch ?? Create().LiveWatch,
            dispatcher ?? new StubUiDispatcher());
}
