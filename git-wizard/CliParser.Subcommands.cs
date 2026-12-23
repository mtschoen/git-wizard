// ReSharper disable once CheckNamespace
namespace GitWizard.CLI;

using System.Text.RegularExpressions;
using McMaster.Extensions.CommandLineUtils;

static partial class CliParser
{
    /// <summary>
    /// A registered subcommand: its application (to recognize it as the selected command), its
    /// help option, and the builder that turns the parsed options into a configuration.
    /// </summary>
    sealed record SubcommandHandle(
        CommandLineApplication Application,
        CommandOption HelpOption,
        Func<RunConfiguration> Build);

    /// <summary>
    /// The options every inventory subcommand shares, registered after the subcommand's own
    /// options so help output lists them last.
    /// </summary>
    sealed record InventoryOptions(
        CommandOption Paths,
        CommandOption Filter,
        CommandOption SavePath,
        CommandOption ConfigPath,
        CommandOption Minified,
        CommandOption NoMft,
        CommandOption Verbose,
        CommandOption Silent,
        CommandOption Help);

    static SubcommandHandle SetupTagsCommand(CommandLineApplication app)
    {
        var tagsApp = app.Command("tags", _ => { });
        tagsApp.Description = "Scan all clones for tags matching a pattern and report whether they exist on remotes.";
        var matchOption = tagsApp.Option("-m|--match <PATTERN>", "Glob pattern to match tag names against (e.g. 'archive/*')", CommandOptionType.SingleValue);
        var inventoryOptions = AddInventoryOptions(tagsApp);

        return new SubcommandHandle(tagsApp, inventoryOptions.Help, () =>
            BuildInventoryConfiguration(inventoryOptions, CommandKind.Tags) with
            {
                TagMatchPattern = matchOption.Value() ?? "*"
            });
    }

    static SubcommandHandle SetupBranchesCommand(CommandLineApplication app)
    {
        var branchesApp = app.Command("branches", _ => { });
        branchesApp.Description = "Scan all clones for local branches and report upstream divergence and unique commit counts.";
        var notMergedOption = branchesApp.Option("--not-merged <BRANCH>", "Requires a branch; show only branches not merged into it", CommandOptionType.SingleValue);
        var localOnlyOption = branchesApp.Option("--local-only", "Keep only unmerged branches whose commits are on no remote-tracking ref, and unmerged stashes", CommandOptionType.NoValue);
        var inventoryOptions = AddInventoryOptions(branchesApp);

        return new SubcommandHandle(branchesApp, inventoryOptions.Help, () =>
            BuildInventoryConfiguration(inventoryOptions, CommandKind.Branches) with
            {
                NotMergedBranch = notMergedOption.Value(),
                NotMergedOnly = notMergedOption.HasValue(),
                LocalOnly = localOnlyOption.HasValue()
            });
    }

    static SubcommandHandle SetupPruneCommand(CommandLineApplication app)
    {
        var pruneApp = app.Command("prune", _ => { });
        pruneApp.Description = "List (dry run) or, with --apply, delete local branches and drop stashes whose changes are already in the base branch.";
        var branchesOption = pruneApp.Option("--branches", "Consider local branches (default: branches and stashes)", CommandOptionType.NoValue);
        var stashesOption = pruneApp.Option("--stashes", "Consider stashes (default: branches and stashes)", CommandOptionType.NoValue);
        var applyOption = pruneApp.Option("--apply", "Delete eligible branches and drop eligible stashes, archiving every stash first; without it nothing is deleted", CommandOptionType.NoValue);
        var baseOption = pruneApp.Option("--base <BRANCH>", "Base branch to compare against (defaults to origin's default branch)", CommandOptionType.SingleValue);
        var inventoryOptions = AddInventoryOptions(pruneApp);

        return new SubcommandHandle(pruneApp, inventoryOptions.Help, () =>
        {
            var neither = !branchesOption.HasValue() && !stashesOption.HasValue();
            return BuildInventoryConfiguration(inventoryOptions, CommandKind.Prune) with
            {
                PruneBranches = neither || branchesOption.HasValue(),
                PruneStashes = neither || stashesOption.HasValue(),
                PruneApply = applyOption.HasValue(),
                PruneBaseBranch = baseOption.Value()
            };
        });
    }

    static SubcommandHandle SetupRemotesCommand(CommandLineApplication app)
    {
        var remotesApp = app.Command("remotes", _ => { });
        remotesApp.Description = "List remotes whose credential-stripped fetch or push URL matches a pattern.";
        var matchOption = remotesApp.Option("-m|--match <PATTERN>", "Glob pattern to match remote URLs against (default '*')", CommandOptionType.SingleValue);
        var regexOption = remotesApp.Option("--regex", "Treat --match as an unanchored .NET regular expression", CommandOptionType.NoValue);
        var inventoryOptions = AddInventoryOptions(remotesApp);

        return new SubcommandHandle(remotesApp, inventoryOptions.Help, () =>
        {
            var isRegex = regexOption.HasValue();
            var rawPattern = matchOption.Value();
            var defaultPattern = isRegex ? ".*" : "*";
            var pattern = string.IsNullOrWhiteSpace(rawPattern) ? defaultPattern : rawPattern;
            var configuration = BuildInventoryConfiguration(inventoryOptions, CommandKind.Remotes) with
            {
                RemoteMatchPattern = pattern,
                RemoteMatchRegex = isRegex
            };
            if (isRegex)
            {
                try
                {
                    _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                }
                catch (RegexParseException exception)
                {
                    remotesApp.Error.WriteLine($"Invalid --match regular expression: {exception.Message}");
                    configuration = configuration with { HasParseError = true };
                }
            }

            return configuration;
        });
    }

    static SubcommandHandle SetupContainsCommand(CommandLineApplication app)
    {
        var containsApp = app.Command("contains", _ => { });
        containsApp.Description = "Report which local object stores hold each revision and which local branches contain each commit.";
        var revisionsArgument = containsApp.Argument("REVISION", "Commit object id, short id or ref to look up", multipleValues: true);
        var inventoryOptions = AddInventoryOptions(containsApp);

        return new SubcommandHandle(containsApp, inventoryOptions.Help, () =>
        {
            if (revisionsArgument.Values.Count == 0)
            {
                containsApp.Error.WriteLine("Specify --help for more information.");
                containsApp.ShowHelp();
            }

            var configuration = BuildInventoryConfiguration(inventoryOptions, CommandKind.Contains) with
            {
                ContainsRevisions = revisionsArgument.Values.OfType<string>().ToArray()
            };
            return configuration with { HasParseError = configuration.HasParseError || revisionsArgument.Values.Count == 0 };
        });
    }

    static SubcommandHandle SetupCheckCommand(CommandLineApplication app)
    {
        var checkApp = app.Command("check", _ => { });
        checkApp.Description = "Fetch one checkout and its submodules and say whether it is ready to ship: exit 0 when ready, 1 when not ready or unknown.";
        var pathArgument = checkApp.Argument("PATH", "Working directory of the checkout to judge");
        var verboseOption = checkApp.Option("-v|--verbose", "Enable verbose logging.", CommandOptionType.NoValue);
        var silentOption = checkApp.Option("-s|--silent", "Do not print to the console", CommandOptionType.NoValue);
        var helpOption = checkApp.HelpOption("-h|-?|--help");

        return new SubcommandHandle(checkApp, helpOption, () =>
        {
            GitWizardLog.VerboseMode = verboseOption.HasValue();
            GitWizardLog.SilentMode = silentOption.HasValue();
            var missingPath = string.IsNullOrWhiteSpace(pathArgument.Value);
            if (missingPath)
            {
                checkApp.Error.WriteLine("Specify --help for more information.");
                checkApp.ShowHelp();
            }

            return new RunConfiguration
            {
                Command = CommandKind.Check,
                CheckPath = pathArgument.Value ?? string.Empty,
                HasParseError = missingPath,
                Silent = silentOption.HasValue()
            };
        });
    }

    static InventoryOptions AddInventoryOptions(CommandLineApplication subcommand) => new(
        Paths: subcommand.Option("-p|--paths <PATHS>", "Report on specific repo paths (newline-separated file or comma-separated list)", CommandOptionType.MultipleValue),
        Filter: subcommand.Option("-f|--filter <PATTERN>", "Filter output to repositories whose path contains <PATTERN> (case-insensitive)", CommandOptionType.MultipleValue),
        SavePath: subcommand.Option("--save-path <PATH>", "Path where the report will be saved to disk", CommandOptionType.MultipleValue),
        ConfigPath: subcommand.Option("--config-path <PATH>", "Path to custom configuration file", CommandOptionType.MultipleValue),
        Minified: subcommand.Option("--minified", "Print the output as minified JSON", CommandOptionType.NoValue),
        NoMft: subcommand.Option("--no-mft", "Use uncached directory-walk indexes (WalkOnly), without MFT scanning, elevation, or NTFS journal watch", CommandOptionType.NoValue),
        Verbose: subcommand.Option("-v|--verbose", "Enable verbose logging.", CommandOptionType.NoValue),
        Silent: subcommand.Option("-s|--silent", "Do not print to the console", CommandOptionType.NoValue),
        Help: subcommand.HelpOption("-h|-?|--help"));

    static RunConfiguration BuildInventoryConfiguration(InventoryOptions options, CommandKind command)
    {
        var hasError = false;
        GitWizardLog.VerboseMode = options.Verbose.HasValue();
        GitWizardLog.SilentMode = options.Silent.HasValue();

        var savePath = GetLastValue(options.SavePath);
        var configPath = GetLastValue(options.ConfigPath);
        ValidateSavePath(ref savePath, ref hasError);
        ValidateConfigPath(ref configPath, ref hasError);

        return new RunConfiguration
        {
            Command = command,
            NoMft = options.NoMft.HasValue(),
            FilterPattern = GetLastValue(options.Filter),
            PathsArgument = GetLastValue(options.Paths),
            RefreshReport = false,
            Minified = options.Minified.HasValue(),
            SavePath = savePath,
            CustomConfigurationPath = configPath,
            HasParseError = hasError,
            Silent = options.Silent.HasValue()
        };
    }
}
