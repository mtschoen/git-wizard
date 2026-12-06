using System.Reflection;
using System.Text.Json.Nodes;
using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// Pins issue 772: a report is serialized one repository at a time under that repository's refresh
/// gate (so a concurrent Refresh cannot tear or fail the save), and a failed save reaches the caller.
/// </summary>
[NonParallelizable]
public class ReportSaveSnapshotTests
{
    [Test]
    public async Task CreateSerializationNode_SerializesEachRepositoryUnderItsRefreshGate()
    {
        await using var report = NewReportWithRepositories("a", "b");
        var heldWhileSerializing = new List<bool>();

        _ = report.CreateSerializationNode(repository => heldWhileSerializing.Add(repository.IsRefreshGateHeldByCurrentThread));

        Assert.That(heldWhileSerializing, Is.EqualTo([true, true]),
            "Each repository must be serialized while the serializing thread holds that repository's refresh gate.");
    }

    [Test]
    public async Task CreateSerializationNode_ReleasesEveryGateBeforeReturning()
    {
        await using var report = NewReportWithRepositories("a", "b");

        _ = report.CreateSerializationNode();

        Assert.That(report.Repositories.Values.Select(repository => repository.IsRefreshGateHeldByCurrentThread),
            Has.All.False, "No gate may stay held once the tree exists, so file I/O never runs under a gate.");
    }

    [Test]
    public async Task CreateSerializationNode_KeepsRepositoriesInKeyOrder()
    {
        await using var report = NewReportWithRepositories("b", "a", "c");

        var node = report.CreateSerializationNode();

        var paths = ((JsonObject)node[nameof(GitWizardReport.Repositories)]!).Select(pair => pair.Key).ToArray();
        Assert.That(paths, Is.EqualTo(report.Repositories.Keys.ToArray()));
    }

    [Test]
    public async Task Save_SerializerFailure_ReachesCallerAndLeavesPreviousFileIntact()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(path, "previous contents");
        await using var report = NewReportWithRepositories("a");
        MakeSelfReferencing(report.Repositories.Values.Single());

        Assert.Throws<System.Text.Json.JsonException>(() => report.Save(path));

        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("previous contents"));
    }

    [Test]
    public async Task SaveAsync_SerializerFailure_ReachesCaller()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        Assert.That(async () =>
        {
            await using var report = NewReportWithRepositories("a");
            MakeSelfReferencing(report.Repositories.Values.Single());
            await report.SaveAsync(path);
        }, Throws.InstanceOf<System.Text.Json.JsonException>());

        Assert.That(File.Exists(path), Is.False);
    }

    [Test]
    public async Task SaveAsync_WritesRepositoriesInKeyOrder()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await using var report = NewReportWithRepositories("b", "a");

        await report.SaveAsync(path);

        var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        Assert.That(((JsonObject)saved[nameof(GitWizardReport.Repositories)]!).Select(pair => pair.Key),
            Is.EqualTo(report.Repositories.Keys));
    }

    static GitWizardReport NewReportWithRepositories(params string[] names)
    {
        var report = new GitWizardReport();
        foreach (var name in names)
        {
            var workingDirectory = Path.Combine(TempDirectory.SystemTempPath, "gw-snapshot-" + name);
            report.Repositories[workingDirectory] = new GitWizardRepository(workingDirectory);
        }

        return report;
    }

    static void MakeSelfReferencing(GitWizardRepository repository)
    {
        typeof(GitWizardRepository).GetProperty(nameof(GitWizardRepository.Submodules))!
            .SetValue(repository, new SortedDictionary<string, GitWizardRepository?> { ["self"] = repository },
                BindingFlags.NonPublic | BindingFlags.Instance, null, null, null);
    }
}
