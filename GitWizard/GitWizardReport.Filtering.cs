namespace GitWizard;

public partial class GitWizardReport
{
    /// <summary>
    /// A view of this report that keeps only the repositories <paramref name="keep"/> accepts. Every
    /// other member is copied by the runtime (<see cref="object.MemberwiseClone"/>), so a member added to
    /// the report later survives filtering without anyone remembering to list it. The discovery
    /// session, cached sizes and previous-report link stay with the original, which remains the owner.
    /// </summary>
    internal GitWizardReport CopyWithRepositories(Func<string, bool> keep)
    {
        var copy = (GitWizardReport)MemberwiseClone();
        copy._discoverySession = null;
        copy._indexedSizes = null;
        copy._previousReport = null;
        copy.Repositories = new SortedDictionary<string, GitWizardRepository>(StringComparer.Ordinal);
        lock (Repositories)
        {
            foreach (var (path, repository) in Repositories)
            {
                if (keep(path))
                {
                    copy.Repositories[path] = repository;
                }
            }
        }

        return copy;
    }
}
