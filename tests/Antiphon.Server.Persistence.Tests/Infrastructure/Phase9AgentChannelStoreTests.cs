using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentChannelStoreTests
{
    [Test]
    public async Task Source_and_target_reads_filter_status_include_the_card_and_targets_stay_on_the_board()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var otherCard = await Phase9Rows.AddCardAsync(db, boardId, "CARD-0002");
        var (_, foreignCard) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var now = DateTime.UtcNow;
        var source = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, now);
        source.CardId = cardId;
        var running = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        running.CardId = otherCard;
        var pending = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        pending.CardId = cardId;
        pending.RunnerId = "server2";
        pending.RunnerStoreId = Guid.NewGuid();
        pending.RunnerCwd = "/work";
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, now);
        stopped.CardId = cardId;
        var foreign = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        foreign.CardId = foreignCard;
        var notLive = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        notLive.CardId = cardId;
        db.AgentSessions.AddRange(source, running, pending, stopped, foreign, notLive);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentChannelStore(db);

        (await store.FindObservedSourceAsync(stopped.Id, default)).ShouldNotBeNull().Card.ShouldNotBeNull().Id.ShouldBe(cardId);
        (await store.FindMentionSourceAsync(stopped.Id, default)).ShouldBeNull();
        var mentionSource = (await store.FindMentionSourceAsync(source.Id, default)).ShouldNotBeNull();
        mentionSource.Card.BoardId.ShouldBe(boardId);
        (await store.FindSourceAsync(running.Id, default)).ShouldNotBeNull();
        (await store.FindSourceAsync(stopped.Id, default)).ShouldBeNull();
        (await store.FindTargetAsync(source.Id, default)).ShouldBeNull();
        (await store.FindTargetAsync(running.Id, default)).ShouldNotBeNull().Card.Identifier.ShouldBe("CARD-0002");

        var targets = await store.ListMentionTargetsAsync(
            mentionSource, [source.Id, running.Id, stopped.Id, foreign.Id], ["server2"], default);
        targets.Select(s => s.Id).OrderBy(id => id).ShouldBe(new[] { running.Id, pending.Id }.OrderBy(id => id));
        targets.ShouldAllBe(s => s.Card != null);
        (await store.ListMentionTargetsAsync(mentionSource, [], [], default)).ShouldBeEmpty();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
