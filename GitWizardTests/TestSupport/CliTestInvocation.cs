using GitWizard.CLI;

namespace GitWizardTests.TestSupport;

static class CliTestInvocation
{
    internal static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunCliInProcessAsync(
        params string[] arguments)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await Program.RunAsync(["git-wizard", .. arguments], stdout, stderr);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }
}
