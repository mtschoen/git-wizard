using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Discovery;

/// <summary>
/// Repository sizes come from the MFT index in one pass instead of a directory walk per repository. They must
/// equal the walk's total, and any repository the index cannot size completely must be left to the walk.
/// </summary>
[TestFixture]
[Platform("Win")]
[Category("OsSpecific")]
[NonParallelizable]
public class RepositorySizeCalculatorTests : RepositorySizeCalculatorFixture
{
    async Task<(DiscoveryInventory Inventory, IReadOnlyDictionary<string, long> Sizes)> DiscoverAsync(bool walkOnly = false)
    {
        await using var result = await CreateCoordinator().DiscoverAsync(
            new DiscoveryRequest(Configuration(), DiscoveryPurpose.Rebuild, false, walkOnly, []), null, CancellationToken.None);
        return (result.Inventory, await result.RepositorySizes);
    }

    [Test]
    public async Task NestedAndSiblingRepositories_SizeLikeTheDirectoryWalk()
    {
        var outer = CreateRepositoryDirectory("outer");
        var inner = CreateRepositoryDirectory(Path.Combine("outer", "vendor", "inner"));
        var solo = CreateRepositoryDirectory("solo");
        WriteFile(Path.Combine("outer", "src", "a.txt"), 10);
        WriteFile(Path.Combine("outer", "vendor", "inner", "b.txt"), 20);
        WriteFile(Path.Combine("solo", "c.txt"), 30);
        WriteFile(Path.Combine("elsewhere", "d.txt"), 40);

        var (_, sizes) = await DiscoverAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sizes.Keys, Is.EquivalentTo([outer, inner, solo]));
            Assert.That(sizes[outer], Is.EqualTo(GitWizardRepository.ComputeDirectorySize(outer)));
            Assert.That(sizes[inner], Is.EqualTo(GitWizardRepository.ComputeDirectorySize(inner)));
            Assert.That(sizes[solo], Is.EqualTo(GitWizardRepository.ComputeDirectorySize(solo)));
            Assert.That(sizes[outer], Is.EqualTo(700 + 700 + 10 + 20));
        }
    }

    [Test]
    public async Task LinkedFile_CountsOnceInEachRepository()
    {
        var first = CreateRepositoryDirectory("first");
        var second = CreateRepositoryDirectory("second");
        WriteFile(Path.Combine("first", "original.bin"), 40);
        await using var index = await PackedRepositoryRows.OpenRowsAsync(_files,
            PackedRepositoryRows.Directory(6, "first", RootRow),
            PackedRepositoryRows.Directory(7, ".git", 6),
            PackedRepositoryRows.File(8, "original.bin", 6) with { Size = 40, SequenceNumber = 1 },
            PackedRepositoryRows.Directory(9, "second", RootRow),
            PackedRepositoryRows.Directory(10, ".git", 9));
        await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
        [
            PackedIndexFixture.Entry(8, 9, "second-link.bin", SyntheticJournalReason.HardLinkChange | SyntheticJournalReason.Close)
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1001));

        var sizes = RepositorySizeCalculator.Default.Compute(new FileIndexSet([index]), [first, second],
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sizes[first], Is.EqualTo(40));
            Assert.That(sizes[second], Is.EqualTo(40));
        }
    }

    [Test]
    public async Task LinkedFileInNestedRepository_CountsOnceInOuterTotal()
    {
        var outer = CreateRepositoryDirectory("outer");
        var inner = CreateRepositoryDirectory(Path.Combine("outer", "inner"));
        WriteFile(Path.Combine("outer", "inner", "original.bin"), 40);
        await using var index = await PackedRepositoryRows.OpenRowsAsync(_files,
            PackedRepositoryRows.Directory(6, "outer", RootRow),
            PackedRepositoryRows.Directory(7, ".git", 6),
            PackedRepositoryRows.Directory(8, "inner", 6),
            PackedRepositoryRows.Directory(9, ".git", 8),
            PackedRepositoryRows.File(10, "original.bin", 8) with { Size = 40, SequenceNumber = 1 });
        await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
        [
            PackedIndexFixture.Entry(10, 6, "outer-link.bin", SyntheticJournalReason.HardLinkChange | SyntheticJournalReason.Close)
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1001));

        var sizes = RepositorySizeCalculator.Default.Compute(new FileIndexSet([index]), [outer, inner],
            TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sizes[outer], Is.EqualTo(40));
            Assert.That(sizes[inner], Is.EqualTo(40));
        }
    }

    [Test, NonParallelizable]
    public async Task UnknownSize_IsCompletedFromTheFileSystemInsteadOfWalkingTheRepositories()
    {
        var outer = CreateRepositoryDirectory("outer");
        var inner = CreateRepositoryDirectory(Path.Combine("outer", "vendor", "inner"));
        var sibling = CreateRepositoryDirectory("sibling");
        WriteFile(Path.Combine("outer", "vendor", "inner", UnsizedFileName), 50);

        var (inventory, sizes, log) = await DiscoverWithLogAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inventory.Paths, Is.EquivalentTo([outer, inner, sibling]));
            Assert.That(sizes.Keys, Is.EquivalentTo([outer, inner, sibling]));
            Assert.That(sizes[outer], Is.EqualTo(GitWizardRepository.ComputeDirectorySize(outer)));
            Assert.That(sizes[inner], Is.EqualTo(GitWizardRepository.ComputeDirectorySize(inner)));
            Assert.That(sizes[inner], Is.EqualTo(700 + 50));
            Assert.That(log, Does.Contain("3 of 3 from the index (2 completed by reading 2 unknown-size file(s) from disk); 0 walked."));
        }
    }

    [Test, NonParallelizable]
    public async Task UnknownSize_AboveTheLimit_WalksTheRepositoriesAroundItAndCountsThem()
    {
        var outer = CreateRepositoryDirectory("outer");
        var sibling = CreateRepositoryDirectory("sibling");
        WriteFile(Path.Combine("outer", "a", UnsizedFileName), 50);
        WriteFile(Path.Combine("outer", "b", UnsizedFileName), 60);
        var (inventory, sizes, log) = await DiscoverWithLogAsync(new RepositorySizeCalculator(1).Compute);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inventory.Paths, Is.EquivalentTo([outer, sibling]));
            Assert.That(sizes.Keys, Is.EqualTo([sibling]));
            Assert.That(log, Does.Contain(
                "1 of 2 from the index; 1 walked (1 more unknown-size files than the 1 read limit (2 file(s)))."));
        }
    }

    [Test, NonParallelizable]
    public void ProductionReader_WhenFileIsMissing_ReturnsZero()
    {
        var path = Path.Combine(_files.TreePath, "missing.bin");

        Assert.That(RepositorySizeCalculator.ReadFileLength(path), Is.EqualTo(0));
    }

    [Test, NonParallelizable]
    public void ProductionReader_WhenMetadataReadFails_ReturnsNull()
    {
        var path = Path.Combine(_files.TreePath, new string('x', 300));
        using (Assert.EnterMultipleScope())
        {
            var exception = Assert.Catch<Exception>(() => _ = new FileInfo(path).Length);
            Assert.That(exception, Is.InstanceOf<IOException>());
            Assert.That(exception, Is.Not.InstanceOf<FileNotFoundException>());
            Assert.That(exception, Is.Not.InstanceOf<DirectoryNotFoundException>());
            Assert.That(RepositorySizeCalculator.ReadFileLength(path), Is.Null);
        }
    }

    [Test, NonParallelizable]
    public async Task UnknownSize_WhenTheFileCannotBeRead_WalksTheRepositoryAndCountsIt()
    {
        var outer = CreateRepositoryDirectory("outer");
        var sibling = CreateRepositoryDirectory("sibling");
        WriteFile(Path.Combine("outer", UnsizedFileName), 50);
        var previousReader = RepositorySizeCalculator.ReadFileLength;
        RepositorySizeCalculator.ReadFileLength = _ => null;
        try
        {
            var (inventory, sizes, log) = await DiscoverWithLogAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(inventory.Paths, Is.EquivalentTo([outer, sibling]));
                Assert.That(sizes.Keys, Is.EqualTo([sibling]));
                Assert.That(log, Does.Contain("1 of 2 from the index; 1 walked (1 an unknown-size file could not be read)."));
            }
        }
        finally
        {
            RepositorySizeCalculator.ReadFileLength = previousReader;
        }
    }

    [Test]
    public async Task ReusedDirectoryRecord_DoesNotAttributeReplacementFilesToRepository()
    {
        var repositoryPath = Path.Combine(_files.TreePath, "repository");
        var producer = new SyntheticMftProducer(_ =>
        [
            new SyntheticRow(RootRow, "root", RootRow) { IsDirectory = true, SequenceNumber = 1 },
            new SyntheticRow(42, "repository", RootRow) { IsDirectory = true, SequenceNumber = 1 },
            new SyntheticRow(43, "elsewhere.bin", RootRow) { Size = 10, SequenceNumber = 1 }
        ]);
        await using var index = await FileIndex.OpenAsync(_files.ConfigureOptions(new FileIndexOptions
        {
            Root = (RootKey)new VolumeKey('X'),
            CacheMode = CacheMode.Disabled,
            MftSource = SyntheticIndexSource.Create(producer)
        }), TestContext.CurrentContext.CancellationToken);
        var repository = index.Find(repositoryPath, TestContext.CurrentContext.CancellationToken)!.Value;
        await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
        [
            PackedIndexFixture.Entry(42, RootRow, "repository", SyntheticJournalReason.FileDelete, directory: true),
            PackedIndexFixture.Entry(42, RootRow, "replacement", SyntheticJournalReason.FileCreate, directory: true)
                with { SequenceNumber = 2 },
            PackedIndexFixture.Entry(44, 42, "child.bin", SyntheticJournalReason.FileCreate)
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1003));
        var resolver = new RepositorySizeCalculator.OwnerResolver(new() { [repository.RecordKey] = 0 });
        var replacementParent = index.Search(new SearchQuery("child.bin", NameMatchMode.Exact),
            TestContext.CurrentContext.CancellationToken).Single().Parent;

        var owner = resolver.Resolve(replacementParent);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replacementParent, Is.Not.Null);
            Assert.That(owner, Is.EqualTo(-1),
                $"The replacement directory's child must not belong to the deleted repository. Old={repository.RecordKey}; new={replacementParent!.Value.RecordKey}");
        }
    }

    [Test, NonParallelizable]
    public async Task SizeSummary_CountsPathsTheCompleteIndexCannotLocate()
    {
        var repository = CreateRepositoryDirectory("repo");
        var missing = Path.Combine(_files.TreePath, "never-indexed");
        var uncovered = Path.Combine(Path.GetPathRoot(_files.TreePath)!, "outside-every-index", "repo");

        var (_, sizes, log) = await DiscoverWithLogAsync((index, paths, token) =>
            RepositorySizeCalculator.Default.Compute(index, [.. paths, missing, uncovered], token));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sizes.Keys, Is.EqualTo([repository]));
            Assert.That(log, Does.Contain("1 of 3 from the index; 2 walked (1 not found in a complete index; 1 no index covers their root)."));
        }
    }

    [Test, NonParallelizable]
    public async Task SizeSummary_NamesTheFieldThatMakesAnIndexIncomplete()
    {
        CreateRepositoryDirectory("repo");

        var (_, sizes, log) = await DiscoverWithLogAsync(walkOnly: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sizes, Is.Empty);
            Assert.That(log, Does.Contain("0 of 1 from the index; 1 walked (1 on ").And.Contain("(index not a complete snapshot: Producer=Walk)"));
        }
    }

    async Task<(DiscoveryInventory Inventory, IReadOnlyDictionary<string, long> Sizes, string Log)> DiscoverWithLogAsync(
        Func<FileIndexSet, IReadOnlyCollection<string>, CancellationToken, IReadOnlyDictionary<string, long>>? computeSizes = null,
        bool walkOnly = false)
    {
        DiscoveryInventory? inventory = null;
        IReadOnlyDictionary<string, long>? sizes = null;
        var log = await CaptureLogAsync(async () =>
        {
            await using var result = await CreateCoordinator(computeSizes).DiscoverAsync(
                new DiscoveryRequest(Configuration(), DiscoveryPurpose.Rebuild, false, walkOnly, []), null, CancellationToken.None);
            inventory = result.Inventory;
            sizes = await result.RepositorySizes;
        });
        return (inventory!, sizes!, log);
    }

    [Test]
    public async Task WalkProducedIndex_IsNeverUsedForSizes()
    {
        CreateRepositoryDirectory("repo");

        var (inventory, sizes) = await DiscoverAsync(walkOnly: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inventory.Paths, Has.Count.EqualTo(1));
            Assert.That(sizes, Is.Empty);
        }
    }
}
