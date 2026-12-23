using GitWizard;
using GitWizard.Watch;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.TestSupport;

// A source over a scripted MFT index, with what it reported recorded for assertions.
internal sealed class FaultHarness : IAsyncDisposable
{
    readonly CancellationTokenSource _cancellation = new();
    readonly List<VolumeReadinessSnapshot> _snapshots = [];
    IAsyncEnumerator<VolumeChangeBatch>? _reader;

    FaultHarness(PackedIndexFixture files, ScriptedWatchSource scripted, MftIndexSession owner,
        IndexVolumeChangeSource source)
    {
        Files = files;
        Scripted = scripted;
        Owner = owner;
        Source = source;
        source.SourceDied += reason =>
        {
            lock (_deaths)
            {
                _deaths.Add(reason);
            }
        };
        source.DriveFailed += (drive, message) =>
        {
            lock (_failures)
            {
                _failures.Add((drive, message));
            }
        };
        source.ReadinessChanged += snapshot =>
        {
            lock (_snapshots)
            {
                _snapshots.Add(snapshot);
            }
        };
        _signals = new WatchSignals(source, owner.Indices);
    }

    readonly WatchSignals _signals;

    public Task WhenAsync(Func<bool> condition) => _signals.WhenAsync(condition);

    public ScriptedWatchSource Scripted { get; }
    public PackedIndexFixture Files { get; }
    public MftIndexSession Owner { get; }
    public IndexVolumeChangeSource Source { get; }
    readonly List<string> _deaths = [];
    readonly List<(string Drive, string Message)> _failures = [];

    public string[] Deaths
    {
        get
        {
            lock (_deaths)
            {
                return [.. _deaths];
            }
        }
    }

    public (string Drive, string Message)[] Failures
    {
        get
        {
            lock (_failures)
            {
                return [.. _failures];
            }
        }
    }
    /// <summary>The read the harness issued at start; later reads are issued by <see cref="ReadAsync" />.</summary>
    public Task<bool> PendingRead { get; private set; } = Task.FromResult(false);
    bool _pendingReadConsumed;
    public VolumeChangeBatch Current => _reader!.Current;

    public static Task<FaultHarness> StartAsync(params char[] drives) => StartAsync(drives, null);

    /// <summary>Opens, arms and starts reading a source over a scripted MFT index.</summary>
    /// <param name="drives">The drives to open and watch.</param>
    /// <param name="beforeRescan">Awaited before every production after the open: the recoveries' rescans.</param>
    /// <param name="beforeArm">Awaited with the opened indices before the source arms.</param>
    public static async Task<FaultHarness> StartAsync(char[] drives, Func<CancellationToken, Task>? beforeRescan,
        Func<IReadOnlyList<FileIndex>, Task>? beforeArm = null)
    {
        var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var names = drives.Select(drive => drive.ToString()).ToArray();
        var index = await files.OpenMftIndicesAsync(scripted, drives);
        if (beforeRescan is not null)
        {
            files.BeforeProduceAsync = (_, token) => beforeRescan(token);
        }

        if (beforeArm is not null)
        {
            await beforeArm(index);
        }

        var owner = PackedIndexFixture.Owner(index, names);
        var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        var harness = new FaultHarness(files, scripted, owner, source);
        await source.ArmAndCatchUpAsync(names, CancellationToken.None);
        harness._reader = source.WatchAsync(harness._cancellation.Token).GetAsyncEnumerator(harness._cancellation.Token);
        harness.PendingRead = harness._reader.MoveNextAsync().AsTask();
        return harness;
    }

    public void Inject(string kind, char drive)
    {
        switch (kind)
        {
            case "drive":
                Scripted.WatchFor(drive).FailVolume(new IOException($"{drive} failed"));
                break;
            case "apply":
                Scripted.WatchFor(drive).FailApply(new IOException($"{drive} apply failed"));
                break;
            case "channel":
                Scripted.WatchFor(drive).LoseChannel(new IOException($"{drive} channel lost"));
                break;
            default:
                Scripted.WatchFor(drive).End();
                break;
        }
    }

    public Task<bool> ReadAsync()
    {
        // Current stays valid until the next read is issued, so each read starts here.
        if (_pendingReadConsumed)
        {
            PendingRead = _reader!.MoveNextAsync().AsTask();
        }

        _pendingReadConsumed = true;
        return PendingRead.WaitAsync(TestContext.CurrentContext.CancellationToken);
    }

    public RootStatus StatusOf(char drive) => Owner.Indices.Select(owned => owned.Status).Single(status => status.Root == new VolumeKey(drive));

    public VolumeWatchState? ReadinessOf(char drive) =>
        Source.Readiness.TryGet(drive.ToString(), out var status) ? status.State : null;

    public VolumeWatchState[] States(char drive)
    {
        lock (_snapshots)
        {
            return [.. _snapshots.Select(snapshot => snapshot.TryGet(drive.ToString(), out var status)
                    ? status.State
                    : (VolumeWatchState?)null)
                .OfType<VolumeWatchState>()];
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Source.DisposeAsync();
            if (_reader is not null)
            {
                await _cancellation.CancelAsync();
                try
                {
                    await PendingRead.WaitAsync(TestContext.CurrentContext.CancellationToken);
                }
                catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException)
                {
                    // The reader ends with the source; how it ends is each test's own assertion.
                }
            }
        }
        finally
        {
            _signals.Dispose();
            _cancellation.Dispose();
            Files.Dispose();
        }
    }
}
