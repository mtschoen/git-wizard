using GitWizard.Watch;

namespace GitWizardTests.TestSupport;

/// <summary>
/// Shared drain helper for <see cref="RepositoryWatchService"/> fixtures: enumerates the
/// service's event stream to completion and returns the events in delivery order. The test
/// host's blame hang collector bounds a stream that never ends (issue 841).
/// </summary>
static class WatchEventDrain
{
    public static async Task<List<RepositoryChangeEvent>> DrainAsync(RepositoryWatchService service)
    {
        var events = new List<RepositoryChangeEvent>();
        await foreach (var changeEvent in service.RunAsync(CancellationToken.None))
        {
            events.Add(changeEvent);
        }

        return events;
    }
}
