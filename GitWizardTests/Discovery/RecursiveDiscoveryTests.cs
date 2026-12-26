using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Discovery;

[TestFixture]
[NonParallelizable]
public class RecursiveDiscoveryTests
{
    TempDirectory? _tempDirectory;
    string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDirectory = new TempDirectory("GitWizardTests_Recurse_");
        _tempDir = _tempDirectory.Path;
    }

    [TearDown]
    public void TearDown()
    {
        _tempDirectory?.Dispose();
    }

    [Test]
    public void DiscoverRecursively_FindsOrdinaryBareAndGitFile()
    {
        var ordinaryRepo = Path.Combine(_tempDir, "ordinary");
        Directory.CreateDirectory(Path.Combine(ordinaryRepo, ".git"));

        var bareRepo = Path.Combine(_tempDir, "bare.git");
        Directory.CreateDirectory(bareRepo);
        File.WriteAllText(Path.Combine(bareRepo, "HEAD"), "ref: refs/heads/main");
        Directory.CreateDirectory(Path.Combine(bareRepo, "objects"));
        Directory.CreateDirectory(Path.Combine(bareRepo, "refs"));

        var gitFileRepo = Path.Combine(_tempDir, "worktree");
        Directory.CreateDirectory(gitFileRepo);
        File.WriteAllText(Path.Combine(gitFileRepo, ".git"), "gitdir: /somewhere/else");

        var nonRepo = Path.Combine(_tempDir, "regular_folder");
        Directory.CreateDirectory(nonRepo);
        File.WriteAllText(Path.Combine(nonRepo, "HEAD"), "just a file");

        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { _tempDir },
            IncludeTempDirectories = true
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, true, []);

        var result = EnumeratedDiscovery.Run(request, _tempDir);

        Assert.That(result.Paths, Does.Contain(SearchPaths.ResolveOnDiskPath(ordinaryRepo)));
        Assert.That(result.Paths, Does.Contain(SearchPaths.ResolveOnDiskPath(bareRepo)));
        Assert.That(result.Paths, Does.Contain(SearchPaths.ResolveOnDiskPath(gitFileRepo)));
        Assert.That(result.Paths, Does.Not.Contain(SearchPaths.ResolveOnDiskPath(nonRepo)));
    }

    [Test]
    public void DiscoverRecursively_ExcludesInternalGitDirectory_WhenHiddenEnabled()
    {
        var ordinaryRepo = Path.Combine(_tempDir, "ordinary");
        var internalGit = Path.Combine(ordinaryRepo, ".git");
        Directory.CreateDirectory(internalGit);
        // Put HEAD, objects, refs inside .git (standard structure)
        File.WriteAllText(Path.Combine(internalGit, "HEAD"), "ref: refs/heads/main");
        Directory.CreateDirectory(Path.Combine(internalGit, "objects"));
        Directory.CreateDirectory(Path.Combine(internalGit, "refs"));

        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { _tempDir },
            SkipHiddenDirectories = false, // Even if hidden directories are examined
            IncludeTempDirectories = true
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, true, []);

        var result = EnumeratedDiscovery.Run(request, _tempDir);

        Assert.That(result.Paths, Does.Contain(SearchPaths.ResolveOnDiskPath(ordinaryRepo)));
        Assert.That(result.Paths, Does.Not.Contain(SearchPaths.ResolveOnDiskPath(internalGit)));
    }

    [Test]
    public void DiscoverRecursively_HonorsIgnoredPaths()
    {
        var repo1 = Path.Combine(_tempDir, "repo1");
        Directory.CreateDirectory(Path.Combine(repo1, ".git"));

        var ignored = Path.Combine(_tempDir, "ignored");
        var ignoredRepo = Path.Combine(ignored, "repo2");
        Directory.CreateDirectory(Path.Combine(ignoredRepo, ".git"));

        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { _tempDir },
            IgnoredPaths = { ignored },
            IncludeTempDirectories = true
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, true, []);

        var result = EnumeratedDiscovery.Run(request, _tempDir);

        Assert.That(result.Paths, Does.Contain(SearchPaths.ResolveOnDiskPath(repo1)));
        Assert.That(result.Paths, Does.Not.Contain(SearchPaths.ResolveOnDiskPath(ignoredRepo)));
    }

    [Test]
    public void DiscoverRecursively_ThrowsOnCancellation()
    {
        var repo = Path.Combine(_tempDir, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));

        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { _tempDir },
            IncludeTempDirectories = true
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, true, []);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            EnumeratedDiscovery.Run(request, _tempDir, cts.Token));
    }

    // DeniedDirectory changes the process token on Windows.
    [Test, NonParallelizable]
    public void DiscoverRecursively_RecordsDeniedSubtreeInFailedSubtrees()
    {
        var accessibleRepo = Path.Combine(_tempDir, "accessible", "repo");
        Directory.CreateDirectory(Path.Combine(accessibleRepo, ".git"));
        var denied = Path.Combine(_tempDir, "denied");
        Directory.CreateDirectory(Path.Combine(denied, "inner"));

        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { _tempDir },
            IncludeTempDirectories = true
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, true, []);

        using var restore = DeniedDirectory.Deny(denied);
        var result = EnumeratedDiscovery.Run(request, _tempDir);

        var normalizedRoot = SearchPaths.ResolveOnDiskPath(_tempDir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Paths, Does.Contain(SearchPaths.ResolveOnDiskPath(accessibleRepo)));
            Assert.That(result.FailedSubtrees, Does.Contain(normalizedRoot));
            Assert.That(result.Errors, Does.ContainKey(normalizedRoot));
        }
    }

    // DeniedDirectory changes the process token on Windows.
    [Test, NonParallelizable]
    public void DiscoverRecursively_IgnoresDeniedSubtreesUnderIgnoredPaths()
    {
        var accessibleRepo = Path.Combine(_tempDir, "accessible", "repo");
        Directory.CreateDirectory(Path.Combine(accessibleRepo, ".git"));
        var ignoredLibrary = Path.Combine(_tempDir, "Library");
        var deniedLibraryMail = Path.Combine(ignoredLibrary, "Mail");
        Directory.CreateDirectory(Path.Combine(deniedLibraryMail, "V10"));
        var deniedTrash = Path.Combine(_tempDir, ".Trash");
        Directory.CreateDirectory(Path.Combine(deniedTrash, "old"));

        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { _tempDir },
            IgnoredPaths = { ignoredLibrary, deniedTrash },
            IncludeTempDirectories = true
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, true, []);

        using var restoreMail = DeniedDirectory.Deny(deniedLibraryMail);
        using var restoreTrash = DeniedDirectory.Deny(deniedTrash);
        var result = EnumeratedDiscovery.Run(request, _tempDir);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Paths, Does.Contain(SearchPaths.ResolveOnDiskPath(accessibleRepo)));
            Assert.That(result.FailedSubtrees, Is.Empty);
            Assert.That(result.Errors, Is.Empty);
            Assert.That(result.AccessDeniedSubtreeCount, Is.EqualTo(0));
        }
    }

    [Test]
    public async Task DiscoverAndGenerateReport_ZeroByteGitFileIgnored_NonEmptyMalformedReported()
    {
        var emptyGitFileDir = Path.Combine(_tempDir, "empty-gitfile");
        var malformedGitFileDir = Path.Combine(_tempDir, "malformed-gitfile");
        Directory.CreateDirectory(emptyGitFileDir);
        Directory.CreateDirectory(malformedGitFileDir);
        await File.WriteAllBytesAsync(Path.Combine(emptyGitFileDir, ".git"), []);
        await File.WriteAllTextAsync(Path.Combine(malformedGitFileDir, ".git"), "not a gitdir");

        var configuration = new GitWizardConfiguration { SearchPaths = { _tempDir }, IncludeTempDirectories = true };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, true, []);
        var discovered = EnumeratedDiscovery.Run(request, _tempDir);
        var emptyResolved = SearchPaths.ResolveOnDiskPath(emptyGitFileDir);
        var malformedResolved = SearchPaths.ResolveOnDiskPath(malformedGitFileDir);

        using var sandbox = new LocalFilesSandbox();
        List<string> messages = [];
        var (origLog, origVerbose, origSilent) = (GitWizardLog.LogMethod, GitWizardLog.VerboseMode, GitWizardLog.SilentMode);
        (GitWizardLog.LogMethod, GitWizardLog.VerboseMode, GitWizardLog.SilentMode) = (m => { if (m is not null) { messages.Add(m); } }, false, false);
        GitWizardReport report;
        try
        {
            var options = new GitWizardReportOptions { NoMft = true, DiscoveryPurpose = DiscoveryPurpose.Rebuild, AllowRepositoryList = false };
            report = await GitWizardReport.GenerateReportAsync(configuration, options: options);
        }
        finally
        {
            (GitWizardLog.LogMethod, GitWizardLog.VerboseMode, GitWizardLog.SilentMode) = (origLog, origVerbose, origSilent);
        }

        await using (report)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(discovered.Paths, Does.Not.Contain(emptyResolved));
            Assert.That(discovered.Paths, Does.Contain(malformedResolved));
            Assert.That(report.Repositories, Does.Not.ContainKey(emptyResolved));
            Assert.That(messages, Has.None.Matches<string>(m =>
                m.Contains("Exception thrown trying to refresh", StringComparison.Ordinal) &&
                m.Contains(emptyResolved, StringComparison.OrdinalIgnoreCase)));
            Assert.That(report.Repositories, Does.ContainKey(malformedResolved));
            Assert.That(report.Repositories[malformedResolved].RefreshError,
                Is.Not.Null.And.Not.EqualTo(GitWizardRepository.NotAGitRepositoryError));
            Assert.That(messages, Has.Some.Matches<string>(m =>
                m.Contains("Exception thrown trying to refresh", StringComparison.Ordinal) &&
                m.Contains(malformedResolved, StringComparison.OrdinalIgnoreCase)));
        }
    }
}
