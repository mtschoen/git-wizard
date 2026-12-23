using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// <para>
/// Assembly-wide safety net: redirects GitWizard's data dir (config/cache/report) to an isolated
/// temp home for the ENTIRE test run via GITWIZARD_HOME, so no test ever reads or writes the real
/// ~/.GitWizard - even one that forgets to call <see cref="GitWizardTests.TestSupport.LocalFilesSandbox"/>.
/// </para>
/// <para>
/// This exists because the per-class opt-in redirect pattern leaked twice: GitWizardConfigurationTests
/// wrote to the real config, and the historical API local-files test called the delete-all-local-files API
/// without a redirect and recursively DELETED the user's real ~/.GitWizard (their search paths,
/// including custom include folders, were lost). A safety net makes isolation the default, not an
/// opt-in every new test class has to remember.
/// </para>
/// <para>
/// The temp home is placed under the user profile so path-shape assertions still hold cross-platform
/// (e.g. LocalFilesRunHomeTests.GetLocalFilesPath_ContainsUserProfile). When the run arrives with an explicit
/// GITWIZARD_HOME (an isolated writer profile), the temp home is created beneath that directory instead,
/// because the real profile folder cannot be redirected on Windows and must not be written. Per-class redirects via
/// <see cref="GitWizardTests.TestSupport.LocalFilesSandbox"/> still override this for their own isolation;
/// their teardown restores this fallback (see <see cref="TestUtilities.ClearLocalFilesRedirect"/>).
/// </para>
/// </summary>
[SetUpFixture]
public class GlobalTestSetup
{
    string? _home;

    /// <summary>
    /// True when the run arrived with an explicit GITWIZARD_HOME, so the temp home lives under that
    /// directory rather than under the real user profile.
    /// </summary>
    internal static bool UsesExplicitIsolation { get; private set; }

    /// <summary>
    /// Builds the unique per-run home. An explicit isolated home is the only parent used when one is given;
    /// otherwise the home goes under the user profile. Nothing is created here.
    /// </summary>
    internal static string ResolveRunHome(string? explicitIsolatedHome, string userProfile) =>
        string.IsNullOrEmpty(explicitIsolatedHome)
            ? Path.Combine(userProfile, ".GitWizardTestHome", Guid.NewGuid().ToString("N"))
            : Path.Combine(explicitIsolatedHome, Guid.NewGuid().ToString("N"));

    /// <summary>
    /// The names of the sandbox homes still present under <paramref name="runRoot"/>. Every
    /// <see cref="LocalFilesSandbox"/> removes its own, so any left when the assembly finishes is a leak.
    /// </summary>
    internal static IReadOnlyList<string> LeftoverHomes(string runRoot) =>
        [.. Directory.EnumerateDirectories(runRoot, LocalFilesSandbox.HomePrefix + "*").Select(home => Path.GetFileName(home))];

    [OneTimeSetUp]
    public void RedirectDataDirForWholeAssembly()
    {
        TempDirectory.EnsureWindowsTempPathBudget();

        var explicitIsolatedHome = Environment.GetEnvironmentVariable("GITWIZARD_HOME");
        UsesExplicitIsolation = !string.IsNullOrEmpty(explicitIsolatedHome);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _home = ResolveRunHome(explicitIsolatedHome, profile);
        Directory.CreateDirectory(_home);

        // A killed run never reaches teardown, so this run clears up after the ones that are provably gone.
        TestRunOwnership.SweepAbandoned(TempDirectory.SystemTempPath, TempDirectory.RunRootPrefix + "*");
        TestRunOwnership.SweepAbandoned(Path.GetDirectoryName(_home)!, "*");
        TestRunOwnership.Claim(_home);
        Environment.SetEnvironmentVariable("GITWIZARD_HOME", _home);
        TestUtilities.DefaultHome = _home;

        // Silence GitWizardLog once for the whole assembly so fixtures need no per-fixture write and can run in
        // parallel. A serial fixture that needs the default (false) sets it itself and restores true in teardown.
        GitWizardLog.SilentMode = true;
    }

    [OneTimeTearDown]
    public void RestoreDataDir()
    {
        // Release the open log-file handle GitWizardLog keeps in the data dir, then remove the temp
        // home and the TempDirectory run root. Cleanup is best-effort and reports what it could not delete:
        // a still-locked file must not fail the whole run. The one deliberate failure is a sandbox home
        // that outlived its fixture: a thrown OneTimeTearDown makes `dotnet test` exit non-zero.
        // GITWIZARD_HOME is deliberately NOT restored to null: unsetting it would re-expose ~/.GitWizard
        // to any shutdown finalizers or lingering threads in the dying moments of the test process.
        GitWizardLog.CloseCurrentLogFile();
        if (!string.IsNullOrEmpty(_home))
        {
            TempDirectoryCleanup.DeleteOrReport(_home);
            TestRunOwnership.Release(_home);
        }

        var leftovers = LeftoverHomes(TempDirectory.RunRoot);
        TempDirectory.DeleteRunRoot();
        if (leftovers.Count > 0)
        {
            throw new InvalidOperationException(
                $"The test run left {leftovers.Count} sandbox home folders behind: {string.Join(", ", leftovers)}");
        }
    }
}
