using GitWizardUI.Services;

namespace GitWizardTests;

public class AvaloniaUserDialogsTests
{
    [Test]
    public void ShowAlertAsync_NoDesktopOwner_CompletesWithoutThrowing()
    {
        var dialogs = new AvaloniaUserDialogs();
        Assert.DoesNotThrowAsync(() => dialogs.ShowAlertAsync("Title", "Message"));
    }

    [Test]
    public async Task ConfirmAsync_NoDesktopOwner_ReturnsFalse()
    {
        var dialogs = new AvaloniaUserDialogs();
        var result = await dialogs.ConfirmAsync("Title", "Message");
        Assert.That(result, Is.False);
    }
}
