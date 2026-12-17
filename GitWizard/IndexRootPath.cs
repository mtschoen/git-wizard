using MFTLib.Index;

namespace GitWizard;

static class IndexRootPath
{
    internal static string? Read(FileIndex index, CancellationToken cancellationToken = default)
    {
        if (index.Status.Block is null)
        {
            return null;
        }

        FileEntry rootEntry;
        try
        {
            rootEntry = index.RootEntry(cancellationToken);
        }
        catch (InvalidOperationException exception) when (exception is not ObjectDisposedException)
        {
            // The directory view can lose its binding between the status read and query admission.
            return null;
        }

        return rootEntry.Path;
    }
}
