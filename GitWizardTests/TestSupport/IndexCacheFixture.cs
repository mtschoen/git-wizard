using GitWizard;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.TestSupport;

sealed class IndexCacheFixture : IDisposable
{
    static readonly byte[] FreeBlockBytes = "invalid but deletable canonical block"u8.ToArray();

    readonly PackedIndexFixture _files = new(onDisk: true);
    public string Home { get; }
    public string Cache { get; }
    public string OwnedPath => SyntheticBlock.CachedPath(Cache, new VolumeKey('X'), 1);
    public string FreePath => SyntheticBlock.CachedPath(Cache, new VolumeKey('Y'), 1);

    public IndexCacheFixture(string? home = null)
    {
        Home = home ?? _files.DirectoryPath;
        Cache = MftIndexCachePolicy.GetCacheDirectory(Home);
        Directory.CreateDirectory(Cache);
        File.WriteAllBytes(FreePath, FreeBlockBytes);
        File.WriteAllText(Path.Combine(Cache, "unrelated.txt"), "keep");
    }

    public Task<FileIndex> OpenOwnerAsync() => FileIndex.OpenAsync(SyntheticVolumeFacts.Apply(new FileIndexOptions
    {
        Root = (RootKey)new VolumeKey('X'),
        CacheDirectory = Cache
    } with
    { Producer = ProducerSelection.WalkOnly }, 1, volume: new VolumeKey('X'), volumeRootDirectory: _files.TreePath), CancellationToken.None);

    public static RepositoryDiscoveryCoordinator CreateCachedOnlyCoordinator() => new(
        new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Cached paths must not crawl."),
            OpenIndexAsync = (_, _, _, _) => throw new AssertionException("Cached paths must not open an index."),
            ReadListAsync = GitWizardApi.GetCachedRepositoryPathsAsync,
            WriteListAsync = GitWizardApi.SaveCachedRepositoryPathsAsync,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new AssertionException("A report must not start a watch.")
        });

    public void Dispose() => _files.Dispose();
}
