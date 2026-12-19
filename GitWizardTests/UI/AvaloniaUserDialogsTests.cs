using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using GitWizardUI.Services;

namespace GitWizardTests;

[NonParallelizable]
public class AvaloniaUserDialogsTests
{
    [AvaloniaTest]
    public void ShowAlertAsync_NoDesktopOwner_CompletesWithoutThrowing()
    {
        var dialogs = new AvaloniaUserDialogs();
        Assert.DoesNotThrowAsync(() => dialogs.ShowAlertAsync("Title", "Message"));
    }

    [AvaloniaTest]
    public async Task ConfirmAsync_NoDesktopOwner_ReturnsFalse()
    {
        var dialogs = new AvaloniaUserDialogs();
        var result = await dialogs.ConfirmAsync("Title", "Message");
        Assert.That(result, Is.False);
    }

    [AvaloniaTest]
    public async Task ConfirmAsync_FromWorker_OpensModalOnUiThread()
    {
        var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var owner = new Window();
        desktop.MainWindow = owner;
        owner.Show();
        try
        {
            var dialogs = new AvaloniaUserDialogs();
            var invocation = await Task.Run(() => (Confirmation: dialogs.ConfirmAsync("Confirm", "Message"),
                IsOnUiThread: Dispatcher.UIThread.CheckAccess()));
            Dispatcher.UIThread.RunJobs();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(invocation.IsOnUiThread, Is.False);
                Assert.That(owner.OwnedWindows, Has.Count.EqualTo(1), invocation.Confirmation.Exception?.ToString());
                Assert.That(invocation.Confirmation.IsCompleted, Is.False);
            }
            owner.OwnedWindows.Single().Close();
            Assert.That(await invocation.Confirmation, Is.False);
        }
        finally
        {
            owner.Close();
        }
    }

    [AvaloniaTest]
    public Task ShowAlertAsync_WhenDisplayFails_PropagatesException()
    {
        var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var owner = new Window();
        owner.Close();
        desktop.MainWindow = owner;

        var dialogs = new AvaloniaUserDialogs();
        return Assert.ThatAsync(() => dialogs.ShowAlertAsync("Title", "Message"),
            Throws.InvalidOperationException.With.Message.Contains("closed owner"));
    }
}
