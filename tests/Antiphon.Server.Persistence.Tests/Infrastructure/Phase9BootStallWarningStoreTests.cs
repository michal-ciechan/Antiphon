using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9BootStallWarningStoreTests
{
    [Test]
    public async Task Warning_store_skips_a_session_locked_by_another_writer_then_saves_the_warning()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var blocker = new AppDbContext(options);
        var now = DateTime.UnixEpoch.AddDays(20000);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        session.LaunchResumedAt = now.AddMinutes(1);
        var task = Phase9Rows.Task(now, session.Id, status: AgentTaskStatus.Dispatched);
        blocker.AddRange(session, task);
        await blocker.SaveChangesAsync();

        await using var held = await new EfUnitOfWork(blocker).BeginAsync(default);
        (await new EfRowLocks(blocker).LockAsync<AgentSession>(session.Id, default)).ShouldBeTrue();

        await using var store = new BootStallWarningStore(new AppDbContext(options),
            (_, _, _) => throw new InvalidOperationException("This test exercises the store's locked reads."));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var write = await store.UnitOfWork.BeginAsync(timeout.Token, joinExisting: false);
        (await store.LockTaskAsync(task.Id, timeout.Token)).ShouldNotBeNull().Status.ShouldBe(AgentTaskStatus.Dispatched);
        (await store.TryShareLockSessionAsync(session.Id, timeout.Token)).ShouldBeNull();

        await held.CommitAsync(default);
        var clock = (await store.TryShareLockSessionAsync(session.Id, timeout.Token)).ShouldNotBeNull();
        clock.StartedAt.ShouldBe(now);
        clock.LaunchResumedAt.ShouldBe(session.LaunchResumedAt);
        const string detail = "BootStallDetected episode=test";
        store.AddWarning(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Warning, At = now, Detail = detail,
        });
        await store.UnitOfWork.SaveAsync(timeout.Token);
        await write.CommitAsync(timeout.Token);

        (await store.ReadDetailsAsync(task.Id, default)).ShouldHaveSingleItem().ShouldBe(detail);
    }
}
