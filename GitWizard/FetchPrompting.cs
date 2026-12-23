namespace GitWizard;

/// <summary>Whether a fetch may ask the person running it for credentials.</summary>
public enum FetchPrompting
{
    /// <summary>Git, ssh and the credential helper run as the user configured them, so they may prompt.</summary>
    Interactive = 0,

    /// <summary>Nothing waits for an answer: a fetch that would have prompted fails instead.</summary>
    NonInteractive = 1
}
