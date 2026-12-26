using GitWizard.Discovery;
// ReSharper disable once CheckNamespace
namespace GitWizard.CLI;

public static partial class Program
{
    static Task<int> RunSweepAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration configuration,
        RepositoryDiscoveryCoordinator? coordinator,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken) =>
        RunInventoryCommandAsync(
            runConfiguration,
            configuration,
            new InventoryCommand<RepositorySweepReport>(
                // Sweep discovery must rebuild, which the all-clone inventory route does not, so it expands afterwards.
                IncludeLinkedClones: false,
                (paths, _) => Task.FromResult(RepositorySweepReport.Scan(paths)),
                ExpandDiscoveredPaths: true),
            new CommandEnvironment(coordinator, stdout, stderr),
            cancellationToken);

    static Task<int> RunTagsAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration configuration,
        RepositoryDiscoveryCoordinator? coordinator,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken) =>
        RunInventoryCommandAsync(
            runConfiguration,
            configuration,
            new InventoryCommand<TagInventoryReport>(
                IncludeLinkedClones: true,
                (paths, scanToken) => TagInventoryReport.ScanAsync(
                    paths, matchPattern: runConfiguration.TagMatchPattern ?? "*", cancellationToken: scanToken)),
            new CommandEnvironment(coordinator, stdout, stderr),
            cancellationToken);

    static Task<int> RunBranchesAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration configuration,
        RepositoryDiscoveryCoordinator? coordinator,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken) =>
        RunInventoryCommandAsync(
            runConfiguration,
            configuration,
            new InventoryCommand<BranchInventoryReport>(
                IncludeLinkedClones: true,
                (paths, _) => Task.FromResult(BranchInventoryReport.Scan(
                    paths,
                    baseBranchName: runConfiguration.NotMergedBranch,
                    notMergedOnly: runConfiguration.NotMergedOnly,
                    localOnly: runConfiguration.LocalOnly))),
            new CommandEnvironment(coordinator, stdout, stderr),
            cancellationToken);

    static Task<int> RunPruneAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration configuration,
        RepositoryDiscoveryCoordinator? coordinator,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var options = new PruneOptions(
            Branches: runConfiguration.PruneBranches,
            Stashes: runConfiguration.PruneStashes,
            Apply: runConfiguration.PruneApply,
            BaseBranchName: runConfiguration.PruneBaseBranch);
        return RunInventoryCommandAsync(
            runConfiguration,
            configuration,
            new InventoryCommand<PruneReport>(
                IncludeLinkedClones: true,
                (paths, _) => Task.FromResult(Pruner.Run(paths, options, stderr)),
                AllowPartialDiscovery: !options.Apply),
            new CommandEnvironment(coordinator, stdout, stderr),
            cancellationToken);
    }

    static Task<int> RunRemotesAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration configuration,
        RepositoryDiscoveryCoordinator? coordinator,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken) =>
        RunInventoryCommandAsync(
            runConfiguration,
            configuration,
            new InventoryCommand<RemoteInventoryReport>(
                IncludeLinkedClones: true,
                (paths, _) => Task.FromResult(RemoteInventoryReport.Scan(
                    paths,
                    matchPattern: runConfiguration.RemoteMatchPattern ?? "*",
                    matchRegex: runConfiguration.RemoteMatchRegex))),
            new CommandEnvironment(coordinator, stdout, stderr),
            cancellationToken);

    static Task<int> RunContainsAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration configuration,
        RepositoryDiscoveryCoordinator? coordinator,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken) =>
        RunInventoryCommandAsync(
            runConfiguration,
            configuration,
            new InventoryCommand<ContainsReport>(
                IncludeLinkedClones: true,
                (paths, _) => Task.FromResult(ContainsReport.Scan(paths, runConfiguration.ContainsRevisions))),
            new CommandEnvironment(coordinator, stdout, stderr),
            cancellationToken);

    static async Task<int> RunScanOnlyAsync(
        RunConfiguration runConfiguration,
        GitWizardConfiguration configuration,
        RepositoryDiscoveryCoordinator? coordinator,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        GitWizardLog.LogMethod = stderr.WriteLine;

        if (!EnsureUsableSearchPaths(configuration))
        {
            return 1;
        }

        await using var result = await DiscoverForCommandAsync(
            runConfiguration, configuration, new CommandEnvironment(coordinator, stdout, stderr), cancellationToken: cancellationToken).ConfigureAwait(false);

        WriteDiscoveryDiagnostics(result.Inventory, stderr);
        WritePartialDiscoverySummary(result.Inventory, stderr);

        foreach (var path in result.Inventory.Paths.Where(path => MatchesFilter(path, runConfiguration.FilterPattern)))
        {
            await stdout.WriteLineAsync(path).ConfigureAwait(false);
        }

        return result.Inventory.Outcome switch
        {
            DiscoveryOutcome.Partial => PartialDiscoveryExitCode,
            DiscoveryOutcome.Unusable => 1,
            _ => 0
        };
    }
}
