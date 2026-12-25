using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class PublishedBranchDeletionStore(AppDbContext db) : IPublishedBranchDeletionStore
{
    private static readonly LandBranchDeletionState[] Pending =
        [LandBranchDeletionState.None, LandBranchDeletionState.Deferred, LandBranchDeletionState.Deleting];

    public Task<List<AgentTaskLanding>> ListCandidatesAsync(DateTime cutoff, CancellationToken ct) =>
        db.AgentTaskLandings
            .Where(o => o.Active && o.RemoteConfirmedAt != null && o.RemoteConfirmedAt > cutoff
                && Pending.Contains(o.BranchDeletionState)
                && (o.Publication == LandPublicationOutcome.Landed || o.Publication == LandPublicationOutcome.AlreadyPresent))
            .OrderBy(o => o.RemoteConfirmedAt).ThenBy(o => o.Id)
            .ToListAsync(ct);

    public Task<List<string>> ListRunnerIdsAsync(Guid ownerTaskId, string[] branchNames, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => (t.Id == ownerTaskId || t.WorktreeBranch != null && branchNames.Contains(t.WorktreeBranch)) && t.RunnerId != null)
            .Select(t => t.RunnerId!).Distinct().ToListAsync(ct);

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);
}
