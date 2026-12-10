using System.Text;

namespace GitWizardTests.TestSupport;

/// <summary>
/// Reads a file named by a <c>GIT_TRACE*</c> variable. Git opens trace targets with full sharing and a
/// long-lived descendant that inherited the variable (for example the fsmonitor daemon a status run starts)
/// keeps its own write handle open after the status process exits. <see cref="File.ReadAllText(string)"/>
/// requests <see cref="FileShare.Read"/>, which Windows refuses while any writer is open, so the reader
/// must share with writers.
/// </summary>
internal static class GitTraceFile
{
    internal static string ReadAllText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    internal static async Task<string> ReadAllTextAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }
}
