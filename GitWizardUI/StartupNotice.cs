using GitWizard;

namespace GitWizardUI;

static class StartupNotice
{
    internal static void Show(string message)
    {
        Console.Error.WriteLine(message);
        if (OperatingSystem.IsWindows())
        {
            WindowsMessageBox.ShowInformation("GitWizard", message);
        }
    }
}
