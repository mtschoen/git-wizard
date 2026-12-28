using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using static GitWizardTests.TestSupport.WatchEventDrain;

namespace GitWizardTests.Watch;

// Watch tests are split by concern because the combined fixture exceeds 500 lines.
// Covers RepositoryWatchService (membership admission, creation, and deletion tracking).
[TestFixture]
public class RepositoryWatchServiceMembershipTests
{
    [Test]
    public async Task DotGitCreatedUnderTempDirectory_ExcludedByDefault()
    {
        var repositoryPath = Path.Combine(TempDirectory.SystemTempPath, "gw-membership", "repo");
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource(
                [ new VolumeChangeBatch(WatchPath.Parse(repositoryPath).Volume!,
                [
                    new VolumeChangeEntry(Path.Combine(repositoryPath, ".git"), VolumeEntryKind.Created)
                    ]) ]),
            trackedRoots: [],
            searchRoots: [Path.GetPathRoot(repositoryPath)!],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Is.Empty);
    }

    [Test]
    public async Task DotGitCreatedUnderTempDirectory_EmittedWhenIncludeTempDirectories()
    {
        var repositoryPath = Path.Combine(TempDirectory.SystemTempPath, "gw-membership", "repo");
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource(
                [ new VolumeChangeBatch(WatchPath.Parse(repositoryPath).Volume!,
                [
                    new VolumeChangeEntry(Path.Combine(repositoryPath, ".git"), VolumeEntryKind.Created)
                    ]) ]),
            trackedRoots: [],
            searchRoots: [Path.GetPathRoot(repositoryPath)!],
            debounce: TimeSpan.FromMilliseconds(10),
            includeTempDirectories: true);

        var events = await DrainAsync(svc);

        Assert.That(events, Is.EqualTo([
                new RepositoryChangeEvent(repositoryPath, RepositoryChangeKind.Created),
            ]));
    }

    [Test]
    public async Task TrackedTempDirectory_ExcludedByDefault_OnModificationAndGitRecreation()
    {
        var trackedTempRepo = Path.Combine(TempDirectory.SystemTempPath, "gw-membership", "repo");
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource(
                [
                    new VolumeChangeBatch(WatchPath.Parse(trackedTempRepo).Volume!,
                        [
                            new VolumeChangeEntry(Path.Combine(trackedTempRepo, "file.txt"), VolumeEntryKind.Modified),
                            new VolumeChangeEntry(Path.Combine(trackedTempRepo, ".git"), VolumeEntryKind.Created),
                        ])
                ]),
            trackedRoots: [trackedTempRepo],
            searchRoots: [Path.GetPathRoot(trackedTempRepo)!],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Is.Empty);
    }

    [Test]
    public async Task IgnoredPath_ExcludedEvenWhenIncludeTempDirectoriesTrue()
    {
        var ignoredTempSubtree = Path.Combine(TempDirectory.SystemTempPath, "gw-membership", "ignored");
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource(
                [
                    new VolumeChangeBatch(WatchPath.Parse(ignoredTempSubtree).Volume!,
                        [
                            new VolumeChangeEntry(Path.Combine(ignoredTempSubtree, "repo", ".git"), VolumeEntryKind.Created),
                        ])
                ]),
            trackedRoots: [],
            searchRoots: [Path.GetPathRoot(ignoredTempSubtree)!],
            debounce: TimeSpan.FromMilliseconds(10),
            includeTempDirectories: true,
            ignoredPaths: [ignoredTempSubtree]);

        var events = await DrainAsync(svc);

        Assert.That(events, Is.Empty);
    }

    [Test]
    [Platform("Win")]
    [Category("OsSpecific")]
    public async Task LiveBatches_SkipUnsupportedWindowsRepositories()
    {
        const string root = @"X:\tree";
        const string insideSpace = root + @"\container \repo";
        var source = new ScriptedVolumeChangeSource(
        [
            new VolumeChangeBatch("X", [
                new VolumeChangeEntry(root + @"\work.\repo\.git", VolumeEntryKind.Created),
                new VolumeChangeEntry(root + @"\direct.\.git", VolumeEntryKind.Created),
                new VolumeChangeEntry(root + @"\leaf \.git", VolumeEntryKind.Created),
                new VolumeChangeEntry(root + @"\work.\arrived", VolumeEntryKind.MovedIn),
                new VolumeChangeEntry(root + @"\work.\bare\HEAD", VolumeEntryKind.Created),
                new VolumeChangeEntry(root + @"\arrived ", VolumeEntryKind.MovedIn),
                new VolumeChangeEntry(insideSpace, VolumeEntryKind.MovedIn)
            ])
        ]);
        var probed = new List<string>();
        var service = new RepositoryWatchService(source, [], [root], debounce: TimeSpan.Zero)
        {
            CandidateExists = (path, _) =>
            {
                probed.Add(path);
                return true;
            }
        };

        var events = await DrainAsync(service);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probed, Is.EqualTo([insideSpace]));
            Assert.That(events, Is.EqualTo([new RepositoryChangeEvent(insideSpace, RepositoryChangeKind.Created)]));
        }
    }

    [Test]
    public async Task LiveDiscoveredRepository_SubsequentEdit_EmitsChanged()
    {
        var batches = new[]
        {
                new VolumeChangeBatch("C", [
                    new VolumeChangeEntry(@"C:\repo\newrepo\.git", VolumeEntryKind.Created)
                ]),
                new VolumeChangeBatch("C", [
                    new VolumeChangeEntry(@"C:\repo\newrepo\a.txt", VolumeEntryKind.Modified)
                ]),
            };
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource(batches),
            trackedRoots: [],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Does.Contain(
            new RepositoryChangeEvent(@"C:\repo\newrepo", RepositoryChangeKind.Created)));
        Assert.That(events, Does.Contain(
            new RepositoryChangeEvent(@"C:\repo\newrepo", RepositoryChangeKind.Changed)));
    }

    [Test]
    public async Task BareRepositoryCreatedInPlace_EmitsCreatedAndTracksLaterChanges()
    {
        using var temporaryRoot = new TempDirectory("watch-bare-create-");
        var searchRoot = temporaryRoot.Path;
        var repositoryPath = Path.Combine(searchRoot, "bare");
        Directory.CreateDirectory(Path.Combine(repositoryPath, "objects"));
        Directory.CreateDirectory(Path.Combine(repositoryPath, "refs"));
        await File.WriteAllTextAsync(Path.Combine(repositoryPath, "HEAD"), "ref: refs/heads/main");
        var volume = WatchPath.Parse(repositoryPath).Volume!;
        var batches = new[]
        {
            (Batch: new VolumeChangeBatch(volume, [
                new VolumeChangeEntry(Path.Combine(repositoryPath, "HEAD"), VolumeEntryKind.Created),
                new VolumeChangeEntry(Path.Combine(repositoryPath, "objects"), VolumeEntryKind.Created),
                new VolumeChangeEntry(Path.Combine(repositoryPath, "refs"), VolumeEntryKind.Created)
            ]), EventCount: 1),
            (Batch: new VolumeChangeBatch(volume, [
                new VolumeChangeEntry(Path.Combine(repositoryPath, "config"), VolumeEntryKind.Modified)
            ]), EventCount: 1)
        };
        var clock = new TimerSignalingClock();
        var source = new PacedVolumeChangeSource();
        var service = new RepositoryWatchService(
            source,
            trackedRoots: [],
            searchRoots: [searchRoot],
            debounce: TimeSpan.FromMilliseconds(10))
        {
            DebounceClock = clock
        };

        var token = TestContext.CurrentContext.CancellationToken;
        var events = await source.DeliverEachInItsOwnWindowAsync(
            clock, service.RunAsync(token), batches, token);

        Assert.That(events, Is.EqualTo([
            new RepositoryChangeEvent(repositoryPath, RepositoryChangeKind.Created),
            new RepositoryChangeEvent(repositoryPath, RepositoryChangeKind.Changed)
        ]));
    }

    [Test]
    public async Task OrdinaryCreatedEntries_QueueNoRepositoryProbes()
    {
        var batches = new[]
        {
            new VolumeChangeBatch("C", [
                new VolumeChangeEntry(@"C:\repo\plain\readme.txt", VolumeEntryKind.Created),
                new VolumeChangeEntry(@"C:\repo\plain\src", VolumeEntryKind.Created),
                new VolumeChangeEntry(@"C:\repo\plain\image.png", VolumeEntryKind.Created)
            ])
        };
        var probeCount = 0;
        var service = new RepositoryWatchService(
            new ScriptedVolumeChangeSource(batches),
            trackedRoots: [],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.Zero)
        {
            CandidateExists = (_, _) =>
            {
                probeCount++;
                return false;
            }
        };

        var events = await DrainAsync(service);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(events, Is.Empty);
            Assert.That(probeCount, Is.Zero);
        }
    }

    [Test]
    public async Task TrackedRootDeletedThenRecreated_EmitsDeletedThenCreatedAgain()
    {
        var batches = new[]
        {
                new VolumeChangeBatch("C", [
                    new VolumeChangeEntry(@"C:\repo\gone\.git", VolumeEntryKind.Deleted)
                ]),
                new VolumeChangeBatch("C", [
                    new VolumeChangeEntry(@"C:\repo\gone\.git", VolumeEntryKind.Created)
                ]),
                new VolumeChangeBatch("C", [
                    new VolumeChangeEntry(@"C:\repo\gone\a.txt", VolumeEntryKind.Modified)
                ]),
            };
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource(batches),
            trackedRoots: [@"C:\repo\gone"],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Is.EqualTo([
                new RepositoryChangeEvent(@"C:\repo\gone", RepositoryChangeKind.Deleted),
                new RepositoryChangeEvent(@"C:\repo\gone", RepositoryChangeKind.Created),
                new RepositoryChangeEvent(@"C:\repo\gone", RepositoryChangeKind.Changed),
            ]));
    }

    [Test]
    public async Task TrackedRootDeletedThenRecreatedInSameBatch_EmitsDeletedThenCreatedAndRemainsTracked()
    {
        var batches = new[]
        {
                new VolumeChangeBatch("C", [
                    new VolumeChangeEntry(@"C:\repo\lifecycle\.git", VolumeEntryKind.Deleted),
                    new VolumeChangeEntry(@"C:\repo\lifecycle\.git", VolumeEntryKind.Created),
                ]),
                new VolumeChangeBatch("C", [
                    new VolumeChangeEntry(@"C:\repo\lifecycle\file.txt", VolumeEntryKind.Modified)
                ]),
            };
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource(batches),
            trackedRoots: [@"C:\repo\lifecycle"],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Is.EqualTo([
                new RepositoryChangeEvent(@"C:\repo\lifecycle", RepositoryChangeKind.Deleted),
                new RepositoryChangeEvent(@"C:\repo\lifecycle", RepositoryChangeKind.Created),
                new RepositoryChangeEvent(@"C:\repo\lifecycle", RepositoryChangeKind.Changed),
            ]));
    }

    [Test]
    public async Task TrackedRootDeletedThenRecreatedAndModifiedInSameBatch_EmitsInOrder()
    {
        var batch = new VolumeChangeBatch("C", [
                new VolumeChangeEntry(@"C:\repo\lifecycle\.git", VolumeEntryKind.Deleted),
                new VolumeChangeEntry(@"C:\repo\lifecycle\.git", VolumeEntryKind.Created),
                new VolumeChangeEntry(@"C:\repo\lifecycle\file.txt", VolumeEntryKind.Modified),
            ]);
        var svc = new RepositoryWatchService(
            new ScriptedVolumeChangeSource([batch]),
            trackedRoots: [@"C:\repo\lifecycle"],
            searchRoots: [@"C:\repo"],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(svc);

        Assert.That(events, Is.EqualTo([
                new RepositoryChangeEvent(@"C:\repo\lifecycle", RepositoryChangeKind.Deleted),
                new RepositoryChangeEvent(@"C:\repo\lifecycle", RepositoryChangeKind.Created),
                new RepositoryChangeEvent(@"C:\repo\lifecycle", RepositoryChangeKind.Changed),
            ]));
    }

    [Test]
    public async Task MovedInAfterCreatedAndDeletedInSameBatch_EmitsCreatedDeletedCreated()
    {
        using var temporaryRoot = new TempDirectory("watch-recreate-");
        var searchRoot = temporaryRoot.Path;
        var repoPath = Path.Combine(searchRoot, "repo");
        var gitPath = Path.Combine(repoPath, ".git");
        Directory.CreateDirectory(gitPath);
        var volume = WatchPath.Parse(repoPath).Volume!;
        var batch = new VolumeChangeBatch(volume, [
                new VolumeChangeEntry(gitPath, VolumeEntryKind.Created),
                new VolumeChangeEntry(repoPath, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(repoPath, VolumeEntryKind.MovedIn),
            ]);
        var service = new RepositoryWatchService(
            new ScriptedVolumeChangeSource([batch]),
            trackedRoots: [],
            searchRoots: [searchRoot],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(service);

        Assert.That(events, Is.EqualTo([
                new RepositoryChangeEvent(repoPath, RepositoryChangeKind.Created),
                new RepositoryChangeEvent(repoPath, RepositoryChangeKind.Deleted),
                new RepositoryChangeEvent(repoPath, RepositoryChangeKind.Created),
            ]));
    }

    [Test]
    public async Task MovedInAfterCreatedAndDeleted_EmitsChangedOnSubsequentBatch()
    {
        using var temporaryRoot = new TempDirectory("watch-recreate-changed-");
        var searchRoot = temporaryRoot.Path;
        var repoPath = Path.Combine(searchRoot, "repo");
        var gitPath = Path.Combine(repoPath, ".git");
        Directory.CreateDirectory(gitPath);
        var volume = WatchPath.Parse(repoPath).Volume!;
        var batches = new[]
        {
                (Batch: new VolumeChangeBatch(volume, [
                    new VolumeChangeEntry(gitPath, VolumeEntryKind.Created),
                    new VolumeChangeEntry(repoPath, VolumeEntryKind.Deleted),
                    new VolumeChangeEntry(repoPath, VolumeEntryKind.MovedIn),
                ]), EventCount: 3),
                (Batch: new VolumeChangeBatch(volume, [
                    new VolumeChangeEntry(Path.Combine(repoPath, "file.txt"), VolumeEntryKind.Modified),
                ]), EventCount: 1),
            };
        var clock = new TimerSignalingClock();
        var source = new PacedVolumeChangeSource();
        var service = new RepositoryWatchService(
            source,
            trackedRoots: [],
            searchRoots: [searchRoot],
            debounce: TimeSpan.FromMilliseconds(10))
        {
            DebounceClock = clock
        };

        var token = TestContext.CurrentContext.CancellationToken;
        var events = await source.DeliverEachInItsOwnWindowAsync(
            clock, service.RunAsync(token), batches, token);

        Assert.That(events, Is.EqualTo([
                new RepositoryChangeEvent(repoPath, RepositoryChangeKind.Created),
                new RepositoryChangeEvent(repoPath, RepositoryChangeKind.Deleted),
                new RepositoryChangeEvent(repoPath, RepositoryChangeKind.Created),
                new RepositoryChangeEvent(repoPath, RepositoryChangeKind.Changed),
            ]));
    }

    [Test]
    [Category("OsSpecific")]
    public async Task WindowsCaseRenameAfterCreatedInSameBatch_EmitsCreatedDeletedCreated()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("Case-only Windows rename test is Windows-only.");
        }

        using var temporaryRoot = new TempDirectory("watch-case-rename-create-");
        var searchRoot = temporaryRoot.Path;
        var lowerPath = Path.Combine(searchRoot, "repo");
        var upperPath = Path.Combine(searchRoot, "Repo");
        var gitPath = Path.Combine(upperPath, ".git");
        Directory.CreateDirectory(gitPath);
        var volume = WatchPath.Parse(upperPath).Volume!;
        var batch = new VolumeChangeBatch(volume, [
                new VolumeChangeEntry(Path.Combine(lowerPath, ".git"), VolumeEntryKind.Created),
                new VolumeChangeEntry(lowerPath, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(upperPath, VolumeEntryKind.MovedIn),
            ]);
        var service = new RepositoryWatchService(
            new ScriptedVolumeChangeSource([batch]),
            trackedRoots: [],
            searchRoots: [searchRoot],
            debounce: TimeSpan.FromMilliseconds(10));

        var events = await DrainAsync(service);

        Assert.That(events, Is.EqualTo([
                new RepositoryChangeEvent(lowerPath, RepositoryChangeKind.Created),
                new RepositoryChangeEvent(lowerPath, RepositoryChangeKind.Deleted),
                new RepositoryChangeEvent(upperPath, RepositoryChangeKind.Created),
            ]));
    }

    public enum HiddenArrivalKind
    {
        CreatedGitMarker = 0,
        MovedInUntracked = 1,
        ReplacedTrackedInSameWindow = 2,
        ReplacedRetainedOutsideSearchRoots = 3
    }

    public sealed record HiddenAdmissionCase(
        string Name,
        HiddenArrivalKind Arrival,
        string RelativeRepository,
        bool SkipHiddenDirectories,
        RepositoryChangeKind[] ExpectedKinds)
    {
        public string? HiddenAttributeDirectory { get; init; }
        public override string ToString() => Name;
    }

    static IEnumerable<HiddenAdmissionCase> HiddenAdmissionCases()
    {
        yield return new("dot-prefixed Created skipped", HiddenArrivalKind.CreatedGitMarker, ".cache/repo", true, []);
        yield return new("dot-prefixed Created kept when skip off", HiddenArrivalKind.CreatedGitMarker, ".cache/repo", false, [RepositoryChangeKind.Created]);
        yield return new("dot-prefixed MovedIn skipped", HiddenArrivalKind.MovedInUntracked, ".cache/repo", true, []);
        yield return new("dot-prefixed MovedIn kept when skip off", HiddenArrivalKind.MovedInUntracked, ".cache/repo", false, [RepositoryChangeKind.Created]);
        yield return new("dot-prefixed same-window replacement skipped", HiddenArrivalKind.ReplacedTrackedInSameWindow, ".cache/repo", true, [RepositoryChangeKind.Deleted]);
        yield return new("dot-prefixed same-window replacement kept when skip off", HiddenArrivalKind.ReplacedTrackedInSameWindow, ".cache/repo", false, [RepositoryChangeKind.Deleted, RepositoryChangeKind.Created]);
        yield return new("visible same-window replacement re-adds when skip on", HiddenArrivalKind.ReplacedTrackedInSameWindow, "visible/repo", true, [RepositoryChangeKind.Deleted, RepositoryChangeKind.Created]);
        yield return new("retained root outside search roots same-window replacement re-adds", HiddenArrivalKind.ReplacedRetainedOutsideSearchRoots, ".cache/repo", true, [RepositoryChangeKind.Deleted, RepositoryChangeKind.Created]);
        yield return new("Windows Hidden-attribute Created skipped", HiddenArrivalKind.CreatedGitMarker, "plain/repo", true, []) { HiddenAttributeDirectory = "plain" };
        yield return new("Windows Hidden-attribute Created kept when skip off", HiddenArrivalKind.CreatedGitMarker, "plain/repo", false, [RepositoryChangeKind.Created]) { HiddenAttributeDirectory = "plain" };
        yield return new("Windows Hidden-attribute MovedIn skipped", HiddenArrivalKind.MovedInUntracked, "plain/repo", true, []) { HiddenAttributeDirectory = "plain" };
        yield return new("Windows Hidden-attribute MovedIn kept when skip off", HiddenArrivalKind.MovedInUntracked, "plain/repo", false, [RepositoryChangeKind.Created]) { HiddenAttributeDirectory = "plain" };
        yield return new("Windows Hidden-attribute same-window replacement skipped", HiddenArrivalKind.ReplacedTrackedInSameWindow, "repo", true, [RepositoryChangeKind.Deleted]) { HiddenAttributeDirectory = "repo" };
        yield return new("Windows Hidden-attribute same-window replacement kept when skip off", HiddenArrivalKind.ReplacedTrackedInSameWindow, "repo", false, [RepositoryChangeKind.Deleted, RepositoryChangeKind.Created]) { HiddenAttributeDirectory = "repo" };
    }

    [TestCaseSource(nameof(HiddenAdmissionCases))]
    [Category("OsSpecific")]
    public async Task HiddenDirectoryAdmission_FollowsTheStartupSkipHiddenSetting(HiddenAdmissionCase testCase)
    {
        if (testCase.HiddenAttributeDirectory is not null && !OperatingSystem.IsWindows())
        {
            Assert.Ignore("The Hidden file attribute exists only on Windows.");
        }

        using var scratch = new TempDirectory("gw-watch-hidden-");
        var repositoryPath = Path.Combine(scratch.Path, testCase.RelativeRepository.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));
        if (testCase.HiddenAttributeDirectory is { } hiddenDirectory)
        {
            var directory = Path.Combine(scratch.Path, hiddenDirectory.Replace('/', Path.DirectorySeparatorChar));
            File.SetAttributes(directory, File.GetAttributes(directory) | FileAttributes.Hidden);
        }

        var configuration = new GitWizardConfiguration
        {
            IncludeTempDirectories = testCase.Arrival == HiddenArrivalKind.ReplacedRetainedOutsideSearchRoots,
            SkipHiddenDirectories = testCase.SkipHiddenDirectories
        };
        configuration.SearchPaths.Add(testCase.Arrival == HiddenArrivalKind.ReplacedRetainedOutsideSearchRoots
            ? Path.Combine(scratch.Path, "unclaimed-search-root")
            : scratch.Path);
        var retainedRoots = testCase.Arrival is HiddenArrivalKind.ReplacedTrackedInSameWindow or HiddenArrivalKind.ReplacedRetainedOutsideSearchRoots
            ? new[] { repositoryPath }
            : [];
        var entries = testCase.Arrival switch
        {
            HiddenArrivalKind.CreatedGitMarker => new[] { new VolumeChangeEntry(Path.Combine(repositoryPath, ".git"), VolumeEntryKind.Created) },
            HiddenArrivalKind.MovedInUntracked => [new VolumeChangeEntry(repositoryPath, VolumeEntryKind.MovedIn)],
            _ =>
            [
                new VolumeChangeEntry(repositoryPath, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(repositoryPath, VolumeEntryKind.MovedIn),
            ]
        };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, retainedRoots);
        var source = new ScriptedVolumeChangeSource([new VolumeChangeBatch(WatchPath.Parse(repositoryPath).Volume!, entries)]);
        await using var startup = await FakeLiveStartup.FromSourceArmedAsync(source, request, CancellationToken.None);
        var service = new RepositoryWatchService(startup, debounce: TimeSpan.Zero);

        var events = await DrainAsync(service);

        var expected = testCase.ExpectedKinds
            .Select(kind => new RepositoryChangeEvent(repositoryPath, kind))
            .ToArray();
        Assert.That(events, Is.EqualTo(expected));
    }
}
