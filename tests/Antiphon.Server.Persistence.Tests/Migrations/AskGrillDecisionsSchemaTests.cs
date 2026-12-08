using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #183 grill decisions: after AddAskGrillDecisions the Asks table has the reminder and next-due columns (Q7) with their index,
/// AskPreferences has the per-author finding delivery, cap and minimum severity (Q5), and AskDeliveries has the digest-only flag. Each
/// round-trips through AppDbContext: a preference with its own severity (stored as its name), an ask due for its next step is listed
/// by the store's due query, and a digest-only delivery keeps its flag.
/// </summary>
[Category("Integration")]
public sealed class AskGrillDecisionsSchemaTests
{
    [Test]
    public async Task Migrated_grill_decision_columns_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261208212440_AddAskGrillDecisions");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || '.' || column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name IN ('Asks', 'AskPreferences', 'AskDeliveries')
            """).ToListAsync();
        columns.ShouldContain("Asks.RemindedAt:timestamp with time zone:YES");
        columns.ShouldContain("Asks.NextDueAt:timestamp with time zone:YES");
        columns.ShouldContain("AskPreferences.FindingDelivery:character varying:YES");
        columns.ShouldContain("AskPreferences.FindingMaxPerRound:integer:YES");
        columns.ShouldContain("AskPreferences.FindingMinSeverity:character varying:YES");
        columns.ShouldContain("AskDeliveries.DigestOnly:boolean:NO");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'Asks'
            """).ToListAsync();
        indexes.ShouldContain("IX_Asks_State_NextDueAt");

        var store = new AskStore(db);
        var now = new DateTime(2026, 12, 8, 21, 30, 0, DateTimeKind.Utc);
        await store.SavePreferenceAsync(new AskPreference
        {
            Login = "Jo", FindingDelivery = "digest", FindingMaxPerRound = 5, FindingMinSeverity = ReviewSeverity.Major, UpdatedAt = now,
        }, default);
        var jo = (await store.FindPreferenceAsync("jo", default)).ShouldNotBeNull();
        (jo.FindingDelivery, jo.FindingMaxPerRound, jo.FindingMinSeverity).ShouldBe(("digest", (int?)5, (ReviewSeverity?)ReviewSeverity.Major));
        (await db.Database.SqlQueryRaw<string>("""SELECT "FindingMinSeverity" AS "Value" FROM "AskPreferences" WHERE "Login" = 'jo'""").SingleAsync())
            .ShouldBe("Major");

        var ask = new Ask
        {
            Id = Guid.NewGuid(), Kind = "review-gate", SubjectKind = "review-gate", SubjectId = Guid.NewGuid().ToString("D"), Title = "A gate",
            DedupeKey = $"review-gate:{Guid.NewGuid():D}", CreatedBy = "antiphon", CreatedAt = now.AddHours(-5), UpdatedAt = now.AddHours(-5),
            NextDueAt = now.AddHours(-1), Recipients = [new AskRecipient { Id = Guid.NewGuid(), Login = "lee", Reason = "test", AddedAt = now }],
        };
        (await store.TryAddAsync(ask, default)).ShouldBeTrue();
        (await store.ListDueAsync(now, 10, default)).ShouldContain(ask.Id, "its next escalation step is due");
        (await store.ListDueAsync(now.AddHours(-2), 10, default)).ShouldNotContain(ask.Id);
        var tracked = (await store.FindAsync(ask.Id, tracked: true, default))!;
        tracked.RemindedAt = now;
        tracked.NextDueAt = now.AddHours(19);
        (await store.TrySaveAsync(default)).ShouldBeTrue();
        var reloaded = (await store.FindAsync(ask.Id, tracked: false, default))!;
        (reloaded.RemindedAt, reloaded.NextDueAt).ShouldBe(((DateTime?)now, (DateTime?)now.AddHours(19)));

        var chat = new AskChatStore(db);
        var linkId = Guid.NewGuid();
        await chat.AddDeliveryAsync(new AskDelivery
        {
            Id = Guid.NewGuid(), AskId = ask.Id, LinkId = linkId, Login = "lee", Provider = "slack", ConversationId = "D0LEE", SentVersion = 1, SentHash = "h",
            DigestOnly = true, CreatedAt = now, UpdatedAt = now,
        }, default);
        (await chat.ListDeliveriesAsync(ask.Id, default)).ShouldHaveSingleItem().DigestOnly.ShouldBeTrue();
    }
}
