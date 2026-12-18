using GitWizard.Watch;

// ReSharper disable once CheckNamespace
namespace GitWizard.CLI;

public static partial class Program
{
    // Drains service.RunAsync, printing one line per RepositoryChangeEvent kind plus one line
    // per new or changed drive failure, and reports whether the underlying source died mid-run.
    // Internal (rather than folded into RunWatchAsync) so GitWizardTests can drive it with a
    // fake-source-backed RepositoryWatchService, a capturing sink, and a fake exit, without
    // touching the real Environment.Exit or a real elevated broker. The exit callback (defaulted
    // to Environment.Exit by the production caller) fires the non-zero exit for a failed broker
    // spawn - the one terminal condition that must exit before any events flow.
    internal static Task<bool> RunWatchLoopAsync(
        RepositoryWatchService service, Action<string> writeLine, Action<int> exit,
        CancellationToken cancellationToken,
        bool verbose = false,
        TimeProvider? clock = null) =>
        RunWatchLoopAsync(service, writeLine, exit,
            new WatchLineWriter(writeLine, verbose, clock ?? TimeProvider.System), cancellationToken);

    internal static async Task<bool> RunWatchLoopAsync(
        RepositoryWatchService service, Action<string> writeLine, Action<int> exit,
        WatchLineWriter writer, CancellationToken cancellationToken)
    {
        var stopped = false;
        var reported = new ScanErrorChangeFilter();
        var reportedWarnings = new ScanErrorChangeFilter();
        var reportedCapacity = new ScanErrorChangeFilter();
        var reportingLock = new Lock();
        void OnStopped(string reason)
        {
            stopped = true;
            writer.Write($"Broker died: {reason}");
        }
        void OnScanErrorsChanged()
        {
            lock (reportingLock)
            {
                foreach (var (drive, message) in service.ScanErrors)
                {
                    if (!reported.TryReport(drive, message))
                    {
                        continue;
                    }

                    writer.Write($"scan error on {drive}: {message}");
                }
            }
        }
        void OnScanWarningsChanged()
        {
            lock (reportingLock)
            {
                foreach (var warning in service.ScanWarnings)
                {
                    if (!reportedWarnings.TryReport(warning.DriveLetter, warning.Message))
                    {
                        continue;
                    }

                    writer.Write(warning.Message);
                }

                foreach (var warning in service.CapacityWarnings)
                {
                    var line = FormatCapacityWarningLine(warning);
                    if (reportedCapacity.TryReport(warning.DriveLetter, line))
                    {
                        writer.Write(line);
                    }
                }
            }
        }
        void OnReady(WatchReadiness readiness) => writer.Write(FormatReadyLine(readiness));
        void OnVolumeReadinessChanged(VolumeReadinessSnapshot snapshot) => writer.WriteVolumes(snapshot);

        service.Stopped += OnStopped;
        service.ScanErrorsChanged += OnScanErrorsChanged;
        service.ScanWarningsChanged += OnScanWarningsChanged;
        service.Ready += OnReady;
        service.VolumeReadinessChanged += OnVolumeReadinessChanged;
        try
        {
            return await RunWatchEventsAsync(service, writer, exit, () => stopped, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            service.Stopped -= OnStopped;
            service.ScanErrorsChanged -= OnScanErrorsChanged;
            service.ScanWarningsChanged -= OnScanWarningsChanged;
            service.Ready -= OnReady;
            service.VolumeReadinessChanged -= OnVolumeReadinessChanged;
        }
    }
}
