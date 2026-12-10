namespace GitWizard.CLI;

public static partial class Program
{
    static Task<int> RunIndexCacheStatusAsync(TextWriter stdout, TextWriter stderr)
    {
        GitWizardLog.LogMethod = stderr.WriteLine;
        var snapshot = new MftIndexCacheInspection().Capture(GitWizardApi.GetLocalFilesPath());
        return WriteIndexCacheStatusAsync(snapshot, stdout, stderr);
    }

    internal static async Task<int> WriteIndexCacheStatusAsync(MftIndexCacheSnapshot snapshot,
        TextWriter output, TextWriter error)
    {
        await output.WriteLineAsync(MftIndexCacheStatusFormatter.Format(snapshot)).ConfigureAwait(false);
        foreach (var message in snapshot.Errors)
        {
            await error.WriteLineAsync(message).ConfigureAwait(false);
        }

        return snapshot.Succeeded ? 0 : 1;
    }
}
