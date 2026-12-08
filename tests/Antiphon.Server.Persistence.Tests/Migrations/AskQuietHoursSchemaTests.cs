using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #183 phase 4: after AddAskQuietHours the AskPreferences table has the quiet hours, time zone, digest interval, last digest
/// and held-since columns, and AskStore round-trips them through AppDbContext. The preferences of several logins are listed
/// case-insensitively, and a login with none is absent.
/// </summary>
[Category("Integration")]
public sealed class AskQuietHoursSchemaTests
{
    [Test]
    public async Task Migrated_quiet_hours_and_digest_columns_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261208142307_AddAskQuietHours");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'AskPreferences'
            """).ToListAsync();
        columns.ShouldContain("QuietHours:character varying:YES");
        columns.ShouldContain("TimeZone:character varying:YES");
        columns.ShouldContain("DigestMinutes:integer:NO");
        columns.ShouldContain("LastDigestAt:timestamp with time zone:YES");
        columns.ShouldContain("HeldSince:timestamp with time zone:YES");

        var store = new AskStore(db);
        var now = new DateTime(2026, 12, 8, 22, 30, 0, DateTimeKind.Utc);
        await store.SavePreferenceAsync(new AskPreference
        {
            Login = "Fiona", QuietHours = "22:00-07:00", TimeZone = "Europe/London", DigestMinutes = 60, LastDigestAt = now, HeldSince = now, UpdatedAt = now,
        }, default);
        await store.SavePreferenceAsync(new AskPreference { Login = "kim", UpdatedAt = now }, default);

        var listed = await store.ListPreferencesAsync(["FIONA", "kim", "lee"], default);
        listed.Select(p => p.Login).OrderBy(l => l).ShouldBe(["fiona", "kim"]);
        var fiona = listed.Single(p => p.Login == "fiona");
        (fiona.QuietHours, fiona.TimeZone, fiona.DigestMinutes, fiona.LastDigestAt, fiona.HeldSince, fiona.FindingAsks)
            .ShouldBe(("22:00-07:00", "Europe/London", 60, now, now, true));
        var kim = listed.Single(p => p.Login == "kim");
        (kim.QuietHours, kim.DigestMinutes, kim.HeldSince).ShouldBe((null, 0, null));
    }
}
