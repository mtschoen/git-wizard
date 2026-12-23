namespace GitWizard.CLI;

static class ReportTextFormatter
{
    internal static void Write(TextWriter writer, GitWizardReport report, bool cached,
        IReadOnlyCollection<(string Path, RepositoryHealthFinding Finding)>? unreadablePaths = null,
        TimeProvider? timeProvider = null)
    {
        unreadablePaths ??= [];
        var summary = GitWizardSummary.FromReport(report);
        var heading = cached ? "Cached report" : "Repositories";
        writer.WriteLine($"{heading}: {summary.TotalRepositories}; dirty={summary.Dirty} unpushed={summary.Unpushed} stale={summary.Stale} merged-branches={summary.MergedBranches} behind-remote={summary.BehindRemote} unhealthy-submodules={summary.UnhealthySubmodules} unknown={summary.Unknown + unreadablePaths.Count}");
        foreach (var item in summary.NeedingAttention)
        {
            if (item.Reasons.Count > 0)
            {
                writer.WriteLine($"{item.Path}: {string.Join(", ", item.Reasons)}");
            }

            foreach (var finding in item.Findings)
            {
                writer.WriteLine($"{item.Path}: {finding}");
            }
        }

        foreach (var (path, finding) in unreadablePaths)
        {
            writer.WriteLine($"{path}: {finding.Description}");
        }

        FetchReportFormatter.Write(writer, report, timeProvider ?? TimeProvider.System);
        WriteRun(writer, report.Run ?? new ReportRunSummary());
    }

    internal static void WriteRun(TextWriter writer, ReportRunSummary run)
    {
        writer.WriteLine($"Run: created={run.Created} refreshed={run.Refreshed} skipped={run.Skipped}");
        foreach (var warning in run.Warnings)
        {
            writer.WriteLine(warning);
        }
    }
}
