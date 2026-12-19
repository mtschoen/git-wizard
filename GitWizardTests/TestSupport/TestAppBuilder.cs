using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(GitWizardTests.TestAppBuilder))]

namespace GitWizardTests;

/// <summary>
/// Headless Avalonia app used by the <c>[AvaloniaTestApplication]</c> attribute to give [AvaloniaTest]
/// methods a real UI thread + platform. Reuses <see cref="GitWizardUI.App"/> styles while supplying an
/// empty classic-desktop lifetime (no <c>MainWindow</c> opened on startup), so tests needing an owner
/// window can attach one on the adapter's session without starting a second headless session.
/// </summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<HeadlessTestApplication>().UseHeadless(new AvaloniaHeadlessPlatformOptions());

    sealed class HeadlessTestApplication : GitWizardUI.App
    {
        public override void RegisterServices()
        {
            ApplicationLifetime = new ClassicDesktopStyleApplicationLifetime();
            base.RegisterServices();
        }

        public override void OnFrameworkInitializationCompleted()
        {
            // Keep MainWindow null so headless tests never auto-open MainWindow or start a refresh.
        }
    }
}
