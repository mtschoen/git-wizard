using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// Shared test utilities for resetting static caches.
/// Reduces duplication across test files that need static isolation.
/// </summary>
public static class TestUtilities
{
    /// <summary>
    /// Resets static caches in GitWizardReport and GitWizardConfiguration.
    /// Call in SetUp and TearDown to ensure test isolation.
    /// Does NOT delete cached files.
    /// </summary>
    public static void ResetStaticCaches()
    {
        GitWizardReport.ResetCachedReport();
        GitWizardConfiguration.ResetGlobalConfiguration();
    }

    /// <summary>
    /// The assembly-wide fallback GITWIZARD_HOME set by <see cref="GlobalTestSetup"/>. Clearing a
    /// per-class redirect restores this instead of null, so a later test that forgets to redirect
    /// still lands on an isolated temp dir - never the real ~/.GitWizard.
    /// </summary>
    public static string? DefaultHome { get; set; }

    /// <summary>
    /// Clears the GITWIZARD_HOME redirect set by <see cref="LocalFilesSandbox"/> and
    /// deletes the temp dir. Safe to call with a null/missing path. NUnit runs TearDown even
    /// after a failing test, so the env var never leaks into the next test.
    /// </summary>
    public static void ClearLocalFilesRedirect(string? temp)
    {
        // Restore the assembly-wide isolated home, NOT null. A null here would re-expose the real
        // ~/.GitWizard to any later test that forgets to redirect - and a TryDeleteAllLocalFiles there
        // wipes the user's real config (search paths and all). GlobalTestSetup sets DefaultHome.
        Environment.SetEnvironmentVariable("GITWIZARD_HOME", DefaultHome);
        if (string.IsNullOrEmpty(temp))
        {
            return;
        }

        // The log writer keeps its file open, which on Windows blocks the delete. Closing after the redirect
        // above means a record still queued is written to the assembly home, not back into this directory.
        GitWizardLog.CloseCurrentLogFile();
        TempDirectoryCleanup.DeleteOrReport(temp);
    }

    public static bool IsBrokerConnectionFailure(string error) =>
        error.Contains("never connected", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("Failed to launch the elevated broker", StringComparison.OrdinalIgnoreCase) ||
        (error.Contains("timed out", StringComparison.OrdinalIgnoreCase) && error.Contains("to connect", StringComparison.OrdinalIgnoreCase));
}
