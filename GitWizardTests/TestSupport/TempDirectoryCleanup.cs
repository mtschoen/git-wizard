namespace GitWizardTests.TestSupport;

/// <summary>
/// Deletion for <see cref="TempDirectory"/> trees: clears read-only attributes (git writes read-only
/// object files), retries because a handle can be released between attempts, and reports what still
/// could not be deleted to the test output. The retries do not wait: a tree that stays locked is
/// reported. At assembly teardown the run-root cleanup tries again and reports any remaining failure.
/// </summary>
static class TempDirectoryCleanup
{
    internal const int DeleteAttempts = 5;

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
    /// <paramref name="afterFailedAttempt"/> between attempts. Returns the last exception, or null once the tree is gone.
    /// </summary>
    internal static Exception? TryDelete(string directory, int attempts, Action afterFailedAttempt)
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
                    afterFailedAttempt();
                }
            }
        }

        return last;
    }

    /// <summary>Deletes with the default retry policy and writes any remaining failure to the test output.</summary>
    internal static void DeleteOrReport(string directory, TextWriter? output = null)
    {
        var failure = TryDelete(directory, DeleteAttempts, static () => { });
        if (failure is not null)
        {
            (output ?? TestContext.Progress).WriteLine($"TempDirectory could not delete {directory}: {failure.GetType().Name}: {failure.Message}");
        }
    }
}
