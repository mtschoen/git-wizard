using LibGit2Sharp;

namespace GitWizard;

static class ModuleDirectories
{
    static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static bool IsModuleDirectoryPath(string path)
    {
        if (!File.Exists(Path.Combine(path, "HEAD")) || !Directory.Exists(Path.Combine(path, "objects")))
        {
            return false;
        }

        var segments = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var index = 1; index < segments.Length; index++)
        {
            if (PathComparer.Equals(segments[index], "modules") &&
                PathComparer.Equals(segments[index - 1], ".git"))
            {
                return true;
            }
        }

        return false;
    }

    internal static Repository Open(string path) =>
        IsModuleDirectoryPath(path)
            ? new Repository(path, new RepositoryOptions { WorkingDirectoryPath = path })
            : new Repository(path);

    internal static IReadOnlyList<string> Expand(IEnumerable<string> repositoryPaths)
    {
        ArgumentNullException.ThrowIfNull(repositoryPaths);
        var paths = new HashSet<string>(PathComparer);
        var gitDirectories = new HashSet<string>(PathComparer);
        foreach (var path in repositoryPaths)
        {
            paths.Add(path);
            try
            {
                if (!Repository.IsValid(path))
                {
                    continue;
                }

                using var repository = Open(path);
                var (commonDirectory, _) = SharedGitDirectories.ResolveCommonDirectory(repository);
                CollectModules(commonDirectory, paths, gitDirectories);
            }
            catch (Exception exception)
            {
                GitWizardLog.LogException(exception, $"Exception enumerating module directories for {path}");
            }
        }

        return paths.Order(StringComparer.Ordinal).ToList();
    }

    static void CollectModules(string gitDirectory, HashSet<string> paths, HashSet<string> gitDirectories)
    {
        if (!gitDirectories.Add(gitDirectory))
        {
            return;
        }

        var modules = Path.Combine(gitDirectory, "modules");
        if (!Directory.Exists(modules))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(modules, "*", SearchOption.AllDirectories))
        {
            if (!PathAdmission.Evaluate(directory, new PathAdmissionContext()).IsAdmitted ||
                !File.Exists(Path.Combine(directory, "HEAD")) || !Directory.Exists(Path.Combine(directory, "objects")))
            {
                continue;
            }

            if (paths.Add(directory))
            {
                CollectModules(directory, paths, gitDirectories);
            }
        }
    }
}
