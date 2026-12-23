using GitWizard;
using GitWizard.CLI;
using GitWizard.Watch;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.TestSupport;

// Sandbox setup and discovery coordinators shared by the watch startup fixtures.
public abstract class ProgramWatchStartupFixture
{
    private protected LocalFilesSandbox? _sandbox;
    private protected MemoryCacheDirectory? _cache;
    private protected string? _previousInvokingUser;
    private protected string _root = null!;

    [SetUp]
    public void SetUp()
    {
        VolumeChangeSourceFactory._isElevatedOverride = () => true;
        _previousInvokingUser = Environment.GetEnvironmentVariable(ElevatedDataFolderOwnership.InvokingUserVariable);
        Environment.SetEnvironmentVariable(ElevatedDataFolderOwnership.InvokingUserVariable, null);
        _sandbox = new LocalFilesSandbox();
        _cache = new MemoryCacheDirectory(new FrozenCacheClock());
        _root = Path.Combine(_sandbox.Path, "search");
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            GitWizardLog.SilentMode = true;
            _cache?.Dispose();
            _cache = null;
            _sandbox?.Dispose();
            _sandbox = null;
        }
        finally
        {
            Environment.SetEnvironmentVariable(ElevatedDataFolderOwnership.InvokingUserVariable, _previousInvokingUser);
            VolumeChangeSourceFactory.ResetToDefaults();
        }
    }

    private protected static RepositoryDiscoveryCoordinator CreateWindowsCoordinator(
        Func<IReadOnlyList<string>, CacheMode, IProgress<IndexScanProgress>?, CancellationToken, Task<MftIndexSession>> openIndexAsync,
        Func<string, RepositoryCandidateKind, bool>? candidateExists = null) =>
        new(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            OpenIndexAsync = openIndexAsync,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled"),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = candidateExists ?? RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

    private protected static RepositoryDiscoveryCoordinator CreateCoordinator(PackedIndexFixture files) =>
        CreateWindowsCoordinator((roots, _, _, _) => files.OpenDirectorySessionAsync(roots), (path, _) => Directory.Exists(path));

    // Discover before arming so repositories created since the last cache write are tracked.
    private protected static async Task<List<string>> LoadTrackedRepositoryPathsAsync(
        GitWizardConfiguration configuration, RepositoryDiscoveryCoordinator coordinator)
    {
        var retainedRoots = await LocalFiles.GetCachedRepositoryPathsAsync() ?? [];
        await using var startup = await coordinator.PrepareWatchAsync(
            new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, retainedRoots), null, CancellationToken.None);
        return [.. startup.Inventory.Paths];
    }

    private protected static RepositoryDiscoveryCoordinator CreateLinuxCoordinator(
        Func<IVolumeChangeSource> createSource,
        Func<DiscoveryRequest, string, CancellationToken, Task<RecursiveDiscovery>> crawlRootAsync) =>
        new(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = crawlRootAsync,
            CreateLinuxSource = createSource,
            OpenIndexAsync = (_, _, _, _) => throw new PlatformNotSupportedException(),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists
        });

    private protected sealed class CreationRepairRecorder
    {
        readonly Lock _gate = new();
        readonly HashSet<string> _repairedPaths = new(StringComparer.Ordinal);
        readonly List<(uint UserId, string[] NewlyRepaired)> _batches = [];
        readonly TaskCompletionSource _logFileRepaired = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task LogFileRepaired => _logFileRepaired.Task;

        public int Reassign(string folder, uint userId)
        {
            lock (_gate)
            {
                string[] existing = Directory.Exists(folder)
                    ? [folder, .. Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)]
                    : [];
                var newlyRepaired = existing.Where(_repairedPaths.Add).ToArray();
                _batches.Add((userId, newlyRepaired));
                if (newlyRepaired.Any(path => Path.GetFileName(path).StartsWith("GitWizardLog_", StringComparison.Ordinal)))
                {
                    _logFileRepaired.TrySetResult();
                }
                return 0;
            }
        }

        public (uint UserId, string[] NewlyRepaired)[] Snapshot()
        {
            lock (_gate)
            {
                return [.. _batches];
            }
        }
    }
}
