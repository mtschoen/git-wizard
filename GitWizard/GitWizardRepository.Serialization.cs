using System.Text.Json;
using System.Text.Json.Nodes;

namespace GitWizard;

public partial class GitWizardRepository
{
    /// <summary>
    /// Serializes this repository to a private JSON tree while holding the same gate
    /// <see cref="RefreshWithOutcome"/> holds, so a concurrent refresh of this object (which also covers
    /// its submodules and worktrees, refreshed only from inside it) can neither tear nor fail the read.
    /// The gate is released before returning; the caller does its file I/O from the finished tree.
    /// <paramref name="whileSerializing"/> runs inside the gate; tests use it to observe the held lock.
    /// </summary>
    internal JsonNode? SerializeConsistently(JsonSerializerOptions options, Action<GitWizardRepository>? whileSerializing)
    {
        lock (_refreshGate)
        {
            var node = JsonSerializer.SerializeToNode(this, options);
            whileSerializing?.Invoke(this);
            return node;
        }
    }

    internal bool IsRefreshGateHeldByCurrentThread => _refreshGate.IsHeldByCurrentThread;
}
