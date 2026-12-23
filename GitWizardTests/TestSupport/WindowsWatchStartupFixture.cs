using MFTLibTestExtensions;

namespace GitWizardTests.TestSupport;

// Synthetic journal records shared by the Windows watch startup fixtures.
public abstract class WindowsWatchStartupFixture
{
    private protected static SyntheticJournalRecord Entry(ulong recordNumber, ulong parentNumber, string name, SyntheticJournalReason reason, bool isDirectory = false) =>
        new()
        {
            RecordNumber = recordNumber,
            ParentRecordNumber = parentNumber,
            SequenceNumber = 1,
            FileName = name,
            Reason = reason,
            FileAttributes = isDirectory ? FileAttributes.Directory : FileAttributes.Normal,
            Timestamp = PackedIndexFixture.CompletionTimestamp,
            Usn = 1001
        };
}
