using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CapacityRecoveryStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 17, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Provider_rows_waits_and_locks_track_and_save_on_the_callers_transaction()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new CapacityRecoveryStore(db);

        store.Work.InTransaction.ShouldBeFalse();
        await using (var tx = await store.Work.BeginAsync(default, joinExisting: false))
        {
            await store.TakeProviderLockAsync(AgentKind.Codex, default);
            // Re-entrant for the transaction that holds it.
            (await store.TryTakeProviderLockAsync(AgentKind.Codex, default)).ShouldBeTrue();
            await store.TakeCountedTaskLockAsync(default);
            var wait = Wait("agent:" + Guid.NewGuid().ToString("N"), CapacityRecoveryWaitState.ActionPending);
            store.AddWait(wait);
            store.AddProviderState(new CapacityRecoveryProviderState
            {
                Kind = AgentKind.Codex, GrantedWaitId = wait.Id, GrantedActionKey = wait.ActionKey, UpdatedAt = Now,
            });
            await store.Work.SaveAsync(default);
            await tx.CommitAsync(default);
        }

        db.ChangeTracker.Clear();
        var state = (await store.FindProviderStateAsync(AgentKind.Codex, default)).ShouldNotBeNull();
        db.Entry(state).State.ShouldBe(EntityState.Unchanged);
        (await store.FindProviderStateAsync(AgentKind.Grok, default)).ShouldBeNull();
        (await store.FindProviderStateGrantingAsync(state.GrantedWaitId!.Value, default)).ShouldBeSameAs(state);
        var tracked = (await store.FindWaitAsync(state.GrantedWaitId.Value, default)).ShouldNotBeNull();
        (await store.FindUnfinishedByConsumerKeyAsync(tracked.ConsumerKey, default)).ShouldBeSameAs(tracked);
        (await store.SingleUnfinishedByConsumerKeyAsync(tracked.ConsumerKey, default)).ShouldBeSameAs(tracked);
        var untracked = (await store.FindWaitUntrackedAsync(tracked.Id, default)).ShouldNotBeNull();
        untracked.ShouldNotBeSameAs(tracked);
        (await store.FindCompatibilityCursorAsync(default)).ShouldBeNull();

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "CapacityRecoveryWaits" SET "Version" = 7 WHERE "Id" = {tracked.Id}""");
        await store.ReloadAsync(tracked, default);
        tracked.Version.ShouldBe(7);
        store.Detach(tracked);
        db.Entry(tracked).State.ShouldBe(EntityState.Detached);

        store.HasDirtyLaunchRows().ShouldBeFalse();
        db.AgentTasks.Add(Phase9Rows.Task(Now));
        store.HasDirtyLaunchRows().ShouldBeTrue();
        store.IsSaveFailure(new DbUpdateException("x")).ShouldBeTrue();
        store.IsLockNotAvailable(new InvalidOperationException("x")).ShouldBeFalse();
    }

    [Test]
    public async Task Task_waits_orphans_stalls_and_the_demand_loss_compare_and_set_filter_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new CapacityRecoveryStore(db);
        var taskId = Guid.NewGuid();
        var key = $"task:{taskId:N}";
        var admitted = Wait(key, CapacityRecoveryWaitState.Admitted, AgentKind.Codex, Now.AddHours(-2), blockedMinutesAgo: 180);
        var ready = Wait(key, CapacityRecoveryWaitState.Ready, AgentKind.ClaudeCode, blockedMinutesAgo: 120);
        ready.ConsumerKey = "task-other";
        ready.TaskId = taskId;
        var finished = Wait(key, CapacityRecoveryWaitState.Canceled, AgentKind.Grok, blockedMinutesAgo: 60);
        store.AddWait(admitted);
        store.AddWait(ready);
        store.AddWait(finished);
        await store.Work.SaveAsync(default);
        db.ChangeTracker.Clear();

        (await store.ListTaskWaitKindsAsync(taskId, key, default))
            .ShouldBe(new[] { AgentKind.ClaudeCode, AgentKind.Codex, AgentKind.Grok }.Order());
        db.ChangeTracker.Entries().ShouldBeEmpty();
        (await store.ListSupersedableTaskWaitsAsync(taskId, key, AgentKind.Codex, default)).Select(w => w.Id).ShouldBe([admitted.Id]);
        (await store.ListUnfinishedTaskWaitsAsync(taskId, key, AgentKind.Grok, default)).ShouldBeEmpty();
        (await store.FindAdmittedTaskWaitAsync(taskId, key, AgentKind.Codex, default)).ShouldNotBeNull().Id.ShouldBe(admitted.Id);
        (await store.FindAdmittedTaskWaitAsync(taskId, key, AgentKind.ClaudeCode, default)).ShouldBeNull();
        db.ChangeTracker.Clear();

        // No task row exists, so both unfinished task waits are orphans (BlockedAt order); the canceled one is not.
        var orphans = await store.ListOrphanCandidatesAsync(10, default);
        orphans.Select(o => o.Id).ShouldBe([admitted.Id, ready.Id]);
        (await store.ListOrphanedWaitsAsync([ready.Id, finished.Id], default)).Select(w => w.Id).ShouldBe([ready.Id]);
        (await store.FindOrphanTaskAsync(ready, default)).ShouldBeNull();
        (await store.ListStalledAdmissionsAsync(Now.AddHours(-1), 10, default)).ShouldBe(new[] { new CapacityWaitKindRow(admitted.Id, AgentKind.Codex) });
        (await store.ListStalledAdmissionsAsync(Now.AddHours(-3), 10, default)).ShouldBeEmpty();

        var stale = new CapacityRecoveryWait { Id = ready.Id, Version = ready.Version + 1, ActionKey = ready.ActionKey };
        (await store.MarkQueueDemandLostAsync(stale, Now, default)).ShouldBe(0);
        (await store.MarkQueueDemandLostAsync(ready, Now, default)).ShouldBe(1);
        var lost = (await store.FindWaitUntrackedAsync(ready.Id, default)).ShouldNotBeNull();
        (lost.OutcomeReason, lost.Version).ShouldBe(("queue-demand-lost", ready.Version + 1));
    }

    [Test]
    public async Task A_row_another_transaction_holds_is_refused_without_waiting()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        await using var holderDb = new AppDbContext(options);
        var agent = new Agent { Id = Guid.NewGuid(), Name = "phase9-capacity", Slug = "phase9-capacity", WorkingDirectory = Path.GetTempPath(), CreatedAt = Now, UpdatedAt = Now };
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        var store = new CapacityRecoveryStore(db);
        var holder = new CapacityRecoveryStore(holderDb);

        await using var held = await holder.Work.BeginAsync(default, joinExisting: false);
        (await holder.TryLockRowNoWaitAsync("Agents", agent.Id, default)).ShouldBeTrue();
        await using (var tx = await store.Work.BeginAsync(default, joinExisting: false))
        {
            (await store.TryLockRowNoWaitAsync("Agents", agent.Id, default)).ShouldBeFalse();
            await tx.RollbackAsync(default);
        }

        await held.RollbackAsync(default);
        await Should.ThrowAsync<InvalidOperationException>(() => store.TryLockRowNoWaitAsync("Cards", agent.Id, default));
    }

    private static CapacityRecoveryWait Wait(
        string consumerKey, CapacityRecoveryWaitState state, AgentKind kind = AgentKind.ClaudeCode, DateTime? updated = null,
        int blockedMinutesAgo = 10)
    {
        var id = Guid.NewGuid();
        return new CapacityRecoveryWait
        {
            Id = id, ConsumerKind = CapacityWaitConsumerKind.QueuedTask, ConsumerKey = consumerKey,
            BlockedAt = Now.AddMinutes(-blockedMinutesAgo), ExecutionKind = kind, RequestedKind = kind,
            State = state, ActionKey = $"{id:N}:0", Version = 1, UpdatedAt = updated ?? Now,
        };
    }
}
