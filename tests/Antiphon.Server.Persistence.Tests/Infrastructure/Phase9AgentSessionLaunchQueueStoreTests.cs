using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="AgentSessionLaunchQueueStore"/>, the launch queue's reads, against PostgreSQL: the Starting
/// generation check, the start's run attempt (untracked), and the two tracked card reads with their includes.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentSessionLaunchQueueStoreTests
{
    [Test]
    public async Task The_generation_check_the_attempt_and_the_card_reads_match_the_queue()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var starting = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, now);
        var running = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        db.AgentSessions.AddRange(starting, running);
        var attempt = new RunAttempt
        {
            Id = Guid.NewGuid(), CardId = cardId, AgentSessionId = starting.Id, AttemptNumber = 1, Phase = RunPhase.Succeeded,
            CreatedAt = now, StartedAt = now, LastEventAt = now, PhaseStartedAt = now,
        };
        db.RunAttempts.Add(attempt);
        await db.SaveChangesAsync();
        await db.Cards.Where(c => c.Id == cardId).ExecuteUpdateAsync(s => s.SetProperty(c => c.OwnerSessionId, starting.Id));
        db.ChangeTracker.Clear();
        var store = new AgentSessionLaunchQueueStore(db);

        (await store.StartingGenerationExistsAsync(starting.Id, now, default)).ShouldBeTrue();
        (await store.StartingGenerationExistsAsync(starting.Id, now.AddSeconds(1), default)).ShouldBeFalse();
        (await store.StartingGenerationExistsAsync(running.Id, now, default)).ShouldBeFalse();
        (await store.RunAttemptAsync(new AgentSessionStartResult(starting.Id, attempt.Id, Guid.Empty, false), default)).Phase.ShouldBe(RunPhase.Succeeded);
        await Should.ThrowAsync<InvalidOperationException>(() => store.RunAttemptAsync(new AgentSessionStartResult(starting.Id, Guid.NewGuid(), Guid.Empty, false), default));
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var withColumns = await store.FindCardWithColumnsAsync(cardId, default);
        withColumns.ShouldNotBeNull();
        (withColumns.BoardColumn is not null, withColumns.Board.Columns.Count).ShouldBe((true, 1));
        db.Entry(withColumns).State.ShouldBe(EntityState.Unchanged);
        db.ChangeTracker.Clear();
        var withOwner = await store.FindCardWithOwnerSessionAsync(cardId, default);
        withOwner!.OwnerSession!.Id.ShouldBe(starting.Id);
        db.Entry(withOwner).State.ShouldBe(EntityState.Unchanged);
        (await store.FindCardWithOwnerSessionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindCardWithColumnsAsync(Guid.NewGuid(), default)).ShouldBeNull();
    }
}
