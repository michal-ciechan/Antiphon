using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ExpectationWatchdogStatusStore(AppDbContext db) : IExpectationWatchdogStatusStore
{
    public Task<Guid> FindBoardIdAsync(Guid boardId, CancellationToken ct) =>
        db.Boards.AsNoTracking().Where(b => b.Id == boardId)
            .Select(b => b.Id).SingleOrDefaultAsync(ct);

    public Task<string> ResolveConfigDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing,
        CancellationToken ct) =>
        ExpectationConfigIdentity.ResolveAsync(db, directive, timing, ct);

    public Task<ExpectationWatchState?> FindWatchStateAsync(string directiveId, CancellationToken ct) =>
        db.ExpectationWatchStates.AsNoTracking()
            .SingleOrDefaultAsync(s => s.DirectiveId == directiveId, ct);

    public Task<List<ExpectationStatusEpisode>> ListEpisodesAsync(string directiveId, int skip, int take,
        CancellationToken ct) =>
        db.ExpectationEpisodes.AsNoTracking()
            .Where(e => e.DirectiveId == directiveId)
            .OrderByDescending(e => e.FirstObservedAt).ThenByDescending(e => e.Id)
            .Skip(skip).Take(take + 1)
            .Select(e => new ExpectationStatusEpisode(e.Id, e.SubjectKey, e.Kind.ToString(),
                e.FirstObservedAt, e.LastObservedAt, e.ResolvedAt, e.Evidence))
            .ToListAsync(ct);

    public Task<List<ExpectationStatusNudge>> ListNudgesAsync(string directiveId, int skip, int take, CancellationToken ct) =>
        db.ExpectationNudges.AsNoTracking()
            .Where(n => n.DirectiveId == directiveId)
            .OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
            .Skip(skip).Take(take)
            .Select(n => new ExpectationStatusNudge(n.Id, n.Ordinal, n.CreatedAt,
                n.AttemptState.ToString(), n.AttemptStartedAt, n.AnswerDueAt,
                n.ReceiptAt, n.ReceiptSequence, n.AnsweredAt, n.AnsweredSequence,
                n.OperatorOutboxState.ToString(), n.OperatorAttemptCount, n.OperatorNextAttemptAt,
                n.OperatorPublishedAt, n.AuditCommentId))
            .ToListAsync(ct);

    public Task<List<Guid>> ListBoardCardIdsAsync(Guid boardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.BoardId == boardId)
            .Select(c => c.Id).ToListAsync(ct);

    public async Task<List<ExpectationStatusTaskRow>> ListCardTasksAsync(List<Guid> cardIds, CancellationToken ct) =>
        (await db.AgentTasks.AsNoTracking().Where(t => t.CardId != null
                && cardIds.Contains(t.CardId.Value))
            .Select(t => new { t.RunnerId, t.Status }).ToListAsync(ct))
        .Select(t => new ExpectationStatusTaskRow(t.RunnerId, t.Status)).ToList();
}
