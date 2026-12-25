namespace GitWizard;

/// <summary>A mounted filesystem as <see cref="DriveInfo" /> reports it.</summary>
readonly record struct MountPoint(string Path, DriveType Type);

/// <summary>
/// The default network-share exclusion for directory walks: a share mounted below a search root is
/// not walked, because reading a whole tree over the network can keep a scan from finishing. Naming
/// the share, or a directory inside it, as a search path opts it back in.
/// </summary>
static class NetworkMounts
{
    /// <summary>
    /// The network mount paths strictly below <paramref name="searchRoot" />, or none when the root
    /// is itself on a network mount. The deepest mount containing the root is the one it is on.
    /// Containment is lexical, so both sides must spell a directory the same way:
    /// <see cref="DriveInfo" /> reports real paths, which match a root whose links are resolved.
    /// </summary>
    public static IReadOnlyList<string> PathsToPrune(string searchRoot, IReadOnlyList<MountPoint> mounts)
    {
        var root = WatchPath.Parse(searchRoot);
        var parsed = mounts.Select(mount => (Path: WatchPath.Parse(mount.Path), mount.Type)).ToList();

        var rootMount = parsed
            .Where(mount => root.IsUnderOrEqual(mount.Path))
            .OrderByDescending(mount => mount.Path.Comparison.Length)
            .FirstOrDefault();
        if (rootMount.Type == DriveType.Network)
        {
            return [];
        }

        return (string[])[.. parsed
            .Where(mount => mount.Type == DriveType.Network && mount.Path.IsUnderOrEqual(root) && !mount.Path.IsEqualTo(root))
            .Select(mount => mount.Path.Original)];
    }

    /// <summary>This machine's mounts. A mount that cannot be queried is logged and left out.</summary>
    public static IReadOnlyList<MountPoint> ReadMounts()
    {
        var mounts = new List<MountPoint>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                mounts.Add(new MountPoint(drive.Name, drive.DriveType));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                GitWizardLog.LogException(exception, $"Cannot query the mount at {drive.Name}");
            }
        }

        return mounts;
    }
}
