using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the attachment reads and writes behind <c>AgentBundleAttachments</c>.
/// </summary>
public interface IAgentBundleAttachmentStore
{
    /// <summary>The agents' attachment keys, untracked, ordered by position then key.</summary>
    Task<List<AgentBundleKey>> ReadKeysAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct);

    /// <summary>The agent's attachment rows, tracked, in no particular order.</summary>
    Task<List<AgentBundleAttachment>> ListTrackedAsync(Agent agent, CancellationToken ct);

    /// <summary>Marks the rows for deletion; the caller saves.</summary>
    void RemoveRange(IEnumerable<AgentBundleAttachment> attachments);

    /// <summary>Adds the row; the caller saves.</summary>
    void Add(AgentBundleAttachment attachment);
}
