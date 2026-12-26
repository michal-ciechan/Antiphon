using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Data;

internal static class LegacyMigrationChain
{
    internal const string MinimumVersion = "197eba7d5";
    internal const string LegacyTip = "20261128054109_AddReviewNodeExecutionWarnings";
    private const string Resource = "Antiphon.Server.LegacyMigrationChain.txt";
    private static readonly Lazy<IReadOnlyList<string>> Manifest = new(ReadManifest);

    internal static IReadOnlyList<string> LegacyIds => Manifest.Value;

    internal static void EnsureBaselineRecorded(AppDbContext db, ILogger logger, DatabaseRelease? release = null)
    {
        var baseline = db.Database.GetMigrations().First();
        if (!baseline.EndsWith("_Baseline", StringComparison.Ordinal))
            throw new InvalidOperationException("The first assembly migration must be the baseline.");

        var history = db.GetService<IHistoryRepository>();
        using var transaction = db.Database.BeginTransaction();
        // Serialize competing startup checks without creating anything in an unrecognized database.
        db.Database.ExecuteSqlRaw("SELECT pg_advisory_xact_lock(4720543371226013991)");
        var hasHistory = db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"__EFMigrationsHistory"') IS NOT NULL AS "Value"
            """).Single();
        if (hasHistory)
        {
            db.Database.ExecuteSqlRaw("""LOCK TABLE "__EFMigrationsHistory" IN SHARE ROW EXCLUSIVE MODE""");
            release?.EnsureCompatible(() => DatabaseRelease.ReadStamp(db));
            if (db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = {baseline}) AS "Value"
                """).Single())
                return;
        }

        var applied = hasHistory
            ? history.GetAppliedMigrations().Select(row => row.MigrationId).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        if (applied.Count == 0)
        {
            if (db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = current_schema() AND c.relkind IN ('r', 'p', 'f')
                        AND c.relname <> '__EFMigrationsHistory'
                        AND NOT ({hasHistory} AND c.relname = 'DatabaseReleaseStamps')
                ) AS "Value"
                """).Single())
                throw Incomplete("application tables exist without migration history", LegacyIds);

            if (!hasHistory && release?.Running is not null)
            {
                // Publish history and its restart marker together, before EF can commit any migration.
                db.Database.ExecuteSqlRaw(history.GetCreateScript());
                release.BeginInstallation(db);
                transaction.Commit();
            }
            return;
        }

        // All or nothing: without the baseline, the history must be exactly the frozen legacy chain.
        var missing = LegacyIds.Where(id => !applied.Contains(id)).ToArray();
        var unknown = applied.Where(id => !LegacyIds.Contains(id, StringComparer.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        if (missing.Length == LegacyIds.Count)
            throw Unknown("the history has neither the legacy chain nor the baseline", unknown);
        if (missing.Length != 0)
            throw Incomplete("the legacy history is partial", missing);
        if (unknown.Length != 0)
            throw Unknown("the legacy history has migrations after the expected tip " + LegacyTip, unknown);

        var productVersion = ProductInfo.GetVersion();
        db.Database.ExecuteSqlInterpolated($"""
            INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
            VALUES ({baseline}, {productVersion})
            """);
        transaction.Commit();
        logger.LogInformation("legacy-chain-cutover: baseline recorded {MigrationId}", baseline);
    }

    private static InvalidOperationException Unknown(string reason, IReadOnlyList<string> unknown) =>
        new($"legacy-chain-incomplete: {reason}. Unknown IDs: {string.Join(", ", unknown)}. "
            + $"This build starts only a database with no history, the whole legacy chain ending at {LegacyTip} "
            + $"(start {MinimumVersion} once to get there), or the baseline.");

    private static InvalidOperationException Incomplete(string reason, IReadOnlyList<string> missing) =>
        new($"legacy-chain-incomplete: {reason}. Missing IDs: {string.Join(", ", missing)}. "
            + $"Start {MinimumVersion} once to finish the legacy migrations, then start this build.");

    private static IReadOnlyList<string> ReadManifest()
    {
        using var stream = typeof(LegacyMigrationChain).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"Missing migration manifest resource {Resource}.");
        using var reader = new StreamReader(stream);
        var expectedHeader = $"# Minimum version: {MinimumVersion}; tip: {LegacyTip}";
        if (reader.ReadLine() != expectedHeader)
            throw new InvalidOperationException("The embedded legacy migration manifest has an unexpected header.");

        var ids = new List<string>();
        while (reader.ReadLine() is { } id)
        {
            if (id.Length == 0 || (ids.Count != 0 && string.CompareOrdinal(ids[^1], id) >= 0))
                throw new InvalidOperationException("The embedded legacy migration IDs must be nonempty and strictly ordered.");
            ids.Add(id);
        }
        if (ids.Count == 0 || ids[^1] != LegacyTip)
            throw new InvalidOperationException("The embedded legacy migration manifest has an unexpected tip.");
        return ids.AsReadOnly();
    }
}
