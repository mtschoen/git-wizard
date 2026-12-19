using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[TestFixture]
public class GitIndexGitlinkScannerTests
{
    const uint RegularFileMode = 0x81A4; // 0100644
    const uint GitLinkMode = 0xE000; // 0160000

    [Test]
    public void TryScanIndexGitlinks_Version2_FindsOnlyGitlinksAndSkipsRegularFiles()
    {
        var bytes = BuildV2OrV3Index(2,
        [
            (RegularFileMode, "README.md", false),
            (GitLinkMode, "external/dep", false),
            (0x81ED, "scripts/run.sh", false),
            (GitLinkMode, "vendor/lib", false)
        ], trailingExtension: ("TREE", [1, 2, 3, 4]));

        using var stream = new MemoryStream(bytes);
        var ok = GitWizardRepository.TryScanIndexGitlinks(stream, out var gitlinks);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.True);
            Assert.That(gitlinks, Is.EqualTo(["external/dep", "vendor/lib"]));
        }
    }

    [Test]
    public void TryScanIndexGitlinks_Version3WithExtendedFlags_FindsGitlink()
    {
        var bytes = BuildV2OrV3Index(3,
        [
            (RegularFileMode, "a.txt", true),
            (GitLinkMode, "sub/mod", true),
            (RegularFileMode, "z.txt", false)
        ]);

        using var stream = new MemoryStream(bytes);
        var ok = GitWizardRepository.TryScanIndexGitlinks(stream, out var gitlinks);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.True);
            Assert.That(gitlinks, Is.EqualTo(["sub/mod"]));
        }
    }

    [Test]
    public void TryScanIndexGitlinks_Version4PrefixCompressed_ReconstructsGitlinkPath()
    {
        var bytes = BuildV4Index(
        [
            (RegularFileMode, "packages/alpha/index.ts"),
            (GitLinkMode, "packages/alpha/submod"),
            (RegularFileMode, "packages/beta/index.ts"),
            (GitLinkMode, "tools/ext")
        ]);

        using var stream = new MemoryStream(bytes);
        var ok = GitWizardRepository.TryScanIndexGitlinks(stream, out var gitlinks);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.True);
            Assert.That(gitlinks, Is.EqualTo(["packages/alpha/submod", "tools/ext"]));
        }
    }

    [Test]
    public void TryScanIndexGitlinks_SplitIndexLinkExtension_ReturnsFalseForFallback()
    {
        var bytes = BuildV2OrV3Index(2,
        [
            (GitLinkMode, "sub/mod", false)
        ], trailingExtension: ("link", new byte[24]));

        using var stream = new MemoryStream(bytes);
        var ok = GitWizardRepository.TryScanIndexGitlinks(stream, out _);

        Assert.That(ok, Is.False);
    }

    [TestCase(1u)]
    [TestCase(5u)]
    public void TryScanIndexGitlinks_UnsupportedVersion_ReturnsFalseForFallback(uint version)
    {
        var bytes = new byte[32];
        Encoding.ASCII.GetBytes("DIRC").CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4, 4), version);

        using var stream = new MemoryStream(bytes);
        var ok = GitWizardRepository.TryScanIndexGitlinks(stream, out _);

        Assert.That(ok, Is.False);
    }

    [Test]
    public void TryScanIndexGitlinks_TruncatedOrCorruptStream_ReturnsFalseForFallback()
    {
        var valid = BuildV2OrV3Index(2, [(GitLinkMode, "sub/mod", false)]);
        using var truncated = new MemoryStream(valid[..^5]);
        using var badMagic = new MemoryStream([.. "NOPE"u8, .. new byte[32]]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(GitWizardRepository.TryScanIndexGitlinks(truncated, out _), Is.False);
            Assert.That(GitWizardRepository.TryScanIndexGitlinks(badMagic, out _), Is.False);
        }
    }

    [Test]
    public void TryScanIndexGitlinks_LongPathsAndLargeExtension_GrowPathBufferAndSkipSeekablePayload()
    {
        var longGitlink = "modules/" + new string('a', 5000);
        var longRegularPath = "source/" + new string('b', 70000);
        var bytes = BuildV2OrV3Index(2,
        [
            (GitLinkMode, longGitlink, false),
            (RegularFileMode, longRegularPath, false)
        ], trailingExtension: ("TREE", Enumerable.Repeat((byte)1, 70000).ToArray()));
        bytes = [.. bytes[..^20], .. "EOIE"u8, .. new byte[4], .. new byte[20]];

        using var stream = new MemoryStream(bytes);
        var ok = GitWizardRepository.TryScanIndexGitlinks(stream, out var gitlinks);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.True);
            Assert.That(gitlinks, Is.EqualTo([longGitlink]));
        }
    }

    [Test]
    public void TryScanIndexGitlinks_Version4MultibyteStrip_ReconstructsLongGitlinkPath()
    {
        var previousPath = new string('p', 300);
        var gitlinkPath = new string('q', 400);
        var bytes = BuildV4Index(
        [
            (RegularFileMode, previousPath),
            (GitLinkMode, gitlinkPath)
        ]);

        using var stream = new MemoryStream(bytes);
        var ok = GitWizardRepository.TryScanIndexGitlinks(stream, out var gitlinks);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.True);
            Assert.That(gitlinks, Is.EqualTo([gitlinkPath]));
        }
    }

    [TestCaseSource(nameof(CorruptIndexes))]
    public void TryScanIndexGitlinks_CorruptEntryOrExtension_ReturnsFalseForFallback(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);

        Assert.That(GitWizardRepository.TryScanIndexGitlinks(stream, out _), Is.False);
    }

    [Test]
    public void TryScanIndexGitlinks_MissingLockedOrNonSeekableInput_ReturnsFalseForFallback()
    {
        using var directory = new TempDirectory();
        var indexPath = Path.Combine(directory.Path, "index");
        var missing = GitWizardRepository.TryScanIndexGitlinks(indexPath, out _);
        File.WriteAllBytes(indexPath, BuildV2OrV3Index(2, []));
        using var locked = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.None);
        var lockedResult = GitWizardRepository.TryScanIndexGitlinks(indexPath, out _);
        using var nonSeekable = new DeflateStream(new MemoryStream(), CompressionMode.Decompress);
        var nonSeekableResult = GitWizardRepository.TryScanIndexGitlinks(nonSeekable, out _);
        using var positionedAtEnd = new MemoryStream(BuildV2OrV3Index(2, []));
        positionedAtEnd.Position = positionedAtEnd.Length;
        var positionedAtEndResult = GitWizardRepository.TryScanIndexGitlinks(positionedAtEnd, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(missing, Is.False);
            Assert.That(lockedResult, Is.False);
            Assert.That(nonSeekableResult, Is.False);
            Assert.That(positionedAtEndResult, Is.False);
        }
    }

    [Test]
    public void FindIndexGitlinks_LockedIndexFile_FallsBackToLibGit2Index()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var repository = new Repository(fixture.Path);
        var tree = repository.ObjectDatabase.CreateTree(
            TreeDefinition.From(repository.Head.Tip.Tree)
                .Add("dep", repository.Head.Tip.Id, Mode.GitLink));
        repository.Index.Replace(tree);
        repository.Index.Write();
        Assert.That(repository.Index.Count, Is.EqualTo(2));

        var indexPath = Path.Combine(repository.Info.Path, "index");
        using var locked = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.None);

        var gitlinks = GitWizardRepository.FindIndexGitlinks(repository);

        Assert.That(gitlinks, Is.EqualTo(["dep"]));
    }

    [Test]
    public void FindIndexGitlinks_SplitIndex_ReturnsSubmodulePath()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddInitializedSubmodule("external/dep");
        TempRepoFixture.RunGit(fixture.Path, "update-index", "--split-index");
        using var repository = new Repository(fixture.Path);

        var gitlinks = GitWizardRepository.FindIndexGitlinks(repository);

        Assert.That(gitlinks, Is.EqualTo(["external/dep"]));
    }

    static IEnumerable<TestCaseData> CorruptIndexes()
    {
        var missingTerminator = BuildV2OrV3Index(2, [(GitLinkMode, "sub/mod", false)]);
        missingTerminator[12 + 62 + 7] = 1;
        yield return new TestCaseData(missingTerminator).SetName("CorruptIndex_MissingShortNameTerminator");

        using (var truncatedFixed = new MemoryStream())
        {
            WriteHeader(truncatedFixed, 2, 1);
            truncatedFixed.Write(new byte[10]);
            truncatedFixed.Write(new byte[20]);
            yield return new TestCaseData(truncatedFixed.ToArray()).SetName("CorruptIndex_TruncatedFixedPart");
        }

        using (var truncatedExtended = new MemoryStream())
        {
            WriteHeader(truncatedExtended, 3, 1);
            var fixedHeader = new byte[62];
            BinaryPrimitives.WriteUInt16BigEndian(fixedHeader.AsSpan(60, 2), 0x4000);
            truncatedExtended.Write(fixedHeader);
            yield return new TestCaseData(truncatedExtended.ToArray()).SetName("CorruptIndex_TruncatedExtendedFlags");
        }

        using (var truncatedV4Strip = new MemoryStream())
        {
            WriteHeader(truncatedV4Strip, 4, 1);
            truncatedV4Strip.Write(new byte[62]);
            yield return new TestCaseData(truncatedV4Strip.ToArray()).SetName("CorruptIndex_TruncatedVersion4Strip");
        }

        using (var skipPastEnd = new MemoryStream())
        {
            WriteHeader(skipPastEnd, 2, 1);
            var fixedHeader = new byte[62];
            BinaryPrimitives.WriteUInt32BigEndian(fixedHeader.AsSpan(24, 4), RegularFileMode);
            BinaryPrimitives.WriteUInt16BigEndian(fixedHeader.AsSpan(60, 2), 30);
            skipPastEnd.Write(fixedHeader);
            yield return new TestCaseData(skipPastEnd.ToArray()).SetName("CorruptIndex_SkipPastEnd");
        }

        using (var truncatedShortName = new MemoryStream())
        {
            WriteHeader(truncatedShortName, 2, 1);
            var fixedHeader = new byte[62];
            BinaryPrimitives.WriteUInt32BigEndian(fixedHeader.AsSpan(24, 4), GitLinkMode);
            BinaryPrimitives.WriteUInt16BigEndian(fixedHeader.AsSpan(60, 2), 30);
            truncatedShortName.Write(fixedHeader);
            truncatedShortName.Write(new byte[20]);
            yield return new TestCaseData(truncatedShortName.ToArray()).SetName("CorruptIndex_TruncatedShortName");
        }

        var truncatedExtension = BuildV2OrV3Index(2, []);
        yield return new TestCaseData(truncatedExtension[..^20].Concat([.. "TREE"u8, .. new byte[20]]).ToArray())
            .SetName("CorruptIndex_TruncatedExtensionHeader");

        var oversizedExtension = BuildV2OrV3Index(2, [], trailingExtension: ("TREE", []));
        BinaryPrimitives.WriteUInt32BigEndian(oversizedExtension.AsSpan(16, 4), 1);
        yield return new TestCaseData(oversizedExtension).SetName("CorruptIndex_ExtensionSkipsPastEnd");

        var missingLongTerminator = BuildV2OrV3Index(2, [(GitLinkMode, new string('x', 5000), false)]);
        Array.Fill(missingLongTerminator, (byte)'x', 12 + 62, missingLongTerminator.Length - 12 - 62);
        yield return new TestCaseData(missingLongTerminator).SetName("CorruptIndex_MissingLongNameTerminator");

        var excessiveStrip = BuildV4Index([(RegularFileMode, "short"), (GitLinkMode, "x")]);
        excessiveStrip[12 + 62 + 1 + "short".Length + 1 + 62] = 6;
        yield return new TestCaseData(excessiveStrip).SetName("CorruptIndex_Version4StripExceedsPreviousPath");

        var missingVersion4Terminator = BuildV4Index([(GitLinkMode, "x")]);
        Array.Fill(missingVersion4Terminator, (byte)'x', 12 + 62, missingVersion4Terminator.Length - 12 - 62);
        missingVersion4Terminator[12 + 62] = 0;
        yield return new TestCaseData(missingVersion4Terminator).SetName("CorruptIndex_MissingVersion4NameTerminator");

        using (var overflowingStrip = new MemoryStream())
        {
            WriteHeader(overflowingStrip, 4, 1);
            overflowingStrip.Write(new byte[62]);
            overflowingStrip.Write(Enumerable.Repeat((byte)0xFF, 8).ToArray());
            overflowingStrip.Write(new byte[20]);
            yield return new TestCaseData(overflowingStrip.ToArray()).SetName("CorruptIndex_Version4StripOverflow");
        }
    }

    static byte[] BuildV2OrV3Index(
        uint version,
        (uint Mode, string Path, bool Extended)[] entries,
        (string Signature, byte[] Payload)? trailingExtension = null)
    {
        using var ms = new MemoryStream();
        WriteHeader(ms, version, (uint)entries.Length);

        foreach (var (mode, path, extended) in entries)
        {
            var pathBytes = Encoding.UTF8.GetBytes(path);
            var fixedSize = extended ? 64 : 62;
            var fixedHeader = new byte[fixedSize];
            BinaryPrimitives.WriteUInt32BigEndian(fixedHeader.AsSpan(24, 4), mode);
            var flags = (ushort)(Math.Min(pathBytes.Length, 0x0FFF) | (extended ? 0x4000 : 0));
            BinaryPrimitives.WriteUInt16BigEndian(fixedHeader.AsSpan(60, 2), flags);
            ms.Write(fixedHeader);
            ms.Write(pathBytes);
            var totalSize = (fixedSize + pathBytes.Length + 8) & ~7;
            var padding = totalSize - fixedSize - pathBytes.Length;
            ms.Write(new byte[padding]);
        }

        if (trailingExtension is { } ext)
        {
            ms.Write(Encoding.ASCII.GetBytes(ext.Signature));
            var sizeBytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(sizeBytes, (uint)ext.Payload.Length);
            ms.Write(sizeBytes);
            ms.Write(ext.Payload);
        }

        ms.Write(new byte[20]); // SHA-1 checksum placeholder
        return ms.ToArray();
    }

    static byte[] BuildV4Index((uint Mode, string Path)[] entries)
    {
        using var ms = new MemoryStream();
        WriteHeader(ms, 4, (uint)entries.Length);

        var prevPath = Array.Empty<byte>();
        foreach (var (mode, path) in entries)
        {
            var pathBytes = Encoding.UTF8.GetBytes(path);
            var fixedHeader = new byte[62];
            BinaryPrimitives.WriteUInt32BigEndian(fixedHeader.AsSpan(24, 4), mode);
            BinaryPrimitives.WriteUInt16BigEndian(fixedHeader.AsSpan(60, 2), (ushort)Math.Min(pathBytes.Length, 0x0FFF));
            ms.Write(fixedHeader);

            var common = 0;
            while (common < prevPath.Length && common < pathBytes.Length && prevPath[common] == pathBytes[common])
            {
                common++;
            }

            var stripCount = prevPath.Length - common;
            WriteOffsetVarint(ms, stripCount);
            ms.Write(pathBytes.AsSpan(common));
            ms.WriteByte(0);
            prevPath = pathBytes;
        }

        ms.Write(new byte[20]);
        return ms.ToArray();
    }

    static void WriteHeader(Stream stream, uint version, uint count)
    {
        var header = new byte[12];
        Encoding.ASCII.GetBytes("DIRC").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), version);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8, 4), count);
        stream.Write(header);
    }

    static void WriteOffsetVarint(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[8];
        var pos = buf.Length - 1;
        buf[pos] = (byte)(value & 0x7F);
        while ((value >>= 7) > 0)
        {
            buf[--pos] = (byte)(0x80 | (--value & 0x7F));
        }

        stream.Write(buf[pos..]);
    }
}
