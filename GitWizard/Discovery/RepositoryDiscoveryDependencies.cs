using System.Runtime.Versioning;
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
    { get; set; } = RepositorySizeCalculator.Compute;

    /// <summary>Entries between progress reports while the startup buffer reconciles.</summary>
    internal int ReconcileProgressInterval
    {
        get => _reconcileProgressInterval;
        init => _reconcileProgressInterval = value >= 1
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "The progress interval must be at least 1.");
    }

    int _reconcileProgressInterval = 50_000;

    internal async Task<MftIndexSession> OpenAsync(DiscoveryScope scope, CacheMode cacheMode,
        IProgress<IndexScanProgress>? progress, CancellationToken cancellationToken)
    {
        if (OpenIndexAsync is { } open)
        {
            return await open(scope.IndexRoots, cacheMode, progress, cancellationToken).ConfigureAwait(false);
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("MFT discovery requires Windows.");
        }

        var gate = new BrokerLaunchGate(BrokerLaunch ?? BrokerLauncher.Launch);
        var cache = new MftIndexSession.CacheSelection(
            MftIndexCachePolicy.GetCacheDirectory(GitWizardApi.GetLocalFilesPath()), cacheMode);
        var session = BrokerSessionFactory is { } factory
            ? await OpenWithAsync(scope, factory(gate, BrokerConnectTimeout), cache, progress, cancellationToken).ConfigureAwait(false)
            : await OpenWithAsync(scope, new BrokerSession(gate.Launch, BrokerConnectTimeout), cache, progress, cancellationToken)
                .ConfigureAwait(false);
        session.LaunchGate = gate;
        return session;
    }

    [SupportedOSPlatform("windows")]
    Task<MftIndexSession> OpenWithAsync(DiscoveryScope scope, BrokerSession broker,
        MftIndexSession.CacheSelection cache, IProgress<IndexScanProgress>? progress, CancellationToken cancellationToken) =>
        MftIndexSession.OpenSelectedVolumesAsync(scope.IndexRoots, broker, cache, progress, cancellationToken,
            options => ConfigureOptions(EnumerationDiscovery.ConfigureWalk(options, scope.Request.Configuration)));

    public static RepositoryDiscoveryDependencies CreateDefault(Func<FileIndexOptions, FileIndexOptions>? configureOptions = null)
    {
        return new RepositoryDiscoveryDependencies
        {
            IsWindows = OperatingSystem.IsWindows(),
            IsLinux = OperatingSystem.IsLinux(),
            CrawlRootAsync = (request, root, token) => EnumerationDiscovery.DiscoverAsync(request, root, token,
                configureOptions: configureOptions),
            ConfigureOptions = configureOptions ?? (options => options),
            ReadListAsync = GitWizardApi.GetCachedRepositoryPathsAsync,
            WriteListAsync = GitWizardApi.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => OperatingSystem.IsLinux()
                ? new FanotifyVolumeChangeSource()
                : throw new PlatformNotSupportedException("Linux source requires Linux.")
        };
    }
}
