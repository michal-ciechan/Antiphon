using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="ModelAvailabilityStore"/> against Postgres: live, sweepable and per-alias
/// reads, a staged hold invisible until saved, and a staged hold committed by the caller's own save of the context.
/// </summary>
[Category("Integration")]
public sealed class ModelAvailabilityStoreTests
{
    [Test]
    public async Task Reads_holds_and_commits_staged_holds_with_the_context()
    {
        // The live and sweepable lists are global, so the test owns an isolated clone.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        ModelAvailabilityHold Hold(string alias, DateTime? until, ModelAvailabilitySource source = ModelAvailabilitySource.Manual) => new()
        {
            Id = Guid.NewGuid(), Kind = AgentKind.ClaudeCode, ModelAlias = alias, Source = source,
            DisabledUntil = until, HitAt = now, Reason = "phase9",
        };
        var live = Hold("opus", now.AddHours(1));
        var elapsed = Hold("sonnet", now.AddHours(-1));
        var legacy = Hold("haiku", null, ModelAvailabilitySource.AutoDetected);
        var wide = Hold("*", null);
        await using (var db = new AppDbContext(options))
        {
            db.ModelAvailabilityHolds.AddRange(live, elapsed, legacy, wide);
            await db.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
        {
            var store = new ModelAvailabilityStore(db);
            (await store.ListLiveAsync(now, CancellationToken.None)).Select(h => h.ModelAlias).ToArray()
                .ShouldBe(["*", "haiku", "opus"]);
            (await store.LiveKeysAsync(now, CancellationToken.None)).Count.ShouldBe(3);
            (await store.ListSweepableAsync(now, CancellationToken.None)).Select(h => h.ModelAlias).Order(StringComparer.Ordinal)
                .ShouldBe(["haiku", "sonnet"]);
            (await store.FindOpenAsync(AgentKind.ClaudeCode, "opus", CancellationToken.None)).ShouldNotBeNull().Id.ShouldBe(live.Id);
            (await store.ListOpenForAliasAsync(AgentKind.ClaudeCode, "opus", "*", CancellationToken.None))
                .Select(h => h.ModelAlias).Order(StringComparer.Ordinal).ShouldBe(["*", "opus"]);

            store.Add(Hold("fable", now.AddHours(2)));
            (await store.FindOpenAsync(AgentKind.ClaudeCode, "fable", CancellationToken.None))
                .ShouldBeNull("a staged hold is not visible to a read");
            await db.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
            (await db.ModelAvailabilityHolds.AsNoTracking().AnyAsync(h => h.ModelAlias == "fable")).ShouldBeTrue(
                "the caller's save of the shared context commits the staged hold");
    }
}
