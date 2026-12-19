using LibGit2Sharp;

namespace GitWizard;

/// <summary>
/// Checks whether the target already contains every text hunk the branch changed since the
/// merge base. This checks for work that pruning would lose, not whether Git would merge
/// cleanly or produce the same tree. Merge attributes and drivers are not consulted.
/// </summary>
static class BlobMergeCheck
{
    const char ReplacementCharacter = '\uFFFD';

    static readonly CompareOptions ZeroContext = new() { ContextLines = 0, InterhunkLines = 0 };

    /// <summary>
    /// True when each zero-context hunk of <paramref name="mergeBase"/> to <paramref name="branch"/>
    /// also appears, with the same old-side range and the same replacement lines, among the hunks of
    /// <paramref name="mergeBase"/> to <paramref name="baseTip"/>. False for binary content and for
    /// any hunk the base does not carry exactly, which includes branch and base edits that touch.
    /// Also false when either patch holds U+FFFD: LibGit2Sharp decodes patch lines as UTF-8 with
    /// replacement, so different legacy-encoded bytes (such as Windows-1252 accents) would compare
    /// equal, and an unproven comparison must report not merged.
    /// </summary>
    public static bool BranchChangesAlreadyInBase(Repository repository, Blob mergeBase, Blob baseTip, Blob branch)
    {
        var branchChanges = repository.Diff.Compare(mergeBase, branch, ZeroContext);
        var baseChanges = repository.Diff.Compare(mergeBase, baseTip, ZeroContext);
        if (branchChanges.IsBinaryComparison || baseChanges.IsBinaryComparison)
        {
            return false;
        }

        if (branchChanges.Patch.Contains(ReplacementCharacter, StringComparison.Ordinal) ||
            baseChanges.Patch.Contains(ReplacementCharacter, StringComparison.Ordinal))
        {
            return false;
        }

        var baseHunks = Hunks(baseChanges.Patch).ToHashSet(StringComparer.Ordinal);
        return Hunks(branchChanges.Patch).All(baseHunks.Contains);
    }

    // Each hunk is its old-side range from the "@@ -a,b +c,d @@" header (the new-side range shifts
    // with unrelated edits and is left out) followed by its body lines.
    static IEnumerable<string> Hunks(string patch)
    {
        const string headerStart = "@@ -";
        var current = new List<string>();
        foreach (var line in patch.Split('\n'))
        {
            if (line.StartsWith(headerStart, StringComparison.Ordinal))
            {
                if (current.Count > 0)
                {
                    yield return string.Join('\n', current);
                    current.Clear();
                }

                var newSideStart = line.IndexOf(" +", StringComparison.Ordinal);
                current.Add(line[headerStart.Length..newSideStart]);
            }
            else if (current.Count > 0 && line.Length > 0)
            {
                current.Add(line);
            }
        }

        if (current.Count > 0)
        {
            yield return string.Join('\n', current);
        }
    }
}
