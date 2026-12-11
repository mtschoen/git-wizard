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

    internal static async Task<MftIndexSession> OpenSelectedVolumesAsync(IReadOnlyList<string> drives,
        BrokerSession brokerSession,
        CacheSelection cache, IProgress<IndexScanProgress>? progress, CancellationToken cancellationToken,
        Func<FileIndexOptions, FileIndexOptions>? configureOptions = null)
    {
        var requested = RootKeyProjection.ParseRootKeys(drives);
        var session = await OpenAsync(requested, brokerSession, cache, progress, cancellationToken, options =>
        {
            var selected = options with
            {
                Producer = cache.CacheMode == CacheMode.Disabled
                ? ProducerSelection.WalkOnly : ProducerSelection.Automatic
            };
            return configureOptions?.Invoke(selected) ?? selected;
        }).ConfigureAwait(false);
        return session;
    }
}
