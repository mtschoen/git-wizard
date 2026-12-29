using GitWizard;
using MFTLibTestExtensions;

namespace GitWizardTests.TestSupport;

/// <summary>Runs the walk-backed discovery of one recursive root the way production does.</summary>
static class EnumeratedDiscovery
{
    static RecursiveDiscovery Run(
        string rootPath, ICollection<string> ignoredPaths, bool? skipHiddenDirectories = null,
        bool? includeTempDirectories = null)
    {
        var configuration = new GitWizardConfiguration();
        if (skipHiddenDirectories.HasValue)
        {
            configuration.SkipHiddenDirectories = skipHiddenDirectories.Value;
        }

        if (includeTempDirectories.HasValue)
        {
            configuration.IncludeTempDirectories = includeTempDirectories.Value;
        }

        foreach (var ignored in ignoredPaths)
        {
            configuration.IgnoredPaths.Add(ignored);
        }

        return Run(new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, true, []), rootPath);
    }

    public static RecursiveDiscovery Run(DiscoveryRequest request, string rootPath, CancellationToken cancellationToken = default)
    {
        var expanded = PathAdmission.Evaluate(rootPath, PathAdmissionContext.SearchRoot).AdmittedPath;
        return expanded == null
            ? new RecursiveDiscovery([], [], new Dictionary<string, string>())
            : Discover(request, expanded, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Walks <paramref name="expandedRoot" /> through <see cref="EnumerationDiscovery.DiscoverAsync" /> with the index's
    /// block in memory instead of a delete-on-close temporary file; the walk still reads the real tree.
    /// </summary>
    public static RecursiveDiscovery Discover(DiscoveryRequest request, string expandedRoot,
        CandidateSelectionDiagnostics? diagnostics = null, CancellationToken cancellationToken = default)
    {
        var cache = new MemoryCacheDirectory(new FrozenCacheClock());
        try
        {
            return EnumerationDiscovery.DiscoverAsync(request, expandedRoot, cancellationToken, diagnostics, cache.Apply)
                .GetAwaiter().GetResult();
        }
        finally
        {
            cache.Dispose();
        }
    }

    /// <summary>Adds the repositories found under <paramref name="rootPath" /> to <paramref name="paths" />.</summary>
    public static void GetRepositoryPaths(
        string rootPath, ICollection<string> paths, ICollection<string> ignoredPaths,
        bool? skipHiddenDirectories = null, bool? includeTempDirectories = null)
    {
        foreach (var path in Run(rootPath, ignoredPaths, skipHiddenDirectories, includeTempDirectories).Paths)
        {
            paths.Add(path);
        }
    }
}
