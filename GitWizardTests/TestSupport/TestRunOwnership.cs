using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace GitWizardTests.TestSupport;

/// <summary>
/// Records which process owns a per-run test directory, so that a later run can delete the directories of
/// runs that were killed before assembly teardown. The record is a sibling file, so tests that empty the
/// directory cannot remove it. A directory is deleted only when its record names a process of this machine
/// (and, on Linux, this process-id namespace) that no longer runs, or whose process id now belongs to a
/// process with another start time. Anything that cannot be proven is left alone, whatever its age.
/// </summary>
static class TestRunOwnership
{
    internal const string MarkerSuffix = ".owner";
    const int StartTimeFieldAfterCommandName = 19;

    internal static string MarkerPath(string directory) => directory + MarkerSuffix;

    public static void Claim(string directory) => Claim(directory, Environment.ProcessId);

    internal static void Claim(string directory, int processId)
    {
        if (!TryReadStartMarker(processId, out var startMarker) || startMarker is null)
        {
            return;
        }

        File.WriteAllLines(MarkerPath(directory), [Environment.MachineName, ProcessScope(), processId.ToString(CultureInfo.InvariantCulture), startMarker]);
    }

    /// <summary>Removes the record once the directory is gone. A directory that survived keeps it for a later run.</summary>
    public static void Release(string directory)
    {
        if (!Directory.Exists(directory))
        {
            File.Delete(MarkerPath(directory));
        }
    }

    /// <summary>
    /// Deletes every directory under <paramref name="parent"/> whose name matches
    /// <paramref name="directoryPattern"/> and whose owning process is provably gone.
    /// </summary>
    public static void SweepAbandoned(string parent, string directoryPattern, TextWriter? output = null)
    {
        foreach (var marker in Directory.GetFiles(parent, directoryPattern + MarkerSuffix))
        {
            var directory = marker[..^MarkerSuffix.Length];
            try
            {
                if (!IsOwnerGone(File.ReadAllLines(marker)))
                {
                    continue;
                }

                TempDirectoryCleanup.DeleteOrReport(directory, output);
                Release(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Another run may be sweeping the same record; a failed sweep must not fail this run.
                (output ?? TestContext.Progress).WriteLine($"Could not sweep {directory}: {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    static bool IsOwnerGone(string[] record)
    {
        if (record is not [var machine, var scope, var processIdText, var startMarker]
            || machine != Environment.MachineName
            || scope != ProcessScope()
            || !int.TryParse(processIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var processId))
        {
            return false;
        }

        return TryReadStartMarker(processId, out var current) && current != startMarker;
    }

    static string ProcessScope() =>
        OperatingSystem.IsLinux() ? new FileInfo("/proc/self/ns/pid").LinkTarget ?? "" : "";

    /// <summary>
    /// False when the process cannot be inspected. Otherwise <paramref name="startMarker"/> identifies the
    /// process that holds <paramref name="processId"/> now, or is null when no process does.
    /// </summary>
    static bool TryReadStartMarker(int processId, out string? startMarker)
    {
        startMarker = null;
        return OperatingSystem.IsLinux()
            ? TryReadLinuxStartMarker(processId, ref startMarker)
            : TryReadProcessStartMarker(processId, ref startMarker);
    }

    // Process.StartTime is derived from a per-reader estimate of the boot time on Linux, so two processes
    // can disagree about it. The kernel's own tick count, qualified by the boot, is stable.
    static bool TryReadLinuxStartMarker(int processId, ref string? startMarker)
    {
        try
        {
            var status = File.ReadAllText($"/proc/{processId}/stat");
            var fields = status[(status.LastIndexOf(')') + 2)..].Split(' ');
            var boot = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
            startMarker = $"{boot}:{fields[StartTimeFieldAfterCommandName]}";
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    static bool TryReadProcessStartMarker(int processId, ref string? startMarker)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            startMarker = process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
            return true;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
