using System.Text.Json;
using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;
using static GitWizardTests.TestSupport.CliTestInvocation;

namespace GitWizardTests;

// --no-worktrees: linked worktrees are left alone, and what a stored report holds about them survives.
[TestFixture, NonParallelizable]
public class NoWorktreesCliTests
{
    LocalFilesSandbox? _sandbox;
    TempRepoFixture? _repository;
    string _worktree = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _sandbox = new LocalFilesSandbox();
        _repository = TempRepoFixture.CreateWithInitialCommit();
        _worktree = _repository.AddWorktree("linked");
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.SilentMode = true;
        _repository?.Dispose();
        _sandbox?.Dispose();
    }

    string Main => _repository!.Path;

    string OutputFile(string name) => Path.Combine(_sandbox!.Path, name);

    [Test]
    public async Task Report_WithoutTheFlag_ListsTheLinkedWorktree()
    {
        var saved = OutputFile("saved.json");

        var result = await RunCliInProcessAsync("--no-mft", "--paths", Main, "--json", "--save-path", saved);

        using var printed = JsonDocument.Parse(result.StandardOutput);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(WorktreePaths(Entry(printed, Main)), Is.EqualTo([_worktree]));
            Assert.That(await WorktreePathsInFileAsync(saved, Main), Is.EqualTo([_worktree]));
        }
    }

    [Test]
    public async Task Report_WithTheFlag_OmitsWorktreesFromOutputAndSavedReport()
    {
        var saved = OutputFile("saved.json");

        var result = await RunCliInProcessAsync(
            "--no-mft", "--no-worktrees", "--paths", Main, "--json", "--save-path", saved);

        using var printed = JsonDocument.Parse(result.StandardOutput);
        var entry = Entry(printed, Main);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.TryGetProperty("Worktrees", out _), Is.False);
            Assert.That(entry.GetProperty("CurrentBranch").GetString(), Is.Not.Empty);
            Assert.That(await WorktreePathsInFileAsync(saved, Main), Is.Empty);
            Assert.That(await WorktreePathsInFileAsync(GitWizardReport.GetCachedReportPath(), Main), Is.Empty,
                "a cache that never held worktrees gains none");
        }
    }

    [Test]
    public async Task Report_WithTheFlag_StillReportsAnExplicitlyListedWorktree()
    {
        var result = await RunCliInProcessAsync(
            "--no-mft", "--no-worktrees", "--paths", string.Join(",", Main, _worktree), "--json");

        using var printed = JsonDocument.Parse(result.StandardOutput);
        var linked = Entry(printed, _worktree);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(linked.GetProperty("IsWorktree").GetBoolean(), Is.True);
            Assert.That(linked.GetProperty("CurrentBranch").GetString(), Is.EqualTo("linked"));
            Assert.That(Entry(printed, Main).TryGetProperty("Worktrees", out _), Is.False);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Report_WithTheFlag_KeepsTheWorktreesStoredInTheCache(bool saveOverTheCache)
    {
        await RunCliInProcessAsync("--no-mft", "--paths", Main);
        _repository!.AddUntrackedFile("pending.txt");
        var cache = GitWizardReport.GetCachedReportPath();
        string[] arguments = ["--no-mft", "--no-worktrees", "--paths", Main, "--json"];

        var result = await RunCliInProcessAsync(saveOverTheCache ? [.. arguments, "--save-path", cache] : arguments);

        using var printed = JsonDocument.Parse(result.StandardOutput);
        using var cached = JsonDocument.Parse(await File.ReadAllTextAsync(cache));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Entry(printed, Main).TryGetProperty("Worktrees", out _), Is.False);
            Assert.That(WorktreePaths(Entry(cached, Main)), Is.EqualTo([_worktree]));
            Assert.That(Entry(cached, Main).GetProperty("HasPendingChanges").GetBoolean(), Is.True,
                "the rest of the cached entry is the fresh one");
        }
    }

    [Test]
    public async Task Merge_WithTheFlag_KeepsTheWorktreesStoredInTheTarget()
    {
        var target = OutputFile("merged.json");
        await RunCliInProcessAsync("--no-mft", "--merge", "--paths", Main, "--save-path", target);
        _repository!.AddUntrackedFile("pending.txt");

        var result = await RunCliInProcessAsync(
            "--no-mft", "--no-worktrees", "--merge", "--paths", Main, "--save-path", target);

        using var merged = JsonDocument.Parse(await File.ReadAllTextAsync(target));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(WorktreePaths(Entry(merged, Main)), Is.EqualTo([_worktree]));
            Assert.That(Entry(merged, Main).GetProperty("HasPendingChanges").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task Merge_WithTheFlag_IntoANewFileWritesNoWorktrees()
    {
        var target = OutputFile("merged.json");

        await RunCliInProcessAsync("--no-mft", "--no-worktrees", "--merge", "--paths", Main, "--save-path", target);

        Assert.That(await WorktreePathsInFileAsync(target, Main), Is.Empty);
    }

    [Test]
    public async Task Report_WithTheFlag_LeavesSubmoduleWorktreesAloneAndStored()
    {
        var submodule = _repository!.AddInitializedSubmodule("lib");
        using var submoduleWorktree = new TempDirectory("gw-wt-", create: false);
        using (var repository = new Repository(submodule))
        {
            repository.Worktrees.Add("nested", submoduleWorktree.Path, isLocked: false);
        }

        var before = await RunCliInProcessAsync("--no-mft", "--paths", Main, "--json");
        var flagged = await RunCliInProcessAsync("--no-mft", "--no-worktrees", "--paths", Main, "--json");

        using var printedBefore = JsonDocument.Parse(before.StandardOutput);
        using var printed = JsonDocument.Parse(flagged.StandardOutput);
        using var cached = JsonDocument.Parse(await File.ReadAllTextAsync(GitWizardReport.GetCachedReportPath()));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(WorktreePaths(Submodule(Entry(printedBefore, Main))), Is.EqualTo([submoduleWorktree.Path]));
            Assert.That(WorktreePaths(Submodule(Entry(printed, Main))), Is.Empty);
            Assert.That(WorktreePaths(Submodule(Entry(cached, Main))), Is.EqualTo([submoduleWorktree.Path]));
        }
    }

    static JsonElement Entry(JsonDocument report, string path) =>
        report.RootElement.GetProperty("Repositories").GetProperty(path);

    static JsonElement Submodule(JsonElement entry) =>
        entry.GetProperty("Submodules").EnumerateObject().Single().Value;

    static string[] WorktreePaths(JsonElement entry) =>
        entry.TryGetProperty("Worktrees", out var worktrees)
            ? [.. worktrees.EnumerateObject().Select(worktree => worktree.Name)]
            : [];

    static async Task<string[]> WorktreePathsInFileAsync(string file, string path)
    {
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(file));
        return WorktreePaths(Entry(report, path));
    }
}
