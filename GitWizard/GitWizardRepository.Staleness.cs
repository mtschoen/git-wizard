using System.Text.Json.Serialization;

namespace GitWizard;

public partial class GitWizardRepository
{
    /// <summary>Days without a commit after which a repository counts as stale (exclusive: day 30 is not stale).</summary>
    public const int StaleAfterDays = 30;

    /// <summary>
    /// The one stale predicate: the CLI "stale" reason, the row day-count decoration and the Stale filter
    /// all read it, so they cannot drift apart.
    /// </summary>
    [JsonIgnore]
    public bool IsStale => DaysSinceLastCommit > StaleAfterDays;
}
