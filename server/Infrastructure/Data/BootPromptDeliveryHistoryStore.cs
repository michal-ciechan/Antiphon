using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class BootPromptDeliveryHistoryStore(AppDbContext db) : IBootPromptDeliveryHistoryStore
{
    public void AddAudit(AuditRecord record) => db.AuditRecords.Add(record);

    public void RemoveLocalAudit(string summaryPrefix)
    {
        var attempt = db.AuditRecords.Local.SingleOrDefault(a =>
            a.EventType == AuditEventType.BootPromptDelivery && a.Summary.StartsWith(summaryPrefix, StringComparison.Ordinal));
        if (attempt is not null)
        {
            db.AuditRecords.Remove(attempt);
        }
    }

    public Task<List<BootPromptHistoryEntry>> ListHistoryAsync(string summaryPrefix, DateTime since, CancellationToken ct) =>
        db.AuditRecords.AsNoTracking()
            .Where(a => a.EventType == AuditEventType.BootPromptDelivery
                && a.CreatedAt >= since && a.Summary.StartsWith(summaryPrefix))
            .OrderBy(a => a.CreatedAt)
            .Select(a => new BootPromptHistoryEntry(a.CreatedAt, a.Summary))
            .ToListAsync(ct);
}
