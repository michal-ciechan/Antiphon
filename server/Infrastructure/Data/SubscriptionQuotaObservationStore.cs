using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SubscriptionQuotaObservationStore(AppDbContext db) : ISubscriptionQuotaObservationStore
{
    internal const string PrimaryKey = "PK_SubscriptionQuotaObservations";

    public async Task<IReadOnlyDictionary<Guid, DateTime>> LatestSlotsAsync(
        IReadOnlyList<CodexQuotaEnrollment> enrollments, CancellationToken ct)
    {
        var ids = enrollments.Select(e => e.BindingId).ToArray();
        var generations = enrollments.Select(e => e.Generation).ToArray();

        // One reverse index lookup per exact generation. A retained history or a retired
        // generation cannot expand the amount of history read in the standing sweep.
        var slots = await db.Database.SqlQuery<LatestSlot>($"""
            SELECT binding.id AS "BindingId", latest."SlotAt"
            FROM unnest({ids}, {generations}) AS binding(id, generation)
            CROSS JOIN LATERAL (
                SELECT "SlotAt"
                FROM "SubscriptionQuotaObservations"
                WHERE "BindingId" = binding.id AND "Generation" = binding.generation
                ORDER BY "SlotAt" DESC LIMIT 1
            ) latest
            """).ToListAsync(ct);

        return slots.ToDictionary(s => s.BindingId, s => s.SlotAt);
    }

    public async Task<bool> TryRecordAsync(SubscriptionQuotaObservation observation, CancellationToken ct)
    {
        db.SubscriptionQuotaObservations.Add(observation);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: PrimaryKey })
        {
            // A second host may have attempted this same slot. Its committed result wins.
            db.Entry(observation).State = EntityState.Detached;
            return false;
        }
    }

    private sealed record LatestSlot(Guid BindingId, DateTime SlotAt);
}
