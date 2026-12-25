using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ExpectationResponseStore(AppDbContext db) : IExpectationResponseStore
{
    public Task<string> ResolveDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing, CancellationToken ct) =>
        ExpectationConfigIdentity.ResolveAsync(db, directive, timing, ct);

    public async Task<List<ExpectationNudge>> ReadRotatedPageAsync(
        string directiveId, bool published, DateTime now, int pageSize, CancellationToken ct)
    {
        var unanswered = db.ExpectationNudges.AsNoTracking()
            .Where(n => n.DirectiveId == directiveId && n.AnsweredAt == null);
        var query = published
            ? unanswered.Where(n => n.OperatorOutboxState == ExpectationOperatorOutboxState.Published)
            : unanswered.Where(n => n.OperatorOutboxState != ExpectationOperatorOutboxState.Published
                && n.OperatorOutboxState != ExpectationOperatorOutboxState.Suppressed);
        var count = await query.CountAsync(ct);
        var pageCount = Math.Max(1, (count + pageSize - 1) / pageSize);
        var page = (int)((now.Ticks / TimeSpan.TicksPerMinute) % pageCount);
        return await query.OrderBy(n => n.CreatedAt).ThenBy(n => n.Id)
            .Skip(page * pageSize).Take(pageSize).ToListAsync(ct);
    }

    public Task<DateTime?> FindSessionStartAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => (DateTime?)s.StartedAt).SingleOrDefaultAsync(ct);

    public Task<List<TranscriptEntry>> ReadPromptsAsync(Guid sessionId, long after, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId && t.Sequence > after
            && t.Kind == TranscriptKinds.UserPrompt).OrderBy(t => t.Sequence).ToListAsync(ct);

    public Task<long?> FindNextPromptAsync(Guid sessionId, long after, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId && t.Sequence > after
            && (t.Kind == TranscriptKinds.UserPrompt || t.Kind == TranscriptKinds.QueuedUserPrompt))
            .OrderBy(t => t.Sequence).Select(t => (long?)t.Sequence).FirstOrDefaultAsync(ct);

    public Task<List<TranscriptEntry>> ReadAnswersAsync(Guid sessionId, long after, long? before, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId && t.Sequence > after
            && (before == null || t.Sequence < before) && t.Kind == TranscriptKinds.AssistantText)
            .OrderBy(t => t.Sequence).ToListAsync(ct);

    public Task<int> TryRecordAnswerAsync(Guid nudgeId, long sequence, DateTime at, CancellationToken ct) =>
        db.ExpectationNudges.Where(n => n.Id == nudgeId && n.AnsweredAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(n => n.AnsweredAt, at)
                .SetProperty(n => n.AnsweredSequence, sequence)
                .SetProperty(n => n.OperatorOutboxState,
                    n => n.OperatorOutboxState == ExpectationOperatorOutboxState.Published
                        ? ExpectationOperatorOutboxState.Published
                        : ExpectationOperatorOutboxState.Suppressed), ct);

    public Task<ExpectationResponsePublication> ReadPublicationAsync(Guid nudgeId, CancellationToken ct) =>
        db.ExpectationNudges.AsNoTracking().Where(n => n.Id == nudgeId)
            .Select(n => new ExpectationResponsePublication(n.OperatorOutboxState, n.OperatorPublicationOrdinal))
            .SingleAsync(ct);

    public async Task AddAuditAsync(Guid nudgeId, string detail, string author, TimeProvider time, CancellationToken ct)
    {
        var row = await db.ExpectationNudges.AsNoTracking().Where(n => n.Id == nudgeId)
            .Select(n => new { n.AuditCommentId, n.CheckEventIdsJson }).SingleAsync(ct);
        await ExpectationAuditWriter.AddAsync(db, row.AuditCommentId, row.CheckEventIdsJson,
            detail, author, time.GetUtcNow().UtcDateTime, ct);
    }
}
