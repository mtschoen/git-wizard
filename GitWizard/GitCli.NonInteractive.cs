namespace GitWizard;

internal static partial class GitCli
{
    /// <summary>
    /// <see cref="RunQuietInDirectory"/> for commands that reach a remote with nobody to answer: git
    /// does not prompt on the terminal, Git Credential Manager shows no dialog and OpenSSH asks nothing.
    /// </summary>
    internal static GitCliResult RunNonInteractiveInDirectory(string workingDirectory, int timeoutMilliseconds,
        string[] arguments)
    {
        // Exits non-zero when unset, which leaves the output empty.
        var configured = RunCore(null, logNonZeroExit: false, ["config", "--get", "core.sshCommand"],
            new InvocationOptions(WorkingDirectory: workingDirectory));
        var environment = NonInteractiveEnvironment(Environment.GetEnvironmentVariable("GIT_SSH_COMMAND"),
            configured.Succeeded ? configured.Output.Trim() : null, Environment.GetEnvironmentVariable("GIT_SSH"));
        return RunCore(null, logNonZeroExit: false, arguments,
            new InvocationOptions(WorkingDirectory: workingDirectory, TimeoutMilliseconds: timeoutMilliseconds,
                DiscardOutput: true, Environment: environment));
    }

    /// <summary>
    /// The variables that stop a prompt from blocking. Askpass programs (<c>GIT_ASKPASS</c>,
    /// <c>core.askPass</c>, <c>SSH_ASKPASS</c>) are left as configured, since one can hand over a token
    /// with nobody present; with none configured, git only has the terminal prompt turned off here.
    /// </summary>
    internal static Dictionary<string, string> NonInteractiveEnvironment(string? sshCommandVariable,
        string? configuredSshCommand, string? sshProgramVariable)
    {
        var environment = new Dictionary<string, string>
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GCM_INTERACTIVE"] = "never"
        };

        // BatchMode is an OpenSSH option; another client would reject the whole command line.
        var command = EffectiveSshCommand(sshCommandVariable, configuredSshCommand, sshProgramVariable);
        if (command != null && IsOpenSsh(command))
        {
            environment["GIT_SSH_COMMAND"] = command + " -o BatchMode=yes";
        }

        return environment;
    }

    // Git's own precedence. GIT_SSH names a bare program that cannot take an option, so it is left alone.
    static string? EffectiveSshCommand(string? sshCommandVariable, string? configuredSshCommand,
        string? sshProgramVariable)
    {
        if (!string.IsNullOrWhiteSpace(sshCommandVariable))
        {
            return sshCommandVariable;
        }

        if (!string.IsNullOrWhiteSpace(configuredSshCommand))
        {
            return configuredSshCommand;
        }

        return string.IsNullOrWhiteSpace(sshProgramVariable) ? "ssh" : null;
    }

    static bool IsOpenSsh(string command)
    {
        var trimmed = command.TrimStart();
        var quote = trimmed[0] is '"' or '\'' ? trimmed[0] : (char?)null;
        var program = quote is { } mark ? trimmed[1..].Split(mark)[0] : trimmed.Split(' ')[0];
        return Path.GetFileNameWithoutExtension(program.Replace('\\', '/'))
            .Equals("ssh", StringComparison.OrdinalIgnoreCase);
    }
}
