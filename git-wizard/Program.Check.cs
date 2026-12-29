namespace GitWizard.CLI;

public static partial class Program
{
    // Judges the checkout and prints the answer. The cached report is neither read nor written.
    static async Task<int> RunCheckAsync(RunConfiguration runConfiguration, TextWriter stdout, CancellationToken cancellationToken)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            PathAdmission.Require(runConfiguration.CheckPath, new PathAdmissionContext())));
        var result = ReadinessCheck.Run(path, FetchPrompting.NonInteractive, cancellationToken);
        if (!runConfiguration.Silent && !GitWizardLog.SilentMode)
        {
            var verdict = result.Verdict switch
            {
                ReadinessVerdict.Ready => "ready",
                ReadinessVerdict.NotReady => "not ready",
                _ => "unknown"
            };
            await stdout.WriteLineAsync($"{path}: {verdict}").ConfigureAwait(false);
            foreach (var reason in result.Reasons)
            {
                await stdout.WriteLineAsync($"{path}: {reason.Description}").ConfigureAwait(false);
            }
        }

        return result.Verdict == ReadinessVerdict.Ready ? 0 : 1;
    }
}
