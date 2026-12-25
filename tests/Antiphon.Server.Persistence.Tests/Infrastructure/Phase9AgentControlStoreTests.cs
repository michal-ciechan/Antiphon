using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9, round (d) batch g02: the control store's agent row lock, lost-commit reread and history SQL.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentControlStoreTests
{
    [Test]
    public async Task Agent_row_lock_lost_commit_reread_and_history_keep_the_service_sql()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var at = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var agent = Agent("owner", at);
        var older = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, at);
        var newer = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, at.AddMinutes(1));
        older.StandingAgentId = agent.Id;
        newer.StandingAgentId = agent.Id;
        agent.PersistentSessionId = newer.Id.ToString("D");
        await using (var seed = new AppDbContext(options))
        {
            seed.AddRange(agent, older, newer);
            await seed.SaveChangesAsync();
        }

        await using var held = new AppDbContext(options);
        await using var waiting = new AppDbContext(options);
        var heldStore = new AgentControlStore(held);
        var first = await new EfUnitOfWork(held).BeginAsync(CancellationToken.None, joinExisting: false);
        (await heldStore.LockAgentAsync(agent.Id, CancellationToken.None))!.Id.ShouldBe(agent.Id);
        var rowWait = new AgentControlStore(waiting).LockAgentAsync(agent.Id, CancellationToken.None);
        await Task.Delay(300);
        rowWait.IsCompleted.ShouldBeFalse("SELECT * FOR UPDATE waits for the first transaction");

        var observed = await heldStore.ObserveLostCommitAsync(agent.Id, newer.Id, timeoutSeconds: 5, CancellationToken.None);
        observed.HasValue.ShouldBeTrue();
        observed!.Value.PersistentSessionId.ShouldBe(newer.Id.ToString("D"));
        observed.Value.StartedAt.ShouldBe(newer.StartedAt);
        (await heldStore.ObserveLostCommitAsync(Guid.NewGuid(), newer.Id, 5, CancellationToken.None)).ShouldBeNull();

        var page = await heldStore.ListHistoryAsync(agent.Id, agent.PersistentSessionId, null, null, 10, CancellationToken.None);
        page.Select(s => s.Id).ShouldBe([newer.Id, older.Id]);
        (await heldStore.FindHistoryCursorAsync(agent.Id, agent.PersistentSessionId, older.Id, CancellationToken.None))!
            .Id.ShouldBe(older.Id);
        var rest = await heldStore.ListHistoryAsync(
            agent.Id, agent.PersistentSessionId, older.CreatedAt, older.Id, 10, CancellationToken.None);
        rest.ShouldBeEmpty();

        await first.CommitAsync(CancellationToken.None);
        (await rowWait)!.Id.ShouldBe(agent.Id);
        await first.DisposeAsync();
    }

    private static Agent Agent(string name, DateTime created) => new()
    {
        Id = Guid.NewGuid(),
        Name = name + Guid.NewGuid().ToString("N")[..6],
        Slug = name + Guid.NewGuid().ToString("N")[..6],
        CreatedAt = created,
    };
}
