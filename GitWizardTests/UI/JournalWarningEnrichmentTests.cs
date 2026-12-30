using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;
using MFTLib;
using MFTLib.Index;

namespace GitWizardTests.UI;

// Regression tests for journal warning enrichment running off the UI thread without
// blocking Live scan warning delivery or overwriting newer/stopped/enlarged state.
[NonParallelizable]
public class JournalWarningEnrichmentTests
{
    LocalFilesSandbox? _sandbox;

    [SetUp]
    public void SetUp() => _sandbox = new LocalFilesSandbox();

    [TearDown]
    public void TearDown()
    {
        _sandbox?.Dispose();
        _sandbox = null;
    }

    [Test]
    public async Task StartupEnrichmentQueriesRunOffUiThreadAndDoNotBlockUiCallback()
    {
        using var dispatcher = new ThreadedUiDispatcher();
        var source = CreateSingleDriveSource('C', 32L * 1024 * 1024, 130L * 1024 * 1024);
        var maxGate = CreateOffUiGate(dispatcher);
        var settingsGate = CreateOffUiGate(dispatcher);
        source.OnQueryMaximumRecommendedSize = maxGate.OnQuery;
        source.OnQueryUsnJournalSettings = settingsGate.OnQuery;

        var main = CreateMainViewModel(dispatcher, source);
        var running = main.LiveWatch.ToggleLiveAsync();
        try
        {
            await source.Started;
            Assert.That(await maxGate.Entered.Task, Is.False,
                "QueryMaximumRecommendedSize must run off the UI thread when surfacing Live scan warnings.");

            var rowCountWhileMaxBlocked = 0;
            await dispatcher.InvokeAsync(() => rowCountWhileMaxBlocked = main.LiveWatch.JournalWarnings.Count);
            Assert.That(rowCountWhileMaxBlocked, Is.EqualTo(1),
                "SurfaceNewLiveScanWarnings must return on the UI thread while QueryMaximumRecommendedSize is in flight.");

            var row = await GetSingleRowAsync(dispatcher, main);
            var enrichment = await CurrentEnrichmentAsync(dispatcher, main);

            maxGate.Release.SetResult();
            Assert.That(await settingsGate.Entered.Task, Is.False,
                "QueryUsnJournalSettings must run off the UI thread when surfacing Live scan warnings.");

            var uiResponsiveWhileSettingsBlocked = false;
            await dispatcher.InvokeAsync(() => uiResponsiveWhileSettingsBlocked = main.LiveWatch.IsLive);
            Assert.That(uiResponsiveWhileSettingsBlocked, Is.True,
                "SurfaceNewLiveScanWarnings must not block the UI thread while QueryUsnJournalSettings is in flight.");

            settingsGate.Release.SetResult();
            await enrichment.Completion;

            string? enrichedMessage = null;
            await dispatcher.InvokeAsync(() => enrichedMessage = row.Warning.Message);
            Assert.That(enrichedMessage, Does.Contain("recommended maximum is 4 GB"));
        }
        finally
        {
            maxGate.Release.TrySetResult();
            settingsGate.Release.TrySetResult();
            await main.DisposeAsync();
            await running;
            await source.DisposeAsync();
        }
    }

    [Test]
    public async Task EnrichmentCompletingAfterLiveStopsDoesNotOverwriteState()
    {
        using var dispatcher = new ThreadedUiDispatcher();
        var source = CreateSingleDriveSource('C', 32L * 1024 * 1024, 130L * 1024 * 1024);
        var settingsGate = CreateOffUiGate(dispatcher);
        source.OnQueryUsnJournalSettings = settingsGate.OnQuery;

        var main = CreateMainViewModel(dispatcher, source);
        var running = main.LiveWatch.ToggleLiveAsync();
        try
        {
            await source.Started;
            Assert.That(await settingsGate.Entered.Task, Is.False,
                "Enrichment query must run off the UI thread so Live stop can race it.");
            var staleRow = await GetSingleRowAsync(dispatcher, main);

            await main.LiveWatch.ToggleLiveAsync();
            await running;

            await dispatcher.InvokeAsync(() =>
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(main.LiveWatch.IsLive, Is.False);
                    Assert.That(main.LiveWatch.JournalWarnings, Is.Empty);
                }
            });

            var enrichment = await CurrentEnrichmentAsync(dispatcher, main);
            settingsGate.Release.SetResult();
            await enrichment.Completion;

            await dispatcher.InvokeAsync(() =>
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(main.LiveWatch.JournalWarnings, Is.Empty);
                    Assert.That(staleRow.Warning.CurrentMaximumSize, Is.Null);
                }
            });
        }
        finally
        {
            settingsGate.Release.TrySetResult();
            await main.DisposeAsync();
            await running;
            await source.DisposeAsync();
        }
    }

    [Test]
    public async Task EnrichmentCompletingAfterNewerWarningSupersedesItDoesNotOverwriteState()
    {
        const long staleRecommendedMax = 1L * 1024 * 1024 * 1024;
        const long freshRecommendedMax = 2L * 1024 * 1024 * 1024;
        const long staleCurrentMax = 32L * 1024 * 1024;
        const long freshCurrentMax = 64L * 1024 * 1024;

        using var dispatcher = new ThreadedUiDispatcher();
        var source = CreateSingleDriveSource('C', staleCurrentMax, 130L * 1024 * 1024);
        source.MaximumRecommendedSizes['C'] = staleRecommendedMax;

        var firstSettingsGate = CreateFirstCallOffUiGate(dispatcher);
        source.OnQueryUsnJournalSettings = firstSettingsGate.OnQuery;

        var main = CreateMainViewModel(dispatcher, source);
        var running = main.LiveWatch.ToggleLiveAsync();
        try
        {
            await source.Started;
            Assert.That(await firstSettingsGate.Entered.Task, Is.False,
                "Enrichment query must run off the UI thread so a newer warning can supersede it.");

            source.MaximumRecommendedSizes['C'] = freshRecommendedMax;
            source.Settings['C'] = source.Settings['C'] with { MaximumSize = freshCurrentMax };
            var newerLoss = FakeJournalSettingsSource.TrimmedLoss('C', freshCurrentMax, 200L * 1024 * 1024,
                detectedDuring: JournalCheckpointLossDetection.LiveWatch);
            source.RaiseJournalWarning(new JournalWarning
            {
                DriveLetter = "C",
                VolumeSerial = 'C',
                Loss = newerLoss,
                WatchState = WatchState.CaughtUp
            });

            await dispatcher.InvokeAsync(() => { });
            var currentRow = await GetSingleRowAsync(dispatcher, main);
            await WatchForEnrichment(currentRow, freshRecommendedMax, freshCurrentMax);
            var enrichment = await CurrentEnrichmentAsync(dispatcher, main);

            firstSettingsGate.Release.SetResult();
            await enrichment.Completion;

            await dispatcher.InvokeAsync(() =>
            {
                var activeRow = main.LiveWatch.JournalWarnings.Single();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(activeRow.Warning.Loss, Is.EqualTo(newerLoss));
                    Assert.That(activeRow.Warning.MaximumRecommendedSize, Is.EqualTo(freshRecommendedMax));
                    Assert.That(activeRow.Warning.CurrentMaximumSize, Is.EqualTo(freshCurrentMax));
                }
            });
        }
        finally
        {
            firstSettingsGate.Release.TrySetResult();
            await main.DisposeAsync();
            await running;
            await source.DisposeAsync();
        }
    }

    [Test]
    public async Task EnrichmentCompletingAfterEnlargeJournalDoesNotOverwriteGrowthOutcome()
    {
        const long twoGigabytes = 2L * 1024 * 1024 * 1024;
        const long threeGigabytes = 3L * 1024 * 1024 * 1024;
        const long initialSize = 32L * 1024 * 1024;

        using var dispatcher = new ThreadedUiDispatcher();
        var source = CreateSingleDriveSource('C', initialSize, threeGigabytes);
        source.MaximumRecommendedSizes['C'] = twoGigabytes;
        var firstSettingsGate = CreateFirstCallOffUiGate(dispatcher);
        source.OnQueryUsnJournalSettings = firstSettingsGate.OnQuery;

        var main = CreateMainViewModel(dispatcher, source);
        var settings = TestViewModels.CreateSettings(liveWatch: main.LiveWatch, dispatcher: dispatcher);
        var running = main.LiveWatch.ToggleLiveAsync();
        try
        {
            await source.Started;
            Assert.That(await firstSettingsGate.Entered.Task, Is.False,
                "Enrichment query must run off the UI thread so EnlargeJournalAsync can complete while enrichment is in flight.");

            var row = await GetSingleRowAsync(dispatcher, main);
            var enrichment = await CurrentEnrichmentAsync(dispatcher, main);
            await settings.EnlargeJournalAsync(row);

            firstSettingsGate.Release.SetResult();
            await enrichment.Completion;

            await dispatcher.InvokeAsync(() =>
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(row.Warning.CurrentMaximumSize, Is.EqualTo(twoGigabytes));
                    Assert.That(row.Warning.LastGrowthOutcome, Is.EqualTo(UsnJournalGrowthOutcome.GrewClampedToMaximumRecommended));
                    Assert.That(row.HasGrowAction, Is.False);
                    Assert.That(row.CanGrowAboveMaximumRecommended, Is.True);
                }
            });
        }
        finally
        {
            firstSettingsGate.Release.TrySetResult();
            await main.DisposeAsync();
            await running;
            await source.DisposeAsync();
        }
    }

    static QueryGate CreateOffUiGate(ThreadedUiDispatcher dispatcher)
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return new QueryGate(entered, release, _ =>
        {
            var onUiThread = dispatcher.IsOnUiThread;
            entered.TrySetResult(onUiThread);
            if (!onUiThread)
            {
                release.Task.GetAwaiter().GetResult();
            }
        });
    }

    static QueryGate CreateFirstCallOffUiGate(ThreadedUiDispatcher dispatcher)
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        return new QueryGate(entered, release, _ =>
        {
            if (Interlocked.Increment(ref callCount) != 1)
            {
                return;
            }

            var onUiThread = dispatcher.IsOnUiThread;
            entered.TrySetResult(onUiThread);
            if (!onUiThread)
            {
                release.Task.GetAwaiter().GetResult();
            }
        });
    }

    static async Task<EnrichmentRun> CurrentEnrichmentAsync(ThreadedUiDispatcher dispatcher, MainViewModel main)
    {
        var enrichment = Task.CompletedTask;
        await dispatcher.InvokeAsync(() => { enrichment = main.LiveWatch.JournalWarningEnrichment; });
        return new EnrichmentRun(enrichment);
    }

    static FakeJournalSettingsSource CreateSingleDriveSource(char driveLetter, long currentMaximumSize, long neededSize)
    {
        var source = new FakeJournalSettingsSource();
        source.CheckpointLosses.Clear();
        source.CheckpointLosses.Add(FakeJournalSettingsSource.TrimmedLoss(driveLetter, currentMaximumSize, neededSize));
        source.Settings[driveLetter] = new UsnJournalSettings
        {
            MaximumSize = currentMaximumSize,
            AllocationDelta = 8L * 1024 * 1024
        };
        return source;
    }

    static MainViewModel CreateMainViewModel(ThreadedUiDispatcher dispatcher, FakeJournalSettingsSource source)
    {
        var main = TestViewModels.Create(dispatcher: dispatcher);
        main.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
        main.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        main.LiveWatch.IsElevated = () => false;
        return main;
    }

    static async Task<JournalWarningViewModel> GetSingleRowAsync(ThreadedUiDispatcher dispatcher, MainViewModel main)
    {
        JournalWarningViewModel? row = null;
        await dispatcher.InvokeAsync(() => row = main.LiveWatch.JournalWarnings.Single());
        return row!;
    }

    static Task WatchForEnrichment(JournalWarningViewModel row, long expectedMaximumRecommended, long expectedCurrentMaximum)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (row.Warning.MaximumRecommendedSize == expectedMaximumRecommended &&
                row.Warning.CurrentMaximumSize == expectedCurrentMaximum)
            {
                completion.TrySetResult();
            }
        }

        row.PropertyChanged += (_, _) => Check();
        Check();
        return completion.Task;
    }

    readonly record struct EnrichmentRun(Task Completion);

    sealed record QueryGate(
        TaskCompletionSource<bool> Entered,
        TaskCompletionSource Release,
        Action<VolumeKey> OnQuery);

    sealed class FailingInvokeUiDispatcher : GitWizardUI.ViewModels.Services.IUiDispatcher
    {
        readonly QueuedUiDispatcher _inner = new();

        public bool FailInvoke { get; set; }
        public bool IsOnUiThread => _inner.IsOnUiThread;

        public void Drain() => _inner.Drain();

        public void Post(Action action, string callbackName = "") => _inner.Post(action, callbackName);

        public Task InvokeAsync(Action action, string callbackName = "") =>
            FailInvoke
                ? Task.FromException(new InvalidOperationException("enrichment UI invoke failed"))
                : _inner.InvokeAsync(action, callbackName);

        public Task InvokeAsync(Func<Task> action, string callbackName = "") => _inner.InvokeAsync(action, callbackName);
    }

    [Test]
    public async Task Enrichment_EmptyDriveLetter_LeavesWarningUnchanged()
    {
        var dispatcher = new QueuedUiDispatcher();
        var source = new FakeJournalSettingsSource();
        source.CheckpointLosses.Clear();
        var main = TestViewModels.Create(dispatcher: dispatcher);
        main.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
        main.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        main.LiveWatch.IsElevated = () => false;
        var running = main.LiveWatch.ToggleLiveAsync();
        try
        {
            await source.Started;
            dispatcher.Drain();
            source.RaiseJournalWarning(new JournalWarning
            {
                DriveLetter = string.Empty,
                VolumeSerial = 42,
                Loss = FakeJournalSettingsSource.TrimmedLoss('C', 16L * 1024 * 1024, 48L * 1024 * 1024),
                WatchState = WatchState.CaughtUp
            });
            dispatcher.Drain();
            await main.LiveWatch.JournalWarningEnrichment;
            dispatcher.Drain();

            var row = main.LiveWatch.JournalWarnings.Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(row.DriveLetter, Is.Empty);
                Assert.That(row.Warning.MaximumRecommendedSize, Is.Null);
                Assert.That(row.Warning.CurrentMaximumSize, Is.Null);
            }
        }
        finally
        {
            await main.DisposeAsync();
            await running;
            await source.DisposeAsync();
            dispatcher.Drain();
        }
    }

    [Test]
    public async Task Enrichment_UiDispatchFailure_LogsException()
    {
        var messages = new List<string?>();
        var previousLogger = GitWizard.GitWizardLog.LogMethod;
        var dispatcher = new FailingInvokeUiDispatcher();
        var source = CreateSingleDriveSource('C', 32L * 1024 * 1024, 130L * 1024 * 1024);
        var main = TestViewModels.Create(dispatcher: dispatcher);
        main.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
        main.LiveWatch.PrepareWatchAsync = (request, _, _, cancellationToken) =>
            FakeLiveStartup.FromSourceArmedAsync(source, request, cancellationToken);
        main.LiveWatch.IsElevated = () => false;
        var running = main.LiveWatch.ToggleLiveAsync();
        try
        {
            GitWizard.GitWizardLog.LogMethod = messages.Add;
            await source.Started;
            dispatcher.FailInvoke = true;
            dispatcher.Drain();
            await main.LiveWatch.JournalWarningEnrichment;

            Assert.That(messages, Does.Contain("enrichment UI invoke failed"));
        }
        finally
        {
            dispatcher.FailInvoke = false;
            GitWizard.GitWizardLog.LogMethod = previousLogger;
            await main.DisposeAsync();
            await running;
            await source.DisposeAsync();
            dispatcher.Drain();
        }
    }
}
