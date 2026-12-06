using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9OrchestratorInstructionsSnapshotStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Active_holds_and_pins_are_untracked_and_card_labels_carry_the_board_name()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9702");
        var otherCard = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9703");
        ModelAvailabilityHold Hold(string alias, DateTime? until, DateTime hit, DateTime? cleared = null) => new()
        {
            Id = Guid.NewGuid(), Kind = AgentKind.ClaudeCode, ModelAlias = alias, Source = ModelAvailabilitySource.Manual,
            DisabledUntil = until, HitAt = hit, ClearedAt = cleared, Reason = "phase9",
        };
        var open = Hold("b-open", null, At.AddMinutes(-1));
        var later = Hold("a-later", At.AddHours(1), At.AddMinutes(-1));
        var newest = Hold("z-newest", At.AddHours(1), At);
        db.ModelAvailabilityHolds.AddRange(open, later, newest, Hold("elapsed", At, At.AddMinutes(-2)),
            Hold("cleared", null, At.AddMinutes(-2), At.AddMinutes(-1)));
        RoutingPin Pin(Guid? card, DateTime? notAfter, DateTime? cleared = null) => new()
        {
            Id = Guid.NewGuid(), CardId = card, Role = AgentTaskRole.Code, Provenance = RoutingPinProvenance.Human,
            Strength = RoutingPinStrength.Required, NotAfter = notAfter, ClearedAt = cleared, Reason = "phase9",
            CreatedAt = At, UpdatedAt = At,
        };
        var stageWide = Pin(null, null);
        var cardPin = Pin(cardId, At.AddDays(1));
        db.RoutingPins.AddRange(stageWide, cardPin, Pin(otherCard, At), Pin(null, null, At));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new OrchestratorInstructionsSnapshotStore(db);

        (await store.ListActiveHoldsAsync(At, default)).Select(h => h.Id).ShouldBe([newest.Id, later.Id, open.Id]);
        (await store.ListActivePinsAsync(At, default)).Select(p => p.Id).Order().ShouldBe(new[] { stageWide.Id, cardPin.Id }.Order());
        (await store.ListCardLabelsAsync([cardId, otherCard], default)).OrderBy(l => l.Identifier).ShouldBe([
            new PinnedCardLabel(cardId, "CARD-9702", "phase9"),
            new PinnedCardLabel(otherCard, "CARD-9703", "phase9"),
        ]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
