using System.Runtime.Versioning;
using GitWizard.Discovery;
using MFTLib;
using MFTLib.Index;

namespace GitWizard;

public sealed partial class MftIndexSession
{
    internal static Task<MftIndexSession> OpenSelectedVolumesAsync(IReadOnlyList<string> drives,
        BrokerSession brokerSession,
        string cacheDirectory, IProgress<IndexScanProgress>? progress, CancellationToken cancellationToken,
        Func<FileIndexOptions, FileIndexOptions>? configureOptions = null) =>
        OpenSelectedVolumesAsync(drives, brokerSession,
            new CacheSelection(cacheDirectory, CacheMode.Persistent), progress, cancellationToken, configureOptions);

    internal readonly record struct CacheSelection(string Directory, CacheMode CacheMode);

    internal readonly record struct SessionOpenOptions(
        CacheMode CacheMode, Func<FileIndexOptions, FileIndexOptions>? ConfigureOptions,
        Func<string, bool>? Launch, TimeSpan? ConnectTimeout = null,
        Func<BrokerLaunchGate, TimeSpan?, BrokerSession>? BrokerFactory = null);

    [SupportedOSPlatform("windows")]
    internal static async Task<MftIndexSession> OpenWithLaunchGateAsync(
        IReadOnlyList<string> roots, GitWizardConfiguration configuration, SessionOpenOptions openOptions,
        IProgress<IndexScanProgress>? progress, CancellationToken cancellationToken)
    {
        var cache = new CacheSelection(MftIndexCachePolicy.GetCacheDirectory(GitWizardApi.GetLocalFilesPath()), openOptions.CacheMode);
        var gate = new BrokerLaunchGate(openOptions.Launch ?? BrokerLauncher.Launch);
        // Persistent opens can scan immediately. Cache-only and walk-only opens never launch a broker;
        // discovery brackets the later rescan, and watch startup keeps that pass open through arming.
        if (openOptions.CacheMode == CacheMode.Persistent)
        {
            gate.BeginPass();
        }

        BrokerSession? broker = null;
        try
        {
            FileIndexOptions ConfigureWalk(FileIndexOptions options)
            {
                var configured = EnumerationDiscovery.ConfigureWalk(options, configuration);
                return openOptions.ConfigureOptions?.Invoke(configured) ?? configured;
            }

            var createBroker = openOptions.BrokerFactory ?? ((launchGate, timeout) => new BrokerSession(launchGate.Launch, timeout));
            broker = createBroker(gate, openOptions.ConnectTimeout);
            var opening = OpenSelectedVolumesAsync(roots, broker, cache, progress, cancellationToken, ConfigureWalk);
            broker = null;
            var session = await opening.ConfigureAwait(false);
            session.LaunchGate = gate;
            return session;
        }
        finally
        {
            gate.EndPass();
            if (broker is not null)
            {
                await broker.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static Task<MftIndexSession> OpenSelectedVolumesAsync(IReadOnlyList<string> drives,
        BrokerSession brokerSession,
        CacheSelection cache, IProgress<IndexScanProgress>? progress, CancellationToken cancellationToken,
        Func<FileIndexOptions, FileIndexOptions>? configureOptions = null)
    {
        var requested = RootKeyProjection.ParseRootKeys(drives);
        return OpenAsync(requested, brokerSession, cache, progress, cancellationToken, options =>
        {
            var selected = options with
            {
                Producer = cache.CacheMode == CacheMode.Disabled
                ? ProducerSelection.WalkOnly : ProducerSelection.Automatic
            };
            return configureOptions?.Invoke(selected) ?? selected;
        });
    }
}
