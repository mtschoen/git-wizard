using System.Diagnostics;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests.TestSupport;

// Launcher double and arm handshake shared by the ElevatedHelperVolumeChangeSource fixtures.
public abstract class ElevatedHelperSourceFixture
{
    private protected sealed class RecordingLauncher(HelperPipes pipes)
    {
        public List<ProcessStartInfo> Starts { get; } = [];

        public LinuxWatchHelperProcess Launch(ProcessStartInfo startInfo)
        {
            Starts.Add(startInfo);
            return pipes.Process;
        }
    }

    private protected static ElevatedHelperVolumeChangeSource CreateSource(LinuxWatchHelperLauncher launcher, TimeProvider? clock = null) =>
        new(LinuxWatchHelperLaunch.CreatePkexecStartInfo("/opt/git-wizard/GitWizardUI"), launcher,
            clock ?? new FakeTimeProvider(), TestTimeouts.ShortHangGuard, _ => false);

    // Plays the helper's side of a successful arm and returns the roots the client requested.
    private protected static async Task<IReadOnlyList<string>> AnswerArmAsync(HelperPipes pipes, IReadOnlyDictionary<string, string>? errors = null,
        params VolumeWatchStatus[] readiness)
    {
        await pipes.SendFrameAsync(new HelloFrame(LinuxWatchHelperProtocol.Version));
        var request = (ArmRequestFrame)(await pipes.ReadRequestAsync())!;
        if (readiness.Length > 0)
        {
            await pipes.SendFrameAsync(new ReadinessFrame(readiness));
        }

        await pipes.SendFrameAsync(new ArmResultFrame(errors ?? new Dictionary<string, string>()));
        return request.Roots;
    }

    // Completes when the source publishes a readiness snapshot holding the given number of volumes.
    private protected static Task ReadinessWithVolumeCount(ElevatedHelperVolumeChangeSource source, int count)
    {
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ReadinessChanged += snapshot =>
        {
            if (snapshot.Volumes.Count == count)
            {
                applied.TrySetResult();
            }
        };
        return applied.Task;
    }

    private protected sealed class DeathLog : List<string>
    {
        readonly TaskCompletionSource _died = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Died => _died.Task;

        public void Record(string reason)
        {
            Add(reason);
            _died.TrySetResult();
        }
    }

    private protected static readonly string[] DeathRoots = ["/x/Repos", "/x/repos", "/y/other"];

    // Arms DeathRoots with /x/repos excluded at startup, as the helper's settled arm readiness reports it.
    private protected static async Task<ElevatedHelperVolumeChangeSource> ArmWithOneRootExcludedAsync(HelperPipes pipes, DeathLog deaths)
    {
        var source = CreateSource(new RecordingLauncher(pipes).Launch);
        source.SourceDied += deaths.Record;
        var arm = source.ArmAndCatchUpAsync(DeathRoots, CancellationToken.None);
        await AnswerArmAsync(pipes, new Dictionary<string, string> { ["/x/repos"] = "mark failed at startup" }, readiness:
        [
            VolumeWatchStatus.CaughtUp("/x/Repos", VolumeBlockOrigin.Unknown),
            VolumeWatchStatus.Excluded("/x/repos", VolumeBlockOrigin.Unknown, "mark failed at startup"),
            VolumeWatchStatus.CaughtUp("/y/other", VolumeBlockOrigin.Unknown)
        ]);
        await arm;
        return source;
    }
}
