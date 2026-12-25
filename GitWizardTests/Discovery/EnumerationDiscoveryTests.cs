using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Discovery;

[TestFixture]
[NonParallelizable]
public class EnumerationDiscoveryTests
{
    TempDirectory? _tempDirectory;
    string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDirectory = new TempDirectory("GitWizardTests_Enum_");
        _root = _tempDirectory.Path;
    }

    [TearDown]
    public void TearDown()
    {
        TempDirectories.IsTempPathOverride = null;
        _tempDirectory?.Dispose();
    }

    [Test]
    public void IndexOptionsSelectWalkOnlyWithoutAnyCache()
    {
        var options = EnumerationDiscovery.CreateIndexOptions(new GitWizardConfiguration(), _root, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(options.Producer, Is.EqualTo(ProducerSelection.WalkOnly));
            Assert.That(options.CacheMode, Is.EqualTo(CacheMode.Disabled));
            Assert.That(options.CacheDirectory, Is.Null);
            Assert.That(options.Root, Is.EqualTo(RootKey.FromDirectory(_root)));
        }
    }

    [Test]
    public void WalkAlwaysPrunesGitDirectories_InEveryCasing()
    {
        var walk = EnumerationDiscovery.CreateDirectoryWalk(new GitWizardConfiguration(), _root, []);

        var pattern = walk.PrunedDirectoryNamePatterns.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(walk.PrunedDirectoryNames, Is.Empty);
            Assert.That(new[] { ".git", ".Git", ".gIt", ".giT", ".GIt", ".GiT", ".gIT", ".GIT" }.Select(name => pattern.IsMatch(name)),
                Is.All.True);
            Assert.That(new[] { ".github", "git", "x.git", ".git.bak" }.Select(name => pattern.IsMatch(name)), Is.All.False);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void HiddenSettingMapsToDotAndHiddenAttributePruning(bool skipHidden)
    {
        var configuration = new GitWizardConfiguration { SkipHiddenDirectories = skipHidden };

        var walk = EnumerationDiscovery.CreateDirectoryWalk(configuration, _root, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(walk.PruneDotDirectories, Is.EqualTo(skipHidden));
            Assert.That(walk.PrunedDirectoryAttributes, Is.EqualTo(skipHidden ? FileAttributes.Hidden : 0));
        }
    }

    [Test]
    public void UnsetHiddenSettingPrunesNothingByHiddenness()
    {
        var walk = EnumerationDiscovery.CreateDirectoryWalk(new GitWizardConfiguration(), _root, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(walk.PruneDotDirectories, Is.False);
            Assert.That(walk.PrunedDirectoryAttributes, Is.EqualTo((FileAttributes)0));
        }
    }

    [Test]
    public void IgnoredPathsArePrunedByFullPath()
    {
        var ignored = Path.Combine(_root, "skipped");

        var walk = EnumerationDiscovery.CreateDirectoryWalk(new GitWizardConfiguration(), _root, [ignored]);

        Assert.That(walk.PrunedDirectoryPaths, Does.Contain(ignored));
    }

    [Test]
    public void TemporaryDirectoriesBecomeConcretePrunedPathsWhenTheRootIsNotTemporary()
    {
        var temporary = Path.Combine(_root, "scratch");
        Directory.CreateDirectory(temporary);
        TempDirectories.IsTempPathOverride = path => path.StartsWith(temporary, StringComparison.OrdinalIgnoreCase);
        var previous = Environment.GetEnvironmentVariable("TMPDIR");
        try
        {
            Environment.SetEnvironmentVariable("TMPDIR", temporary);
            var configuration = new GitWizardConfiguration { IncludeTempDirectories = false };
            var walk = EnumerationDiscovery.CreateDirectoryWalk(configuration, _root, []);

            Assert.That(walk.PrunedDirectoryPaths, Does.Contain(temporary));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", previous);
        }
    }

    [Test]
    public void TemporaryDirectoriesAreWalkedWhenIncludedOrWhenTheRootIsTemporary()
    {
        TempDirectories.IsTempPathOverride = _ => true;

        var rootIsTemporary = EnumerationDiscovery.CreateDirectoryWalk(
            new GitWizardConfiguration { IncludeTempDirectories = false }, _root, []);
        Assert.That(rootIsTemporary.PrunedDirectoryPaths, Is.Empty);

        TempDirectories.IsTempPathOverride = path => !path.Equals(_root, StringComparison.OrdinalIgnoreCase);
        var included = EnumerationDiscovery.CreateDirectoryWalk(
            new GitWizardConfiguration { IncludeTempDirectories = true }, _root, []);
        Assert.That(included.PrunedDirectoryPaths, Is.Empty);
    }

    static IEnumerable<TestCaseData> NetworkMountCases()
    {
        yield return Case("network mount below root is pruned", "/searched",
            [new("/searched/mnt/share", DriveType.Network)], "/searched/mnt/share");
        yield return Case("local mount below root is kept", "/searched",
            [new("/searched/mnt/disk", DriveType.Fixed)]);
        yield return Case("network mount outside root is ignored", "/searched",
            [new("/srv/share", DriveType.Network)]);
        yield return Case("sibling sharing a name prefix is not below root", "/searched/mnt",
            [new("/searched/mnt2", DriveType.Network)]);
        yield return Case("root equal to a network mount is walked", "/searched/mnt/share",
            [new("/searched/mnt/share", DriveType.Network)]);
        yield return Case("root inside a network mount walks its nested network mounts", "/searched/mnt/share/work",
            [
                new("/", DriveType.Fixed), new("/searched/mnt/share", DriveType.Network),
                new("/searched/mnt/share/work/Documents", DriveType.Network)
            ]);
        yield return Case("local mount inside a network mount still prunes below itself", "/mnt/share/disk",
            [
                new("/mnt/share", DriveType.Network), new("/mnt/share/disk", DriveType.Fixed),
                new("/mnt/share/disk/remote", DriveType.Network)
            ], "/mnt/share/disk/remote");

        static TestCaseData Case(string name, string root, MountPoint[] mounts, params string[] pruned) =>
            new TestCaseData(root, mounts, pruned).SetArgDisplayNames(name);
    }

    [TestCaseSource(nameof(NetworkMountCases))]
    public void NetworkMountsStrictlyBelowALocalRootArePruned(string root, object mounts, string[] pruned)
    {
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };

        var walk = EnumerationDiscovery.CreateDirectoryWalk(configuration, root, [], (MountPoint[])mounts);

        Assert.That(walk.PrunedDirectoryPaths, Is.EqualTo(pruned));
    }

    [Test]
    public async Task PrunedNetworkMountDoesNotMakeDiscoveryPartial()
    {
        var mount = Path.Combine(_root, "share");
        Directory.CreateDirectory(Path.Combine(mount, "remote", ".git"));
        var repository = Path.Combine(_root, "kept");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, true, []);
        var root = SearchPaths.ResolveOnDiskPath(_root);
        MountPoint[] mounts = [new(SearchPaths.ResolveOnDiskPath(mount), DriveType.Network)];

        var result = await EnumerationDiscovery.DiscoverAsync(request, root, CancellationToken.None,
            configureOptions: options => options with
            {
                DirectoryWalk = EnumerationDiscovery.CreateDirectoryWalk(configuration, root, [], mounts)
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Paths, Is.EqualTo([SearchPaths.ResolveOnDiskPath(repository)]));
            Assert.That(result.Errors, Is.Empty);
            Assert.That(result.FailedSubtrees, Is.Empty);
        }
    }

    [Test]
    public void DefaultCrawlDependencyDiscoversRepositoriesThroughTheEnumerationIndex()
    {
        var repository = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, true, []);

        using var cache = new MemoryCacheDirectory(new FrozenCacheClock());
        var result = RepositoryDiscoveryDependencies.CreateDefault(cache.Apply)
            .CrawlRootAsync(request, _root, CancellationToken.None).GetAwaiter().GetResult();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Paths, Is.EqualTo([SearchPaths.ResolveOnDiskPath(repository)]));
            Assert.That(result.Errors, Is.Empty);
        }
    }

    [Test]
    public void DirectoriesBeneathAnIgnoredPathAreNeverEntered()
    {
        var ignored = Path.Combine(_root, "ignored");
        Directory.CreateDirectory(Path.Combine(ignored, "nested", ".git"));
        Directory.CreateDirectory(Path.Combine(_root, "kept", ".git"));

        var paths = new List<string>();
        EnumeratedDiscovery.GetRepositoryPaths(_root, paths, [ignored], includeTempDirectories: true);

        Assert.That(paths, Is.EqualTo([SearchPaths.ResolveOnDiskPath(Path.Combine(_root, "kept"))]));
    }

    [Test]
    public async Task OpenFailure_IsReportedAsFailedSubtree()
    {
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Ordinary, false, true, []);

        var result = await EnumerationDiscovery.DiscoverAsync(request, _root, CancellationToken.None,
            configureOptions: _ => throw new IOException("open refused"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.FailedSubtrees, Is.EqualTo([_root]));
            Assert.That(result.Errors[_root], Is.EqualTo("open refused"));
        }
    }

    [Test]
    public async Task FailedRootStatus_IsReportedAsFailedSubtree()
    {
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Ordinary, false, true, []);

        var result = await EnumerationDiscovery.DiscoverAsync(request, _root, CancellationToken.None,
            configureOptions: options => SyntheticVolumeFacts.Apply(options with
            {
                Producer = ProducerSelection.Automatic,
                MftSource = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => throw new IOException("scan refused")))
            }, 1, volume: new VolumeKey('X'), volumeRootDirectory: _root));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.FailedSubtrees, Is.EqualTo([_root]));
            Assert.That(result.Errors[_root], Is.EqualTo("scan refused"));
        }
    }

    [Test]
    public async Task UnresolvedCandidatePath_IsReportedAsFailedSubtree()
    {
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Ordinary, false, true, []);
        const int maximumPathDepth = 16_383;
        var rows = new List<SyntheticRow>
        {
            new(5, "root", 5) { IsDirectory = true, Attributes = FileAttributes.Directory }
        };
        for (var row = 6; row <= maximumPathDepth + 6; row++)
        {
            rows.Add(new SyntheticRow((uint)row, "d", (uint)row - 1)
            {
                IsDirectory = true,
                Attributes = FileAttributes.Directory
            });
        }

        rows.Add(new SyntheticRow(maximumPathDepth + 7, ".git", maximumPathDepth + 6)
        {
            IsDirectory = true,
            Attributes = FileAttributes.Directory
        });
        var producer = new SyntheticMftProducer(_ => rows);

        var result = await EnumerationDiscovery.DiscoverAsync(request, _root, CancellationToken.None,
            configureOptions: options => SyntheticVolumeFacts.Apply(options with
            {
                Producer = ProducerSelection.Automatic,
                MftSource = SyntheticIndexSource.Create(producer)
            }, 1, volume: new VolumeKey('X'), volumeRootDirectory: _root));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.FailedSubtrees, Is.EqualTo([_root]));
            Assert.That(result.Errors[_root], Does.Contain("1 repository candidate(s)"));
        }
    }

    [Test]
    public void MissingRootIsReportedAsFailedSubtree()
    {
        var missing = Path.Combine(_root, "absent");
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Ordinary, false, true, []);

        var result = EnumerationDiscovery.DiscoverAsync(request, missing, CancellationToken.None).GetAwaiter().GetResult();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.FailedSubtrees, Is.EqualTo([missing]));
            Assert.That(result.Errors, Does.ContainKey(missing));
        }
    }
}
