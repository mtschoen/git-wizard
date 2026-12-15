using System.Text.Json;
using System.Text.Json.Nodes;

namespace GitWizard;

public partial class GitWizardRepository
{
    /// <summary>
    /// Serializes this repository to a private JSON tree while holding the same gate
    /// <see cref="RefreshWithOutcome"/> holds, so a concurrent refresh of this object (including
    /// submodule and worktree refreshes driven from inside it) can neither tear nor fail the read.
    /// A <see cref="Refresh"/> called directly on a child <see cref="Submodules"/> or
    /// <see cref="Worktrees"/> instance takes only that child's gate and is not serialized by this lock.
    /// The gate is released before returning; the caller does its file I/O from the finished tree.
    /// </summary>
    internal JsonNode? SerializeConsistently(JsonSerializerOptions options)
    {
        using (EnterRefreshGate())
        {
            return JsonSerializer.SerializeToNode(this, options);
        }
    }
}
