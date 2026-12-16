namespace GitWizard.Discovery;

/// <summary>
/// Lets the elevated broker launch run at most once within one automatic discovery or index-opening pass.
/// MFTLib does not cache a failed launch, so every volume that reaches the broker after the first failure
/// would prompt again; once a pass has launched, later calls in it fail with the first attempt's cause
/// without prompting. Outside a pass the gate passes every call through, so an explicit user action may prompt once.
/// </summary>
internal sealed class BrokerLaunchGate(Func<string, bool> launch)
{
    enum Outcome
    {
        None = 0,
        Declined = 1,
        LaunchedWithoutConnecting = 2
    }

    readonly Lock _lock = new();
    int _passDepth;
    Outcome _outcome;

    // Passes nest: a rescan inside a watch start belongs to the start's pass, so only the outermost
    // begin clears the outcome and only the outermost end returns the gate to pass-through.
    internal void BeginPass()
    {
        lock (_lock)
        {
            if (_passDepth++ == 0)
            {
                _outcome = Outcome.None;
            }
        }
    }

    internal void EndPass()
    {
        lock (_lock)
        {
            if (_passDepth > 0 && --_passDepth == 0)
            {
                _outcome = Outcome.None;
            }
        }
    }

    internal bool Launch(string arguments)
    {
        lock (_lock)
        {
            if (_passDepth == 0)
            {
                return launch(arguments);
            }

            switch (_outcome)
            {
                case Outcome.Declined:
                    return false;
                case Outcome.LaunchedWithoutConnecting:
                    throw new TimeoutException(
                        "The elevated broker was launched earlier in this discovery pass but never connected; it is not launched again.");
            }

            _outcome = Outcome.Declined;
            var launched = launch(arguments);
            _outcome = launched ? Outcome.LaunchedWithoutConnecting : Outcome.Declined;
            return launched;
        }
    }
}
