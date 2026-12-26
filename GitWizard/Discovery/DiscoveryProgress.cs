using System.Globalization;

namespace GitWizard.Discovery;

/// <summary>How far a discovery walk has read, summed over every search root it has entered.</summary>
/// <param name="EntryCount">Files and directories recorded so far.</param>
/// <param name="DirectoryCount">Directories whose entries have been read so far.</param>
/// <param name="CurrentDirectory">The directory read most recently.</param>
public sealed record DiscoveryProgress(long EntryCount, long DirectoryCount, string? CurrentDirectory)
{
    /// <summary>One status line, counts first so that trimming a long path keeps them readable.</summary>
    public string Describe() =>
        string.Create(CultureInfo.InvariantCulture,
            $"Scanned {EntryCount:N0} entries in {DirectoryCount:N0} directories, latest: {CurrentDirectory}");
}
