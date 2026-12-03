using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ExpectationOperatorDeliveryStore(AppDbContext db) : IExpectationOperatorDeliveryStore
{
    public Task<string> ResolveDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing, CancellationToken ct) =>
        ExpectationConfigIdentity.ResolveAsync(db, directive, timing, ct);

    public Task<List<Guid>> ReadDueIdsAsync(string directiveId, string digest, DateTime now, int repeatMinutes, CancellationToken ct) =>
        db.ExpectationNudges.AsNoTracking()
            .Where(n => n.DirectiveId == directiveId && n.ConfigDigest == digest
                && n.AnsweredAt == null
                && (n.OperatorOutboxState == ExpectationOperatorOutboxState.Due
                    || (n.OperatorOutboxState == ExpectationOperatorOutboxState.Published
                        && n.OperatorPublishedAt != null
                        && n.OperatorPublishedAt <= now.AddMinutes(-repeatMinutes))))
            .OrderBy(n => n.OperatorNextAttemptAt).ThenBy(n => n.CreatedAt)
            .Select(n => n.Id).Take(50).ToListAsync(ct);

    public Task<ExpectationOperatorChannel?> FindEnabledChannelAsync(Guid id, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().Where(c => c.Id == id && c.Enabled)
            .Select(c => new ExpectationOperatorChannel(c.Id, c.Provider, c.ExternalId)).SingleOrDefaultAsync(ct);

    public Task<ExpectationOperatorRoute?> FindRouteAsync(Guid id, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().Where(c => c.Id == id)
            .Select(c => new ExpectationOperatorRoute(c.Enabled, c.Provider, c.ExternalId)).SingleOrDefaultAsync(ct);

    public Task<ExpectationNudge> ReadNudgeAsync(Guid id, CancellationToken ct) =>
        db.ExpectationNudges.AsNoTracking().SingleAsync(n => n.Id == id, ct);

    public Task<bool> HasOpenEpisodeAsync(Guid[] ids, string digest, CancellationToken ct) =>
        db.ExpectationEpisodes.AsNoTracking().AnyAsync(e => ids.Contains(e.Id)
            && e.ResolvedAt == null && e.ConfigDigest == digest, ct);

    public Task AddAuditAsync(Guid commentId, string checkEventIdsJson, string detail, string author, DateTime at, CancellationToken ct) =>
        ExpectationAuditWriter.AddAsync(db, commentId, checkEventIdsJson, detail, author, at, ct);

    public async Task AddNudgeAuditAsync(Guid id, string detail, string author, TimeProvider time, CancellationToken ct)
    {
        var nudge = await db.ExpectationNudges.AsNoTracking().Where(n => n.Id == id)
            .Select(n => new { n.AuditCommentId, n.CheckEventIdsJson }).SingleAsync(ct);
        await AddAuditAsync(nudge.AuditCommentId, nudge.CheckEventIdsJson, detail, author, time.GetUtcNow().UtcDateTime, ct);
    }
}
