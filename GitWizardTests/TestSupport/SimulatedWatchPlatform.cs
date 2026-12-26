using GitWizard.CLI;
using GitWizard.Watch;

namespace GitWizardTests.TestSupport;

/// <summary>
/// Declares the platform the watch command sees, so fixtures with fake watch sources pass its platform gate on every host.
/// </summary>
static class SimulatedWatchPlatform
{
    // Windows never takes the sudo relaunch path, so a fixture cannot start a real elevation.
    public static void UseElevatedWindows()
    {
        Program._isWindows = () => true;
        Program._isLinux = () => false;
        VolumeChangeSourceFactory._isElevatedOverride = () => true;
    }

    public static void Reset()
    {
        Program._isWindows = OperatingSystem.IsWindows;
        Program._isLinux = OperatingSystem.IsLinux;
        VolumeChangeSourceFactory.ResetToDefaults();
    }
}
