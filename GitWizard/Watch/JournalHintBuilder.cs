using MFTLib.Index;

namespace GitWizard.Watch;

static class JournalHintBuilder
{
    // The retained loss says what happened and when it was found; the watch state and the
    // recovery-stopped flag say where recovery stands now. A null state means the caller does not
    // know it, and the hint then makes no claim about recovery.
    public static string BuildHint(
        JournalCheckpointLoss loss,
        WatchState? watchState,
        bool recoveryStopped,
        long? maximumRecommendedSize = null,
        long? currentMaximumSize = null)
    {
        return loss.Cause switch
        {
            JournalCheckpointLossCause.JournalRecreated => BuildRecreatedHint(loss, watchState, recoveryStopped),

            JournalCheckpointLossCause.CheckpointTrimmed => BuildTrimmedHint(
                loss,
                watchState,
                recoveryStopped,
                maximumRecommendedSize,
                currentMaximumSize),

            JournalCheckpointLossCause.JournalAdvanced => BuildAdvancedHint(loss, watchState, recoveryStopped),

            _ => $"Hint on {loss.Volume}: Checkpoint loss detected."
        };
    }

    static string BuildRecreatedHint(JournalCheckpointLoss loss, WatchState? watchState, bool recoveryStopped)
    {
        return loss.DetectedDuring switch
        {
            JournalCheckpointLossDetection.LiveWatch =>
                $"Hint on {loss.Volume}: The change journal was recreated, so the position " +
                "the watch had reached no longer refers to anything and live updates for this " +
                $"drive stopped.{BuildRecoveryClause(watchState, recoveryStopped)} No journal size change is needed.",
            JournalCheckpointLossDetection.ScanCatchUp =>
                $"Hint on {loss.Volume}: The change journal was recreated while the drive " +
                $"was being scanned, so the scan could not catch up.{BuildRecoveryClause(watchState, recoveryStopped)} " +
                "No journal size change is needed.",
            JournalCheckpointLossDetection.RootOpening =>
                $"Hint on {loss.Volume}: The change journal was recreated, so the saved " +
                "position no longer refers to anything and a full rescan was needed. " +
                "Nothing needs changing.",
            _ => throw new ArgumentOutOfRangeException(nameof(loss), loss.DetectedDuring, "Unknown checkpoint loss detection phase.")
        };
    }

    static string BuildAdvancedHint(JournalCheckpointLoss loss, WatchState? watchState, bool recoveryStopped)
    {
        return loss.DetectedDuring switch
        {
            JournalCheckpointLossDetection.LiveWatch =>
                $"Hint on {loss.Volume}: The change journal moved while the watch was running, " +
                $"so live updates for this drive stopped.{BuildRecoveryClause(watchState, recoveryStopped)} " +
                "No journal size change is needed.",
            JournalCheckpointLossDetection.ScanCatchUp =>
                $"Hint on {loss.Volume}: The change journal moved while the drive was being " +
                $"scanned, so the scan could not catch up.{BuildRecoveryClause(watchState, recoveryStopped)} " +
                "No journal size change is needed.",
            JournalCheckpointLossDetection.RootOpening =>
                $"Hint on {loss.Volume}: The change journal moved while the index was closed, " +
                "so the saved journal position could not be resumed. A full open rescans the drive; " +
                "a snapshot open keeps the cached index until the next full open. Nothing needs changing.",
            _ => throw new ArgumentOutOfRangeException(nameof(loss), loss.DetectedDuring, "Unknown checkpoint loss detection phase.")
        };
    }

    static string BuildTrimmedHint(
        JournalCheckpointLoss loss,
        WatchState? watchState,
        bool recoveryStopped,
        long? maximumRecommendedSize,
        long? currentMaximumSize)
    {
        var rescan = BuildRescanClause(loss, watchState, recoveryStopped);
        if (WindowsJournalLimit.IsExceededBy(loss))
        {
            return $"Hint on {loss.Volume}: {rescan}{BuildLimitSentence(loss.JournalSettings.MaximumSize)}";
        }

        if (loss.SizeThatWouldHaveRetained is not { } suggestedSize)
        {
            return $"Hint on {loss.Volume}: {rescan}The size that would have avoided this " +
                   "rescan is too large to represent, so no new size is suggested.";
        }

        var capClause = BuildCapClause(suggestedSize, maximumRecommendedSize);
        var appliedClause = currentMaximumSize is { } current && current > loss.JournalSettings.MaximumSize
            ? $"; applied {ByteSizeFormatter.Format(current)}"
            : string.Empty;

        return $"Hint on {loss.Volume}: {rescan}To prevent this, increase the journal size: " +
               $"a journal of at least {ByteSizeFormatter.Format(suggestedSize)} would have avoided " +
               $"this rescan (it was {ByteSizeFormatter.Format(loss.JournalSettings.MaximumSize)} when this was detected" +
               $"{capClause}{appliedClause}).";
    }

    // The needed size is left out: Windows keeps no journal that large. A journal already at the limit
    // is not quoted a second time.
    static string BuildLimitSentence(long detectedMaximumSize)
    {
        var detectedClause = detectedMaximumSize < WindowsJournalLimit.MaximumSizeBytes
            ? $" (it was {ByteSizeFormatter.Format(detectedMaximumSize)})"
            : string.Empty;

        return $"Windows keeps at most {ByteSizeFormatter.Format(WindowsJournalLimit.MaximumSizeBytes)} of journal, " +
               $"too little to have avoided this rescan{detectedClause}.";
    }

    static string BuildCapClause(long suggestedSize, long? maximumRecommendedSize)
    {
        if (maximumRecommendedSize is not { } maximumRecommended)
        {
            return string.Empty;
        }

        return suggestedSize > maximumRecommended
            ? $"; Enlarge stops at the recommended maximum of {ByteSizeFormatter.Format(maximumRecommended)} unless overridden"
            : $"; recommended maximum is {ByteSizeFormatter.Format(maximumRecommended)}";
    }

    // What the loss means for the drive depends on when it was found: at open the cold scan has
    // already happened, while a live-watch or scan catch-up loss leaves recovery to MFTLib and the
    // claim about it follows the current state.
    static string BuildRescanClause(JournalCheckpointLoss loss, WatchState? watchState, bool recoveryStopped)
    {
        switch (loss.DetectedDuring)
        {
            case JournalCheckpointLossDetection.LiveWatch:
                var recovery = BuildRecoveryClause(watchState, recoveryStopped);
                return loss.BytesBehind is { } liveBytesBehind
                    ? "Live updates for this drive stopped because the change journal moved " +
                      $"{ByteSizeFormatter.Format(liveBytesBehind)} past the position the watch had " +
                      $"reached.{recovery} "
                    : "Live updates for this drive stopped because the change journal moved past " +
                      $"the position the watch had reached.{recovery} ";
            case JournalCheckpointLossDetection.ScanCatchUp:
                return "The change journal moved past the position recorded before the drive's scan " +
                       $"while the scan ran, so the scan could not catch up.{BuildRecoveryClause(watchState, recoveryStopped)} ";
            case JournalCheckpointLossDetection.RootOpening:
                return loss.BytesBehind is { } bytesBehind
                    ? $"The last saved position was {ByteSizeFormatter.Format(bytesBehind)} older than " +
                      "the change journal still holds, so a full rescan was needed. "
                    : "The last saved position fell out of the change journal, so a full rescan was needed. ";
            default:
                throw new ArgumentOutOfRangeException(nameof(loss), loss.DetectedDuring, "Unknown checkpoint loss detection phase.");
        }
    }

    // Starts with a space so it follows the sentence it qualifies. Only a stopped recovery, a
    // recovering state and the two running states support a claim; any other state, or none, does not.
    static string BuildRecoveryClause(WatchState? watchState, bool recoveryStopped)
    {
        if (recoveryStopped)
        {
            return " Automatic recovery stopped, so this drive is not being kept current. Rescan this drive.";
        }

        return watchState switch
        {
            WatchState.Recovering => " The drive is being rescanned to catch up.",
            WatchState.CatchingUp => " The watch is catching up with the change journal.",
            WatchState.CaughtUp => " The drive was rescanned and the watch has caught up.",
            _ => " The current watch state is unknown, so check the drive's watch status before deciding whether to rescan."
        };
    }
}
