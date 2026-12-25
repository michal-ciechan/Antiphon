using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #298: after AddStatsDigestPreference the AskPreferences table has a nullable StatsDigests column, and AskStore round-trips a
/// person's choice through AppDbContext: unset (null, the instance default), opted in (true) and opted out (false). A row saved before
/// the column (the chaser opt-out of GitHub #284) keeps null.
/// </summary>
[Category("Integration")]
public sealed class AskStatsDigestPreferenceSchemaTests
{
    [Test]
    public async Task Migrated_stats_digest_preference_is_nullable_and_round_trips_opted_in_out_and_unset()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261216005453_AddStatsDigestPreference");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'AskPreferences'
            """).ToListAsync();
        columns.ShouldContain("StatsDigests:boolean:YES");

        var store = new AskStore(db);
        var now = new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);
        await store.SavePreferenceAsync(new AskPreference { Login = "gina", Chasers = false, UpdatedAt = now }, default);
        await store.SavePreferenceAsync(new AskPreference { Login = "hal", StatsDigests = true, UpdatedAt = now }, default);
        await store.SavePreferenceAsync(new AskPreference { Login = "ivy", StatsDigests = false, UpdatedAt = now }, default);

        (await store.FindPreferenceAsync("gina", default)).ShouldNotBeNull().StatsDigests.ShouldBeNull("unset follows the instance");
        (await store.FindPreferenceAsync("HAL", default)).ShouldNotBeNull().StatsDigests.ShouldBe(true);
        (await store.FindPreferenceAsync("ivy", default)).ShouldNotBeNull().StatsDigests.ShouldBe(false);
    }
}
