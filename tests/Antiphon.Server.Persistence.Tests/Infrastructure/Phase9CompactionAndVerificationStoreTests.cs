using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CompactionAndVerificationStoreTests
{
    [Test]
    public async Task Compaction_store_reads_standing_agent_and_only_observes_committed_watermark()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        var session = Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, now);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "standing", WorkingDirectory = session.Cwd,
            PersistentSessionId = session.Id.ToString("D"), SystemPromptAppend = "Preamble",
            CreatedAt = now, UpdatedAt = now,
        };
        db.AddRange(session, agent);
        await db.SaveChangesAsync();

        await using var observer = new AppDbContext(options);
        var store = new CompactionRecoveryStore(observer);
        (await store.UsesGrokRulesAsync(session.Id, default)).ShouldBeFalse();
        (await store.FindStandingAgentAsync(session.Id, default)).ShouldNotBeNull().Id.ShouldBe(agent.Id);
        (await store.FindSessionAsync(Guid.NewGuid(), default)).ShouldBeNull();

        var unit = new EfUnitOfWork(db);
        await using var tx = await unit.BeginAsync(default, joinExisting: false);
        var writer = new EfSetBasedWriter(db);
        (await writer.UpdateAsync<AgentSession>(s => s.Id == session.Id && s.CompactionRecoveryWatermark == null,
            [ColumnValue<AgentSession>.Of(s => s.CompactionRecoveryWatermark, 7L)], default)).ShouldBe(1);
        (await store.FindSessionAsync(session.Id, default)).ShouldNotBeNull().CompactionRecoveryWatermark.ShouldBeNull();
        await tx.CommitAsync(default);
        (await store.FindSessionAsync(session.Id, default)).ShouldNotBeNull().CompactionRecoveryWatermark.ShouldBe(7);

        session.GrokRulesGeneration = Guid.NewGuid();
        await db.SaveChangesAsync();
        (await store.UsesGrokRulesAsync(session.Id, default)).ShouldBeTrue();
    }

    [Test]
    public async Task Verification_store_stages_reservation_and_reads_task_under_a_real_row_lock()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, now);
        var source = Phase9Rows.Task(now);
        var landing = Phase9Rows.Landing(source.Id, LandPhase.Complete, now);
        var task = Phase9Rows.Task(now, session.Id, status: AgentTaskStatus.Dispatched);
        task.SourceLandingOperationId = landing.Id;
        task.SourceLandingSha = new string('a', 40);
        task.WorktreePath = "/trees/verification";
        db.AddRange(session, source, landing, task);
        await db.SaveChangesAsync();

        var store = new VerificationExecutionStore(db);
        var unit = new EfUnitOfWork(db);
        await using var observer = new AppDbContext(options);
        var observed = new VerificationExecutionStore(observer);
        (await observed.FindSourcedTaskAsync(session.Id, default)).ShouldBe(task.Id);
        (await observed.ReadSnapshotPathsAsync(default)).ShouldBe([new VerificationSnapshotPath(task.Id, task.WorktreePath)]);
        (await observed.ReadSessionAsync(session.Id, default)).StartedAt.ShouldBe(now);

        var attempt = new VerificationExecution
        {
            Id = Guid.NewGuid(), TaskId = task.Id, SourceLandingOperationId = landing.Id,
            SessionId = session.Id, AcceptedStartedAt = now, BindingJson = "{}", CreatedAt = now,
        };
        await using var tx = await unit.BeginAsync(default, joinExisting: false);
        (await store.ReadLockedTaskAsync(task.Id, default)).Id.ShouldBe(task.Id);
        store.AddExecution(attempt);
        await unit.SaveAsync(default);
        (await observed.HasUnresolvedExecutionAsync(task.Id, default)).ShouldBeFalse();

        await using (var contender = await observer.Database.BeginTransactionAsync())
        {
            await observer.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '250ms'");
            var error = await Should.ThrowAsync<Exception>(() => observed.ReadLockedTaskAsync(task.Id, default));
            error.GetBaseException().ShouldBeOfType<PostgresException>().SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
            await contender.RollbackAsync();
        }

        await tx.CommitAsync(default);
        (await observed.HasUnresolvedExecutionAsync(task.Id, default)).ShouldBeTrue();
        (await observed.ReadAttemptsAsync(session.Id, default)).ShouldHaveSingleItem().Id.ShouldBe(attempt.Id);
    }
}
