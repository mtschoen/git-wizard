using MFTLib.Index;

namespace GitWizard;

public static class MftIndexCacheMaintenance
{
    public static MftIndexCacheMaintenanceResult Clear(string localFilesPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(localFilesPath);
        var errors = new List<string>();
        var deletions = new List<CachedBlockDeletionResult>();
        var inventory = new List<CachedBlockStatus>();
        var root = MftIndexCachePolicy.GetCacheRoot(localFilesPath);
        try
        {
            if (IsLinkedDirectory(root))
            {
                errors.Add($"Skipped linked cache root: {root}");
                return Complete(deletions, inventory, errors);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{root}: {exception.Message}");
            return Complete(deletions, inventory, errors);
        }

        var directory = MftIndexCachePolicy.GetCacheDirectory(localFilesPath);
        try
        {
            if (IsLinkedDirectory(directory))
            {
                errors.Add($"Skipped linked cache directory: {directory}");
                return Complete(deletions, inventory, errors);
            }

            deletions.AddRange(CacheDirectory.DeleteCached(directory));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{directory}: {exception.Message}");
        }

        try
        {
            inventory.AddRange(CacheDirectory.InspectCached(directory,
                rejectedFile: rejection => errors.Add($"{rejection.Path}: {rejection.Message}")));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            errors.Add($"Inspection of {directory}: {exception.Message}");
        }

        return Complete(deletions, inventory, errors);
    }

    static bool IsLinkedDirectory(string path) =>
        Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    static MftIndexCacheMaintenanceResult Complete(
        List<CachedBlockDeletionResult> deletions, List<CachedBlockStatus> inventory, List<string> errors)
    {

        return new MftIndexCacheMaintenanceResult(
            Array.AsReadOnly<CachedBlockDeletionResult>([.. deletions.OrderBy(row => row.File.Path, StringComparer.Ordinal)]),
            Array.AsReadOnly<CachedBlockStatus>([.. inventory.OrderBy(row => row.File.Path, StringComparer.Ordinal)]),
            errors.AsReadOnly());
    }
}
