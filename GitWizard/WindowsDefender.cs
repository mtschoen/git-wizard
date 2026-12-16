using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MFTLib;

namespace GitWizard;

public static class WindowsDefender
{
    static readonly string[] ProcessExclusions =
        ["dotnet.exe", "git.exe", "git-lfs.exe", "git-wizard.exe", "GitWizardUI.exe"];

    const string ElevatedHelperArgument = "--elevated-defender";
    const int PowerShellCaptureTimeoutMs = 30000;
    const int PowerShellReadTimeoutMs = 5000;

    internal const string ActiveStatusScript =
        "Get-MpComputerStatus -ErrorAction Stop | Select-Object -Property AMRunningMode, AntivirusEnabled | ConvertTo-Json -Compress";

    public const string UnavailableMessage =
        "Windows Defender exclusions are unavailable because Windows Defender is not the active antivirus on this machine (for example, on a managed machine with another endpoint protection product).";

    internal static Func<bool> _isWindows = OperatingSystem.IsWindows;
    internal static Func<bool> _isActive = CheckIsActiveCore;
    internal static Func<string, (int ExitCode, string Output)> _runPowerShellCapture = RunPowerShellCaptureCore;
    internal static IElevationProvider? _defaultElevation;

    public static string ExclusionsAddedMessage =>
        $"Windows Defender process exclusions added: {string.Join(", ", ProcessExclusions)}.";

    internal static void ResetToDefaults()
    {
        _isWindows = OperatingSystem.IsWindows;
        _isActive = CheckIsActiveCore;
        _runPowerShellCapture = RunPowerShellCaptureCore;
        _defaultElevation = null;
    }

    public static bool IsActive() => _isWindows() && _isActive();

    internal static bool CheckIsActiveCore()
    {
        if (!_isWindows())
        {
            return false;
        }

        var (exitCode, output) = _runPowerShellCapture(ActiveStatusScript);
        return ParseActiveStatus(exitCode, output);
    }

    internal static bool ParseActiveStatus(int exitCode, string output)
    {
        if (exitCode != 0 || string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("AMRunningMode", out var runningMode)
                || runningMode.ValueKind != JsonValueKind.String
                || !string.Equals(runningMode.GetString(), "Normal", StringComparison.Ordinal))
            {
                return false;
            }

            return root.TryGetProperty("AntivirusEnabled", out var antivirusEnabled)
                && antivirusEnabled.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    static (int ExitCode, string Output) RunPowerShellCaptureCore(string script)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(script);

            using var process = Process.Start(startInfo);
            return process is null ? (-1, string.Empty) : CaptureProcessOutput(process);
        }
        catch (Exception exception) when (exception is Win32Exception or PlatformNotSupportedException or InvalidOperationException)
        {
            return (-1, string.Empty);
        }
    }

    static (int ExitCode, string Output) CaptureProcessOutput(Process process)
    {
        using var capture = new ProcessOutputCapture();
        process.OutputDataReceived += capture.OnOutputDataReceived;
        process.ErrorDataReceived += (_, _) => { };
        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            if (!process.WaitForExit(PowerShellCaptureTimeoutMs))
            {
                try
                {
                    process.Kill();
                }
                catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
                {
                    // Process already exited or could not be terminated.
                }

                return (-1, string.Empty);
            }

            if (!capture.WaitForCompletion(PowerShellReadTimeoutMs))
            {
                return (-1, string.Empty);
            }

            return (process.ExitCode, capture.Output);
        }
        finally
        {
            process.OutputDataReceived -= capture.OnOutputDataReceived;
        }
    }

    sealed class ProcessOutputCapture : IDisposable
    {
        readonly StringBuilder _outputBuilder = new();
        readonly ManualResetEvent _completed = new(false);

        public string Output => _outputBuilder.ToString();

        public void OnOutputDataReceived(object sender, DataReceivedEventArgs args)
        {
            if (args.Data is null)
            {
                try
                {
                    _completed.Set();
                }
                catch (ObjectDisposedException)
                {
                    // Process timed out and the wait handle was already disposed.
                }

                return;
            }

            _outputBuilder.AppendLine(args.Data);
        }

        public bool WaitForCompletion(int timeoutMilliseconds) => _completed.WaitOne(timeoutMilliseconds);

        public void Dispose() => _completed.Dispose();
    }

    public static bool AddExclusions() => AddExclusions(null);

    /// <summary>
    /// Add Windows Defender process exclusions for GitWizard applications and their external tools.
    /// If already elevated, runs directly. Otherwise, launches an elevated copy of this process.
    /// Falls back to elevated PowerShell if self-elevation is not available (e.g., dotnet run).
    /// </summary>
    /// <returns>True if the exclusions were applied successfully.</returns>
    public static bool AddExclusions(IElevationProvider? elevation)
    {
        if (!IsActive())
        {
            GitWizardLog.Log(UnavailableMessage, GitWizardLog.LogType.Error);
            return false;
        }

        return AddExclusionsAfterActiveCheck(elevation);
    }

    internal static bool AddExclusionsAfterActiveCheck(IElevationProvider? elevation = null)
    {
        if (_isWindows()
            && ElevationUtilities.TryAddDefenderProcessExclusions(
                ProcessExclusions, [ElevatedHelperArgument], elevation ?? _defaultElevation))
        {
            GitWizardLog.Log(ExclusionsAddedMessage);
            return true;
        }

        GitWizardLog.Log("Failed to add Windows Defender exclusions.", GitWizardLog.LogType.Error);
        return false;
    }

    /// <summary>
    /// Runs the elevated defender helper when <paramref name="arguments"/> carry the helper flag,
    /// the child mode a self-elevated launch re-enters through.
    /// </summary>
    /// <returns>The process exit code (0 on success, 1 on failure), or null when the arguments do not request the helper.</returns>
    public static int? TryRunElevatedHelper(string[] arguments) => TryRunElevatedHelper(arguments, null);

    internal static int? TryRunElevatedHelper(string[] arguments, IElevationProvider? elevation)
    {
        if (!arguments.Contains(ElevatedHelperArgument))
        {
            return null;
        }

        return AddExclusions(elevation) ? 0 : 1;
    }
}
