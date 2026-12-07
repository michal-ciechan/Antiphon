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
    public async Task Waits_owned_by_a_live_task_or_session_are_not_orphans_and_dead_or_missing_owners_are()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var liveTask = Phase9Rows.Task(Now, status: AgentTaskStatus.Queued);
        var deadTask = Phase9Rows.Task(Now, status: AgentTaskStatus.Failed);
        db.AgentTasks.AddRange(liveTask, deadTask);
        var liveSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        var deadSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, Now);
        db.AgentSessions.AddRange(liveSession, deadSession);
        await db.SaveChangesAsync();
        var store = new CapacityRecoveryStore(db);
        string TaskKey(Guid id) => "task:" + id.ToString("N");
        string SessionKey(Guid id) => "session:" + id.ToString("N");
        CapacityRecoveryWait Owned(CapacityWaitConsumerKind consumer, string key, int minutesAgo,
            Guid? taskId = null, Guid? sessionId = null)
        {
            var wait = Wait(key, CapacityRecoveryWaitState.WaitingForHold, blockedMinutesAgo: minutesAgo);
            (wait.ConsumerKind, wait.TaskId, wait.SessionId) = (consumer, taskId, sessionId);
            store.AddWait(wait);
            return wait;
        }

        // Live owners, matched by the key form and by the id column.
        var liveTaskByKey = Owned(CapacityWaitConsumerKind.QueuedTask, TaskKey(liveTask.Id), 90);
        var liveTaskById = Owned(CapacityWaitConsumerKind.RoutingBlockedTask, "routing-live", 80, taskId: liveTask.Id);
        var liveSessionByKey = Owned(CapacityWaitConsumerKind.LiveSession, SessionKey(liveSession.Id), 70);
        var liveSessionById = Owned(CapacityWaitConsumerKind.LiveSession, "session-live", 60, sessionId: liveSession.Id);
        // Dead and missing owners.
        var deadTaskByKey = Owned(CapacityWaitConsumerKind.QueuedTask, TaskKey(deadTask.Id), 50);
        var deadSessionByKey = Owned(CapacityWaitConsumerKind.LiveSession, SessionKey(deadSession.Id), 40);
        var missingSession = Owned(CapacityWaitConsumerKind.LiveSession, SessionKey(Guid.NewGuid()), 30);
        await store.Work.SaveAsync(default);
        db.ChangeTracker.Clear();

        (await store.ListOrphanCandidatesAsync(10, default)).Select(o => o.Id)
            .ShouldBe([deadTaskByKey.Id, deadSessionByKey.Id, missingSession.Id]);
        Guid[] all =
        [
            liveTaskByKey.Id, liveTaskById.Id, liveSessionByKey.Id, liveSessionById.Id,
            deadTaskByKey.Id, deadSessionByKey.Id, missingSession.Id,
        ];
        (await store.ListOrphanedWaitsAsync([.. all], default)).Select(w => w.Id).Order()
            .ShouldBe(new[] { deadTaskByKey.Id, deadSessionByKey.Id, missingSession.Id }.Order());

        // The owner reads return the owning row whatever its status (the sweep reads that status), and null
        // only when no row matches the id column or the key form.
        (await store.FindOrphanTaskAsync(liveTaskByKey, default)).ShouldNotBeNull().Id.ShouldBe(liveTask.Id);
        (await store.FindOrphanTaskAsync(liveTaskById, default)).ShouldNotBeNull().Id.ShouldBe(liveTask.Id);
        (await store.FindOrphanTaskAsync(deadTaskByKey, default)).ShouldNotBeNull().Status.ShouldBe(AgentTaskStatus.Failed);
        (await store.FindOrphanTaskAsync(liveSessionByKey, default)).ShouldBeNull();
        (await store.FindOrphanSessionAsync(liveSessionByKey, default)).ShouldNotBeNull().Id.ShouldBe(liveSession.Id);
        (await store.FindOrphanSessionAsync(liveSessionById, default)).ShouldNotBeNull().Id.ShouldBe(liveSession.Id);
        (await store.FindOrphanSessionAsync(deadSessionByKey, default)).ShouldNotBeNull().Status.ShouldBe(SessionStatus.Stopped);
        (await store.FindOrphanSessionAsync(missingSession, default)).ShouldBeNull();
        // ListOrphanedWaitsAsync tracks the waits it returns (the sweep finishes them); the owner reads track nothing.
        db.ChangeTracker.Entries().Select(e => e.Entity).OfType<CapacityRecoveryWait>().Select(w => w.Id).Order()
            .ShouldBe(new[] { deadTaskByKey.Id, deadSessionByKey.Id, missingSession.Id }.Order());
        db.ChangeTracker.Entries().Count().ShouldBe(3);
    }

    [Test]
    public async Task A_provider_lock_another_transaction_holds_is_refused_until_that_transaction_commits()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        await using var holderDb = new AppDbContext(options);
        var store = new CapacityRecoveryStore(db);
        var holder = new CapacityRecoveryStore(holderDb);

        await using var held = await holder.Work.BeginAsync(default, joinExisting: false);
        await holder.TakeProviderLockAsync(AgentKind.Codex, default);
        await using (var tx = await store.Work.BeginAsync(default, joinExisting: false))
        {
            (await store.TryTakeProviderLockAsync(AgentKind.Codex, default)).ShouldBeFalse();
            // Another provider's lock is a different key.
            (await store.TryTakeProviderLockAsync(AgentKind.Grok, default)).ShouldBeTrue();
            await tx.RollbackAsync(default);
        }

        await held.CommitAsync(default);
        await using (var tx = await store.Work.BeginAsync(default, joinExisting: false))
        {
            (await store.TryTakeProviderLockAsync(AgentKind.Codex, default)).ShouldBeTrue();
            await tx.CommitAsync(default);
        }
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

    private const int Cap = 3;

    [Test]
    public async Task Grant_candidates_pass_the_kind_state_and_queue_demand_filter_in_re_arm_order()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var sessions = Enumerable.Range(0, 7)
            .Select(_ => Phase9Rows.Session(AgentKind.Codex, SessionStatus.Running, Now.AddHours(-1))).ToArray();
        db.AgentSessions.AddRange(sessions);
        var queuedTask = Phase9Rows.Task(Now, status: AgentTaskStatus.Queued);
        db.AgentTasks.Add(queuedTask);

        // Task-consumer waits pass the demand filter; the kind and state decide.
        var ready = Wait("t:ready", CapacityRecoveryWaitState.Ready, AgentKind.Codex, blockedMinutesAgo: 50);
        var pending = Wait("t:pending", CapacityRecoveryWaitState.ActionPending, AgentKind.Codex, blockedMinutesAgo: 40);
        var revalidate = Wait("t:revalidate", CapacityRecoveryWaitState.Admitted, AgentKind.Codex, blockedMinutesAgo: 30);
        revalidate.NeedsRevalidationGrant = true;
        var admitted = Wait("t:admitted", CapacityRecoveryWaitState.Admitted, AgentKind.Codex, blockedMinutesAgo: 60);
        var otherKind = Wait("t:other-kind", CapacityRecoveryWaitState.Ready, AgentKind.ClaudeCode, blockedMinutesAgo: 70);
        var running = Wait("t:running", CapacityRecoveryWaitState.Running, AgentKind.Codex, blockedMinutesAgo: 80);
        // A revoked handoff rejoins at its due time, not its BlockedAt.
        var expired = Wait("t:expired", CapacityRecoveryWaitState.Ready, AgentKind.Codex, blockedMinutesAgo: 100);
        expired.OutcomeReason = "grant-expired";
        expired.DueAt = Now.AddMinutes(-5);

        // Live-session waits need demand: deliverable queue, launch evidence or a redeemable task.
        var noDemand = LiveWait("s:no-demand", sessions[0].Id, 90);
        var demand = LiveWait("s:demand", sessions[1].Id, 45);
        var receipt = LiveWait("s:receipt", sessions[2].Id, 35);
        receipt.LaunchReceipt = "receipt";
        var capped = LiveWait("s:capped", sessions[3].Id, 85);
        var obsolete = LiveWait("s:obsolete", sessions[4].Id, 75);
        var obsoleteMessage = Message(sessions[4].Id, 1, QueuedMessageStatus.Canceled);
        obsoleteMessage.CapacityWaitId = obsolete.Id;
        obsoleteMessage.CapacityRecoveryActionKey = obsolete.ActionKey;
        obsolete.SelectedMessageId = obsoleteMessage.Id;
        var redeemable = LiveWait("s:task", sessions[5].Id, 20);
        redeemable.TaskId = queuedTask.Id;
        var unbound = Wait("q:unbound", CapacityRecoveryWaitState.Ready, AgentKind.Codex, blockedMinutesAgo: 10);
        unbound.ConsumerKind = CapacityWaitConsumerKind.PendingQueue;

        db.SessionQueuedMessages.AddRange(
            Message(sessions[1].Id, 1),
            Message(sessions[3].Id, 1, attempts: Cap),
            obsoleteMessage,
            Message(sessions[4].Id, 2));
        db.CapacityRecoveryWaits.AddRange(
            ready, pending, revalidate, admitted, otherKind, running, expired,
            noDemand, demand, receipt, capped, obsolete, redeemable, unbound);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CapacityRecoveryStore(db);

        var candidates = await store.ListGrantCandidatesAsync(AgentKind.Codex, Now, Cap, 50, default);

        candidates.Select(w => w.ConsumerKey).ShouldBe(
            ["t:ready", "s:demand", "t:pending", "s:receipt", "t:revalidate", "s:task", "q:unbound", "t:expired"]);
        db.Entry(candidates[0]).State.ShouldBe(EntityState.Unchanged);
        (await store.ListGrantCandidatesAsync(AgentKind.Codex, Now, Cap, 3, default)).Select(w => w.ConsumerKey)
            .ShouldBe(["t:ready", "s:demand", "t:pending"]);
        // A raised attempt cap makes the capped session's queue deliverable again.
        (await store.ListGrantCandidatesAsync(AgentKind.Codex, Now, Cap + 1, 50, default)).Select(w => w.ConsumerKey)
            .ShouldContain("s:capped");
        (await store.ListGrantCandidatesAsync(AgentKind.ClaudeCode, Now, Cap, 50, default)).Select(w => w.ConsumerKey)
            .ShouldBe(["t:other-kind"]);
    }

    [Test]
    public async Task Obsolete_queue_selections_are_found_cleared_and_finished_by_compare_and_set()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var a = Phase9Rows.Session(AgentKind.Codex, SessionStatus.Running, Now.AddHours(-1));
        var b = Phase9Rows.Session(AgentKind.Codex, SessionStatus.Running, Now.AddHours(-1));
        db.AgentSessions.AddRange(a, b);
        var queuedTask = Phase9Rows.Task(Now, status: AgentTaskStatus.Queued);
        db.AgentTasks.Add(queuedTask);
        long sequence = 0;
        var messages = new List<SessionQueuedMessage>();

        CapacityRecoveryWait Selected(
            string key, Guid? waitSession, Guid messageSession, QueuedMessageStatus status, int attempts, int blockedMinutesAgo,
            QueuedMessageOrigin origin = QueuedMessageOrigin.Channel, string? messageActionKey = null)
        {
            var wait = LiveWait(key, waitSession, blockedMinutesAgo);
            var message = Message(messageSession, ++sequence, status, origin, attempts);
            message.CapacityWaitId = wait.Id;
            message.CapacityRecoveryActionKey = messageActionKey ?? wait.ActionKey;
            wait.SelectedMessageId = message.Id;
            messages.Add(message);
            return wait;
        }

        var canceled = Selected("in:canceled", a.Id, a.Id, QueuedMessageStatus.Canceled, 0, 30);
        var parked = Selected("in:parked", null, b.Id, QueuedMessageStatus.Pending, Cap, 40);
        parked.ConsumerKind = CapacityWaitConsumerKind.PendingQueue;
        var belowCap = Selected("out:below-cap", a.Id, a.Id, QueuedMessageStatus.Pending, Cap - 1, 50);
        var launched = Selected("out:launched", a.Id, a.Id, QueuedMessageStatus.Canceled, 0, 51);
        launched.LaunchReceipt = "receipt";
        var rekeyed = Selected("out:rekeyed", a.Id, a.Id, QueuedMessageStatus.Canceled, 0, 52, messageActionKey: "other:1");
        var redeemable = Selected("out:task", a.Id, a.Id, QueuedMessageStatus.Canceled, 0, 53);
        redeemable.TaskId = queuedTask.Id;
        var taskConsumer = Selected("out:task-consumer", a.Id, a.Id, QueuedMessageStatus.Canceled, 0, 54);
        taskConsumer.ConsumerKind = CapacityWaitConsumerKind.QueuedTask;
        var finished = Selected("out:finished", a.Id, a.Id, QueuedMessageStatus.Canceled, 0, 55);
        finished.State = CapacityRecoveryWaitState.Canceled;
        var uiOrigin = Selected("out:ui", a.Id, a.Id, QueuedMessageStatus.Canceled, 0, 56, QueuedMessageOrigin.Ui);
        var otherSession = Selected("out:other-session", a.Id, b.Id, QueuedMessageStatus.Canceled, 0, 57);
        db.SessionQueuedMessages.AddRange(messages);
        db.CapacityRecoveryWaits.AddRange(
            canceled, parked, belowCap, launched, rekeyed, redeemable, taskConsumer, finished, uiOrigin, otherSession);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CapacityRecoveryStore(db);

        var rows = await store.ListObsoleteQueueSelectionsAsync(50, Cap, default);

        rows.Select(r => r.ConsumerKey).ShouldBe(["in:parked", "in:canceled"]);
        rows[1].ShouldBe(new CapacityObsoleteSelectionRow(
            canceled.Id, canceled.Version, canceled.ActionKey, AgentKind.Codex, canceled.SelectedMessageId!.Value, a.Id, a.Id,
            canceled.BlockedAt, "in:canceled"));
        rows[0].WaitSessionId.ShouldBeNull();
        (await store.ListObsoleteQueueSelectionsAsync(1, Cap, default)).Select(r => r.ConsumerKey).ShouldBe(["in:parked"]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        // The message clear is a compare-and-set on the wait, key, session, origin and obsolete status.
        var canceledMessage = canceled.SelectedMessageId!.Value;
        (await store.ClearObsoleteMessageSelectionAsync(canceledMessage, canceled.Id, "stale:0", a.Id, Cap, default)).ShouldBe(0);
        (await store.ClearObsoleteMessageSelectionAsync(canceledMessage, canceled.Id, canceled.ActionKey, b.Id, Cap, default)).ShouldBe(0);
        (await store.ClearObsoleteMessageSelectionAsync(
            belowCap.SelectedMessageId!.Value, belowCap.Id, belowCap.ActionKey, a.Id, Cap, default)).ShouldBe(0);
        (await store.ClearObsoleteMessageSelectionAsync(canceledMessage, canceled.Id, canceled.ActionKey, a.Id, Cap, default)).ShouldBe(1);
        var cleared = (await store.FindMessageUntrackedAsync(canceledMessage, default)).ShouldNotBeNull();
        (cleared.CapacityWaitId, cleared.CapacityWaitVersion, cleared.CapacityRecoveryActionKey).ShouldBe((null, null, null));
        var untouched = (await store.FindMessageUntrackedAsync(belowCap.SelectedMessageId!.Value, default)).ShouldNotBeNull();
        untouched.CapacityWaitId.ShouldBe(belowCap.Id);

        // The wait finish is a compare-and-set on version, action key, selection and state.
        var parkedMessage = parked.SelectedMessageId!.Value;
        var due = Now.AddMinutes(15);
        (await store.FinishObsoleteSelectionAsync(parked, parked.Version + 1, parked.ActionKey, parkedMessage, 4, "next:4",
            Now, CapacityRecoveryWaitState.Ready, "queue-selection-obsolete", due, default)).ShouldBe(0);
        (await store.FinishObsoleteSelectionAsync(parked, parked.Version, parked.ActionKey, Guid.NewGuid(), 4, "next:4",
            Now, CapacityRecoveryWaitState.Ready, "queue-selection-obsolete", due, default)).ShouldBe(0);
        var otherState = new CapacityRecoveryWait { Id = parked.Id, Version = parked.Version, State = CapacityRecoveryWaitState.ActionPending };
        (await store.FinishObsoleteSelectionAsync(otherState, parked.Version, parked.ActionKey, parkedMessage, 4, "next:4",
            Now, CapacityRecoveryWaitState.Ready, "queue-selection-obsolete", due, default)).ShouldBe(0);
        (await store.FinishObsoleteSelectionAsync(parked, parked.Version, parked.ActionKey, parkedMessage, 4, "next:4",
            Now, CapacityRecoveryWaitState.WaitingForHold, "queue-selection-obsolete", due, default)).ShouldBe(1);
        var advanced = (await store.FindWaitUntrackedAsync(parked.Id, default)).ShouldNotBeNull();
        advanced.SelectedMessageId.ShouldBeNull();
        advanced.NeedsRevalidationGrant.ShouldBeFalse();
        (advanced.ActionOrdinal, advanced.ActionKey, advanced.Version).ShouldBe((4, "next:4", parked.Version + 1));
        (advanced.State, advanced.Outcome, advanced.OutcomeReason).ShouldBe(
            (CapacityRecoveryWaitState.WaitingForHold, nameof(CapacityRecoveryWaitState.WaitingForHold), "queue-selection-obsolete"));
        (advanced.UpdatedAt, advanced.DueAt).ShouldBe((Now, due));
        (await store.ListObsoleteQueueSelectionsAsync(50, Cap, default)).ShouldBeEmpty();
    }

    [Test]
    public async Task Standing_start_reads_select_independent_waits_and_the_supersede_is_a_compare_and_set()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var pointed = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now.AddHours(-2));
        pointed.CapacityRecoveryActionKey = "pointed:2";
        var bare = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now.AddHours(-3));
        var unpointed = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now.AddHours(-4));
        db.AgentSessions.AddRange(pointed, bare, unpointed);
        var standing = Agent("standing", pointed.Id.ToString());
        var second = Agent("second", bare.Id.ToString());
        var pool = Agent("pool", unpointed.Id.ToString());
        pool.IsPoolDelegate = true;
        var noPointer = Agent("no-pointer", null);
        db.Agents.AddRange(standing, second, pool, noPointer);

        var independent = StandingWait("agent:standing", standing.Id, 30);
        independent.SessionId = pointed.Id;
        independent.SessionStartedAt = pointed.StartedAt;
        var other = StandingWait("agent:second", second.Id, 20);
        var receipt = StandingWait("agent:receipt", standing.Id, 10);
        receipt.LaunchReceipt = "receipt";
        var selected = StandingWait("agent:selected", standing.Id, 11);
        selected.SelectedMessageId = Guid.NewGuid();
        var confirmed = StandingWait("agent:confirmed", standing.Id, 12);
        confirmed.ConfirmedPromptSequence = 9;
        var superseded = StandingWait("agent:superseded", standing.Id, 13);
        superseded.State = CapacityRecoveryWaitState.Superseded;
        var taskWait = Wait("task:x", CapacityRecoveryWaitState.Ready);
        db.CapacityRecoveryWaits.AddRange(independent, other, receipt, selected, confirmed, superseded, taskWait);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CapacityRecoveryStore(db);

        var waits = await store.ListStandingStartWaitsAsync(default);

        waits.Select(w => w.ConsumerKey).OrderBy(k => k, StringComparer.Ordinal).ShouldBe(["agent:second", "agent:standing"]);
        waits.Single(w => w.Id == independent.Id).ShouldBe(new CapacityStandingWaitRow(
            independent.Id, independent.Version, independent.ActionKey, AgentKind.ClaudeCode, standing.Id, "agent:standing",
            independent.BlockedAt, pointed.Id, pointed.StartedAt));
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var agents = await store.ListStandingAgentPointersAsync(
            [standing.Id, second.Id, pool.Id, noPointer.Id, Guid.NewGuid()], default);
        agents.OrderBy(r => r.Id).ShouldBe(new[]
        {
            new CapacityStandingAgentRow(standing.Id, pointed.Id.ToString()),
            new CapacityStandingAgentRow(second.Id, bare.Id.ToString()),
        }.OrderBy(r => r.Id));

        var sessions = await store.ListStandingSessionsAsync(
            new Dictionary<Guid, Guid> { [standing.Id] = pointed.Id, [second.Id] = bare.Id, [pool.Id] = Guid.NewGuid() }, default);
        sessions.Count.ShouldBe(2);
        sessions[pointed.Id].ShouldBe(new CapacityStandingSessionRow(pointed.Id, pointed.StartedAt, "pointed:2"));
        sessions[bare.Id].ShouldBe(new CapacityStandingSessionRow(bare.Id, bare.StartedAt, null));

        (await store.SupersedeStandingWaitAsync(independent, independent.Version + 1, independent.ActionKey, Now, default)).ShouldBe(0);
        (await store.SupersedeStandingWaitAsync(independent, independent.Version, "stale:0", Now, default)).ShouldBe(0);
        var wrongState = new CapacityRecoveryWait { Id = independent.Id, Version = independent.Version, State = CapacityRecoveryWaitState.ActionPending };
        (await store.SupersedeStandingWaitAsync(wrongState, independent.Version, independent.ActionKey, Now, default)).ShouldBe(0);
        (await store.SupersedeStandingWaitAsync(independent, independent.Version, independent.ActionKey, Now.AddMinutes(1), default)).ShouldBe(1);
        var replaced = (await store.FindWaitUntrackedAsync(independent.Id, default)).ShouldNotBeNull();
        (replaced.State, replaced.Outcome, replaced.OutcomeReason).ShouldBe(
            (CapacityRecoveryWaitState.Superseded, nameof(CapacityRecoveryWaitState.Superseded), "standing-consumer-replaced"));
        (replaced.NeedsRevalidationGrant, replaced.Version, replaced.UpdatedAt).ShouldBe((false, independent.Version + 1, Now.AddMinutes(1)));
        (await store.ListStandingStartWaitsAsync(default)).Select(w => w.ConsumerKey).ShouldBe(["agent:second"]);
    }

    [Test]
    public async Task Deliverable_demand_and_the_obsolete_selected_message_filter_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.Codex, SessionStatus.Running, Now.AddHours(-1));
        var elsewhere = Phase9Rows.Session(AgentKind.Codex, SessionStatus.Running, Now.AddHours(-1));
        db.AgentSessions.AddRange(session, elsewhere);
        var wait = LiveWait("session:demand", session.Id, 10);
        long sequence = 0;
        SessionQueuedMessage Add(
            Guid sessionId, QueuedMessageStatus status = QueuedMessageStatus.Pending,
            QueuedMessageOrigin origin = QueuedMessageOrigin.Channel, int attempts = 0)
        {
            var message = Message(sessionId, ++sequence, status, origin, attempts);
            message.DeferredFromRunAttemptId = Guid.NewGuid();
            db.SessionQueuedMessages.Add(message);
            return message;
        }

        var plain = Add(session.Id);
        plain.MaintenanceAcceptedStartedAt = Now.AddMinutes(-30);
        var dueScheduled = Add(session.Id, origin: QueuedMessageOrigin.Scheduled);
        dueScheduled.HoldUntil = Now;
        var mine = Add(session.Id);
        mine.CapacityRecoveryActionKey = "someone-else:1";
        mine.CapacityWaitId = wait.Id;
        var keyed = Add(session.Id);
        keyed.CapacityRecoveryActionKey = wait.ActionKey;
        Add(session.Id).HoldUntil = Now.AddMinutes(1);
        Add(session.Id, origin: QueuedMessageOrigin.Ui);
        Add(session.Id, attempts: Cap);
        Add(session.Id).MaintenanceKind = RemoteControlMaintenanceKind.LegacyUnclassified;
        Add(session.Id).CapacityRecoveryActionKey = "someone-else:2";
        Add(session.Id, QueuedMessageStatus.Sent);
        Add(elsewhere.Id);

        // The action-key column is unique, so each attached selection belongs to its own (unsaved) wait.
        (SessionQueuedMessage Message, CapacityRecoveryWait Wait) Attached(Guid sessionId, QueuedMessageStatus status, int attempts)
        {
            var id = Guid.NewGuid();
            var selection = new CapacityRecoveryWait { Id = id, ActionKey = $"{id:N}:0" };
            var message = Add(sessionId, status, attempts: attempts);
            message.CapacityWaitId = selection.Id;
            message.CapacityRecoveryActionKey = selection.ActionKey;
            return (message, selection);
        }

        var canceled = Attached(session.Id, QueuedMessageStatus.Canceled, 0);
        var parked = Attached(session.Id, QueuedMessageStatus.Pending, Cap);
        var live = Attached(session.Id, QueuedMessageStatus.Pending, Cap - 1);
        var detached = Add(session.Id, QueuedMessageStatus.Canceled);
        var foreign = Attached(elsewhere.Id, QueuedMessageStatus.Canceled, 0);
        var uiCanceled = Attached(session.Id, QueuedMessageStatus.Canceled, 0);
        uiCanceled.Message.Origin = QueuedMessageOrigin.Ui;
        db.CapacityRecoveryWaits.Add(wait);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CapacityRecoveryStore(db);

        var demand = await store.ListDeliverableDemandAsync(session.Id, wait, Now, Cap, default);

        // Rows stamped for another wait (the attached selections, the foreign key) are not this wait's demand.
        var expected = new[] { plain, dueScheduled, mine, keyed }
            .Select(m => new CapacityQueueDemandRow(m.DeferredFromRunAttemptId, m.MaintenanceAcceptedStartedAt))
            .OrderBy(r => r.DeferredFromRunAttemptId);
        demand.OrderBy(r => r.DeferredFromRunAttemptId).ShouldBe(expected);
        (await store.ListDeliverableDemandAsync(session.Id, live.Wait, Now, Cap, default))
            .Select(r => r.DeferredFromRunAttemptId).ShouldContain(live.Message.DeferredFromRunAttemptId);
        (await store.ListDeliverableDemandAsync(elsewhere.Id, wait, Now, Cap, default)).Count.ShouldBe(1);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        (await store.SelectedMessageIsObsoleteAsync(canceled.Message.Id, session.Id, canceled.Wait, Cap, default)).ShouldBeTrue();
        (await store.SelectedMessageIsObsoleteAsync(parked.Message.Id, session.Id, parked.Wait, Cap, default)).ShouldBeTrue();
        (await store.SelectedMessageIsObsoleteAsync(parked.Message.Id, session.Id, parked.Wait, Cap + 1, default)).ShouldBeFalse();
        (await store.SelectedMessageIsObsoleteAsync(live.Message.Id, session.Id, live.Wait, Cap, default)).ShouldBeFalse();
        (await store.SelectedMessageIsObsoleteAsync(detached.Id, session.Id, wait, Cap, default)).ShouldBeFalse();
        (await store.SelectedMessageIsObsoleteAsync(foreign.Message.Id, session.Id, foreign.Wait, Cap, default)).ShouldBeFalse();
        (await store.SelectedMessageIsObsoleteAsync(foreign.Message.Id, elsewhere.Id, foreign.Wait, Cap, default)).ShouldBeTrue();
        (await store.SelectedMessageIsObsoleteAsync(uiCanceled.Message.Id, session.Id, uiCanceled.Wait, Cap, default)).ShouldBeFalse();
        (await store.SelectedMessageIsObsoleteAsync(canceled.Message.Id, null, canceled.Wait, Cap, default)).ShouldBeFalse();
        (await store.SelectedMessageIsObsoleteAsync(canceled.Message.Id, session.Id, parked.Wait, Cap, default)).ShouldBeFalse();
        var rekeyed = new CapacityRecoveryWait { Id = canceled.Wait.Id, ActionKey = "other:0" };
        (await store.SelectedMessageIsObsoleteAsync(canceled.Message.Id, session.Id, rekeyed, Cap, default)).ShouldBeFalse();
    }

    [Test]
    public async Task Compatibility_keys_the_wall_and_the_held_queue_read_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var running = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        var starting = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, Now);
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, Now);
        var failed = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Failed, Now);
        db.AgentSessions.AddRange(running, starting, stopped, failed);
        var queued = Phase9Rows.Task(Now, status: AgentTaskStatus.Queued);
        var blocked = Phase9Rows.Task(Now, status: AgentTaskStatus.Blocked);
        var retained = Phase9Rows.Task(Now, status: AgentTaskStatus.Working);
        retained.CapacityWaitRetained = true;
        var working = Phase9Rows.Task(Now, status: AgentTaskStatus.Working);
        var dispatched = Phase9Rows.Task(Now, status: AgentTaskStatus.Dispatched);
        var succeeded = Phase9Rows.Task(Now);
        db.AgentTasks.AddRange(queued, blocked, retained, working, dispatched, succeeded);
        var alwaysOn = Agent("always-on", null);
        alwaysOn.AlwaysOn = true;
        var secondAlwaysOn = Agent("always-on-2", null);
        secondAlwaysOn.AlwaysOn = true;
        db.Agents.AddRange(alwaysOn, secondAlwaysOn, Agent("on-demand", null));

        ApiErrorRecovery Recovery(Guid sessionId, long stub, ApiErrorClassification classification, string? reason, bool resolved) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = sessionId, StubSequence = stub, Classification = classification,
            DetectedAt = Now, ResolvedReason = reason, ResolvedAt = resolved ? Now : null,
        };
        db.ApiErrorRecoveries.AddRange(
            Recovery(running.Id, 1, ApiErrorClassification.Wall, null, false),
            Recovery(running.Id, 3, ApiErrorClassification.Wall, ApiErrorRecoveryReasons.WallParked, true),
            Recovery(running.Id, 4, ApiErrorClassification.Wall, ApiErrorRecoveryReasons.WallModelPaused, true),
            Recovery(running.Id, 5, ApiErrorClassification.Wall, ApiErrorRecoveryReasons.Superseded, true),
            Recovery(running.Id, 7, ApiErrorClassification.Unknown, null, false),
            Recovery(starting.Id, 2, ApiErrorClassification.Wall, ApiErrorRecoveryReasons.Superseded, true),
            Recovery(stopped.Id, 2, ApiErrorClassification.Wall, ApiErrorRecoveryReasons.WallParked, true));

        SessionQueuedMessage Held(Guid sessionId, long seq, QueuedMessageStatus status, QueuedMessageOrigin origin, string? header)
        {
            var message = Message(sessionId, seq, status, origin);
            message.NoteHeader = header;
            return message;
        }

        db.SessionQueuedMessages.AddRange(
            Held(running.Id, 1, QueuedMessageStatus.Pending, QueuedMessageOrigin.Scheduled, "Held"),
            Held(starting.Id, 1, QueuedMessageStatus.Sent, QueuedMessageOrigin.Channel, "Held"),
            Held(starting.Id, 2, QueuedMessageStatus.Pending, QueuedMessageOrigin.Ui, "Held"),
            Held(starting.Id, 3, QueuedMessageStatus.Pending, QueuedMessageOrigin.Channel, "Note"),
            Held(stopped.Id, 1, QueuedMessageStatus.Pending, QueuedMessageOrigin.Channel, "Held"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CapacityRecoveryStore(db);

        // Keys are the 'N' form in id order (PostgreSQL uuid order is the hex string's ordinal order).
        static List<string> Keys(string prefix, params Guid[] ids) =>
            ids.Select(id => prefix + id.ToString("N")).OrderBy(k => k, StringComparer.Ordinal).ToList();
        (await store.ListCompatibilitySessionKeysAsync(default)).ShouldBe(Keys("session:", running.Id, starting.Id));
        (await store.ListCompatibilityTaskKeysAsync(default)).ShouldBe(Keys("task:", queued.Id, blocked.Id, retained.Id));
        (await store.ListCompatibilityAgentKeysAsync(default)).ShouldBe(Keys("agent:", alwaysOn.Id, secondAlwaysOn.Id));

        // The latest paused, parked or unresolved Wall by stub sequence; other reasons and classes do not count.
        (await store.FindCompatibilityWallAsync(running.Id, default)).ShouldNotBeNull().StubSequence.ShouldBe(4);
        (await store.FindCompatibilityWallAsync(starting.Id, default)).ShouldBeNull();
        (await store.FindCompatibilityWallAsync(stopped.Id, default)).ShouldNotBeNull().ResolvedReason
            .ShouldBe(ApiErrorRecoveryReasons.WallParked);
        (await store.FindCompatibilityWallAsync(failed.Id, default)).ShouldBeNull();

        (await store.HasHeldQueueAsync(running.Id, default)).ShouldBeTrue();
        (await store.HasHeldQueueAsync(starting.Id, default)).ShouldBeFalse();
        (await store.HasHeldQueueAsync(stopped.Id, default)).ShouldBeTrue();
        (await store.HasHeldQueueAsync(failed.Id, default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static CapacityRecoveryWait LiveWait(string consumerKey, Guid? sessionId, int blockedMinutesAgo)
    {
        var wait = Wait(consumerKey, CapacityRecoveryWaitState.Ready, AgentKind.Codex, blockedMinutesAgo: blockedMinutesAgo);
        wait.ConsumerKind = CapacityWaitConsumerKind.LiveSession;
        wait.SessionId = sessionId;
        return wait;
    }

    private static CapacityRecoveryWait StandingWait(string consumerKey, Guid agentId, int blockedMinutesAgo)
    {
        var wait = Wait(consumerKey, CapacityRecoveryWaitState.Ready, blockedMinutesAgo: blockedMinutesAgo);
        wait.ConsumerKind = CapacityWaitConsumerKind.StandingStart;
        wait.AgentId = agentId;
        return wait;
    }

    private static Agent Agent(string name, string? persistentSessionId) => new()
    {
        Id = Guid.NewGuid(), Name = "phase9-" + name, Slug = "phase9-" + name, WorkingDirectory = Path.GetTempPath(),
        PersistentSessionId = persistentSessionId, CreatedAt = Now, UpdatedAt = Now,
    };

    private static SessionQueuedMessage Message(
        Guid sessionId, long sequence, QueuedMessageStatus status = QueuedMessageStatus.Pending,
        QueuedMessageOrigin origin = QueuedMessageOrigin.Channel, int attempts = 0) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Body = "m", Status = status, Origin = origin,
        DeliveryAttempts = attempts, CreatedAt = Now,
    };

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
