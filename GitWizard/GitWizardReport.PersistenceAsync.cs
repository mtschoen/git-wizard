using System.Text.Json;
using System.Text.Json.Nodes;

namespace GitWizard;

public partial class GitWizardReport
{
    /// <summary>
    /// Targeted merge refresh used by the CLI <c>--merge</c> flag. Reads the existing report at
    /// <paramref name="savePath"/> if present (otherwise starts from an empty report), refreshes only the
    /// supplied <paramref name="repositoryPaths"/>, upserts those entries into the existing report's
    /// repository collection by path key, preserving every other entry except that invalid UTF-8 bytes
    /// in the existing file are decoded as U+FFFD, stamps <see cref="CurrentSchemaVersion"/> on the whole report, and writes it
    /// back atomically (temp file in the same directory followed by an overwriting rename) so a
    /// concurrent reader never observes a half-written file. The existing report is read and the merged
    /// report written with true asynchronous file I/O so a caller on a UI or request thread is never
    /// blocked on the disk. Cancellation is honoured before any file is touched and during I/O; a
    /// cancelled call leaves the existing file untouched and attempts to remove its temporary file.
    /// </summary>
    /// <remarks>
    /// Concurrency: two callers merging disjoint repos race on the file as a whole; last writer wins (a
    /// merge that started from a now-stale snapshot will clobber the other caller's entries). There is no
    /// lockfile. See <c>docs/report-schema.md</c>.
    /// </remarks>
    /// <param name="savePath">Path to the report JSON to read and write.</param>
    /// <param name="configuration">Configuration used to refresh the supplied repos.</param>
    /// <param name="repositoryPaths">The repository paths to refresh and upsert.</param>
    /// <param name="updateHandler">Optional handler for progress updates.</param>
    /// <param name="options">Refresh flags for the supplied repos; a merge reads <c>FetchRemotes</c>,
    /// <c>AllBranches</c>, <c>ComputeLocalCommitCount</c> and <c>SkipWorktrees</c>.</param>
    /// <param name="cancellationToken">Cancels the read, refresh wait and write.</param>
    /// <returns>The merged report (also written to <paramref name="savePath"/>).</returns>
    public static async Task<GitWizardReport> MergeIntoFileAsync(string savePath, GitWizardConfiguration configuration,
        ICollection<string> repositoryPaths, IUpdateHandler? updateHandler = null,
        GitWizardReportOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new GitWizardReportOptions();

        await using var refreshed = new GitWizardReport(configuration);
        await RefreshOnThreadPoolAsync(refreshed, repositoryPaths, updateHandler, options, cancellationToken)
            .ConfigureAwait(false);

        // Read the existing report as a JSON DOM rather than deserializing into GitWizardReport:
        // DOM-level upsert preserves the JSON values of untouched entries, including unknown
        // fields and stored URLs, without applying the typed report's load-time normalization.
        var root = await ReadJsonObjectFromFileAsync(savePath, cancellationToken).ConfigureAwait(false)
                   ?? new JsonObject();
        var jsonText = ApplyRefreshedEntries(root, refreshed, repositoryPaths);
        await WriteAtomicAsync(savePath, jsonText, cancellationToken).ConfigureAwait(false);
        return BuildMergeResult(jsonText, refreshed, configuration);
    }

    /// <summary>
    /// Runs the synchronous repository refresh on the thread pool: it has no asynchronous API (it
    /// is process and CPU bound), so the async merge offloads it instead of blocking the caller.
    /// The report arrives as a parameter so the queued delegate never closes over the caller's
    /// <c>await using</c> variable.
    /// </summary>
    static Task RefreshOnThreadPoolAsync(GitWizardReport refreshed, ICollection<string> repositoryPaths,
        IUpdateHandler? updateHandler, GitWizardReportOptions options, CancellationToken cancellationToken)
    {
        if (repositoryPaths.Count == 0)
        {
            return Task.CompletedTask;
        }

        // A merge does not run the deep index refresh.
        var context = refreshed.CreateRefreshContext(updateHandler, options) with { DeepRefresh = false };
        return Task.Run(() => refreshed.Refresh(repositoryPaths, context), cancellationToken);
    }

    /// <summary>
    /// Reads the existing report as a JSON DOM through an overlapped
    /// file handle, returns null for a missing or malformed file, and lets cancellation and every
    /// other read failure propagate.
    /// </summary>
    internal static async Task<JsonObject?> ReadJsonObjectFromFileAsync(string path,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] buffer;
        int totalRead;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileOptions.Asynchronous);
            var length = checked((int)RandomAccess.GetLength(handle));
            buffer = new byte[length];
            totalRead = 0;
            while (totalRead < length)
            {
                var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(totalRead), totalRead, cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        // Decode leniently (invalid bytes become U+FFFD) so a report with a stray non-UTF-8 byte still merges.
        return ParseReportObject(System.Text.Encoding.UTF8.GetString(buffer, 0, totalRead), path);
    }

    static async Task WriteSerializationNodeAsync(Stream stream, JsonObject node, CancellationToken cancellationToken)
    {
        await using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = SerializerOptions.WriteIndented });
        node.WriteTo(writer);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the report to <paramref name="path"/> atomically: it is serialized straight to a same-directory
    /// temp file with asynchronous I/O, which is then renamed over the destination, so a concurrent reader
    /// sees either the old file or the new one. Stamps <see cref="CurrentSchemaVersion"/> before writing.
    /// Cancellation leaves any existing file untouched and attempts to remove the temp file.
    /// </summary>
    public Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        if (DiscoveryInventory is { CanPublishFullInventory: false })
        {
            throw new InvalidOperationException("Incomplete discovery report cannot be saved.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        SchemaVersion = CurrentSchemaVersion;
        var snapshot = CreateSerializationNode();
        return SaveCoreAsync(path, snapshot, _skippedWorktrees, cancellationToken);
    }

    static async Task SaveCoreAsync(string path, JsonObject snapshot, bool skippedWorktrees,
        CancellationToken cancellationToken)
    {
        var isCachedReport = global::GitWizard.SearchPaths.PathComparer.Equals(
            Path.GetFullPath(path), Path.GetFullPath(GetCachedReportPath()));

        // The cache outlives this run, so a run that did not look at worktrees keeps what it holds.
        if (skippedWorktrees && isCachedReport)
        {
            var stored = await ReadJsonObjectFromFileAsync(path, cancellationToken).ConfigureAwait(false);
            KeepStoredWorktreesOfEach(stored?[nameof(Repositories)], snapshot[nameof(Repositories)]);
        }

        await WriteAtomicAsync(path,
            (stream, token) => WriteSerializationNodeAsync(stream, snapshot, token),
            cancellationToken).ConfigureAwait(false);
        if (isCachedReport)
        {
            ResetCachedReport();
        }
    }

    internal static Task WriteAtomicAsync(string path, string jsonText, CancellationToken cancellationToken)
    {
        return WriteAtomicAsync(path,
            (stream, token) => stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(jsonText), token).AsTask(),
            cancellationToken);
    }

    /// <summary>
    /// Asynchronous atomic write: streams to a same-directory temp file with overlapped I/O, then
    /// renames it over <paramref name="path"/>. Any failure, including cancellation, propagates to
    /// the caller; the destination keeps its previous contents and temp cleanup is best-effort.
    /// </summary>
    /// <remarks>
    /// Internal so tests can drive the two cancellation stages (mid-write and pre-rename) from a
    /// controlled <paramref name="writeContent"/>; neither is reachable deterministically through
    /// the public callers, whose writers are the JSON serializer and an in-memory string.
    /// </remarks>
    internal static async Task WriteAtomicAsync(string path, Func<Stream, CancellationToken, Task> writeContent,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("The save path cannot be empty or whitespace.", nameof(path));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var published = false;
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
                             bufferSize: 4096, useAsync: true))
            {
                await writeContent(stream, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(tempPath, path, overwrite: true);
            }
            catch (UnauthorizedAccessException exception)
            {
                // The replace failure from the OS names neither file; the caller shows only the message.
                throw new UnauthorizedAccessException($"Cannot replace '{path}': {exception.Message}", exception);
            }
            catch (IOException exception) when (!exception.Message.Contains(path, StringComparison.Ordinal))
            {
                throw new IOException($"Cannot replace '{path}': {exception.Message}", exception);
            }

            published = true;
        }
        finally
        {
            if (!published)
            {
                TryDeleteTempFile(tempPath);
            }
        }
    }
}
