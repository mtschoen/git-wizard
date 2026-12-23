using GitWizard;

namespace GitWizardTests;

public class NonInteractiveGitEnvironmentTests
{
    [TestCase(null, null, null, "ssh -o BatchMode=yes")]
    [TestCase(null, "C:/Windows/System32/OpenSSH/ssh.exe", null, "C:/Windows/System32/OpenSSH/ssh.exe -o BatchMode=yes")]
    [TestCase("ssh -i key", "plink", null, "ssh -i key -o BatchMode=yes")]
    [TestCase(null, "\"C:/Program Files/OpenSSH/ssh.exe\" -v", "plink",
        "\"C:/Program Files/OpenSSH/ssh.exe\" -v -o BatchMode=yes")]
    [TestCase(null, "plink -batch", null, null)]
    [TestCase(null, null, "C:/tools/plink.exe", null)]
    public void SshCommand_KeepsTheUsersClient_AndAddsBatchModeForOpenSsh(string? sshCommandVariable,
        string? configuredSshCommand, string? sshProgramVariable, string? expected)
    {
        var environment = GitCli.NonInteractiveEnvironment(sshCommandVariable, configuredSshCommand, sshProgramVariable);

        Assert.That(environment.GetValueOrDefault("GIT_SSH_COMMAND"), Is.EqualTo(expected));
    }
}
