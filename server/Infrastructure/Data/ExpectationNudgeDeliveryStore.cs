using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ExpectationNudgeDeliveryStore(AppDbContext db) : IExpectationNudgeDeliveryStore
{
    public Task<ExpectationNudge?> FindNudgeAsync(Guid id, CancellationToken ct) =>
        db.ExpectationNudges.AsNoTracking().SingleOrDefaultAsync(n => n.Id == id, ct);

    public Task<string> ResolveConfigDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing, CancellationToken ct) =>
        ExpectationConfigIdentity.ResolveAsync(db, directive, timing, ct);

    public Task<ExpectationNudgeAgent?> FindAgentAsync(Guid id, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == id)
            .Select(a => new ExpectationNudgeAgent(a.Id, a.IsPoolDelegate, a.PersistentSessionId))
            .SingleOrDefaultAsync(ct);

    public Task<ExpectationNudgeSession?> FindSessionAsync(Guid id, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == id)
            .Select(s => new ExpectationNudgeSession(s.StandingAgentId, s.Status, s.StartedAt))
            .SingleOrDefaultAsync(ct);

    public Task<DateTime?> ReadSessionStartAsync(Guid id, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == id)
            .Select(s => (DateTime?)s.StartedAt).SingleOrDefaultAsync(ct);

    public async Task<IReadOnlyList<ExpectationNudgeReceiptCandidate>> ListReceiptCandidatesAsync(
        Guid sessionId, long floor, CancellationToken ct) =>
        await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence > floor && t.Kind == TranscriptKinds.UserPrompt)
            .OrderBy(t => t.Sequence)
            .Select(t => new ExpectationNudgeReceiptCandidate(t.Text, t.Timestamp, t.CreatedAt, t.Sequence))
            .ToListAsync(ct);

    public Task<int> SetDebtOutcomeAsync(Guid id, ExpectationAttemptState from, ExpectationAttemptState to, DateTime now,
        CancellationToken ct) =>
        db.ExpectationNudges.Where(n => n.Id == id && n.AttemptState == from)
            .ExecuteUpdateAsync(u => u
                .SetProperty(n => n.AttemptState, to)
                .SetProperty(n => n.AttemptStartedAt, n => to == ExpectationAttemptState.Refused ? null : n.AttemptStartedAt)
                .SetProperty(n => n.AnswerDueAt, n => to == ExpectationAttemptState.Refused ? null : n.AnswerDueAt)
                .SetProperty(n => n.OperatorOutboxState, n => n.OperatorOutboxState == ExpectationOperatorOutboxState.None
                    ? ExpectationOperatorOutboxState.Due
                    : n.OperatorOutboxState)
                .SetProperty(n => n.OperatorNextAttemptAt, n => n.OperatorOutboxState == ExpectationOperatorOutboxState.None
                    ? now
                    : n.OperatorNextAttemptAt)
                .SetProperty(n => n.OperatorFirstDueAt, n => n.OperatorFirstDueAt ?? now)
                .SetProperty(n => n.ConcurrencyToken, Guid.NewGuid()), ct);

    public async Task AddAuditAsync(Guid id, string text, string author, DateTime now, CancellationToken ct)
    {
        var nudge = await db.ExpectationNudges.AsNoTracking().Where(n => n.Id == id)
            .Select(n => new { n.AuditCommentId, n.CheckEventIdsJson }).SingleAsync(ct);
        await ExpectationAuditWriter.AddAsync(db, nudge.AuditCommentId, nudge.CheckEventIdsJson, text, author, now, ct);
    }

    public Task<ExpectationNudgeAuditTarget> ReadHoldAuditTargetAsync(Guid id, CancellationToken ct) =>
        db.ExpectationNudges.AsNoTracking().Where(n => n.Id == id)
            .Select(n => new ExpectationNudgeAuditTarget(n.DestinationSessionId, n.AuditCommentId, n.CheckEventIdsJson))
            .SingleAsync(ct);

    public Task AddHoldAuditAsync(ExpectationNudgeAuditTarget target, string text, string author, DateTime now,
        CancellationToken ct) =>
        ExpectationAuditWriter.AddAsync(db, target.AuditCommentId, target.CheckEventIdsJson, text, author, now, ct);
}
