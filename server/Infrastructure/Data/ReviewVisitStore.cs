using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>One row per pull request and person, written in one statement so two tabs that open at once do not collide.</summary>
public sealed class ReviewVisitStore(AppDbContext db) : IReviewVisitStore
{
    public async Task<DateTime?> SeenAsync(string prKey, string login, DateTime now, TimeSpan sameVisit, CancellationToken ct)
    {
        var newVisitBefore = now - sameVisit;
        var rows = await db.Database.SqlQuery<DateTime?>($"""
            INSERT INTO "ReviewPrVisits" AS v ("PrKey", "Login", "SeenAt", "PreviousAt")
            VALUES ({prKey}, {login}, {now}, NULL)
            ON CONFLICT ("PrKey", "Login") DO UPDATE SET
                "PreviousAt" = CASE WHEN v."SeenAt" < {newVisitBefore} THEN v."SeenAt" ELSE v."PreviousAt" END,
                "SeenAt" = GREATEST(v."SeenAt", EXCLUDED."SeenAt")
            RETURNING "PreviousAt" AS "Value"
            """).ToListAsync(ct);
        return rows[0];
    }
}
