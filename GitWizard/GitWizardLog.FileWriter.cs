using System.Globalization;
using System.Threading.Channels;

namespace GitWizard;

public static partial class GitWizardLog
{
    public static void CloseCurrentLogFile()
    {
        // Drain and dispose the current writer, then start a fresh one (fully idempotent).
        // This ensures that even after CloseCurrentLogFile is called by tests
        // or app shutdown, subsequent Log() calls still work.
        Channel<string> oldChannel;
        CancellationTokenSource oldCts;
        Task? oldTask;

        lock (LogFileLock)
        {
            oldChannel = _logChannel;
            oldCts = _writerCts;
            oldTask = _writerTask;

            // Records logged from now on queue on the new channel until its writer starts below.
            _logChannel = CreateLogChannel();
            _writerCts = new CancellationTokenSource();
            _writerTask = null;
        }

        // Complete the channel so the writer drains every queued record and then ends on its
        // own. Cancelling first would abandon the records still queued. The old writer task
        // flushes and disposes its own file writer when it finishes.
        oldChannel.Writer.Complete();

        // Wait for old writer task to finish draining
        // Invariant: _writerTask is a fire-and-forget background task that never throws;
        // blocking here is safe because StartWriter runs the writer on the thread pool, so its
        // continuations never post to the caller's synchronization context, even when the
        // caller's context is not pumped or this thread is that context's own thread.
        oldTask?.GetAwaiter().GetResult();

        // Start the replacement writer only after the old one released the log file, because the
        // file is opened without write sharing.
        lock (LogFileLock)
        {
            _writerTask = StartWriter();
            oldCts.Dispose();
        }
    }

    // The caller may be on a UI synchronization context that is no longer pumped at shutdown;
    // starting on the thread pool keeps every writer continuation off that context. The reader
    // and token are captured here, under the caller's lock or the static constructor, so a
    // later channel swap cannot hand this writer a different channel. The task itself is never
    // cancelled before it starts: the writer observes the token and runs its flush in its finally.
    static Task StartWriter()
    {
        var reader = _logChannel.Reader;
        var token = _writerCts.Token;
        return Task.Run(() => WriteLogToFileAsync(reader, token), CancellationToken.None);
    }

    internal static async Task WriteLogToFileAsync(ChannelReader<string> reader, CancellationToken token)
    {
        try
        {
            while (await reader.WaitToReadAsync(token))
            {
                for (var index = 0; index < LogWriteBatchSize && reader.TryRead(out var message); index++)
                {
                    await WriteMessageAsync(message);
                }

                await ReportLogEvictionsAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when _writerCts is cancelled
        }
        finally
        {
            try
            {
                await ReportLogEvictionsAsync();
            }
            catch
            {
                // Best-effort final eviction report; still dispose the writer below and preserve any unwinding fault.
            }

            // Flush any remaining buffered data
            // Hold LogFileLock while reading and nulling to prevent use-after-dispose
            // if CloseCurrentLogFile swaps the writer concurrently.
            StreamWriter? localWriter;
            lock (LogFileLock)
            {
                localWriter = _logFileWriter;
                _logFileWriter = null;
            }
            if (localWriter != null)
            {
                await localWriter.DisposeAsync();
            }
        }
    }

    static async ValueTask ReportLogEvictionsAsync()
    {
        var evictedCount = Interlocked.Exchange(ref _evictedLogRecords, 0);
        if (evictedCount == 0)
        {
            return;
        }

        var warning = $"[GitWizardLog] Log channel full, dropped {evictedCount} oldest record(s).";
        var formattedWarning = string.Format(
            CultureInfo.InvariantCulture, LogMessageCompositeFormat, DateTime.UtcNow, LogType.Warning, warning);
        await WriteMessageAsync(formattedWarning);
        WriteDropWarningToStderr(warning);
    }

    static async ValueTask WriteMessageAsync(string message)
    {
        StreamWriter? localWriter;
        lock (LogFileLock)
        {
            if (_logFileWriter is null)
            {
                _logFileWriter = CreateLogFile(out var created);
                if (created)
                {
                    LocalFiles.LocalEntryCreated?.Invoke();
                }
            }

            localWriter = _logFileWriter;
        }

        if (localWriter == null)
        {
            return;
        }

        try
        {
            await localWriter.WriteLineAsync(message);
        }
        catch
        {
            // If writing fails, the writer will be recreated on next message
            lock (LogFileLock)
            {
                _logFileWriter = null;
            }
        }
    }

    static StreamWriter? CreateLogFile(out bool created)
    {
        created = false;
        try
        {
            var fileName = string.Format(CultureInfo.InvariantCulture, LogFileNameCompositeFormat, DateTime.UtcNow);
            LocalFiles.EnsureLocalFolderExists();
            var logFolderPath = LocalFiles.GetLogFolderPath();
            if (!Directory.Exists(logFolderPath))
            {
                Directory.CreateDirectory(logFolderPath);
                LocalFiles.LocalEntryCreated?.Invoke();
            }

            var logFilePath = Path.Combine(logFolderPath, fileName);
            var exists = File.Exists(logFilePath);
            var writer = new StreamWriter(logFilePath, true);
            created = !exists;

            writer.AutoFlush = false;
            return writer;
        }
        catch (Exception exception)
        {
            // Log to console only to avoid recursion
            try
            {
                Console.Error.WriteLine($"[GitWizardLog] Failed to create log file: {exception.Message}");
            }
            catch
            {
                // Silently ignore console write failures during log initialization
            }
            return null;
        }
    }

    /// <summary>
    /// Queues a formatted message without waiting for space. The file writer reports evictions
    /// after each drain batch and on exit; a completed channel rejects the new record and warns every 100 rejections.
    /// </summary>
    static void LogToFile(string formattedMessage)
    {
        if (_logChannel.Writer.TryWrite(formattedMessage))
        {
            return;
        }

        if (Interlocked.Increment(ref _dropWarningCount) % 100 != 0)
        {
            return;
        }

        WriteDropWarningToStderr("[GitWizardLog] Log channel closed, message dropped.");
    }

    static void WriteDropWarningToStderr(string warning)
    {
        try
        {
            Console.Error.WriteLine(warning);
        }
        catch
        {
            // Ignore console failures
        }
    }
}
