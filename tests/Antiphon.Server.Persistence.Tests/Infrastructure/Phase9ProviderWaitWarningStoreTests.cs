using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ProviderWaitWarningStoreTests
{
    [Test]
    public async Task Locked_session_is_skipped_and_warning_is_rolled_back()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var blocker = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        var task = Phase9Rows.Task(now, session.Id, status: AgentTaskStatus.Working);
        blocker.AddRange(session, task);
        await blocker.SaveChangesAsync();

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        await using var held = await new EfUnitOfWork(blocker).BeginAsync(ct);
        (await new EfRowLocks(blocker).LockAsync<AgentSession>(session.Id, ct)).ShouldBeTrue();

        await using var db = new AppDbContext(options);
        var store = new ProviderWaitWarningStore(db);
        var unitOfWork = new EfUnitOfWork(db);
        const string detail = "ProviderInputWait phase9";
        await using (var write = await unitOfWork.BeginAsync(ct, joinExisting: false))
        {
            (await store.LockTaskAsync(task.Id, ct)).ShouldNotBeNull().Id.ShouldBe(task.Id);
            (await store.TryShareLockSessionAsync(session.Id, ct)).ShouldBeNull();
            await held.CommitAsync(ct);
            (await store.TryShareLockSessionAsync(session.Id, ct)).ShouldNotBeNull().Id.ShouldBe(session.Id);
            store.AddWarning(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Warning,
                At = now, Detail = detail,
            });
            await unitOfWork.SaveAsync(ct);
            (await store.ReadWarningDetailsAsync(task.Id, "ProviderInputWait ", ct)).ShouldHaveSingleItem().ShouldBe(detail);
            await write.RollbackAsync(ct);
        }

        (await store.ReadWarningDetailsAsync(task.Id, "ProviderInputWait ", ct)).ShouldBeEmpty();
    }
}
