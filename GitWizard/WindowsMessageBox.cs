using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace GitWizard;

/// <summary>
/// Displays a native Windows message box before Avalonia UI is initialized.
/// </summary>
public static partial class WindowsMessageBox
{
    const uint InformationIcon = 0x00000040;

    [SupportedOSPlatform("windows")]
    public static void ShowInformation(string title, string message) =>
        _ = MessageBox(IntPtr.Zero, message, title, InformationIcon);

    [SupportedOSPlatform("windows")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [ExcludeFromCodeCoverage(Justification = "Opens a blocking modal Win32 MessageBoxW dialog; unreachable in automated tests.")]
    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(IntPtr owner, string text, string caption, uint type);
}
