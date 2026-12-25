using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CommitRecoveryObligationsStore(AppDbContext db) : ICommitRecoveryObligationsStore
{
    private static readonly AgentTaskEventType[] RelevantTypes =
    [
        AgentTaskEventType.Committed,
        AgentTaskEventType.CommitRecoveryStarted,
        AgentTaskEventType.CommitRecoveryNotNeeded,
        AgentTaskEventType.CommitRecoveryAbandoned,
    ];

    public Task<List<AgentTaskEvent>> ListRelevantEventsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && RelevantTypes.Contains(e.Type))
            .ToListAsync(ct);

    public Task<List<AgentTaskEvent>> ListRelevantEventsAsync(Guid[] taskIds, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .TagWith("CommitRecoveryObligations.LoadUnresolved")
            .Where(e => taskIds.Contains(e.AgentTaskId) && RelevantTypes.Contains(e.Type))
            .ToListAsync(ct);

    public Task<List<AgentTaskEvent>> ListStartsAndAbandonmentsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .TagWith("CommitRecoveryObligations.LoadAbandonedForSavedFailure")
            .Where(e => e.AgentTaskId == taskId
                && (e.Type == AgentTaskEventType.CommitRecoveryStarted
                    || e.Type == AgentTaskEventType.CommitRecoveryAbandoned))
            .ToListAsync(ct);
}
