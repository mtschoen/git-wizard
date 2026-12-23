using GitWizard.Watch;
using GitWizardUI.ViewModels;

namespace GitWizardTests.TestSupport;

// Controller construction shared by the LiveWatchController fixtures.
public abstract class LiveWatchControllerFixture
{
    private protected static LiveWatchController NewController(
        Func<IVolumeChangeSource> sourceFactory,
        IReadOnlyList<string> trackedRoots,
        IReadOnlyList<string> searchRoots,
        Action<RepositoryChangeEvent> onEvent,
        Action<string> onStopped,
        Func<bool> isElevated,
        IReadOnlyList<string>? ignoredPaths = null,
        bool includeTempDirectories = false,
        TimeProvider? timeProvider = null) =>
        new(
            FakeLiveStartup.Factory(sourceFactory, trackedRoots, searchRoots, ignoredPaths, includeTempDirectories),
            onEvent,
            onStopped,
            isElevated,
            timeProvider);
}
