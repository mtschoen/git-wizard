using GitWizard.Watch;
using GitWizard.Watch.Linux;
using MFTLib;
using MFTLib.Index;

namespace GitWizard.Discovery;

public sealed class RepositoryDiscoveryDependencies
{
    public required bool IsWindows { get; init; }
    public required bool IsLinux { get; init; }
    public required Func<DiscoveryRequest, string, CancellationToken,
        Task<RecursiveDiscovery>> CrawlRootAsync
    { get; init; }
    public Func<IReadOnlyList<string>, CacheMode,
        IProgress<IndexScanProgress>?, CancellationToken,
        Task<MftIndexSession>>? OpenIndexAsync
    { get; init; }
    public Func<FileIndexOptions, FileIndexOptions> ConfigureOptions { get; init; } = options => options;
    public required Func<CancellationToken, Task<string[]?>> ReadListAsync { get; init; }
    public required Func<IReadOnlyList<string>, CancellationToken, Task> WriteListAsync { get; init; }
    public required Func<string, RepositoryCandidateKind, bool> CandidateExists { get; init; }
    public required Func<IVolumeChangeSource> CreateLinuxSource { get; init; }
    internal Func<string, bool>? BrokerLaunch { get; init; }

    internal TimeSpan? BrokerConnectTimeout { get; init; }

    internal Func<BrokerLaunchGate, TimeSpan?, BrokerSession>? BrokerSessionFactory { get; init; }

    internal Func<string, FileAttributes> GetFileAttributes { get; init; } = File.GetAttributes;

    internal Func<FileIndexSet, IReadOnlyCollection<string>, CancellationToken, IReadOnlyDictionary<string, long>>
        ComputeRepositorySizes
    { get; set; } = RepositorySizeCalculator.Default.Compute;

    /// <summary>Entries between progress reports while the startup buffer reconciles.</summary>
    internal int ReconcileProgressInterval
    {
        get => _reconcileProgressInterval;
        init => _reconcileProgressInterval = value >= 1
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "The progress interval must be at least 1.");
    }

    int _reconcileProgressInterval = 50_000;

    internal Task<MftIndexSession> OpenAsync(DiscoveryScope scope, CacheMode cacheMode,
        IProgress<IndexScanProgress>? progress, CancellationToken cancellationToken)
    {
        if (OpenIndexAsync is { } open)
        {
            return open(scope.IndexRoots, cacheMode, progress, cancellationToken);
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("MFT discovery requires Windows.");
        }

        return MftIndexSession.OpenWithLaunchGateAsync(scope.IndexRoots, scope.Request.Configuration,
            new MftIndexSession.SessionOpenOptions(cacheMode, ConfigureOptions, BrokerLaunch, BrokerConnectTimeout, BrokerSessionFactory),
            progress, cancellationToken);
    }

    public static RepositoryDiscoveryDependencies CreateDefault(Func<FileIndexOptions, FileIndexOptions>? configureOptions = null)
    {
        return new RepositoryDiscoveryDependencies
        {
            IsWindows = OperatingSystem.IsWindows(),
            IsLinux = OperatingSystem.IsLinux(),
            CrawlRootAsync = (request, root, token) => EnumerationDiscovery.DiscoverAsync(request, root, token,
                configureOptions: configureOptions),
            ConfigureOptions = configureOptions ?? (options => options),
            ReadListAsync = LocalFiles.ReadRepositoryPathsForDiscoveryAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => OperatingSystem.IsLinux()
                ? new FanotifyVolumeChangeSource()
                : throw new PlatformNotSupportedException("Linux source requires Linux.")
        };
    }
}
