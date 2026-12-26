using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests;

[TestFixture]
[NonParallelizable]
public class MftIndexCacheMaintenanceTests
{
    [Test]
    public async Task ClearPreservesOwnerDeletesFreeBlocksAndRefreshesInventory()
    {
        using var files = new IndexCacheFixture();
        var unknown = Path.Combine(MftIndexCachePolicy.GetCacheRoot(files.Home), "unrecognized");
        Directory.CreateDirectory(unknown);
        var unknownBlock = SyntheticBlock.CachedPath(unknown, new VolumeKey('Z'), 1);
        await File.WriteAllTextAsync(unknownBlock, "keep unknown layout");
        await using (var owner = await files.OpenOwnerAsync())
        {
            var result = MftIndexCacheMaintenance.Clear(files.Home);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Succeeded, Is.False);
                Assert.That(result.Errors, Is.Empty);
                Assert.That(result.Deletions.Single(row => row.File.Path == files.OwnedPath).Outcome,
                    Is.EqualTo(CachedBlockDeletionOutcome.InUse));
                Assert.That(result.Deletions.Where(row => row.File.Root == new VolumeKey('Y'))
                    .All(row => row.Outcome == CachedBlockDeletionOutcome.Deleted), Is.True);
                Assert.That(result.Deletions, Has.Count.EqualTo(2));
                Assert.That(File.Exists(files.OwnedPath), Is.True);
                Assert.That(File.Exists(files.FreePath), Is.False);
                Assert.That(File.Exists(unknownBlock), Is.True);
                Assert.That(await File.ReadAllTextAsync(Path.Combine(files.Cache, "unrelated.txt")), Is.EqualTo("keep"));
            }
            foreach (var path in new[] { files.OwnedPath, files.FreePath })
            {
                Assert.That(File.Exists(path + ".lock"), Is.True);
            }
            Assert.That(result.Inventory.Select(row => row.File.Path), Is.EqualTo([files.OwnedPath]));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Inventory.Single().Availability, Is.EqualTo(CachedBlockAvailability.InUse));
                Assert.That(owner.Status.State, Is.EqualTo(RootState.Ready));
                Assert.That(owner.RootEntry().IsDirectory, Is.True);
            }
        }
        var retry = MftIndexCacheMaintenance.Clear(files.Home);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retry.Succeeded, Is.True);
            Assert.That(retry.Inventory, Is.Empty);
            Assert.That(File.Exists(files.OwnedPath + ".lock"), Is.True);
        }
        Assert.That(MftIndexCacheMaintenance.Clear(files.Home).Deletions, Is.Empty);
    }

    [Test]
    public void ClearUnreadableDirectoryRootKeyReportsRejectedFile()
    {
        using var files = new IndexCacheFixture();
        var rejected = SyntheticBlock.CachedPath(files.Cache, RootKey.FromDirectory(files.Home), 1);
        File.WriteAllText(rejected, "unreadable stored root key");

        var result = MftIndexCacheMaintenance.Clear(files.Home);
        var text = result.ToClearText();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.Errors, Has.Some.Contains(rejected).And.Contains("Unreadable block root key."));
            Assert.That(text, Does.Contain(rejected).And.Contains("Unreadable block root key."));
            Assert.That(text, Does.Not.Contain("No canonical cached blocks remain"));
            Assert.That(File.Exists(rejected), Is.True);
        }
    }

    [Test]
    public void AbsentCacheDoesNotCreateAnIndexDirectory()
    {
        using var files = new PackedIndexFixture();
        var result = MftIndexCacheMaintenance.Clear(files.DirectoryPath);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Succeeded, Is.True);
            Assert.That(result.Inventory, Is.Empty);
            Assert.That(result.Deletions, Is.Empty);
            Assert.That(Directory.Exists(MftIndexCachePolicy.GetCacheRoot(files.DirectoryPath)), Is.False);
            Assert.That(result.ToClearText(), Does.Contain("No canonical cached blocks remain"));
        }
    }

    [TestCase(CachedBlockDeletionOutcome.Deleted, null, true)]
    [TestCase(CachedBlockDeletionOutcome.InUse, null, false)]
    [TestCase(CachedBlockDeletionOutcome.Failed, "permission denied", false)]
    public void DisplayPreservesPerDriveOutcome(CachedBlockDeletionOutcome outcome,
        string? reason, bool succeeded)
    {
        using var files = new IndexCacheFixture();
        var file = CacheDirectory.InspectCached(files.Cache).Single().File;
        var result = new MftIndexCacheMaintenanceResult(
            [SyntheticNotifications.CreateCachedBlockDeletionResult(file, outcome, reason)], [], []);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Succeeded, Is.EqualTo(succeeded));
            Assert.That(result.ToClearText(), Does.Contain("Y: (00000001)"));
        }
        Assert.That(result.ToClearText(), Does.Contain(outcome.ToString()));
        Assert.That(result.ToClearText(), Does.Contain(file.Path));
        if (reason is not null)
        {
            Assert.That(result.ToClearText(), Does.Contain(reason));
        }
    }

    [Test]
    public void InspectionErrorDoesNotClaimAnEmptyCache()
    {
        var result = new MftIndexCacheMaintenanceResult([], [], ["inspection denied"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ToClearText(), Does.Contain("inspection denied"));
        }
        Assert.That(result.ToClearText(), Does.Not.Contain("No canonical cached blocks remain"));
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public void ReadOnlyBlockReportsFailureAndRetainsIt()
    {
        using var files = new IndexCacheFixture();
        File.SetAttributes(files.FreePath, FileAttributes.ReadOnly);
        try
        {
            var result = MftIndexCacheMaintenance.Clear(files.Home);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Succeeded, Is.False);
                Assert.That(result.Deletions.Single().Outcome, Is.EqualTo(CachedBlockDeletionOutcome.Failed));
                Assert.That(result.Deletions.Single().FailureMessage, Is.Not.Null.And.Not.Empty);
                Assert.That(result.Inventory.Single().File.Path, Is.EqualTo(files.FreePath));
            }
        }
        finally
        {
            File.SetAttributes(files.FreePath, FileAttributes.Normal);
        }
    }

    [Test]
    public void Clear_LinkedCacheRoot_SkipsDeletionAndLeavesTargetUntouched()
    {
        using var home = new PackedIndexFixture();
        using var target = new IndexCacheFixture();
        var linkedRoot = MftIndexCachePolicy.GetCacheRoot(home.DirectoryPath);
        Directory.CreateSymbolicLink(linkedRoot, MftIndexCachePolicy.GetCacheRoot(target.Home));

        var result = MftIndexCacheMaintenance.Clear(home.DirectoryPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.Deletions, Is.Empty);
            Assert.That(result.Inventory, Is.Empty);
            Assert.That(result.Errors, Has.Some.Contains("Skipped linked cache root"));
            Assert.That(File.Exists(target.FreePath), Is.True);
        }
    }

    [Test]
    public void Clear_LinkedCacheDirectory_SkipsDeletionAndLeavesTargetUntouched()
    {
        using var home = new PackedIndexFixture();
        using var target = new IndexCacheFixture();
        Directory.CreateDirectory(MftIndexCachePolicy.GetCacheRoot(home.DirectoryPath));
        Directory.CreateSymbolicLink(MftIndexCachePolicy.GetCacheDirectory(home.DirectoryPath), target.Cache);

        var result = MftIndexCacheMaintenance.Clear(home.DirectoryPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.Deletions, Is.Empty);
            Assert.That(result.Inventory, Is.Empty);
            Assert.That(result.Errors, Has.Some.Contains("Skipped linked cache directory"));
            Assert.That(File.Exists(target.FreePath), Is.True);
        }
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public async Task Clear_RetainedBlocks_ReturnsInventoryInOrdinalPathOrder()
    {
        using var files = new IndexCacheFixture();
        File.SetAttributes(files.FreePath, FileAttributes.ReadOnly);
        try
        {
            await using var owner = await files.OpenOwnerAsync();

            var result = MftIndexCacheMaintenance.Clear(files.Home);

            Assert.That(result.Inventory.Select(row => row.File.Path),
                Is.EqualTo(new[] { files.OwnedPath, files.FreePath }.Order(StringComparer.Ordinal)));
        }
        finally
        {
            File.SetAttributes(files.FreePath, FileAttributes.Normal);
        }
    }

    [Test]
    public void Clear_UnlistableCacheDirectory_ReportsTheDirectoryFailure()
    {
        using var files = new IndexCacheFixture();
        var denied = files.Cache;
        using var restore = DeniedDirectory.Deny(denied);

        var result = MftIndexCacheMaintenance.Clear(files.Home);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.Errors, Is.Not.Empty);
            Assert.That(result.Errors.Any(error => error.Contains(denied, StringComparison.OrdinalIgnoreCase)), Is.True);
        }
    }
}
