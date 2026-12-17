using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    internal const string OwnershipBlockedError = "ownership-blocked: needs safe.directory";

    internal static bool IsOwnershipBlocked(Exception exception) =>
        exception is LibGit2SharpException &&
        exception.Message.StartsWith("repository path '", StringComparison.Ordinal) &&
        exception.Message.EndsWith("' is not owned by current user", StringComparison.Ordinal);

    internal static void LogRepositoryOpenException(string repositoryPath, Exception exception)
    {
        if (IsOwnershipBlocked(exception))
        {
            GitWizardLog.Log($"{OwnershipBlockedError}: {repositoryPath}", GitWizardLog.LogType.Warning);
            return;
        }

        GitWizardLog.LogException(exception, $"Exception opening repository at {repositoryPath}");
    }

    static bool TryFormatUnsupportedFormatError(Exception exception, out string refreshError)
    {
        if (exception is LibGit2SharpException)
        {
            if (exception.Message.Contains("extensions.refstorage", StringComparison.OrdinalIgnoreCase))
            {
                refreshError = "Unsupported repository format: reftable (extensions.refstorage)";
                return true;
            }

            if (exception.Message.Contains("unknown object format", StringComparison.OrdinalIgnoreCase))
            {
                refreshError = $"Unsupported repository format: {exception.Message}";
                return true;
            }
        }

        refreshError = string.Empty;
        return false;
    }

    internal void LogRepositoryException(Exception exception, string message)
    {
        if (IsOwnershipBlocked(exception))
        {
            _refreshOutcome = RepositoryRefreshOutcome.OwnershipBlocked;
            RefreshError = OwnershipBlockedError;
            GitWizardLog.Log($"{OwnershipBlockedError}: {WorkingDirectory}", GitWizardLog.LogType.Warning);
            return;
        }

        RefreshError ??= exception.Message;
        _refreshOutcome = RepositoryRefreshOutcome.TransientFailure;
        GitWizardLog.LogException(exception, message);
    }
}
