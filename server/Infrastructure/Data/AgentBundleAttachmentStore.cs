using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentBundleAttachmentStore(AppDbContext db) : IAgentBundleAttachmentStore
{
    public Task<List<AgentBundleKey>> ReadKeysAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct) =>
        AgentBundleAttachmentQuery.ReadAsync(db, agentIds, ct);

    public Task<List<AgentBundleAttachment>> ListTrackedAsync(Agent agent, CancellationToken ct) =>
        db.AgentBundleAttachments
            .Where(a => a.AgentId == agent.Id)
            .ToListAsync(ct);

    public void RemoveRange(IEnumerable<AgentBundleAttachment> attachments) =>
        db.AgentBundleAttachments.RemoveRange(attachments);

    public void Add(AgentBundleAttachment attachment) => db.AgentBundleAttachments.Add(attachment);
}
