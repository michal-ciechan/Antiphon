using System.Text.RegularExpressions;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
public sealed class BaselineEquivalenceTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    internal static readonly string FixtureSql =
        Path.Combine(RepoRoot, "tests/Antiphon.Migrations.Tests/Fixtures/legacy-chain.sql");
    private static readonly string LegacyIds = Path.Combine(RepoRoot, "server/Migrations/legacy-chain.txt");

    private static string FindRepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Antiphon.sln")))
                return directory.FullName;
        throw new DirectoryNotFoundException("The baseline equivalence tests must run from a build in the Antiphon checkout.");
    }

    [Test]
    public async Task Frozen_chain_matches_the_fixture_ledger(CancellationToken ct)
    {
        var manifest = await File.ReadAllLinesAsync(LegacyIds, ct);
        var ids = manifest.Skip(1).ToArray();
        manifest[0].ShouldBe($"# Minimum version: 197eba7d5; tip: {ids[^1]}");

        ids.ShouldBe(ids.Order(StringComparer.Ordinal).Distinct().ToArray());
        ids.ShouldBe(LegacyMigrationChain.LegacyIds);

        var fixture = await File.ReadAllTextAsync(FixtureSql, ct);
        var inserts = Regex.Matches(fixture,
            """
            INSERT INTO "__EFMigrationsHistory" \("MigrationId", "ProductVersion"\)\s+VALUES \('([^']+)', '[^']+'\);
            """);
        inserts.Select(match => match.Groups[1].Value).ToArray().ShouldBe(ids);
    }

    [Test]
    public async Task Frozen_chain_and_assembly_produce_the_same_schema_and_data(CancellationToken ct)
    {
        await using var legacy = await MigrationDatabase.CreateEmptyAsync(ct);
        await MigrationDatabase.ApplySqlFixtureAsync(legacy, FixtureSql, ct);
        await using var assembly = await MigrationDatabase.CreateEmptyAsync(ct);
        await using var db = MigrationDatabase.Open(assembly.ConnectionString);
        await db.Database.MigrateAsync(db.Database.GetMigrations().First(), ct);
        await using var legacyDb = MigrationDatabase.Open(legacy.ConnectionString);
        (await legacyDb.Database.GetAppliedMigrationsAsync(ct))
            .ShouldBe((await File.ReadAllLinesAsync(LegacyIds, ct)).Skip(1));

        var expected = await CaptureAsync(assembly, ct);
        var actual = await CaptureAsync(legacy, ct);
        Differences(expected, actual).ShouldBeEmpty();
    }

    [Test]
    [Arguments("trigger")]
    [Arguments("function")]
    [Arguments("seed")]
    [Arguments("check")]
    public async Task Comparison_reports_the_changed_object_or_row(string witness, CancellationToken ct)
    {
        await using var legacy = await MigrationDatabase.CreateEmptyAsync(ct);
        await MigrationDatabase.ApplySqlFixtureAsync(legacy, FixtureSql, ct);
        await using var db = MigrationDatabase.Open(legacy.ConnectionString);
        LegacyMigrationChain.EnsureBaselineRecorded(db, NullLogger.Instance);
        await db.Database.MigrateAsync(ct);
        await using var assembly = await MigrationDatabase.CloneTipAsync();
        var expected = await CaptureAsync(assembly, ct);
        Differences(expected, await CaptureAsync(legacy, ct)).ShouldBeEmpty();

        var (sql, preciseDifferences) = witness switch
        {
            "trigger" => (
                """DROP TRIGGER c1915_truncate ON "TranscriptEntries" """,
                new[]
                {
                    "catalog missing from fixture: trigger:TranscriptEntries:c1915_truncate:O",
                    "dump missing from fixture: -- Name: TranscriptEntries c1915_truncate; Type: TRIGGER;",
                }),
            "function" => (
                """
                CREATE OR REPLACE FUNCTION c1915_truncate() RETURNS trigger LANGUAGE plpgsql
                AS $body$ BEGIN RETURN NULL; END $body$
                """,
                new[]
                {
                    "catalog missing from fixture: function:public.c1915_truncate():CREATE OR REPLACE FUNCTION",
                    "catalog extra in fixture: function:public.c1915_truncate():CREATE OR REPLACE FUNCTION",
                    "dump extra in fixture: -- Name: c1915_truncate(); Type: FUNCTION;",
                }),
            "seed" => (
                """DELETE FROM "Users" WHERE "Id" = 'a0000000-0000-0000-0000-000000000001'""",
                new[] { """rows missing from fixture: public."Users": {"Id":"a0000000-0000-0000-0000-000000000001",""" }),
            "check" => (
                """
                ALTER TABLE "CardRelationships" DROP CONSTRAINT "CK_CardRelationships_NotSelf",
                    ADD CONSTRAINT "CK_CardRelationships_NotSelf" CHECK ("CardId" = "RelatedCardId")
                """,
                new[]
                {
                    """catalog extra in fixture: constraint-definition:CardRelationships:CK_CardRelationships_NotSelf:CHECK (("CardId" = "RelatedCardId"))""",
                }),
            _ => throw new ArgumentOutOfRangeException(nameof(witness), witness, null),
        };
        await db.Database.ExecuteSqlRawAsync(sql, ct);

        var differences = Differences(expected, await CaptureAsync(legacy, ct)).ToArray();
        foreach (var precise in preciseDifferences)
            differences.ShouldContain(diff => diff.StartsWith(precise, StringComparison.Ordinal), string.Join('\n', differences));
        if (witness == "function")
            differences.ShouldContain(diff => diff.StartsWith("catalog extra in fixture: function:", StringComparison.Ordinal)
                && diff.Contains("BEGIN RETURN NULL; END", StringComparison.Ordinal));
        if (witness == "check")
            differences.ShouldContain(diff => diff.StartsWith("dump extra in fixture:", StringComparison.Ordinal)
                && diff.Contains("""CONSTRAINT "CK_CardRelationships_NotSelf" CHECK (("CardId" = "RelatedCardId"))""",
                    StringComparison.Ordinal));
    }

    internal sealed record Snapshot(List<string> Catalog, string[] Dump, List<string> Rows);

    internal static async Task<Snapshot> CaptureAsync(IsolatedTestSchema database, CancellationToken ct)
    {
        await using var db = MigrationDatabase.Open(database.ConnectionString);
        var catalog = await WholeMigrationHistoryTests.CatalogAsync(db, ct);
        var dump = await MigrationDatabase.DumpSchemaAsync(database, ct);
        return new Snapshot(catalog, NormalizeDump(dump), await RowsAsync(db, ct));
    }

    private static string[] NormalizeDump(string dump)
    {
        // pg_dump emits objects in dependency order, which can vary with their creation order.
        // Compare complete object blocks, retaining ownership, ACLs, comments and function bodies.
        var blocks = Regex.Split(dump.ReplaceLineEndings("\n"),
            "(?m)^--\n(?=-- (?:Name: .*; Type: .*; Schema: .*; Owner: .*\n--\n|PostgreSQL database dump complete\n))");
        // Recent pg_dump versions pair these psql commands with a random key.
        blocks[0] = Regex.Replace(blocks[0], """(?m)^\\restrict \S+\n""", "");
        blocks[^1] = Regex.Replace(blocks[^1], """(?m)^\\unrestrict \S+\n""", "");
        return blocks.Select(block => block.Trim('\n')).ToArray();
    }

    private static async Task<List<string>> RowsAsync(AppDbContext db, CancellationToken ct)
    {
        var tables = await db.Database.SqlQueryRaw<string>("""
            SELECT format('%I.%I', n.nspname, c.relname) AS "Value"
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname NOT IN ('pg_catalog', 'information_schema')
                AND n.nspname NOT LIKE 'pg_toast%' AND n.nspname NOT LIKE 'pg_temp%'
                AND c.relkind IN ('r', 'p') AND c.relname <> '__EFMigrationsHistory'
            ORDER BY n.nspname, c.relname
            """).ToListAsync(ct);
        var rows = new List<string>();
        foreach (var table in tables)
        {
            // The catalog supplies both identifiers via format('%I.%I'); ONLY avoids counting
            // an inherited or partition row twice. The comparison retains duplicate rows.
            var sql = $"SELECT row_to_json(t)::text AS \"Value\" FROM ONLY {table} t";
            var values = await db.Database.SqlQueryRaw<string>(sql).ToListAsync(ct);
            rows.AddRange(values.Select(value => $"{table}: {value}"));
        }
        return rows;
    }

    internal static IEnumerable<string> Differences(Snapshot expected, Snapshot actual) =>
        Compare("catalog", expected.Catalog, actual.Catalog)
            .Concat(Compare("dump", expected.Dump, actual.Dump))
            .Concat(Compare("rows", expected.Rows, actual.Rows));

    private static IEnumerable<string> Compare(string source, IEnumerable<string> expected, IEnumerable<string> actual)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in expected)
            counts[entry] = counts.GetValueOrDefault(entry) + 1;
        foreach (var entry in actual)
            counts[entry] = counts.GetValueOrDefault(entry) - 1;
        foreach (var (entry, count) in counts)
        {
            if (count > 0)
                yield return $"{source} missing from fixture: {entry} (count {count})";
            if (count < 0)
                yield return $"{source} extra in fixture: {entry} (count {-count})";
        }
    }
}
