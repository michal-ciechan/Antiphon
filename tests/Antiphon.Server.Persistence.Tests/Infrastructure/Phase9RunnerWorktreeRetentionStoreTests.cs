using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RunnerWorktreeRetentionStoreTests
{
    private static readonly DateTime At = DateTime.UnixEpoch.AddDays(1);

    [Test]
    public async Task The_session_tick_lock_is_exclusive_observable_and_released()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var holderDb = new AppDbContext(options);
        await using var otherDb = new AppDbContext(options);
        var holder = new RunnerWorktreeRetentionStore(holderDb);
        var other = new RunnerWorktreeRetentionStore(otherDb);

        (await holder.TryLockTickAsync()).ShouldBeTrue();
        (await other.TryLockTickAsync()).ShouldBeFalse("another session holds the tick");
        otherDb.Database.GetDbConnection().State.ShouldBe(System.Data.ConnectionState.Closed, "a refused try leaves no open connection");
        (await holder.TickLockHeldAsync()).ShouldBeTrue();
        var owner = (await holder.ReadTickLockOwnerAsync(default)).ShouldNotBeNull();
        (await other.TickLockHeldByAsync(owner.ProcessId, owner.BackendStartedAt, default)).ShouldBeTrue();
        (await other.TickLockHeldByAsync(owner.ProcessId, owner.BackendStartedAt.AddSeconds(-1), default)).ShouldBeFalse();

        await holder.UnlockTickAsync();
        (await holder.TickLockHeldAsync()).ShouldBeFalse();
        (await holder.ReadTickLockOwnerAsync(default)).ShouldBeNull();
        await holder.CloseTickConnectionAsync();
        (await other.TryLockTickAsync()).ShouldBeTrue("the released tick is free");
        await other.UnlockTickAsync();
        await other.CloseTickConnectionAsync();
    }

    [Test]
    public async Task Census_reads_classify_tasks_and_rows_are_tracked_for_the_unit_of_work()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var live = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var mirror = Task("/srv/trees/a", completed: At.AddHours(-1));
        var landing = Task("/srv/trees/b", completed: At.AddHours(-2));
        var sharer = Task("/srv/trees/a", completed: null);
        sharer.Status = AgentTaskStatus.Working;
        sharer.RunnerId = "other";
        var noMirror = Task(null, completed: At);
        var owner = Task(null, completed: At.AddHours(-48));
        var bound = Task(null, completed: At.AddHours(-48));
        var cursor = new WorktreeResidueCandidateCursor { Id = Guid.NewGuid(), CandidateKey = "runner-retention:" + mirror.Id.ToString("N"), LastEvaluatedAt = At };
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.Add(live);
            seed.AgentTasks.AddRange(mirror, landing, sharer, noMirror, owner, bound);
            seed.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = bound.Id, AgentSessionId = live.Id, Type = AgentTaskEventType.Warning, At = At, Detail = "bound",
            });
            seed.AgentTaskLandRequests.Add(new AgentTaskLandRequest
            {
                Id = Guid.NewGuid(), TaskId = landing.Id, State = LandRequestState.Queued, IsPending = true, RequestedAt = At,
                LastEvaluatedAt = At, LastProgressAt = At,
            });
            seed.AgentTaskSyncDebts.Add(Phase9Rows.Debt(landing.Id, AgentTaskSyncDebtState.Pending));
            seed.WorktreeResidueCandidateCursors.Add(cursor);
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new RunnerWorktreeRetentionStore(db);
        (await store.ListMirrorPopulationAsync("server2", default)).Select(t => t.Id).ShouldBe([landing.Id, mirror.Id],
            "oldest completion first, only tasks with a mirror path");
        (await store.FindTaskAsync(mirror.Id, default)).ShouldNotBeNull().RemoteWorktreePath.ShouldBe("/srv/trees/a");
        (await store.HasPendingLandRequestAsync(landing.Id, default)).ShouldBeTrue();
        (await store.HasPendingLandRequestAsync(mirror.Id, default)).ShouldBeFalse();
        (await store.HasUnpaidSyncDebtAsync(landing.Id, default)).ShouldBeTrue();
        (await store.IsPathSharedAsync(mirror.Id, "/srv/trees/a", default)).ShouldBeTrue("an open task elsewhere uses the path");
        (await store.IsPathSharedAsync(sharer.Id, "/srv/trees/a", default)).ShouldBeFalse("the other user is terminal");
        (await store.ListEventSessionIdsAsync(bound.Id, default)).ShouldBe([live.Id]);
        (await store.AnyLiveSessionAsync([live.Id], default)).ShouldBeTrue();
        (await store.AnyLiveSessionAsync([Guid.NewGuid()], default)).ShouldBeFalse();
        var cutoff = At.AddHours(-24);
        (await store.ListEvidenceOwnersAsync("server2", cutoff, default)).Select(o => o.Id).ShouldBe([owner.Id],
            "terminal, old enough, no land, no debt and no live session");
        (await store.IsEvidenceOwnerAsync("server2", cutoff, owner.Id, default)).ShouldBeTrue();
        (await store.IsEvidenceOwnerAsync("server2", cutoff, bound.Id, default)).ShouldBeFalse("its event session is live");
        (await store.FindEvidenceOwnerTokenAsync("server2", cutoff, owner.Id, default)).ShouldBe(owner.ConcurrencyToken);
        (await store.ListTasksByIdPrefixAsync(mirror.Id.ToString("N")[..8], default)).ShouldBe([(mirror.Id, AgentTaskStatus.Succeeded)]);
        db.ChangeTracker.Entries().ShouldBeEmpty("the census reads are untracked");

        var cursors = await store.ListCursorsAsync([cursor.CandidateKey, "runner-retention:none"], default);
        cursors.ShouldHaveSingleItem().Id.ShouldBe(cursor.Id);
        var run = new WorktreeResidueRun { Id = Guid.NewGuid(), Scope = "runner-retention:server2", StartedAt = At };
        store.AddRun(run);
        store.AddCandidate(new WorktreeResidueRunCandidate
        {
            Id = Guid.NewGuid(), RunId = run.Id, Lane = "RunnerTemp", Outcome = "Held", ReasonCode = "phase9", RunnerId = "server2",
            Path = "/tmp/x", OperationId = run.Id, EvaluatedAt = At,
        });
        var tracked = await store.GetTaskForUpdateAsync(mirror.Id, default);
        tracked.RemoteWorktreePath = null;
        cursors[0].LastOutcomeKey = "phase9";
        await new EfUnitOfWork(db).SaveAsync(default);

        await using var verify = new AppDbContext(options);
        var verifyStore = new RunnerWorktreeRetentionStore(verify);
        (await verifyStore.FindRunAsync(run.Id, default)).ShouldNotBeNull();
        (await verifyStore.FindReceiptAsync(run.Id, run.Id, "RunnerTemp", "server2", "/tmp/x", default)).ShouldNotBeNull().ReasonCode.ShouldBe("phase9");
        (await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == mirror.Id)).RemoteWorktreePath.ShouldBeNull();
        (await verify.WorktreeResidueCandidateCursors.AsNoTracking().SingleAsync()).LastOutcomeKey.ShouldBe("phase9");
    }

    private static AgentTask Task(string? mirror, DateTime? completed)
    {
        var task = Phase9Rows.Task(At);
        task.RunnerId = "server2";
        task.Workspace = WorkspaceMode.Worktree;
        task.RemoteWorktreePath = mirror;
        task.CompletedAt = completed;
        task.Result = "done";
        return task;
    }
}
