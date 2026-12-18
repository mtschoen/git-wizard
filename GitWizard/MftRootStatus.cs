using MFTLib.Index;

namespace GitWizard;

/// <summary>
/// One requested drive's outcome: the library's immutable status when the drive reached the index,
/// or null when it never did.
/// </summary>
public sealed record MftRootStatus(string Drive, RootStatus? IndexStatus);
