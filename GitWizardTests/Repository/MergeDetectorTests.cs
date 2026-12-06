using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// Each <see cref="MergeDetector"/> tier against real repositories built with the git CLI.
/// </summary>
[TestFixture]
public class MergeDetectorTests
{
    static string? Detect(GitScenarioRepo scenario, string branch, string baseBranch = "main")
    {
        using var repository = new Repository(scenario.Path);
        return MergeDetector.Detect(repository, repository.Branches[branch].Tip, repository.Branches[baseBranch].Tip);
    }

    static string? DetectCheap(GitScenarioRepo scenario, string branch, string baseBranch = "main")
    {
        using var repository = new Repository(scenario.Path);
        return MergeDetector.DetectCheap(repository, repository.Branches[branch].Tip, repository.Branches[baseBranch].Tip);
    }

    [Test]
    public void FastForwardMergedBranch_IsAncestor()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("feature");
        scenario.Commit("feature.txt", "feature", "feature");
        scenario.Checkout("main");
        scenario.Git("merge", "-q", "--ff-only", "feature");

        Assert.That(Detect(scenario, "feature"), Is.EqualTo(MergedBy.Ancestor));
    }

    [TestCase("rebased", MergedBy.PatchId)]
    [TestCase("pr439-merge-only-unmerged-resolution", null)]
    [TestCase("pr439-merge-plus-cherry-picked-commit", null)]
    public void RebaseMergedBranch_IsPatchId(string mode, string? expected)
    {
        using var scenario = GitScenarioRepo.Create();
        if (mode == "rebased")
        {
            scenario.NewBranch("feature");
            scenario.Commit("a.txt", "a", "a");
            scenario.Commit("b.txt", "b", "b");
            scenario.Checkout("main");
            scenario.Commit("unrelated.txt", "unrelated", "unrelated");
            scenario.Git("cherry-pick", "main..feature");
        }
        else
        {
            scenario.Commit("main-side.txt", "main side", "advance main");
            scenario.Git("checkout", "-q", "-b", "feature", "HEAD~1");
            scenario.Git("merge", "-q", "--no-ff", "--no-commit", "main");
            scenario.Write("resolution.txt", "unmerged work in merge commit");
            scenario.Git("add", "resolution.txt");
            scenario.Git("commit", "-q", "-m", "merge main with extra work");
            if (mode == "pr439-merge-plus-cherry-picked-commit")
            {
                scenario.Commit("picked.txt", "picked", "picked commit");
                var pickedSha = scenario.Sha("feature");
                scenario.Checkout("main");
                scenario.Git("cherry-pick", pickedSha);
            }
            else
            {
                scenario.Checkout("main");
            }
        }

        Assert.That(Detect(scenario, "feature"), Is.EqualTo(expected));
    }

    [Test]
    public void SquashMergedBranch_WithLaterBaseCommits_IsSquash()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("feature");
        scenario.Commit("a.txt", "a", "a");
        scenario.Commit("b.txt", "b", "b");
        scenario.Checkout("main");
        scenario.SquashMerge("feature");
        scenario.Commit("later.txt", "later", "later unrelated");
        scenario.Commit("base.txt", "base edited later", "later edit");

        Assert.That(Detect(scenario, "feature"), Is.EqualTo(MergedBy.Squash));
    }

    [Test]
    public void SquashCommitEditedDuringMerge_IsContent()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("feature");
        scenario.Commit("a.txt", "a", "a");
        scenario.Commit("b.txt", "b", "b");
        scenario.Checkout("main");
        scenario.Git("merge", "-q", "--squash", "feature");
        scenario.Write("extra.txt", "reviewer fixup folded into the merge");
        scenario.Git("add", "extra.txt");
        scenario.Git("commit", "-q", "-m", "squash feature with fixup");

        Assert.That(Detect(scenario, "feature"), Is.EqualTo(MergedBy.Content));
    }

    [Test]
    public void SquashMergedBranch_WhenBaseEditedNearbyBeforeSquash_IsMerged()
    {
        using var scenario = GitScenarioRepo.Create();
        var lines = Enumerable.Range(1, 40).Select(number => $"line {number}").ToArray();
        scenario.Commit("shared.txt", string.Join("\n", lines) + "\n", "shared file");
        scenario.NewBranch("feature");
        lines[19] = "line 20 changed by feature";
        scenario.Commit("shared.txt", string.Join("\n", lines) + "\n", "feature edit");
        scenario.Checkout("main");
        var mainLines = Enumerable.Range(1, 40).Select(number => $"line {number}").ToArray();
        mainLines[21] = "line 22 changed on main";
        scenario.Commit("shared.txt", string.Join("\n", mainLines) + "\n", "main edit two lines from the feature edit");
        scenario.SquashMerge("feature");
        mainLines[19] = "line 20 changed by feature";
        mainLines[29] = "line 30 changed later";
        scenario.Commit("shared.txt", string.Join("\n", mainLines) + "\n", "later edit");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Detect(scenario, "feature"), Is.EqualTo(MergedBy.Content));
            Assert.That(DetectCheap(scenario, "feature"), Is.EqualTo(MergedBy.Content));
        }
    }

    [Test]
    public void SquashCommitEditedDuringMerge_IsContentInBothDetectors()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("feature");
        scenario.Commit("a.txt", "a", "a");
        scenario.Checkout("main");
        scenario.Git("merge", "-q", "--squash", "feature");
        scenario.Write("extra.txt", "reviewer fixup folded into the merge");
        scenario.Git("add", "extra.txt");
        scenario.Git("commit", "-q", "-m", "squash feature with fixup");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Detect(scenario, "feature"), Is.EqualTo(MergedBy.Content));
            Assert.That(DetectCheap(scenario, "feature"), Is.EqualTo(MergedBy.Content));
        }
    }

    [Test]
    public void SquashMergedBranchWhoseFileWasLaterRewrittenOnBase_IsSquash()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("feature");
        scenario.Commit("a.txt", "a", "a");
        scenario.Commit("b.txt", "b", "b");
        scenario.Checkout("main");
        scenario.SquashMerge("feature");
        scenario.Commit("a.txt", "a rewritten after landing", "rewrite a");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Detect(scenario, "feature"), Is.EqualTo(MergedBy.Squash));
            Assert.That(DetectCheap(scenario, "feature"), Is.Null);
        }
    }

    [Test]
    public void RebaseMergedBranchWhoseFileWasLaterRewrittenOnBase_IsPatchId()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("feature");
        scenario.Commit("a.txt", "a", "a");
        scenario.Checkout("main");
        scenario.Commit("unrelated.txt", "unrelated", "unrelated");
        scenario.Git("cherry-pick", "main..feature");
        scenario.Commit("a.txt", "a rewritten after landing", "rewrite a");

        Assert.That(Detect(scenario, "feature"), Is.EqualTo(MergedBy.PatchId));
    }

    [Test]
    public void ConflictingLegacyEncodedEdits_AreNullInBothDetectors()
    {
        using var scenario = GitScenarioRepo.Create();
        var lines = new[] { "one", "two", "three", "four", "five", "six", "seven" };
        CommitBytes(scenario, lines, 1, [0x63, 0x61, 0x66, 0xE9], "shared");
        scenario.NewBranch("feature");
        CommitBytes(scenario, lines, 1, [0x63, 0x61, 0x66, 0xE8], "feature edit");
        scenario.Checkout("main");
        CommitBytes(scenario, lines, 1, [0x63, 0x61, 0x66, 0xEA], "main edit of the same line", changedLast: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Detect(scenario, "feature"), Is.Null);
            Assert.That(DetectCheap(scenario, "feature"), Is.Null);
        }
    }

    // Writes shared.txt as raw bytes (Windows-1252 text is not valid UTF-8) with one line replaced.
    static void CommitBytes(GitScenarioRepo scenario, string[] lines, int index, byte[] replacement, string message, bool changedLast = false)
    {
        var content = new List<byte>();
        for (var i = 0; i < lines.Length; i++)
        {
            content.AddRange(i == index ? replacement : System.Text.Encoding.ASCII.GetBytes(changedLast && i == lines.Length - 1 ? "SEVEN" : lines[i]));
            content.Add((byte)'\n');
        }

        File.WriteAllBytes(Path.Combine(scenario.Path, "shared.txt"), content.ToArray());
        scenario.Git("add", "shared.txt");
        scenario.Git("commit", "-q", "-m", message);
    }

    [Test]
    public void ConflictingUnmergedBranch_IsNullInBothDetectors()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Commit("shared.txt", "one\ntwo\nthree\n", "shared");
        scenario.NewBranch("feature");
        scenario.Commit("shared.txt", "one\nfeature\nthree\n", "feature edit");
        scenario.Checkout("main");
        scenario.Commit("shared.txt", "one\nmain\nthree\n", "main edit of the same line");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Detect(scenario, "feature"), Is.Null);
            Assert.That(DetectCheap(scenario, "feature"), Is.Null);
        }
    }

    [Test]
    public void MergeCheck_LeavesWorkingTreeIndexAndRefsUntouched()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Commit("shared.txt", "one\ntwo\nthree\nfour\nfive\nsix\nseven\n", "shared");
        scenario.NewBranch("feature");
        scenario.Commit("shared.txt", "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n", "feature edit");
        scenario.Commit("extra.txt", "extra", "feature second commit");
        scenario.Checkout("main");
        scenario.SquashMerge("feature");
        scenario.Commit("shared.txt", "ONE\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n", "later edit");
        scenario.Write("uncommitted.txt", "dirty");
        var indexPath = Path.Combine(scenario.Path, ".git", "index");
        var indexBefore = File.ReadAllBytes(indexPath);
        var refsBefore = scenario.RefTargets("refs/");
        var headBefore = File.ReadAllText(Path.Combine(scenario.Path, ".git", "HEAD"));
        var workingFileBefore = File.ReadAllText(Path.Combine(scenario.Path, "shared.txt"));

        var cheap = DetectCheap(scenario, "feature");
        var full = Detect(scenario, "feature");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cheap, Is.EqualTo(MergedBy.Content));
            Assert.That(full, Is.EqualTo(MergedBy.Squash));
            Assert.That(File.ReadAllBytes(indexPath), Is.EqualTo(indexBefore));
            Assert.That(scenario.RefTargets("refs/"), Is.EqualTo(refsBefore));
            Assert.That(File.ReadAllText(Path.Combine(scenario.Path, ".git", "HEAD")), Is.EqualTo(headBefore));
            Assert.That(File.ReadAllText(Path.Combine(scenario.Path, "shared.txt")), Is.EqualTo(workingFileBefore));
            Assert.That(File.Exists(Path.Combine(scenario.Path, "uncommitted.txt")), Is.True);
        }
    }

    [Test]
    public void AddedFileIdenticalOnBase_IsContent()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("feature");
        scenario.Commit("added.txt", "added", "add");
        scenario.Checkout("main");
        scenario.Commit("added.txt", "added", "same add");
        scenario.Commit("other.txt", "other", "other");

        Assert.That(DetectCheap(scenario, "feature"), Is.EqualTo(MergedBy.Content));
    }

    [Test]
    public void FileDeletedByBranchAndEditedOnBase_IsNull()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Commit("doomed.txt", "one\ntwo\nthree\n", "doomed");
        scenario.NewBranch("feature");
        scenario.Git("rm", "-q", "doomed.txt");
        scenario.Git("commit", "-q", "-m", "delete");
        scenario.Checkout("main");
        scenario.Commit("doomed.txt", "one\nTWO\nthree\n", "edit");

        Assert.That(DetectCheap(scenario, "feature"), Is.Null);
    }

    [Test]
    public void BranchRenameWhoseTargetWasLaterEditedOnBase_IsNull()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Commit("old.txt", "one\ntwo\nthree\nfour\n", "old");
        scenario.NewBranch("feature");
        scenario.Git("mv", "old.txt", "new.txt");
        scenario.Git("commit", "-q", "-m", "rename");
        scenario.Checkout("main");
        scenario.Git("mv", "old.txt", "new.txt");
        scenario.Git("commit", "-q", "-m", "same rename");
        scenario.Commit("new.txt", "one\ntwo\nthree\nFOUR\n", "edit after rename");

        Assert.That(DetectCheap(scenario, "feature"), Is.Null);
    }

    [Test]
    public void BranchEditWithModeChangeOnlyOnBase_IsNull()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Commit("tool.sh", "one\ntwo\nthree\n", "tool");
        scenario.NewBranch("feature");
        scenario.Commit("tool.sh", "ONE\ntwo\nthree\n", "edit");
        scenario.Checkout("main");
        scenario.Commit("tool.sh", "ONE\ntwo\nthree\n", "same edit");
        scenario.Git("update-index", "--chmod=+x", "tool.sh");
        scenario.Git("commit", "-q", "-m", "make executable");

        Assert.That(DetectCheap(scenario, "feature"), Is.Null);
    }

    [Test]
    public void BinaryFileChangedOnBothSides_IsNull()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Commit("blob.bin", "head\0one\0tail", "binary");
        scenario.NewBranch("feature");
        scenario.Commit("blob.bin", "head\0two\0tail", "edit");
        scenario.Checkout("main");
        scenario.Commit("blob.bin", "head\0two\0tail!", "same edit plus more");

        Assert.That(DetectCheap(scenario, "feature"), Is.Null);
    }

    [Test]
    public void AdjacentBaseEditAfterSquash_IsNull()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Commit("shared.txt", "one\ntwo\nthree\nfour\nfive\n", "shared");
        scenario.NewBranch("feature");
        scenario.Commit("shared.txt", "one\nTWO\nthree\nfour\nfive\n", "edit");
        scenario.Checkout("main");
        scenario.Commit("shared.txt", "one\nTWO\nTHREE\nfour\nfive\n", "edit touching the branch hunk");

        Assert.That(DetectCheap(scenario, "feature"), Is.Null);
    }

    [TestCase(Mode.SymbolicLink, null, false, null, TestName = "DivergentSymlinkTargets_AreNotContentMerged")]
    [TestCase(Mode.NonExecutableFile, "base", false, null, TestName = "BaseTreeWithUnsetMergeAttribute_IsNotContentMerged")]
    [TestCase(Mode.NonExecutableFile, "index", false, null, TestName = "IndexWithUnsetMergeAttribute_IsNotContentMerged")]
    [TestCase(Mode.NonExecutableFile, "info", false, null, TestName = "InfoWithUnsetMergeAttribute_IsNotContentMerged")]
    [TestCase(Mode.NonExecutableFile, "includeIf", false, null, TestName = "ConditionalConfigWithUnsetMergeAttribute_IsNotContentMerged")]
    [TestCase(Mode.SymbolicLink, null, true, MergedBy.Content, TestName = "IdenticalSymlinkTargets_AreContentMerged")]
    [TestCase(Mode.NonExecutableFile, "base", true, MergedBy.Content, TestName = "IdenticalFilesWithUnsetMergeAttribute_AreContentMerged")]
    [TestCase(Mode.NonExecutableFile, "includeIf", true, MergedBy.Content, TestName = "IdenticalFilesWithConditionalConfig_AreContentMerged")]
    public void ContentCheck_RespectsNonTextEntries(Mode mode, string? attributeSource, bool exact, string? expected)
    {
        using var directory = new TempDirectory("gw-merge-mode-");
        Repository.Init(directory.Path);
        using var repository = new Repository(directory.Path);
        var unsetMerge = "shared.txt -merge\n";
        if (attributeSource == "index")
        {
            var attributesPath = Path.Combine(directory.Path, ".gitattributes");
            File.WriteAllText(attributesPath, unsetMerge);
            repository.Index.Add(".gitattributes");
            repository.Index.Write();
            File.Delete(attributesPath);
        }
        else if (attributeSource == "info")
        {
            var infoPath = Path.Combine(repository.Info.Path, "info");
            Directory.CreateDirectory(infoPath);
            File.WriteAllText(Path.Combine(infoPath, "attributes"), unsetMerge);
        }
        else if (attributeSource == "includeIf")
        {
            var attributesPath = Path.Combine(repository.Info.Path, "custom-attributes");
            File.WriteAllText(attributesPath, unsetMerge);
            File.WriteAllText(Path.Combine(repository.Info.Path, "included-config"),
                $"[core]\n\tattributesFile = \"{attributesPath.Replace('\\', '/')}\"\n");
            repository.Config.Set("remote.origin.url", "file:///scratch-git-wizard/fixture");
            repository.Config.Set("includeIf.hasconfig:remote.*.url:file:///scratch-git-wizard/**.path", "included-config");
        }

        var common = CreateMergeFixtureCommit(repository, mode, "one\ntwo\nthree\nfour\nfive\n", "common");
        var featureContent = "ONE\ntwo\nthree\nfour\nfive\n";
        var feature = CreateMergeFixtureCommit(repository, mode, featureContent, "feature", common);
        var main = CreateMergeFixtureCommit(repository, mode,
            exact ? featureContent : "ONE\ntwo\nthree\nfour\nFIVE\n", "main", common,
            attributeSource == "base" ? unsetMerge : null);

        Assert.That(MergeDetector.DetectCheap(repository, feature, main), Is.EqualTo(expected));
    }

    [TestCase(false, null, TestName = "CrossingMergesWithDivergentEntries_AreNotContentMerged")]
    [TestCase(true, MergedBy.Content, TestName = "CrossingMergesWithIdenticalEntries_AreContentMerged")]
    public void ContentCheck_CrossingMerges(bool exact, string? expected)
    {
        using var directory = new TempDirectory("gw-merge-crossing-");
        Repository.Init(directory.Path);
        using var repository = new Repository(directory.Path);
        const string original = "one\ntwo\nthree\nfour\nfive\nsix\nseven\n";
        const string distant = "one\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n";
        const string sharedEdit = "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n";
        const string bothEdits = "ONE\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n";
        const Mode mode = Mode.NonExecutableFile;
        var common = CreateMergeFixtureCommit(repository, mode, original, "common");
        var left = CreateMergeFixtureCommit(repository, mode, original, "left", common);
        var right = CreateMergeFixtureCommit(repository, mode, distant, "right", common);
        var feature = CreateMergeFixtureCommit(repository, mode, sharedEdit, "feature", left, otherParent: right);
        var main = CreateMergeFixtureCommit(repository, mode, exact ? sharedEdit : bothEdits, "main",
            right, otherParent: left);

        Assert.That(MergeDetector.DetectCheap(repository, feature, main), Is.EqualTo(expected));
    }

    static Commit CreateMergeFixtureCommit(Repository repository, Mode mode, string content, string message,
        Commit? parent = null, string? attributes = null, Commit? otherParent = null)
    {
        var tree = new TreeDefinition().Add("shared.txt", CreateBlob(content), mode);
        if (attributes != null)
        {
            tree.Add(".gitattributes", CreateBlob(attributes), Mode.NonExecutableFile);
        }

        var signature = new Signature("Test", "test@example.com", DateTimeOffset.UnixEpoch);
        Commit[] parents = parent == null ? [] : [parent];
        if (otherParent != null)
        {
            parents = [.. parents, otherParent];
        }

        return repository.ObjectDatabase.CreateCommit(signature, signature, message,
            repository.ObjectDatabase.CreateTree(tree), parents, prettifyMessage: false);

        Blob CreateBlob(string text)
        {
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
            return repository.ObjectDatabase.CreateBlob(stream);
        }
    }

    [TestCase("new-file")]
    [TestCase("pr439-executable-bit-only")]
    [TestCase("pr439-symlink-mode-only")]
    public void UnmergedBranch_IsNull(string mode)
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("feature");
        switch (mode)
        {
            case "new-file":
                scenario.Commit("a.txt", "a", "a");
                break;
            case "pr439-executable-bit-only":
                scenario.Git("update-index", "--chmod=+x", "base.txt");
                scenario.Git("commit", "-q", "-m", "make base.txt executable");
                break;
            case "pr439-symlink-mode-only":
                var blobSha = scenario.Sha("HEAD:base.txt");
                scenario.Git("update-index", "--cacheinfo", $"120000,{blobSha},base.txt");
                scenario.Git("commit", "-q", "-m", "make base.txt symlink");
                break;
        }

        scenario.Git("checkout", "-q", "-f", "main");
        scenario.Commit("unrelated.txt", "unrelated", "unrelated");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Detect(scenario, "feature"), Is.Null);
            Assert.That(DetectCheap(scenario, "feature"), Is.Null);
        }
    }

    [Test]
    public void BranchWhosePathWasLaterChangedOnBase_IsNull()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("feature");
        scenario.Commit("a.txt", "a", "a");
        scenario.Checkout("main");
        scenario.Commit("a.txt", "a, but different", "conflicting a");

        Assert.That(Detect(scenario, "feature"), Is.Null);
    }

    [Test]
    public void UnrelatedHistory_IsNull()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.Git("checkout", "-q", "--orphan", "orphan");
        scenario.Commit("orphan.txt", "orphan", "orphan root");
        scenario.Checkout("main");

        Assert.That(Detect(scenario, "orphan"), Is.Null);
    }
}
