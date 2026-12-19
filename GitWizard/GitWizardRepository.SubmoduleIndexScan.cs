using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    const uint GitLinkMode = 0xE000; // 0160000 octal
    const int IndexHeaderSize = 12;
    const int IndexChecksumSize = 20;
    const int IndexEntryFixedSize = 62;
    const int IndexExtendedFlagsSize = 2;
    const ushort IndexExtendedFlagBit = 0x4000;
    const ushort IndexNameLengthMask = 0x0FFF;
    const int IndexReadBufferSize = 65536;

    // git ls-files --stage -z: mode, object ID, stage, then a tab and the verbatim path.
    [GeneratedRegex(@"(?:\A|\x00)160000 [0-9a-f]+ [0-3]\t([^\x00]+)(?=\x00)")]
    private static partial Regex SplitIndexGitlinkPathPattern();

    /// <summary>
    /// Return every gitlink path (mode <c>0160000</c>) recorded in <paramref name="repository"/>'s
    /// index. Reads the binary <c>.git/index</c> file directly with a pooled 64 KB buffer so large
    /// repositories avoid LibGit2Sharp's per-entry P/Invoke and managed allocation overhead, falling
    /// back to <see cref="Repository.Index"/> for unreadable or unsupported layouts it can open.
    /// Git handles the split-index layout that LibGit2Sharp cannot open.
    /// </summary>
    internal static List<string> FindIndexGitlinks(Repository repository)
    {
        try
        {
            if (repository.Index.Count == 0)
            {
                return [];
            }
        }
        catch (LibGit2SharpException exception) when (exception.Message == "unsupported mandatory extension: 'link'")
        {
            var result = GitCli.RunStatus(repository, "--no-optional-locks", "ls-files", "--stage", "-z");
            if (!result.Succeeded)
            {
                throw;
            }

            return [.. SplitIndexGitlinkPathPattern().Matches(result.Output).Select(match => match.Groups[1].Value)];
        }

        var indexPath = Path.Combine(repository.Info.Path, "index");
        return TryScanIndexGitlinks(indexPath, out var gitlinkPaths)
            ? gitlinkPaths
            : EnumerateIndexGitlinksFallback(repository);
    }

    internal static bool TryScanIndexGitlinks(string indexPath, out List<string> gitlinkPaths)
    {
        gitlinkPaths = [];
        try
        {
            if (!File.Exists(indexPath))
            {
                return false;
            }

            using var stream = new FileStream(
                indexPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            return TryScanIndexGitlinks(stream, out gitlinkPaths);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool TryScanIndexGitlinks(Stream stream, out List<string> gitlinkPaths)
    {
        gitlinkPaths = [];
        if (!stream.CanSeek || stream.Length < IndexHeaderSize + IndexChecksumSize)
        {
            return false;
        }

        var reader = new IndexBufferReader(stream, stream.Length);
        byte[]? prevPathBuffer = null;
        try
        {
            if (!TryReadIndexHeader(ref reader, out var version, out var entryCount))
            {
                return false;
            }

            var dataEnd = stream.Length - IndexChecksumSize;
            var prevPathLength = 0;
            for (uint i = 0; i < entryCount; i++)
            {
                if (!ReadIndexEntry(ref reader, version, dataEnd, ref prevPathBuffer, ref prevPathLength, gitlinkPaths))
                {
                    return false;
                }
            }

            return VerifyTrailingExtensions(ref reader, dataEnd);
        }
        finally
        {
            reader.Dispose();
            if (prevPathBuffer != null)
            {
                ArrayPool<byte>.Shared.Return(prevPathBuffer);
            }
        }
    }

    static bool TryReadIndexHeader(ref IndexBufferReader reader, out uint version, out uint entryCount)
    {
        version = 0;
        entryCount = 0;
        if (!reader.Ensure(IndexHeaderSize))
        {
            return false;
        }

        var header = reader.PeekSpan(IndexHeaderSize);
        if (header[0] != (byte)'D' || header[1] != (byte)'I' || header[2] != (byte)'R' || header[3] != (byte)'C')
        {
            return false;
        }

        version = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4));
        if (version is < 2 or > 4)
        {
            return false;
        }

        entryCount = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(8, 4));
        reader.Consume(IndexHeaderSize);
        return true;
    }

    static bool ReadIndexEntry(
        ref IndexBufferReader reader,
        uint version,
        long dataEnd,
        ref byte[]? prevPathBuffer,
        ref int prevPathLength,
        List<string> gitlinkPaths)
    {
        if (!reader.Ensure(IndexEntryFixedSize))
        {
            return false;
        }

        var entryFixed = reader.PeekSpan(IndexEntryFixedSize);
        var mode = BinaryPrimitives.ReadUInt32BigEndian(entryFixed.Slice(24, 4));
        var flags = BinaryPrimitives.ReadUInt16BigEndian(entryFixed.Slice(60, 2));
        var fixedSize = version >= 3 && (flags & IndexExtendedFlagBit) != 0
            ? IndexEntryFixedSize + IndexExtendedFlagsSize
            : IndexEntryFixedSize;

        if (fixedSize > IndexEntryFixedSize && !reader.Ensure(fixedSize))
        {
            return false;
        }

        reader.Consume(fixedSize);
        var isGitlink = mode == GitLinkMode;
        var ok = version < 4
            ? ReadV2OrV3Path(ref reader, fixedSize, flags, isGitlink, gitlinkPaths)
            : ReadV4Path(ref reader, ref prevPathBuffer, ref prevPathLength, isGitlink, gitlinkPaths);
        return ok && reader.Position <= dataEnd;
    }

    static bool ReadV2OrV3Path(
        ref IndexBufferReader reader,
        int fixedSize,
        ushort flags,
        bool isGitlink,
        List<string> gitlinkPaths)
    {
        var nameLength = flags & IndexNameLengthMask;
        if (nameLength < IndexNameLengthMask)
        {
            var entryTotal = (fixedSize + nameLength + 8) & ~7;
            if (!isGitlink)
            {
                return reader.TrySkip(entryTotal - fixedSize);
            }

            if (!reader.Ensure(nameLength + 1))
            {
                return false;
            }

            var span = reader.PeekSpan(nameLength + 1);
            if (span[nameLength] != 0)
            {
                return false;
            }

            gitlinkPaths.Add(Encoding.UTF8.GetString(span[..nameLength]));
            return reader.TrySkip(entryTotal - fixedSize);
        }

        return ReadLongV2OrV3Path(ref reader, fixedSize, isGitlink, gitlinkPaths);
    }

    static bool ReadLongV2OrV3Path(
        ref IndexBufferReader reader,
        int fixedSize,
        bool isGitlink,
        List<string> gitlinkPaths)
    {
        var longPath = isGitlink ? ArrayPool<byte>.Shared.Rent(4096) : null;
        try
        {
            var pathLength = 0;
            while (reader.TryReadByte(out var b))
            {
                if (b == 0)
                {
                    if (longPath != null)
                    {
                        gitlinkPaths.Add(Encoding.UTF8.GetString(longPath, 0, pathLength));
                    }

                    var totalEntrySize = (fixedSize + pathLength + 8) & ~7;
                    return reader.TrySkip(totalEntrySize - fixedSize - pathLength - 1);
                }

                if (longPath != null)
                {
                    EnsureCapacity(ref longPath, pathLength + 1);
                    longPath[pathLength] = b;
                }

                pathLength++;
            }

            return false;
        }
        finally
        {
            if (longPath != null)
            {
                ArrayPool<byte>.Shared.Return(longPath);
            }
        }
    }

    static bool ReadV4Path(
        ref IndexBufferReader reader,
        ref byte[]? prevPathBuffer,
        ref int prevPathLength,
        bool isGitlink,
        List<string> gitlinkPaths)
    {
        if (!reader.TryReadByte(out var b))
        {
            return false;
        }

        var stripCount = b & 0x7F;
        while ((b & 0x80) != 0)
        {
            if (!reader.TryReadByte(out b) || stripCount > (int.MaxValue >> 7) - 1)
            {
                return false;
            }

            stripCount = ((stripCount + 1) << 7) | (b & 0x7F);
        }

        if (stripCount > prevPathLength)
        {
            return false;
        }

        prevPathBuffer ??= ArrayPool<byte>.Shared.Rent(256);
        var writeIndex = prevPathLength - stripCount;
        while (reader.TryReadByte(out var ch))
        {
            if (ch == 0)
            {
                prevPathLength = writeIndex;
                if (isGitlink)
                {
                    gitlinkPaths.Add(Encoding.UTF8.GetString(prevPathBuffer, 0, prevPathLength));
                }

                return true;
            }

            EnsureCapacity(ref prevPathBuffer, writeIndex + 1);
            prevPathBuffer[writeIndex++] = ch;
        }

        return false;
    }

    static bool VerifyTrailingExtensions(ref IndexBufferReader reader, long dataEnd)
    {
        while (reader.Position + 8 <= dataEnd)
        {
            if (!reader.Ensure(8))
            {
                return false;
            }

            var extHeader = reader.PeekSpan(8);
            // Split-index ("link") stores shared entries in a separate file.
            if (extHeader[0] == (byte)'l' && extHeader[1] == (byte)'i' &&
                extHeader[2] == (byte)'n' && extHeader[3] == (byte)'k')
            {
                return false;
            }

            var extSize = BinaryPrimitives.ReadUInt32BigEndian(extHeader.Slice(4, 4));
            reader.Consume(8);
            if (reader.Position + extSize > dataEnd || !reader.TrySkip(extSize))
            {
                return false;
            }
        }

        return reader.Position == dataEnd;
    }

    static void EnsureCapacity(ref byte[] buffer, int required)
    {
        if (required <= buffer.Length)
        {
            return;
        }

        var grown = ArrayPool<byte>.Shared.Rent(Math.Max(required, buffer.Length * 2));
        Buffer.BlockCopy(buffer, 0, grown, 0, buffer.Length);
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = grown;
    }

    static List<string> EnumerateIndexGitlinksFallback(Repository repository)
    {
        var result = new List<string>();
        foreach (var entry in repository.Index)
        {
            if (entry.Mode == Mode.GitLink)
            {
                result.Add(entry.Path);
            }
        }

        return result;
    }
}
