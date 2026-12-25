using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardWorktreeExecutorStore(AppDbContext db, ICardWorktreeMirrorCleanupStore cleanup)
    : ICardWorktreeExecutorStore
{
    public Task<CardWorktreeCleanupEndpoint> GetEndpointAsync(Guid id, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints.Include(e => e.Target).ThenInclude(t => t.Cleanup)
            .SingleAsync(e => e.Id == id, ct);

    public Task<AgentTask> GetTaskAsync(Guid id, CancellationToken ct) => cleanup.GetTaskAsync(id, ct);

    public Task<TaskWorktreeRetirement> GetRetirementAsync(Guid id, CancellationToken ct) =>
        db.TaskWorktreeRetirements.SingleAsync(r => r.Id == id, ct);

    public Task<IReadOnlyList<string>> ListArtifactRootPathsAsync(Guid cleanupId, CancellationToken ct) =>
        cleanup.ListArtifactRootPathsAsync(cleanupId, ct);

    public Task<TaskWorktreeRetirement?> FindActiveRetirementAsync(Guid taskId, int attempt, CancellationToken ct) =>
        db.TaskWorktreeRetirements.AsNoTracking()
            .SingleOrDefaultAsync(r => r.TaskId == taskId && r.TaskAttempt == attempt && r.Active, ct);

    public ICardWorktreeMirrorAdmissionLock MeasureAdmissionLock() => cleanup.MeasureAdmissionLock();
    public Task<Card> LockCardAsync(Guid id, CancellationToken ct) => cleanup.LockCardAsync(id, ct);
    public Task<Guid> LatestDoneRevisionIdAsync(Guid cardId, CancellationToken ct) => cleanup.LatestDoneRevisionIdAsync(cardId, ct);
    public Task<AgentTask> LockTaskAsync(Guid id, CancellationToken ct) => cleanup.LockTaskAsync(id, ct);
    public void AddRetirement(TaskWorktreeRetirement retirement) => db.TaskWorktreeRetirements.Add(retirement);
    public void AddAttempt(TaskWorktreeRetirementAttempt attempt) => db.TaskWorktreeRetirementAttempts.Add(attempt);
    public void AddReservation(WorkspaceUseReservation reservation) => cleanup.AddReservation(reservation);
    public Task<bool?> FindPreviewAsync(Guid runId, CancellationToken ct) => cleanup.FindPreviewAsync(runId, ct);
    public Task<Card> GetCardAsync(Guid id, CancellationToken ct) => cleanup.GetCardAsync(id, ct);
    public Task<bool> HasPendingLandRequestAsync(Guid taskId, CancellationToken ct) => cleanup.HasPendingLandRequestAsync(taskId, ct);
    public Task<bool> HasActiveLandingAsync(Guid taskId, CancellationToken ct) => cleanup.HasActiveLandingAsync(taskId, ct);

    public Task<List<CleanupTaskCoordinates>> ListOtherTaskCoordinatesAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id != taskId)
            .Select(t => new CleanupTaskCoordinates(t.WorktreePath, t.WorktreeBranch)).ToListAsync(ct);

    public Task<AgentTaskLanding?> FindLandingAsync(Guid landingId, Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().SingleOrDefaultAsync(o => o.Id == landingId && o.TaskId == taskId, ct);

    public Task ReloadEndpointAsync(CardWorktreeCleanupEndpoint endpoint, CancellationToken ct) =>
        cleanup.ReloadEndpointAsync(endpoint, ct);

    public Task<List<WorkspaceUseReservation>> ListActiveReservationsAsync(CancellationToken ct) =>
        cleanup.ListActiveReservationsAsync(ct);
}
