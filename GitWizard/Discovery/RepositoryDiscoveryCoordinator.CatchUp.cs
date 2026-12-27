using MFTLib.Index;

namespace GitWizard.Discovery;

public partial class RepositoryDiscoveryCoordinator
{
    async Task<MftIndexSession> OpenAndRefreshIndexSessionAsync(
        DiscoveryRequest request,
        MftIndexSession? prepared,
        DiscoveryAccumulator accumulator,
        DiscoveryScanProgress? scanProgress,
        IUpdateHandler? updateHandler,
        CancellationToken cancellationToken)
    {
        var scope = accumulator.Scope;
        StartCrawlProgress(updateHandler, scope.IndexRoots.Count, walksDirectories: request.NoMft);
        var session = await ReusePreparedSessionAsync(scope, prepared).ConfigureAwait(false) ??
            await Dependencies.OpenAsync(
                scope, request.NoMft ? CacheMode.Disabled : CacheMode.ExistingOnly,
                request.NoMft ? scanProgress : null, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.LaunchGate?.BeginPass();
            try
            {
                await RescanDrivesNeedingScanAsync(session, request.Purpose, accumulator, null, cancellationToken).ConfigureAwait(false);
                if (request.Purpose == DiscoveryPurpose.Current && !request.NoMft)
                {
                    await CatchUpDrivesAsync(session, accumulator, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                session.LaunchGate?.EndPass();
            }

            UpdateCrawlProgress(updateHandler, scope.IndexRoots.Count);
            var completed = session;
            session = null;
            return completed;
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    static async Task CatchUpDrivesAsync(
        MftIndexSession session,
        DiscoveryAccumulator accumulator,
        CancellationToken cancellationToken)
    {
        var candidates = session.Indices
            .Where(index =>
            {
                var drive = index.Status.Root.ToString();
                return !accumulator.RescannedDrives.Contains(drive) &&
                       !accumulator.Errors.ContainsKey(drive) &&
                       index.Status.Watch.IsSupported;
            })
            .ToArray();

        if (candidates.Length == 0)
        {
            return;
        }

        var outcomes = await Task.WhenAll(
            candidates.Select(index => CatchUpIndexAsync(index, cancellationToken))).ConfigureAwait(false);

        var fallbackIndices = outcomes
            .Where(item => item.NeedsFallbackRescan)
            .Select(item => item.Index)
            .ToArray();
        if (fallbackIndices.Length == 0)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await RescanIndicesAsync(session, fallbackIndices, accumulator, cancellationToken).ConfigureAwait(false);
    }

    static async Task<(FileIndex Index, bool NeedsFallbackRescan)> CatchUpIndexAsync(
        FileIndex index,
        CancellationToken cancellationToken)
    {
        var startResult = await index.StartWatchingAsync(cancellationToken).ConfigureAwait(false);
        if (startResult.Outcome != RootOperationOutcome.Succeeded)
        {
            if (startResult.Outcome == RootOperationOutcome.Failed)
            {
                await index.StopWatchingAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return (index, true);
        }

        RootOperationResult catchUpResult;
        try
        {
            catchUpResult = await index.WaitForCatchUpAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await index.StopWatchingAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var needsFallback = catchUpResult.Outcome != RootOperationOutcome.Succeeded ||
                            index.Status.Block is { IsCapacityExhausted: true };
        return (index, needsFallback);
    }

    static async Task RescanIndicesAsync(
        MftIndexSession session,
        FileIndex[] rescanning,
        DiscoveryAccumulator accumulator,
        CancellationToken cancellationToken)
    {
        if (rescanning.Length == 0)
        {
            return;
        }

        foreach (var index in rescanning)
        {
            session.RetainOpeningLossBeforeRescan(index.Status);
        }

        // One pass launches the broker at most once; MFTLib does not cache a failed launch.
        session.LaunchGate?.BeginPass();
        RootOperationResult[] results;
        try
        {
            results = await Task.WhenAll(rescanning.Select(index => index.RescanAsync(cancellationToken))).ConfigureAwait(false);
        }
        finally
        {
            session.LaunchGate?.EndPass();
        }

        foreach (var result in results)
        {
            var drive = result.Root.ToString();
            switch (result.Outcome)
            {
                case RootOperationOutcome.Succeeded:
                    accumulator.RescannedDrives.Add(drive);
                    break;
                case RootOperationOutcome.Failed:
                    accumulator.Errors[drive] = result.Exception?.Message ?? "The drive rescan failed.";
                    break;
                case RootOperationOutcome.NotApplicable:
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(session), result.Outcome, "Unknown rescan outcome.");
            }
        }
    }
}
