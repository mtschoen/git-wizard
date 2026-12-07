namespace GitWizardTests.TestSupport;

/// <summary>
/// Deletion for <see cref="TempDirectory"/> trees: clears read-only attributes (git writes read-only
/// object files), retries because Windows releases directory and file handles shortly after their
/// owner disposes, and reports what still could not be deleted to the test output.
/// </summary>
static class TempDirectoryCleanup
{
    internal const int DeleteAttempts = 5;
    static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);

    internal static void ClearReadOnly(string directory)
    {
        var rootAttributes = File.GetAttributes(directory);
        if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
        {
            return;
        }

        var pending = new Stack<string>();
        pending.Push(directory);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current, "*", SearchOption.TopDirectoryOnly))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if ((attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry);
                }
            }
        }

        if ((rootAttributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(directory, rootAttributes & ~FileAttributes.ReadOnly);
        }
    }

    /// <summary>
    /// Deletes <paramref name="directory"/>, retrying up to <paramref name="attempts"/> times and calling
    /// <paramref name="pause"/> between attempts. Returns the last exception, or null once the tree is gone.
    /// </summary>
    internal static Exception? TryDelete(string directory, int attempts, Action<TimeSpan> pause)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    ClearReadOnly(directory);
                    Directory.Delete(directory, recursive: true);
                }

                return null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                last = exception;
                if (attempt < attempts)
                {
                    pause(RetryDelay * attempt);
                }
            }
        }

        return last;
    }

    /// <summary>Deletes with the default retry policy and writes any remaining failure to the test output.</summary>
    internal static void DeleteOrReport(string directory, TextWriter? output = null)
    {
        var failure = TryDelete(directory, DeleteAttempts, Thread.Sleep);
        if (failure is not null)
        {
            (output ?? TestContext.Progress).WriteLine($"TempDirectory could not delete {directory}: {failure.GetType().Name}: {failure.Message}");
        }
    }
}
