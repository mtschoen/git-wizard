using System.Diagnostics;

namespace GitWizardTests.TestSupport;

static class ChildProcessWaits
{
    /// <summary>
    /// Waits for <paramref name="process"/> to exit without a timeout of its own. The test's
    /// cancellation token is the bound: cancelling it kills the process tree, then throws.
    /// A child that hangs otherwise holds the test until the test host's hang bound (issue 841).
    /// </summary>
    public static void WaitForExit(Process process, CancellationToken token)
    {
        using (token.Register(static state => KillTree((Process)state!), process))
        {
            process.WaitForExit();
        }

        token.ThrowIfCancellationRequested();
    }

    static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process already exited; nothing is left to kill.
        }
    }
}
