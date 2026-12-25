using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9DispatchAndDecisionStoreTests
{
    [Test]
    public async Task Dispatch_store_reads_revision_history_and_respects_repeatable_read()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var store = new DispatchConcurrencySettingsStore(writer);
        var readStore = new DispatchConcurrencySettingsStore(reader);
        var unit = new EfUnitOfWork(writer);
        var now = DateTime.UtcNow;
        var scope = new DispatchConcurrencySettings
        {
            Id = Guid.NewGuid(), ScopeKey = DispatchConcurrencySettings.GlobalScopeKey,
            UpdatedAt = now, SeedJson = "{}", Revision = 1,
        };
        DispatchConcurrencyRevision Revision(long revision) => new()
        {
            Id = Guid.NewGuid(), SettingsId = scope.Id, Revision = revision, CreatedAt = now,
        };

        await using (var seed = await unit.BeginAsync(default))
        {
            await new EfAdvisoryLocks(writer).AcquireAsync(DispatchConcurrencyPolicy.CreateAdvisoryKey, default);
            store.AddSettings(scope);
            store.AddRevision(Revision(1));
            await unit.SaveAsync(default);
            (await readStore.FindSettingsIdAsync(scope.ScopeKey, default)).ShouldBeNull();
            await seed.CommitAsync(default);
        }

        await using (var snapshot = await new EfUnitOfWork(reader).BeginAsync(default, System.Data.IsolationLevel.RepeatableRead))
        {
            (await readStore.CurrentRevisionsAsync(null, default)).ShouldBe((1L, 0L));
            scope.Revision = 2;
            store.AddRevision(Revision(2));
            await unit.SaveAsync(default);
            (await readStore.CurrentRevisionsAsync(null, default)).ShouldBe((1L, 0L));
            await snapshot.CommitAsync(default);
        }

        (await readStore.FindSettingsIdAsync(scope.ScopeKey, default)).ShouldBe(scope.Id);
        (await readStore.ListRevisionsAsync(scope.Id, 2, 10, default)).Select(row => row.Revision).ShouldBe([1L]);
        (await readStore.ReadScopesAsync([scope.ScopeKey], default)).Single().Revision.ShouldBe(2);
    }

    [Test]
    public async Task Decision_store_locks_task_and_session_and_saves_question_with_event()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var session = Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, now);
        var task = Phase9Rows.Task(now, session.Id, status: AgentTaskStatus.Working);
        writer.AddRange(session, task);
        await writer.SaveChangesAsync();

        var store = new AgentTaskDecisionQuestionStore(writer);
        var readStore = new AgentTaskDecisionQuestionStore(observer);
        var unit = new EfUnitOfWork(writer);
        await using var transaction = await unit.BeginAsync(default);
        (await store.LockTaskAndBindingsAsync(task.Id, default)).ShouldNotBeNull().AgentSessionId.ShouldBe(session.Id);
        (await store.LockSessionForReadAsync(session.Id, default)).ShouldNotBeNull().Id.ShouldBe(session.Id);
        (await store.IsRunningAsync(session.Id, default)).ShouldBeTrue();
        (await store.CountActiveBindingsAsync(session.Id, default)).ShouldBe(1);

        await using (var rival = await new EfUnitOfWork(observer).BeginAsync(default))
        {
            var contention = await Should.ThrowAsync<Exception>(() => readStore.LockTaskAndBindingsAsync(task.Id, default));
            store.IsLockContention(contention).ShouldBeTrue();
            await rival.RollbackAsync(default);
        }

        var question = new AgentTaskDecisionQuestion
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, AgentSessionId = session.Id, Attempt = task.Attempt,
            RequestId = Guid.NewGuid(), CanonicalPayloadJson = "{}", PayloadHash = new string('a', 64),
            Reason = "test", CreatedAt = now,
        };
        var evidence = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.DecisionQuestion, At = now,
        };
        store.AddQuestion(question, evidence);
        await unit.SaveAsync(default);
        (await readStore.FindQuestionAsync(task.Id, task.Attempt, question.RequestId, default)).ShouldBeNull();

        await transaction.CommitAsync(default);
        (await readStore.FindQuestionAsync(task.Id, task.Attempt, question.RequestId, default)).ShouldNotBeNull().Id.ShouldBe(question.Id);
        (await readStore.WasBoundAsync(task.Id, session.Id, default)).ShouldBeTrue();
        (await observer.AgentTaskEvents.FindAsync(evidence.Id)).ShouldNotBeNull().Type.ShouldBe(AgentTaskEventType.DecisionQuestion);
    }
}
