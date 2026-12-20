using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace GitWizard.Watch.Linux;

public sealed partial class ElevatedHelperVolumeChangeSource
{
    bool TryLaunchUnlessStopped(CancellationToken ct,
        [NotNullWhen(true)] out LinuxWatchHelperProcess? process, [NotNullWhen(false)] out string? failure)
    {
        lock (_launchGate)
        {
            // Stop either wins admission or takes ownership of the published pkexec process.
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposing, this);
            return TryLaunch(out process, out failure);
        }
    }

    bool TryLaunch([NotNullWhen(true)] out LinuxWatchHelperProcess? process, [NotNullWhen(false)] out string? failure)
    {
        process = null;
        if (_startInfo is null)
        {
            failure = _unavailableReason ?? UnknownExecutableMessage;
            return false;
        }

        LinuxWatchHelperProcess startedProcess;
        try
        {
            startedProcess = _launcher(_startInfo);
        }
        catch (Win32Exception exception)
        {
            GitWizardLog.LogException(exception, $"Starting {_startInfo.FileName} for the elevated Live helper failed.");
            failure = exception.NativeErrorCode == FileNotFoundErrorNumber ? PkexecMissingMessage : LaunchFailedMessage;
            return false;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            GitWizardLog.LogException(exception, $"Starting {_startInfo.FileName} for the elevated Live helper failed.");
            failure = LaunchFailedMessage;
            return false;
        }

        process = _process = startedProcess;
        _readTask = Task.Run(() => ReadMessagesAsync(startedProcess), CancellationToken.None);
        _ = Task.Run(() => DrainErrorAsync(startedProcess.Error), CancellationToken.None);
        failure = null;
        return true;
    }
}
