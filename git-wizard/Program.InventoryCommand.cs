using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using GitWizard.Discovery;

namespace GitWizard.CLI;

public static partial class Program
{
    static readonly ConcurrentDictionary<(bool Minified, JsonIgnoreCondition IgnoreCondition), JsonSerializerOptions> SerializerOptionsByShape = new();

    /// <summary>
    /// True when the path contains the pattern, ignoring case; a null or empty pattern matches every path.
    /// </summary>
    internal static bool MatchesFilter(string path, string? filterPattern) =>
        string.IsNullOrEmpty(filterPattern) || path.Contains(filterPattern, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The JSON options for command output: indented unless minified, and omitting null values
    /// (inventory commands) or default values (the report) as <paramref name="ignoreCondition"/> says.
    /// </summary>
    static JsonSerializerOptions GetSerializerOptions(RunConfiguration runConfiguration, JsonIgnoreCondition ignoreCondition) =>
        SerializerOptionsByShape.GetOrAdd(
            (runConfiguration.Minified, ignoreCondition),
            shape => new JsonSerializerOptions
            {
                WriteIndented = !shape.Minified,
                DefaultIgnoreCondition = shape.IgnoreCondition
            });

    internal static string SerializeInventoryReport<TReport>(RunConfiguration runConfiguration, TReport report) =>
        JsonSerializer.Serialize(report, GetSerializerOptions(runConfiguration, JsonIgnoreCondition.WhenWritingNull));

    /// <summary>
    /// What distinguishes one inventory command: whether its inventory includes linked worktrees and
    /// submodule checkouts, how it builds its report from the filtered repository paths, and whether
    /// a machine-wide run may proceed over a partial discovery (read-only commands do; mutating
    /// <c>prune --apply</c> still refuses). <c>ExpandDiscoveredPaths</c> adds those checkouts to a
    /// discovered (not explicit) list without changing how discovery runs.
    /// </summary>
    internal sealed record InventoryCommand<TReport>(
        bool IncludeLinkedClones,
        Func<IReadOnlyList<string>, CancellationToken, Task<TReport>> ScanAsync,
        bool AllowPartialDiscovery = true,
        bool ExpandDiscoveredPaths = false);

    /// <summary>
    /// The discovery coordinator and output writers a command runs against; null members default
    /// to a fresh coordinator and the process console.
    /// </summary>
    internal sealed record CommandEnvironment(
        RepositoryDiscoveryCoordinator? Coordinator = null,
        TextWriter? Stdout = null,
        TextWriter? Stderr = null);

    /// <summary>
    /// The skeleton shared by the sweep, tags, branches and prune commands: silence the console log,
    /// discover repositories, apply the filter, build the report, then serialize it to the save
    /// path and stdout. When <see cref="InventoryCommand{TReport}.AllowPartialDiscovery"/> is true,
    /// a partial discovery still scans the repositories it found, marks the report and exits
    /// <see cref="PartialDiscoveryExitCode"/>, refusing only an unusable discovery (exit 3);
    /// otherwise (<c>prune --apply</c>) any incomplete full-inventory discovery refuses with exit 3.
    /// </summary>
    static async Task<int> RunInventoryCommandAsync<TReport>(
        RunConfiguration runConfiguration,
        GitWizardConfiguration configuration,
        InventoryCommand<TReport> command,
        CommandEnvironment environment,
        CancellationToken cancellationToken)
        where TReport : IPartialDiscoveryReport
    {
        var stdout = environment.Stdout ?? Console.Out;
        var stderr = environment.Stderr ?? Console.Error;

        GitWizardLog.SilentMode = true;
        GitWizardLog.LogMethod = stderr.WriteLine;

        var explicitPaths = ParseExplicitPaths(runConfiguration);
        var isFullInventory = explicitPaths == null;

        await using var result = await DiscoverForCommandAsync(
            runConfiguration, configuration, environment, explicitPaths, command.IncludeLinkedClones, cancellationToken).ConfigureAwait(false);

        if (runConfiguration.Command is CommandKind.Prune or CommandKind.Remotes or CommandKind.Contains)
        {
            foreach (var path in result.Inventory.SavedTrailingSpaceSkips)
            {
                await stderr.WriteLineAsync($"({path}): {CandidateAdmissionPolicy.TrailingSpaceReason}").ConfigureAwait(false);
            }
        }

        var exitCode = command.AllowPartialDiscovery
            ? GetInventoryRefusalExitCode(result.Inventory, isFullInventory)
            : GetDiscoveryExitCode(result.Inventory, isFullInventory);
        if (exitCode is { } failureExitCode)
        {
            WriteDiscoveryDiagnostics(result.Inventory, stderr);
            return failureExitCode;
        }

        var inventoryPaths = command.ExpandDiscoveredPaths && isFullInventory
            ? RepositoryInventory.IncludeLinkedClones(result.Inventory.Paths)
            : result.Inventory.Paths;
        var repositoryPaths = inventoryPaths
            .Where(path => MatchesFilter(path, runConfiguration.FilterPattern))
            .ToArray();

        var report = await command.ScanAsync(repositoryPaths, cancellationToken).ConfigureAwait(false);
        var partialDiscovery = isFullInventory ? PartialDiscoverySummary.FromInventory(result.Inventory) : null;
        report.Discovery = partialDiscovery;
        if (partialDiscovery is not null)
        {
            WriteDiscoveryDiagnostics(result.Inventory, stderr);
            WritePartialDiscoverySummary(result.Inventory, stderr);
        }

        var json = SerializeInventoryReport(runConfiguration, report);

        // Print before saving so a failed save never loses the result of work already done (prune --apply).
        if (!runConfiguration.Silent)
        {
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
        }

        if (runConfiguration.SavePath is { } savePath &&
            !await TrySaveFileAsync(
                savePath, token => GitWizardReport.WriteAtomicAsync(savePath, json, token), stderr, cancellationToken)
                .ConfigureAwait(false))
        {
            return SaveFailureExitCode;
        }

        return partialDiscovery is null ? 0 : PartialDiscoveryExitCode;
    }
}
