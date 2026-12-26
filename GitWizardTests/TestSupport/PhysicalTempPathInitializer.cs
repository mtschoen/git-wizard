using System.Runtime.CompilerServices;

namespace GitWizardTests.TestSupport;

static class PhysicalTempPathInitializer
{
    // Runs before any test case source or fixture, because the product captures TMPDIR on first use.
    [ModuleInitializer]
    internal static void Initialize() => TempDirectory.UsePhysicalSystemTempPath();
}
