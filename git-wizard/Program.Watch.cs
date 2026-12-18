using System.Diagnostics;
using GitWizard.Discovery;
using GitWizard.Watch;

// ReSharper disable once CheckNamespace
namespace GitWizard.CLI;

public static partial class Program
{
    internal static string? GetUnsupportedPlatformMessage(bool isWindows, bool isLinux)
    {
        if (!isWindows && !isLinux)
        {
            return "--watch requires Windows or Linux.";
        }

        return null;
    }

    /// <summary>
    /// --watch: auto-detect changes in tracked repositories via platform volume change detection
    /// (Windows USN journal broker with single UAC prompt, or Linux fanotify with a single sudo prompt),
    /// driven through <see cref="RepositoryWatchService"/>.
    /// Prints one line per repository event as it arrives and runs until Ctrl-C or the broker dies.
    /// </summary>
    internal static async Task<int> RunWatchAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration configuration,
        RepositoryDiscoveryCoordinator? coordinator = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken cancellationToken = default)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        if (GetUnsupportedPlatformMessage(OperatingSystem.IsWindows(), OperatingSystem.IsLinux()) is { } unsupportedPlatformMessage)
        {
            await stderr.WriteLineAsync(unsupportedPlatformMessage).ConfigureAwait(false);
            return 1;
        }

        if (OperatingSystem.IsLinux() && !VolumeChangeSourceFactory.IsElevated())
        {
            return await RunUnelevatedWatchAsync(
                new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, runConfiguration.NoMft,
                    await ReadRetainedRootsAsync(cancellationToken).ConfigureAwait(false)),
                stderr,
                StartAndWaitForExitAsync,
                cancellationToken).ConfigureAwait(false);
        }

        coordinator ??= new RepositoryDiscoveryCoordinator();

        // Retained exact roots keep cached repositories outside the configured search roots in
        // both discovery and the journal watch's selected drive set.
        var retainedRoots = await ReadRetainedRootsAsync(cancellationToken).ConfigureAwait(false);
        var request = new DiscoveryRequest(
            configuration,
            DiscoveryPurpose.Watch,
            false,
            runConfiguration.NoMft,
            retainedRoots);

        using var ctrlC = new CtrlCCancellation();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ctrlC.Token, cancellationToken);
        var token = linkedCts.Token;

        var verbose = GitWizardLog.VerboseMode;
        var writer = new WatchLineWriter(stdout.WriteLine, verbose, TimeProvider.System);
        var startupProgress = new SynchronousProgress<WatchStartupProgress>(writer.WriteStartup);
        await using var startup = await coordinator.PrepareWatchAsync(request, null, startupProgress, token).ConfigureAwait(false);
        WriteDiscoveryDiagnostics(startup.Inventory, stderr);

        if (startup.Inventory.Outcome == DiscoveryOutcome.Unusable)
        {
            return 1;
        }

        if (startup.Source is null)
        {
            if (!startup.Inventory.CanPublishFullInventory)
            {
                return 1;
            }

            await stdout.WriteLineAsync("No tracked repositories found; nothing to watch.").ConfigureAwait(false);
            return 0;
        }

        var service = new RepositoryWatchService(startup);
        int? capturedExit = null;
        var stopped = await RunWatchLoopAsync(service, stdout.WriteLine, exitCode => capturedExit = exitCode, writer, token).ConfigureAwait(false);

        if (capturedExit is { } exitVal)
        {
            return exitVal;
        }

        return stopped ? 1 : 0;
    }

    static ElevatedDataFolderOwnership? BeginDataFolderOwnership() =>
        OperatingSystem.IsLinux() && VolumeChangeSourceFactory.IsElevated()
            ? BeginDataFolderOwnership(LinuxOwnershipRepair.Reassign, ElevatedDataFolderOwnership.RegisterTerminationSignals)
            : null;

    internal static ElevatedDataFolderOwnership? BeginDataFolderOwnership(
        Func<string, uint, int> reassign,
        Func<Action, IDisposable> registerTermination) =>
        ElevatedDataFolderOwnership.Begin(
            LocalFiles.GetLocalFilesPath(),
            Environment.GetEnvironmentVariable(ElevatedDataFolderOwnership.InvokingUserVariable),
            reassign,
            message => GitWizardLog.Log(message, GitWizardLog.LogType.Error),
            registerTermination);

    static async Task<int?> StartAndWaitForExitAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo);
        if (process == null)
        {
            return null;
        }

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }

    // An unelevated existence failure is not proof of absence: root may traverse directories
    // this caller cannot. Only conclusive failures can rule out the elevated scope.
    internal static async Task<int> RunUnelevatedWatchAsync(
        DiscoveryRequest request,
        TextWriter stderr,
        Func<ProcessStartInfo, CancellationToken, Task<int?>> runProcess,
        CancellationToken cancellationToken,
        Func<string, FileAttributes>? getAttributes = null,
        Func<string, IEnumerable<string>>? enumerateEntries = null)
    {
        var scope = DiscoveryScope.Create(request);
        if (scope.HasNoRoots && request.Configuration.SearchPaths.All(path => IsSearchPathConclusivelyInvalid(
                path, getAttributes ?? File.GetAttributes, enumerateEntries ?? Directory.EnumerateFileSystemEntries)))
        {
            WriteDiscoveryErrors(scope.GetNoRootsErrors(), stderr);
            return 1;
        }

        return await RunElevatedWatchViaSudoAsync(
            Environment.ProcessPath,
            LocalFiles.GetLocalFilesPath(),
            Environment.GetCommandLineArgs().Skip(1),
            runProcess,
            message => GitWizardLog.Log(message, GitWizardLog.LogType.Error),
            cancellationToken).ConfigureAwait(false);
    }

    static bool IsSearchPathConclusivelyInvalid(string rawPath,
        Func<string, FileAttributes> getAttributes, Func<string, IEnumerable<string>> enumerateEntries)
    {
        try
        {
            var currentPath = SearchPaths.ExpandIgnoredPath(rawPath);
            if (currentPath == null)
            {
                return true;
            }
            string? missingChild = null;
            while (true)
            {
                try
                {
                    var attributes = getAttributes(currentPath);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        return false;
                    }
                    if ((attributes & FileAttributes.Directory) == 0)
                    {
                        return true;
                    }

                    // Stat on an ancestor need not imply permission to traverse it. Enumeration
                    // must complete and omit the next component before absence is established.
                    return missingChild != null && !enumerateEntries(currentPath).Contains(missingChild,
                        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                }
                catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    missingChild = currentPath;
                    currentPath = Path.GetDirectoryName(currentPath);
                    if (currentPath == null)
                    {
                        return false;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static async Task<int> RunElevatedWatchViaSudoAsync(
        string? processPath,
        string localFilesPath,
        IEnumerable<string> arguments,
        Func<ProcessStartInfo, CancellationToken, Task<int?>> runProcess,
        Action<string> logError,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(processPath))
        {
            logError("Cannot determine the current executable path to launch sudo.");
            return 1;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "sudo",
            UseShellExecute = false
        };

        startInfo.ArgumentList.Add("env");
        startInfo.ArgumentList.Add($"GITWIZARD_HOME={localFilesPath}");
        startInfo.ArgumentList.Add(processPath);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            if (await runProcess(startInfo, cancellationToken).ConfigureAwait(false) is { } exitCode)
            {
                return exitCode;
            }

            logError("Failed to start sudo process. Run git-wizard --watch as root instead; the elevation step is skipped when already root.");
            return 1;
        }
        catch (Exception exception)
        {
            logError($"Could not start sudo: {exception.Message}. Install sudo, or run git-wizard --watch as root instead; the elevation step is skipped when already root.");
            return 1;
        }
    }

    static async Task<bool> RunWatchEventsAsync(
        RepositoryWatchService service, WatchLineWriter writer, Action<int> exit,
        Func<bool> isStopped, CancellationToken cancellationToken)
    {
        await using var enumerator = service.RunAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);

        bool hasNext;
        try
        {
            hasNext = await MoveNextIgnoringCancellationAsync(enumerator).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            // A declined or failed broker connection surfaces from the initial index arming.
            // Report a clean startup failure rather than an unhandled stack trace.
            writer.Write($"Could not start the journal broker: {exception.Message}");
            exit(1);
            return true;
        }

        while (hasNext)
        {
            writer.Write(FormatChangeEvent(enumerator.Current));
            try
            {
                hasNext = await MoveNextIgnoringCancellationAsync(enumerator).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                if (!isStopped())
                {
                    writer.Write($"Broker died: {exception.Message}");
                }

                return true;
            }
        }

        return isStopped();
    }

    // Ctrl-C and broker death both cancel the token backing RunAsync's enumeration; both are
    // expected ways for the loop to end, not failures to propagate.
    static async Task<bool> MoveNextIgnoringCancellationAsync(IAsyncEnumerator<RepositoryChangeEvent> enumerator)
    {
        try
        {
            return await enumerator.MoveNextAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // A --watch start rescans every drive whose block is flagged before it arms
    // (RepositoryDiscoveryCoordinator.NeedsScan), so the rescan step is a restart; nothing prompts.
    static string FormatCapacityWarningLine(CapacityWarning warning) =>
        $"{warning.Message} Restart git-wizard --watch to rescan {warning.DriveLetter}:.";

    static string FormatChangeEvent(RepositoryChangeEvent changeEvent) =>
        changeEvent.Kind switch
        {
            RepositoryChangeKind.Changed => $"changed: {changeEvent.RepoRoot}",
            RepositoryChangeKind.Created => $"created: {changeEvent.RepoRoot}",
            RepositoryChangeKind.Deleted => $"deleted: {changeEvent.RepoRoot}",
            _ => $"{changeEvent.Kind.ToString().ToLowerInvariant()}: {changeEvent.RepoRoot}",
        };

    /// <summary>
    /// Bridges Ctrl-C to a <see cref="CancellationTokenSource"/> for the --watch command's
    /// lifetime. A small owned type - the source is an instance field the handler reaches
    /// via <c>this</c>, not a captured local - rather than a bare
    /// <see cref="CancellationTokenSource"/> plus a lambda subscribed to
    /// <see cref="Console.CancelKeyPress"/>: that shape would let the static,
    /// process-lifetime event keep the token source reachable (and callable) past this
    /// type's own <see cref="Dispose"/>.
    /// </summary>
    sealed class CtrlCCancellation : IDisposable
    {
        readonly CancellationTokenSource _source = new();

        public CtrlCCancellation() => Console.CancelKeyPress += OnCancelKeyPress;

        public CancellationToken Token => _source.Token;

        void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs eventArgs)
        {
            eventArgs.Cancel = true;
            _ = _source.CancelAsync();
        }

        public void Dispose()
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
            _source.Dispose();
        }
    }

    static async Task<IReadOnlyList<string>> ReadRetainedRootsAsync(CancellationToken cancellationToken) =>
        await LocalFiles.GetCachedRepositoryPathsAsync(cancellationToken).ConfigureAwait(false) ?? [];
}
