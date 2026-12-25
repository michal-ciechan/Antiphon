using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SessionHealthStoreTests
{
    [Test]
    public async Task Candidate_reads_are_untracked_and_keep_the_card_kind_and_live_filters()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var live = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopping, at);
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, at);
        var codex = Phase9Rows.Session(AgentKind.Codex, SessionStatus.Running, at);
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9001");
        var carded = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        carded.CardId = cardId;
        var standing = Agent("standing", alwaysOn: true);
        db.AgentSessions.AddRange(live, stopped, codex, carded);
        db.Agents.AddRange(standing, Agent("plain", alwaysOn: false));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new SessionHealthStore(db);
        (await store.ListAlwaysOnAgentsAsync(default)).ShouldHaveSingleItem().Id.ShouldBe(standing.Id);
        AgentKind[] kinds = [AgentKind.ClaudeCode];
        (await store.FindCandidateSessionAsync(live.Id, kinds, default)).ShouldNotBeNull().Id.ShouldBe(live.Id);
        (await store.FindCandidateSessionAsync(stopped.Id, kinds, default)).ShouldBeNull();
        (await store.FindCandidateSessionAsync(codex.Id, kinds, default)).ShouldBeNull();
        (await store.FindCandidateSessionAsync(carded.Id, kinds, default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static Agent Agent(string name, bool alwaysOn) => new()
    {
        Id = Guid.NewGuid(), Name = name + Guid.NewGuid().ToString("N")[..6], Slug = name + Guid.NewGuid().ToString("N")[..6],
        AlwaysOn = alwaysOn,
    };
}
