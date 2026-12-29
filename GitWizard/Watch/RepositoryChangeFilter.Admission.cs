namespace GitWizard.Watch;

public sealed partial class RepositoryChangeFilter
{
    // A root not yet tracked enters the Live list only when a search root claims and admits it
    // through the path-only rules of PathAdmission.
    bool AdmitsNewRoot(WatchPath root) =>
        PathAdmission.Evaluate(root.Original, _newRoot).IsAdmitted;

    // Checks search-root admission for a candidate that already passed root-origin selection (a
    // Created root, a case-only rename of a tracked root, or a same-window replacement of a
    // deleted tracked root). An exact retained root outside every search root has no enclosing
    // search root to restrict it.
    internal bool AdmitsWithinSearchRoot(WatchPath candidate) =>
        PathAdmission.Evaluate(candidate.Original, _trackedRoot).IsAdmitted;

    // The same decision once the repository is confirmed, when its Hidden attributes can be read.
    internal bool AdmitsOnDisk(string rootPath) =>
        PathAdmission.Evaluate(rootPath, _trackedRoot with { HasHiddenAttributeWithin = PathAdmission.HasHiddenAttributeOnDisk }).IsAdmitted;

    internal bool AdmitsMovedDescendant(WatchPath candidate, bool returnsToSamePath) =>
        AdmitsNewRoot(candidate) ||
        (returnsToSamePath && AdmitsWithinSearchRoot(candidate));
}
