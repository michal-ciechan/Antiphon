using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentSessionLaunchQueueStore"/> over a launch scope's context. Each query is the one
/// <c>AgentSessionLaunchQueue</c> ran, over values of the names it captured, so its SQL is unchanged.
/// </summary>
public sealed class AgentSessionLaunchQueueStore(AppDbContext db) : IAgentSessionLaunchQueueStore
{
    public IRetrySchedulerStore RetrySchedules { get; } = new RetrySchedulerStore(db);

    public ICardLifecycleTransitionsStore CardLifecycle { get; } = new CardLifecycleTransitionsStore(db);

    public Task<bool> StartingGenerationExistsAsync(Guid sessionId, DateTime acceptedGeneration, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId
                && s.StartedAt == acceptedGeneration && s.Status == SessionStatus.Starting,
            ct);

    public Task<RunAttempt> RunAttemptAsync(AgentSessionStartResult result, CancellationToken ct) =>
        db.RunAttempts
            .AsNoTracking()
            .SingleAsync(a => a.Id == result.RunAttemptId, ct);

    public Task<Card?> FindCardWithColumnsAsync(Guid cardId, CancellationToken ct) =>
        db.Cards
            .Include(c => c.BoardColumn)
            .Include(c => c.Board).ThenInclude(b => b.Columns)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct);

    public Task<Card?> FindCardWithOwnerSessionAsync(Guid cardId, CancellationToken ct) =>
        db.Cards
            .Include(c => c.OwnerSession)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct);
}
