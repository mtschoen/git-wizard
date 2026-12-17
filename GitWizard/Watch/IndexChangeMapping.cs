using MFTLib.Index;

namespace GitWizard.Watch;

static class IndexChangeMapping
{
    // Captured locations preserve event history because Entry.Path follows later moves.
    // Entry.IsDirectory is read here, on the watch thread; when a slot was reused in the same batch,
    // the superseded handle refuses column reads. Unknown types must reach moved-in probing,
    // because Created destinations outside tracked repositories are otherwise ignored.
    // A held-handle delete reports DeletePending at the pre-move path first and Deleted at the same
    // path later, and both map to a deletion because the second is the expected completion.
    internal static IReadOnlyList<VolumeChangeEntry> Map(FileChange change)
    {
        if (change.Path is null)
        {
            return change.Kind == FileChangeKind.Renamed && change.PreviousPath is not null
                ? [new VolumeChangeEntry(change.PreviousPath, VolumeEntryKind.Deleted)]
                : [];
        }

        return change.Kind switch
        {
            FileChangeKind.Created => [new VolumeChangeEntry(change.Path, VolumeEntryKind.Created)],
            FileChangeKind.DeletePending => [new VolumeChangeEntry(change.Path, VolumeEntryKind.Deleted)],
            FileChangeKind.Deleted => [new VolumeChangeEntry(change.Path, VolumeEntryKind.Deleted)],
            FileChangeKind.Modified => [new VolumeChangeEntry(change.Path, VolumeEntryKind.Modified)],
            FileChangeKind.Renamed when NeedsMovedInProbe(change.Entry) && change.PreviousPath is not null =>
            [
                new VolumeChangeEntry(change.PreviousPath, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(change.Path, VolumeEntryKind.MovedIn)
            ],
            FileChangeKind.Renamed when NeedsMovedInProbe(change.Entry) =>
                [new VolumeChangeEntry(change.Path, VolumeEntryKind.MovedIn)],
            FileChangeKind.Renamed when change.PreviousPath is not null =>
            [
                new VolumeChangeEntry(change.PreviousPath, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(change.Path, VolumeEntryKind.Created)
            ],
            FileChangeKind.Renamed => [new VolumeChangeEntry(change.Path, VolumeEntryKind.Created)],
            _ => throw new ArgumentOutOfRangeException(nameof(change), change.Kind, "Unknown file change kind.")
        };
    }

    static bool NeedsMovedInProbe(FileEntry entry)
    {
        try
        {
            return entry.IsDirectory;
        }
        catch (InvalidOperationException exception) when (exception is not ObjectDisposedException && entry.IsDeleted)
        {
            return true;
        }
    }
}
