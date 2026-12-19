using GitWizardUI.ViewModels.Services;

namespace GitWizardTests;

public sealed class StubUserDialogs : IUserDialogs
{
    public record AlertCall(string Title, string Message);

    public List<AlertCall> AlertCalls { get; } = [];
    public List<AlertCall> ConfirmCalls { get; } = [];
    public bool NextConfirmResult { get; set; }
    public Action? OnConfirm { get; set; }

    public Task ShowAlertAsync(string title, string message)
    {
        AlertCalls.Add(new AlertCall(title, message));
        return Task.CompletedTask;
    }

    public Task<bool> ConfirmAsync(string title, string message, string acceptLabel = "Yes", string cancelLabel = "No")
    {
        ConfirmCalls.Add(new AlertCall(title, message));
        OnConfirm?.Invoke();
        return Task.FromResult(NextConfirmResult);
    }
}
