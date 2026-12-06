using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RoutingPinStoreTests
{
    [Test]
    public async Task Pin_agent_and_card_reads_filter_order_and_track_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0305");
        var otherCard = await Phase9Rows.AddCardAsync(db, boardId, "CARD-0306");
        var at = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
        RoutingPin Pin(Guid? card, AgentTaskRole role, DateTime? notAfter = null, DateTime? cleared = null) => new()
        {
            Id = Guid.NewGuid(), CardId = card, Role = role, Reason = "pin", NotAfter = notAfter, ClearedAt = cleared,
            CreatedAt = at, UpdatedAt = at,
        };
        var cardCode = Pin(cardId, AgentTaskRole.Code);
        var stageCode = Pin(null, AgentTaskRole.Code, notAfter: at.AddMinutes(-1));
        var stagePlan = Pin(null, AgentTaskRole.Plan);
        var otherCode = Pin(otherCard, AgentTaskRole.Code);
        var cleared = Pin(cardId, AgentTaskRole.Plan, cleared: at);
        var store = new RoutingPinStore(db);
        foreach (var pin in new[] { cardCode, stageCode, stagePlan, otherCode, cleared })
            store.Add(pin);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "pin-phase9", Slug = "pin-phase9", WorkingDirectory = Path.GetTempPath(),
            Details = "phase9", Status = AgentStatus.Running, ModelLevel = AgentModelLevel.Frontier, IsPoolDelegate = true,
            CreatedAt = at, UpdatedAt = at,
        };
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var grain = await store.ListActiveForGrainAsync(cardId, AgentTaskRole.Code, default);
        grain.Select(p => p.Id).ShouldBe([cardCode.Id]);
        db.Entry(grain[0]).State.ShouldBe(EntityState.Unchanged);
        (await store.ListActiveForGrainAsync(null, AgentTaskRole.Code, default)).Select(p => p.Id).ShouldBe([stageCode.Id]);
        (await store.ListActiveForGrainAsync(cardId, AgentTaskRole.Plan, default)).ShouldBeEmpty("a cleared pin is not active");
        db.ChangeTracker.Clear();

        (await store.ListActiveAsync(cardId, AgentTaskRole.Code, default)).Select(p => p.Id).ToHashSet()
            .SetEquals([cardCode.Id, stageCode.Id]).ShouldBeTrue();
        var all = await store.ListActiveAsync(null, null, default);
        all.Count.ShouldBe(4);
        all.Select(p => p.Role).ShouldBe(all.Select(p => p.Role).Order());
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var expired = await store.ListExpiredAsync(at, default);
        expired.Select(p => p.Id).ShouldBe([stageCode.Id]);
        db.Entry(expired[0]).State.ShouldBe(EntityState.Unchanged);
        (await store.FindAsync(cleared.Id, default))!.ClearedAt.ShouldBe(at);
        db.ChangeTracker.Clear();

        (await store.ReadAgentAsync(agent.Id, default)).ShouldBe(new(agent.Id, "pin-phase9", true));
        (await store.ReadAgentAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.CardExistsAsync(cardId, default)).ShouldBeTrue();
        (await store.CardExistsAsync(Guid.NewGuid(), default)).ShouldBeFalse();
        (await store.ResolveCardIdentifierAsync("CARD-0306", default)).Match!.Id.ShouldBe(otherCard);
        (await store.ResolveCardIdentifierAsync("CARD-0999", default)).Match.ShouldBeNull();
        var names = await store.ReadIdentifiersAsync([cardId, otherCard, Guid.NewGuid()], default);
        names.Count.ShouldBe(2);
        names[otherCard].ShouldBe("CARD-0306");
        (await store.ReadIdentifierAsync(cardId, default)).ShouldBe("CARD-0305");
        (await store.ReadIdentifierAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
