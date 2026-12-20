using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace GitWizard;

// Log-failure fallbacks use stderr so diagnostics preserve machine-readable stdout.
/// <summary>
/// Logging class for GitWizard
/// </summary>
public static partial class GitWizardLog
{
    public enum LogType
    {
        Verbose = 0,
        Info = 1,
        Warning = 2,
        Error = 3,

        /// <summary>Gated by <see cref="VerboseMode"/> exactly like <see cref="Verbose"/>, but
        /// named for messages that diagnose an expected transient state (e.g. a repository
        /// directory that vanished before its refresh ran), so an enabled verbose log reads at
        /// the message's real severity. Appended to preserve existing numeric values.</summary>
        Debug = 4
    }

    const string LogFileNameFormat = "GitWizardLog_{0:yyyy-MM-dd}.log";
    static readonly CompositeFormat LogFileNameCompositeFormat = CompositeFormat.Parse(LogFileNameFormat);

    /// <summary>
    /// Format string for log messages
    /// 0 - DateTime
    /// 1 - Type
    /// 2 - Message
    /// </summary>
    const string LogMessageFormat = "[{0:yyyy-MM-dd|HH:mm:ss.ffff}] - {1}: {2}";
    static readonly CompositeFormat LogMessageCompositeFormat = CompositeFormat.Parse(LogMessageFormat);

    /// <summary>
    /// Set VerboseMode to true to enable logging verbose messages
    /// </summary>
    public static bool VerboseMode { get; set; }

    /// <summary>
    /// Suppress console and file output of ordinary log messages and plain-sink exception
    /// context, stack traces, and inner-exception chains. The plain sink still receives the
    /// top-level exception message, a typed sink still receives warning and error messages and
    /// full exception callbacks so report collection survives silence, and exception file
    /// records remain enabled.
    /// </summary>
    public static bool SilentMode { get; set; }

    /// <summary>
    /// Set to override the method used to log messages
    /// Default: Console.WriteLine
    /// </summary>
    public static Action<string?> LogMethod { get; set; } = Console.WriteLine;

    public static Action<string?, LogType>? TypedLogMethod { get; set; }

    static void DispatchConsole(string? message, LogType type)
    {
        var sink = TypedLogMethod;
        if (sink == null)
        {
            LogMethod(message);
        }
        else
        {
            sink(message, type);
        }
    }

    static readonly Lock LogFileLock = new();
    static readonly TimeSpan LogFileLifetime = TimeSpan.FromDays(30);
    const int LogWriteBatchSize = 100;
    static int _dropWarningCount;
    static long _evictedLogRecords;

    // Async buffered file logging
    internal static Channel<string> _logChannel = CreateLogChannel();
    static CancellationTokenSource _writerCts = new();
    internal static Task? _writerTask;
    internal static StreamWriter? _logFileWriter;

    internal static Channel<string> CreateLogChannel() =>
        Channel.CreateBounded<string>(new BoundedChannelOptions(1000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        }, static _ => Interlocked.Increment(ref _evictedLogRecords));

    static GitWizardLog()
    {
        new Thread(() => CleanLogFolder(TimeProvider.System)).Start();
        _writerTask = StartWriter();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushForProcessExit();
    }

    /// <summary>
    /// Drains the queued file records and flushes the writer when the process exits, so the last
    /// records (for example the final per-repository timing lines) are not lost with the process.
    /// </summary>
    internal static void FlushForProcessExit()
    {
        try
        {
            CloseCurrentLogFile();
        }
        catch (Exception exception)
        {
            // Never throw from the exit path; the log is best-effort diagnostics.
            Console.Error.WriteLine($"[GitWizardLog] Failed to flush log at exit: {exception.Message}");
        }
    }

    /// <summary>
    /// Log a message.
    /// </summary>
    /// <param name="message">The message to log.</param>
    /// <param name="type">The type of log message.</param>
    public static void Log(string message, LogType type = LogType.Info)
    {
        if (type is LogType.Verbose or LogType.Debug && !VerboseMode)
        {
            return;
        }

        var formattedMessage = string.Format(CultureInfo.InvariantCulture, LogMessageCompositeFormat, DateTime.UtcNow, type, message);
        if (SilentMode)
        {
            // Silence suppresses console and file output only; a typed sink (the report
            // diagnostic collector) still receives warnings and errors so the saved
            // run.warnings survive --silent.
            if (type is LogType.Warning or LogType.Error)
            {
                TypedLogMethod?.Invoke(formattedMessage, type);
            }

            return;
        }

        DispatchConsole(formattedMessage, type);
        LogToFile(formattedMessage);
    }

    /// <summary>
    /// Queue the exception's full text and optional context as one file record.
    /// File text uses Exception.ToString(), including aggregate children and available stacks.
    /// Console callbacks retain separate message, stack, and inner-exception label outputs.
    /// </summary>
    /// <remarks>
    /// Silent mode limits the plain console sink to the top-level exception message (omitting
    /// context, stack trace, and inner-exception callbacks); a typed sink still receives the
    /// full sequence.
    /// The bounded best-effort file queue may drop whole records; this method does not flush it.
    /// </remarks>
    /// <param name="exception">The exception to log.</param>
    /// <param name="message">Optional context preceding the exception diagnostics.</param>
    public static void LogException(Exception exception, string? message = null)
    {
        string? context = null;
        if (message != null)
        {
            context = string.Format(CultureInfo.InvariantCulture, LogMessageCompositeFormat,
                DateTime.UtcNow, LogType.Error, $"{message} Exception follows:");
        }

        var body = exception.ToString();
        LogToFile(context == null ? body : $"{context}{Environment.NewLine}{body}");

        if (context != null)
        {
            // Silent mode suppresses the context's console dispatch only; a typed sink
            // (the report diagnostic collector) still receives it.
            if (SilentMode)
            {
                TypedLogMethod?.Invoke(context, LogType.Error);
            }
            else
            {
                DispatchConsole(context, LogType.Error);
            }
        }
        LogExceptionToConsole(exception);
    }

    static void LogExceptionToConsole(Exception exception)
    {
        if (SilentMode && TypedLogMethod == null)
        {
            LogMethod(exception.Message);
            return;
        }

        while (true)
        {
            DispatchConsole(exception.Message, LogType.Error);
            DispatchConsole(exception.StackTrace, LogType.Error);

            var innerException = exception.InnerException;
            if (innerException is null)
            {
                return;
            }

            DispatchConsole("Inner exception:", LogType.Error);
            exception = innerException;
        }
    }

    internal static void CleanLogFolder(TimeProvider clock)
    {
        var logFolder = LocalFiles.GetLogFolderPath();
        if (!Directory.Exists(logFolder))
        {
            return;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        Parallel.ForEach(Directory.EnumerateFiles(logFolder), path =>
        {
            if (now - File.GetCreationTimeUtc(path) > LogFileLifetime)
            {
                File.Delete(path);
            }
        });
    }
}
