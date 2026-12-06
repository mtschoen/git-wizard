using LibGit2Sharp;

namespace GitWizard;

/// <summary>
/// Decides, from three versions of one file, whether a three-way merge of the branch version
/// into the base version would leave the base version unchanged. It never reports true unless
/// every change the branch made to the file is present, hunk for hunk, in the base.
/// </summary>
static class BlobMergeCheck
{
    const char ReplacementCharacter = '\uFFFD';

    static readonly CompareOptions ZeroContext = new() { ContextLines = 0, InterhunkLines = 0 };

    /// <summary>
    /// True when each zero-context hunk of <paramref name="mergeBase"/> to <paramref name="branch"/>
    /// also appears, with the same old-side range and the same replacement lines, among the hunks of
    /// <paramref name="mergeBase"/> to <paramref name="baseTip"/>. False for binary content and for
    /// any hunk the base does not carry exactly, which includes branch and base edits that touch.
    /// Also false when either patch holds U+FFFD: LibGit2Sharp decodes patch lines as UTF-8 with
    /// replacement, so different legacy-encoded bytes (such as Windows-1252 accents) would compare
    /// equal, and an unproven comparison must report not merged.
    /// </summary>
    public static bool BranchChangesAlreadyInBase(Repository repository, Blob mergeBase, Blob baseTip, Blob branch)
    {
        var branchChanges = repository.Diff.Compare(mergeBase, branch, ZeroContext);
        var baseChanges = repository.Diff.Compare(mergeBase, baseTip, ZeroContext);
        if (branchChanges.IsBinaryComparison || baseChanges.IsBinaryComparison)
        {
            return false;
        }

        if (branchChanges.Patch.Contains(ReplacementCharacter) || baseChanges.Patch.Contains(ReplacementCharacter))
        {
            return false;
        }

        var baseHunks = Hunks(baseChanges.Patch).ToHashSet(StringComparer.Ordinal);
        return Hunks(branchChanges.Patch).All(baseHunks.Contains);
    }

    // LibGit2Sharp does not expose merge attribute lookup. Rule out attribute sources that
    // could select a merge driver, without interpreting patterns, macros or precedence.
    public static bool CanAssumeDefaultTextMerge(Repository repository, Tree baseTree, string path)
    {
        try
        {
            var worktree = repository.Info.WorkingDirectory;
            var gitDirectory = repository.Info.Path;
            if (worktree == null || PathMaySupplyAttributes(Path.Combine(gitDirectory, "commondir"))
                || PathMaySupplyAttributes(Path.Combine(gitDirectory, "config.worktree"))
                || PathMaySupplyAttributes(Path.Combine(gitDirectory, "info", "attributes"))
                || HasExternalAttributeSources(repository))
            {
                return false;
            }

            for (var separator = path.LastIndexOf('/'); ; separator = path.LastIndexOf('/'))
            {
                var attributesPath = separator < 0 ? ".gitattributes" : path[..(separator + 1)] + ".gitattributes";
                if (baseTree[attributesPath] != null || repository.Index[attributesPath] != null
                    || PathMaySupplyAttributes(Path.Combine(worktree, attributesPath)))
                {
                    return false;
                }

                if (separator < 0)
                {
                    return true;
                }

                path = path[..separator];
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or LibGit2SharpException or ArgumentException)
        {
            return false;
        }
    }

    static bool HasExternalAttributeSources(Repository repository)
    {
        // Parsed includeIf keys are visible even when libgit2 cannot evaluate their conditions.
        if (repository.Config.Get<string>("core.attributesfile") != null
            || repository.Config.Get<string>("merge.default") != null
            || repository.Config.Any(entry => entry.Key.StartsWith("includeif.", StringComparison.Ordinal)
                && entry.Key.EndsWith(".path", StringComparison.Ordinal))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_ATTR_SOURCE"))
            || OverridesConfiguration("GIT_CONFIG_GLOBAL") || OverridesConfiguration("GIT_CONFIG_SYSTEM"))
        {
            return true;
        }

        return GlobalSettings.GetConfigSearchPaths(ConfigurationLevel.Xdg)
            .Any(directory => MaySpecifyMergeAttribute(Path.Combine(directory, "attributes")))
            || GlobalSettings.GetConfigSearchPaths(ConfigurationLevel.System)
                .Any(directory => MaySpecifyMergeAttribute(Path.Combine(directory, "gitattributes")))
            || (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Where(Path.IsPathFullyQualified)
                .Where(directory => File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "git.exe" : "git")))
                .Any(directory => MaySpecifyMergeAttribute(Path.GetFullPath(Path.Combine(directory, "..", "etc", "gitattributes"))));
    }

    static bool OverridesConfiguration(string variable) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } path && PathMaySupplyAttributes(path);

    // A source cannot assign merge without spelling the attribute or invoking Git's built-in
    // binary macro. Other macros still require one of these literal names in their definitions.
    static bool MaySpecifyMergeAttribute(string path)
    {
        if (!PathMaySupplyAttributes(path))
        {
            return false;
        }

        using var stream = File.OpenRead(path);
        Span<byte> buffer = stackalloc byte[4096];
        var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var content = buffer[..length];
        return length == buffer.Length || content.IndexOf("merge"u8) >= 0 || content.IndexOf("binary"u8) >= 0;
    }

    static bool PathMaySupplyAttributes(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    // Each hunk is its old-side range from the "@@ -a,b +c,d @@" header (the new-side range shifts
    // with unrelated edits and is left out) followed by its body lines.
    static IEnumerable<string> Hunks(string patch)
    {
        const string headerStart = "@@ -";
        var current = new List<string>();
        foreach (var line in patch.Split('\n'))
        {
            if (line.StartsWith(headerStart, StringComparison.Ordinal))
            {
                if (current.Count > 0)
                {
                    yield return string.Join('\n', current);
                    current.Clear();
                }

                var newSideStart = line.IndexOf(" +", StringComparison.Ordinal);
                current.Add(line[headerStart.Length..newSideStart]);
            }
            else if (current.Count > 0 && line.Length > 0)
            {
                current.Add(line);
            }
        }

        if (current.Count > 0)
        {
            yield return string.Join('\n', current);
        }
    }
}
