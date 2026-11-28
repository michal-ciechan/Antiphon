using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Migrations.Tests;

internal static class ReviewEngineDetach
{
    /// <summary>The review engine migration. Its Down throws, so a rewind detaches an empty copy instead.</summary>
    public const string ReviewEngineMigration = "20261122173647_AddReviewEngine";

    /// <summary>The message <c>AddReviewEngine.Down</c> throws, which the detach repeats for stored rows.</summary>
    public const string ReviewEngineDowngradeRefusal = "Review engine tables cannot be discarded by a downgrade.";

    /// <summary>Every table <c>AddReviewEngine</c> creates, dependents before the tables they reference.</summary>
    public static readonly string[] ReviewEngineTables =
    [
        "ReviewContextPacks", "ReviewFindingEvents", "ReviewGatePasses", "ReviewIterations", "ReviewNodeExecutions",
        "ReviewPackLedgerEntries", "ReviewFindings", "ReviewGates", "ReviewRuns", "ReviewSubjects",
        "ReviewWorkflowRevisions",
    ];

    private static readonly string ReviewEngineRowsSql =
        "SELECT (" + string.Join(" OR ", ReviewEngineTables.Select(t => $"EXISTS (SELECT 1 FROM \"{t}\")"))
        + ")::int AS \"Value\"";

    private static readonly string ReviewEngineDetachSql =
        string.Concat(ReviewEngineTables.Select(t => $"DROP TABLE IF EXISTS \"{t}\";\n"))
        + $"DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '{ReviewEngineMigration}';";

    /// <summary>
    /// <c>AddReviewEngine.Down</c> always throws. A tip clone whose review engine tables are all
    /// empty drops every one of them and the history row here. A stored review row in any of them is
    /// refused with that same message; this helper does not call Down and does not discard the rows.
    /// </summary>
    public static async Task DetachReviewEngineAsync(AppDbContext db, CancellationToken ct = default)
    {
        var present = await db.Database.SqlQueryRaw<int>("""
            SELECT count(*)::int AS "Value" FROM information_schema.tables
            WHERE table_schema = current_schema() AND table_name = 'ReviewRuns'
            """).SingleAsync(ct);
        if (present == 0)
            return;

        var recorded = await db.Database.SqlQueryRaw<int>(ReviewEngineRowsSql).SingleAsync(ct);
        if (recorded > 0)
            throw new NotSupportedException(ReviewEngineDowngradeRefusal);

        await db.Database.ExecuteSqlRawAsync(ReviewEngineDetachSql, ct);
    }

}
