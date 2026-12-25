using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #183 phase 3: after AddAskPreferences the AskPreferences table exists with its columns and key, and AskStore round-trips a
/// person's preferences through AppDbContext: none stored means the defaults (null), a save keys the login lower-case, a second save
/// updates the same row, and only the logins that opted out of finding asks are listed as opted out.
/// </summary>
[Category("Integration")]
public sealed class AskPreferencesSchemaTests
{
    [Test]
    public async Task Migrated_ask_preferences_round_trip_and_list_the_finding_opt_outs()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261208135749_AddAskPreferences");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'AskPreferences'
            """).ToListAsync();
        // Phase 4 (AddAskQuietHours) adds its own columns; AskQuietHoursSchemaTests checks those.
        foreach (var column in new[] { "Login:character varying:NO", "FindingAsks:boolean:NO", "UpdatedAt:timestamp with time zone:NO" })
            columns.ShouldContain(column);
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'AskPreferences'
            """).ToListAsync();
        indexes.ShouldContain("PK_AskPreferences");

        var store = new AskStore(db);
        var now = new DateTime(2026, 12, 8, 14, 0, 0, DateTimeKind.Utc);
        (await store.FindPreferenceAsync("fiona", default)).ShouldBeNull("nothing stored: the defaults");

        await store.SavePreferenceAsync(new AskPreference { Login = "Fiona", FindingAsks = false, UpdatedAt = now }, default);
        var saved = (await store.FindPreferenceAsync("FIONA", default)).ShouldNotBeNull();
        (saved.Login, saved.FindingAsks).ShouldBe(("fiona", false));
        await store.SavePreferenceAsync(new AskPreference { Login = "kim", FindingAsks = true, UpdatedAt = now }, default);
        (await store.ListFindingOptOutsAsync(["Fiona", "kim", "lee"], default)).ShouldBe(["fiona"]);

        await store.SavePreferenceAsync(new AskPreference { Login = "fiona", FindingAsks = true, UpdatedAt = now.AddMinutes(1) }, default);
        (await db.Set<AskPreference>().CountAsync()).ShouldBe(2, "the second save updates the same row");
        (await store.FindPreferenceAsync("fiona", default)).ShouldNotBeNull().UpdatedAt.ShouldBe(now.AddMinutes(1));
        (await store.ListFindingOptOutsAsync(["fiona", "kim"], default)).ShouldBeEmpty();
    }
}
