using Avalonia.Threading;
using GitWizard;
using GitWizardUI.Services;

namespace GitWizardUI.Views;

public partial class MainWindow
{
    internal Task? DefenderAvailabilityWork { get; private set; }

    internal void StartDefenderAvailabilityCheck()
    {
        DefenderAvailabilityWork = UpdateDefenderButtonVisibilityAsync()
            .RunAndLogFaults("Checking Windows Defender availability");
    }

    internal async Task UpdateDefenderButtonVisibilityAsync()
    {
        bool available;
        try
        {
            available = await Task.Run(_isDefenderActive).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, "Failed to check whether Windows Defender is active.");
            return;
        }

        if (!available || _isDisposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(DispatcherWatchdog.Wrap("Defender button visibility update", () =>
        {
            if (!_isDisposed)
            {
                DefenderButton.IsVisible = true;
            }
        }));
    }

    internal async Task ConfigureWindowsDefenderAsync()
    {
        bool available;
        try
        {
            available = await Task.Run(_isDefenderActive);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, "Failed to check whether Windows Defender is active.");
            available = false;
        }

        if (!available)
        {
            DefenderButton.IsVisible = false;
            GitWizardLog.Log(WindowsDefender.UnavailableMessage, GitWizardLog.LogType.Error);
            _viewModel.LogError(WindowsDefender.UnavailableMessage);
            await _dialogs.ShowAlertAsync("Defender Setup Unavailable", WindowsDefender.UnavailableMessage);
            return;
        }

        var success = await Task.Run(_addDefenderExclusions);
        var message = success
            ? WindowsDefender.ExclusionsAddedMessage
            : "Failed to add Windows Defender exclusions. You may need to run as administrator.";
        GitWizardLog.Log(message, success ? GitWizardLog.LogType.Info : GitWizardLog.LogType.Error);
        _viewModel.LogError(message);
        await _dialogs.ShowAlertAsync(
            success ? "Defender Exclusions Added" : "Defender Setup Failed", message);
    }
}
