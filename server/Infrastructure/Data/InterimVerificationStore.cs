using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class InterimVerificationStore(AppDbContext db) : IInterimVerificationStore
{
    public Task<Card?> FindCardAsync(Guid id, CancellationToken ct) =>
        db.Cards.AsNoTracking().SingleOrDefaultAsync(card => card.Id == id, ct);

    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(task => task.Id == id, ct);

    public async Task<AgentTask> ReloadOwnerAsync(Guid id, CancellationToken ct)
    {
        var owner = await db.AgentTasks.SingleAsync(task => task.Id == id, ct);
        await db.Entry(owner).ReloadAsync(ct);
        return owner;
    }

    public Task<bool> HasPendingLandAsync(Guid ownerId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().AnyAsync(request => request.TaskId == ownerId && request.IsPending, ct);

    public async Task<IReadOnlyList<AgentTaskLanding>> ListLandingsAsync(Guid ownerId, CancellationToken ct) =>
        await db.AgentTaskLandings.AsNoTracking().Where(landing => landing.TaskId == ownerId).ToListAsync(ct);

    public Task<StageOutcome?> FindOutcomeAsync(Guid id, CancellationToken ct) =>
        db.StageOutcomes.AsNoTracking().SingleOrDefaultAsync(outcome => outcome.Id == id, ct);

    public Task<bool> HasSuccessorAsync(Guid outcomeId, CancellationToken ct) =>
        db.StageOutcomes.AsNoTracking().AnyAsync(outcome => outcome.SupersedesId == outcomeId, ct);
}
