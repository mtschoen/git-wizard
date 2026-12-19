using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace GitWizard.Watch.Linux;

/// <summary>
/// Marks source-generated <see cref="LibraryImportAttribute"/> stubs whose native entry point
/// exists only on Linux so Windows coverage runs omit them without excluding any hand-written code.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class LinuxOnlyLibraryImportAttribute : Attribute;

[SupportedOSPlatform("linux")]
internal static partial class LinuxNative
{
    [LinuxOnlyLibraryImport]
    [LibraryImport("libc", EntryPoint = "geteuid")]
    public static partial uint GetEffectiveUserId();
}
