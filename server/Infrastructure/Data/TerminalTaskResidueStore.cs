using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TerminalTaskResidueStore(AppDbContext db) : ITerminalTaskResidueStore
{
    public Task<List<Guid>> ListUntypedWaitNotesAsync(
        Guid parentSessionId, string conversationKey, Guid taskId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == parentSessionId
                && m.ConversationKey == conversationKey
                && m.SourceTaskId == taskId
                && m.Status == QueuedMessageStatus.Pending
                && m.DeliveryAttempts == 0)
            .Select(m => m.Id)
            .ToListAsync(ct);
}
