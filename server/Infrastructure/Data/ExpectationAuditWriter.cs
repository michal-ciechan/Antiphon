using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal static class ExpectationAuditWriter
{
    internal const int MaxCheckDetailChars = 4000;

    /// <summary>
    /// One comment on the nudge's audit card and one Check note on each task the nudge's own Check
    /// notes were written on. Added to <paramref name="db"/>; the caller saves.
    /// </summary>
    public static async Task AddAsync(
        AppDbContext db, Guid auditCommentId, string checkEventIdsJson, string text, string author, DateTime now,
        CancellationToken ct)
    {
        var cardId = await db.CardComments.AsNoTracking()
            .Where(c => c.Id == auditCommentId)
            .Select(c => (Guid?)c.CardId)
            .FirstOrDefaultAsync(ct);
        if (cardId is { } card)
        {
            db.CardComments.Add(new CardComment
            {
                Id = Guid.NewGuid(),
                CardId = card,
                Body = text,
                Author = author,
                Origin = CardCommentOrigin.Antiphon,
                CreatedAt = now,
            });
        }

        var checkIds = CheckEventIds(checkEventIdsJson);
        if (checkIds.Length == 0)
            return;
        var tasks = await db.AgentTaskEvents.AsNoTracking()
            .Where(e => checkIds.Contains(e.Id))
            .Select(e => e.AgentTaskId)
            .Distinct()
            .ToListAsync(ct);
        var detail = text.Length <= MaxCheckDetailChars
            ? text
            : text[..MaxCheckDetailChars];
        foreach (var task in tasks)
        {
            db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = task,
                Type = AgentTaskEventType.Check,
                At = now,
                Detail = detail,
            });
        }
    }

    private static Guid[] CheckEventIds(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Guid[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
