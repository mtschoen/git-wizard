using System.Collections.ObjectModel;

namespace GitWizard.Discovery;

public sealed class DiscoveryScope
{
    public DiscoveryRequest Request { get; }
    public IReadOnlyList<string> SearchRoots { get; }
    public IReadOnlyList<string> RetainedRoots { get; }
    public IReadOnlyList<string> IgnoredRoots { get; }
    public IReadOnlyList<string> IndexRoots { get; }
    public IReadOnlyDictionary<string, string> ExpansionErrors { get; }
    internal IReadOnlyDictionary<string, (string Reason, bool ExactRoot)> SkippedFolders { get; }

    DiscoveryScope(DiscoveryRequest request, IReadOnlyList<string> searchRoots,
        IReadOnlyList<string> retainedRoots, IReadOnlyList<string> ignoredRoots,
        IReadOnlyDictionary<string, string> errors,
        IReadOnlyDictionary<string, (string Reason, bool ExactRoot)> skippedFolders)
    {
        Request = request;
        SearchRoots = Array.AsReadOnly<string>([.. searchRoots]);
        RetainedRoots = Array.AsReadOnly<string>([.. retainedRoots]);
        IgnoredRoots = Array.AsReadOnly<string>([.. ignoredRoots]);
        IndexRoots = Array.AsReadOnly<string>([.. searchRoots.Concat(retainedRoots.Where(retained =>
            !searchRoots.Any(search => WatchPath.Parse(retained).IsUnderOrEqual(WatchPath.Parse(search)))))
            .Distinct(WatchPath.StringComparer)]);
        ExpansionErrors = new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(errors, WatchPath.StringComparer));
        SkippedFolders = skippedFolders;
    }

    // Inventory error key and text for a scope that names no root at all (see HasNoRoots).
    public const string NoRootsErrorKey = "*";
    public const string NoRootsErrorMessage = "No search roots configured.";

    /// <summary>
    /// True when neither a usable search root nor a retained root remains, so discovery is
    /// <see cref="DiscoveryOutcome.Unusable"/> without scanning anything.
    /// </summary>
    public bool HasNoRoots => SearchRoots.Count == 0 && RetainedRoots.Count == 0;

    /// <summary>
    /// Expansion errors and naming skips when no root remains. If nothing was skipped,
    /// includes <see cref="NoRootsErrorMessage"/>. Empty when any root remains.
    /// </summary>
    public IReadOnlyDictionary<string, string> GetNoRootsErrors()
    {
        if (!HasNoRoots)
        {
            return new Dictionary<string, string>();
        }

        var errors = new Dictionary<string, string>(ExpansionErrors, WatchPath.StringComparer);
        foreach (var (folder, skip) in SkippedFolders)
        {
            errors[folder] = skip.Reason;
        }
        if (SkippedFolders.Count == 0)
        {
            errors[NoRootsErrorKey] = NoRootsErrorMessage;
        }
        return errors;
    }

    public static DiscoveryScope Create(DiscoveryRequest request)
    {
        var skippedFolders = new Dictionary<string, (string Reason, bool ExactRoot)>(WatchPath.StringComparer);
        var errors = new Dictionary<string, string>(WatchPath.StringComparer);
        string[] ExpandRoots(IEnumerable<string> paths, bool retained)
        {
            var roots = new List<string>();
            foreach (var path in paths)
            {
                if (SearchPaths.ExpandDiscoveryRoot(path, retained, out var skippedFolder) is { } expanded)
                {
                    roots.Add(expanded);
                }
                else if (skippedFolder is { } skip)
                {
                    skippedFolders.TryAdd(skip.Path, (skip.Reason, skip.ExactRoot));
                }
                else if (!retained)
                {
                    errors[path] = $"Search path does not exist or could not be expanded: {path}";
                }
            }
            return [.. roots];
        }

        return new DiscoveryScope(request, ExpandRoots(request.Configuration.SearchPaths, retained: false),
            ExpandRoots(request.RetainedRoots, retained: true),
            SearchPaths.ExpandIgnoredPaths(request.Configuration.IgnoredPaths), errors, skippedFolders);
    }

    public static DiscoveryScope CreateExpanded(DiscoveryRequest request, IReadOnlyList<string> searchRoots,
        IReadOnlyList<string> retainedRoots, IReadOnlyList<string> ignoredRoots,
        IReadOnlyDictionary<string, string>? initialErrors = null) =>
        new(request, searchRoots, retainedRoots, ignoredRoots,
            initialErrors ?? new Dictionary<string, string>(WatchPath.StringComparer),
            new Dictionary<string, (string Reason, bool ExactRoot)>(WatchPath.StringComparer));
}
