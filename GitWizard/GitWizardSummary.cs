namespace GitWizard;

public class GitWizardSummary
{
    public int TotalRepositories { get; set; }
    public int Dirty { get; set; }
    public int Unpushed { get; set; }
    public int Stale { get; set; }
    public int MergedBranches { get; set; }
    public int BehindRemote { get; set; }
    public int UnhealthySubmodules { get; set; }

    /// <summary>Repositories, and unreadable paths, with a state that could not be determined.</summary>
    public int Unknown { get; set; }

    public List<AttentionItem> NeedingAttention { get; set; } = [];

    public static GitWizardSummary FromReport(GitWizardReport report)
    {
        var summary = new GitWizardSummary
        {
            TotalRepositories = report.Repositories.Count
        };

        foreach (var (path, repository) in report.Repositories)
        {
            var reasons = new List<string>();

            if (repository.HasPendingChanges)
            {
                summary.Dirty++;
                reasons.Add("dirty");
            }

            if (repository.LocalOnlyCommits)
            {
                summary.Unpushed++;
                reasons.Add("unpushed");
            }

            if (repository.IsStale)
            {
                summary.Stale++;
                reasons.Add("stale");
            }

            if (repository.Branches?.Any(b => b.IsMerged) == true)
            {
                summary.MergedBranches++;
                reasons.Add("merged-branches");
            }

            if (repository.BehindRemoteCount > 0)
            {
                summary.BehindRemote++;
                reasons.Add("behind-remote");
            }

            if (repository.IndexRefreshReason is { } indexReason)
            {
                reasons.Add($"index-needs-refresh ({indexReason})");
            }

            // A failed status refresh leaves these unset or stale; a fetch-only failure still read the checkout.
            if (!repository.HasStatusError)
            {
                if (repository.IsDetachedHead)
                {
                    reasons.Add("detached-head");
                }

                if (!repository.IsPublishReady)
                {
                    reasons.Add("not-publish-ready");
                }
            }

            var findings = RepositoryHealthFindings.Find(repository).ToList();
            summary.UnhealthySubmodules += findings.Count(finding => finding.Kind == RepositoryHealthFindingKind.UnhealthySubmodule);
            if (findings.Any(finding => finding.Kind == RepositoryHealthFindingKind.Unknown))
            {
                summary.Unknown++;
            }

            if (reasons.Count > 0 || findings.Count > 0)
            {
                summary.NeedingAttention.Add(new AttentionItem
                {
                    Path = path,
                    Reasons = reasons,
                    Findings = [.. findings.Select(finding => finding.Description)]
                });
            }
        }

        return summary;
    }
}

public class AttentionItem
{
    public string Path { get; set; } = string.Empty;
    public List<string> Reasons { get; set; } = [];

    /// <summary>Findings that each take a line of their own in the text report.</summary>
    public List<string> Findings { get; set; } = [];
}
