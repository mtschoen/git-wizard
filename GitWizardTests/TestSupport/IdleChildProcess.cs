using System.Diagnostics;

namespace GitWizardTests.TestSupport;

/// <summary>
/// A test child that stays alive without using CPU and ends by itself when its parent goes away. It blocks
/// reading its standard input until end of input, so the pipe closing (the test closes it, or the test host
/// dies and the operating system closes it) ends the child. A child that spins or sleeps for a fixed time
/// outlives a killed test host.
/// </summary>
static class IdleChildProcess
{
    const string ReadyLine = "ready";

    /// <summary>
    /// Starts the child and returns once it has announced that it is blocked on standard input. Closing
    /// <see cref="Process.StandardInput"/> ends it with exit code 0.
    /// </summary>
    public static Process Start(CancellationToken token)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in OperatingSystem.IsWindows()
                     ? new[]
                     {
                         "-NoProfile", "-NonInteractive", "-Command",
                         $"[Console]::Out.WriteLine('{ReadyLine}'); [Console]::Out.Flush(); $null = [Console]::In.ReadToEnd()",
                     }
                     : new[] { "-c", $"echo {ReadyLine}; cat >/dev/null" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException($"Could not start {startInfo.FileName}.");
        try
        {
            var announcement = process.StandardOutput.ReadLineAsync(token).AsTask().GetAwaiter().GetResult();
            if (announcement != ReadyLine)
            {
                throw new InvalidOperationException($"The idle child exited before announcing '{ReadyLine}'.");
            }
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }

        return process;
    }
}
