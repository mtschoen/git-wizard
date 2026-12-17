using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace GitWizard.Watch.Linux;

[SupportedOSPlatform("linux")]
internal static partial class LinuxNative
{
    [LibraryImport("libc", EntryPoint = "geteuid")]
    public static partial uint GetEffectiveUserId();
}
