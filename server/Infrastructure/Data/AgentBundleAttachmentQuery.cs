using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public static class AgentBundleAttachmentQuery
{
    public static Task<List<AgentBundleKey>> ReadAsync(AppDbContext db, IReadOnlyCollection<Guid> agentIds, CancellationToken ct) =>
        db.AgentBundleAttachments.AsNoTracking()
            .Where(a => agentIds.Contains(a.AgentId))
            // A total order keeps the drift stamp stable when attachments share a position.
            .OrderBy(a => a.Position).ThenBy(a => a.BundleKey)
            .Select(a => new AgentBundleKey(a.AgentId, a.BundleKey))
            .ToListAsync(ct);
}
