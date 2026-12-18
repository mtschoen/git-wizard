using System.Buffers.Binary;
using System.Text;
using GitWizard;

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
