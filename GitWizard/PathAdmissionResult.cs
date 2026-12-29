using System.Diagnostics.CodeAnalysis;

namespace GitWizard;

/// <summary>Why <see cref="PathAdmission"/> refused a path.</summary>
enum PathRefusal
{
    Blank = 0,
    UnsupportedWindowsName = 1,
    NotADirectory = 2,
    OutsideParent = 3,
    OutsideScope = 4,
    Ignored = 5,
    InsideGitDirectory = 6,
    Temporary = 7,
    Hidden = 8
}

/// <summary>The admitted form of a path, or the reason it was refused.</summary>
readonly record struct PathAdmissionResult
{
    PathAdmissionResult(string path, PathRefusal? refusal)
    {
        Path = path;
        Refusal = refusal;
    }

    /// <summary>The admitted path, or the refused spelling.</summary>
    public string Path { get; }

    public PathRefusal? Refusal { get; }

    [MemberNotNullWhen(true, nameof(AdmittedPath))]
    public bool IsAdmitted => Refusal is null;

    public string? AdmittedPath => Refusal is null ? Path : null;

    public string Reason => Refusal switch
    {
        null => string.Empty,
        PathRefusal.Blank => "The path is blank.",
        PathRefusal.UnsupportedWindowsName =>
            $"Windows does not support a folder whose name ends in a period or a space: '{Path}'",
        PathRefusal.OutsideParent => $"The path is not below its parent repository: '{Path}'",
        _ => $"The path is refused ({Refusal}): '{Path}'"
    };

    internal static PathAdmissionResult Admitted(string path) => new(path, null);

    internal static PathAdmissionResult Refused(string path, PathRefusal refusal) => new(path, refusal);
}

/// <summary>A path the user typed was refused; the message is the reason.</summary>
sealed class PathRefusedException : Exception
{
    public PathRefusedException()
    {
    }

    public PathRefusedException(string message) : base(message)
    {
    }

    public PathRefusedException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
