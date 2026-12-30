using MFTLib.Index;

namespace GitWizard.Watch;

// Windows keeps no USN journal larger than 4 GiB, so no larger size is named, requested or recommended.
// A checkpoint that needed more than that leaves only the rescan.
public static class WindowsJournalLimit
{
    public const long MaximumSizeBytes = 4L * 1024 * 1024 * 1024;

    public const string GrowRefusalReason = "Enlarging the journal cannot help.";

    public static bool IsExceededBy(JournalCheckpointLoss loss) =>
        loss is { Cause: JournalCheckpointLossCause.CheckpointTrimmed, SizeThatWouldHaveRetained: > MaximumSizeBytes };
}
