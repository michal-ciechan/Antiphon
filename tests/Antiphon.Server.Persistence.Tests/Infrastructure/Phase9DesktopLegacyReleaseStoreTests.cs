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
public sealed class Phase9DesktopLegacyReleaseStoreTests
{
    private const string SystemCaller = "system:desktop-legacy-policy";
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Candidate_fact_release_cursor_and_salvage_reads_filter_track_and_order_as_the_policy_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        AgentTask Task(AgentTaskStatus status, DateTime? completed, string? path = "/trees/card-task-x", int attempt = 1)
        {
            var task = Phase9Rows.Task(At, status: status);
            task.Workspace = path is null ? WorkspaceMode.Shared : WorkspaceMode.Worktree;
            task.WorktreePath = path;
            task.CompletedAt = completed;
            task.Attempt = attempt;
            db.AgentTasks.Add(task);
            return task;
        }
        TaskWorktreeRetirement Release(AgentTask task, int attempt, WorktreeRetirementState state, bool active,
            string caller = "operator", string repository = "/repo/a", DateTime? completed = null)
        {
            var release = new TaskWorktreeRetirement
            {
                Id = Guid.NewGuid(), TaskId = task.Id, TaskAttempt = attempt, TerminalStatus = task.Status,
                TaskCompletedAt = At, ReleasedAt = At, UpdatedAt = At, ReleasedTaskRevision = task.ConcurrencyToken,
                State = state, Active = active, CallerIdentity = caller, RepositoryPath = repository,
                RetirementCompletedAt = completed,
            };
            db.TaskWorktreeRetirements.Add(release);
            return release;
        }
        var later = Task(AgentTaskStatus.Succeeded, At.AddHours(-1));
        var older = Task(AgentTaskStatus.Succeeded, At.AddHours(-2));
        var retired = Task(AgentTaskStatus.Succeeded, At.AddHours(-3));
        var retriedAfterRetire = Task(AgentTaskStatus.Failed, At.AddHours(-4), attempt: 2);
        Task(AgentTaskStatus.Succeeded, At, path: null);
        var open = Task(AgentTaskStatus.Blocked, null, path: "/trees/open");
        open.ParentTaskId = older.Id;
        open.WorktreeBaseRef = "refs/heads/x";
        Release(retired, 1, WorktreeRetirementState.Complete, active: false, SystemCaller, "/repo/a", At.AddDays(-40));
        Release(retriedAfterRetire, 1, WorktreeRetirementState.Complete, active: false, SystemCaller, "/repo/b", At.AddDays(-1));
        var active = Release(older, 1, WorktreeRetirementState.Claimed, active: true, SystemCaller, "/repo/a");
        Release(later, 1, WorktreeRetirementState.Claimed, active: true, "operator", "/repo/c");
        db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = later.Id, State = LandRequestState.Queued, IsPending = true,
            RequestedAt = At, LastEvaluatedAt = At, LastProgressAt = At,
        });
        db.AgentTaskSyncDebts.AddRange(Phase9Rows.Debt(older.Id, AgentTaskSyncDebtState.Pending),
            Phase9Rows.Debt(later.Id, AgentTaskSyncDebtState.Superseded));
        var live = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var dead = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, At);
        db.AgentSessions.AddRange(live, dead);
        AgentTaskEvent Event(AgentTask task, Guid session) => new()
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, AgentSessionId = session, Type = AgentTaskEventType.Dispatched,
            Detail = "d", At = At,
        };
        db.AgentTaskEvents.AddRange(Event(older, live.Id), Event(older, live.Id), Event(later, live.Id), Event(retired, dead.Id));
        db.WorktreeResidueCandidateCursors.AddRange(
            new WorktreeResidueCandidateCursor { Id = Guid.NewGuid(), CandidateKey = "desktop-legacy:a", LastEvaluatedAt = At },
            new WorktreeResidueCandidateCursor { Id = Guid.NewGuid(), CandidateKey = "desktop-legacy:b", LastEvaluatedAt = At });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new DesktopLegacyReleaseStore(db);

        var candidates = await store.ListCandidatesAsync(default);
        candidates.Select(t => t.Id).ShouldBe([retriedAfterRetire.Id, older.Id, later.Id, open.Id]);
        (await store.ListActiveReleasesAsync(default)).OrderBy(r => r.TaskId == older.Id ? 0 : 1)
            .ShouldBe([new DesktopLegacyReleaseKey(older.Id, 1), new DesktopLegacyReleaseKey(later.Id, 1)]);
        (await store.FindTaskAsync(older.Id, default)).ShouldNotBeNull().Id.ShouldBe(older.Id);
        (await store.FindTaskAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.GetTaskAsync(later.Id, default)).Id.ShouldBe(later.Id);
        await Should.ThrowAsync<InvalidOperationException>(() => store.GetTaskAsync(Guid.NewGuid(), default));
        db.ChangeTracker.Entries().ShouldBeEmpty();

        (await store.ListPendingLandTaskIdsAsync(null, default)).ShouldBe([later.Id]);
        (await store.ListPendingLandTaskIdsAsync(older.Id, default)).ShouldBeEmpty();
        (await store.ListUnpaidSyncDebtTaskIdsAsync(null, default)).ShouldBe([older.Id]);
        (await store.ListUnpaidSyncDebtTaskIdsAsync(later.Id, default)).ShouldBeEmpty();
        (await store.ListOpenTasksAsync(default)).ShouldBe(
            [new DesktopLegacyOpenTaskRow(open.Id, "/trees/open", older.Id, "refs/heads/x", null, null)]);
        var liveIds = await store.ListLiveSessionIdsAsync(default);
        liveIds.ShouldBe([live.Id]);
        (await store.ListLiveSessionTaskIdsAsync(liveIds, null, default)).Order().ShouldBe(new[] { older.Id, later.Id }.Order());
        (await store.ListLiveSessionTaskIdsAsync(liveIds, later.Id, default)).ShouldBe([later.Id]);
        (await store.ListSystemReleaseRepositoriesAsync(default)).Order().ShouldBe(["/repo/a", "/repo/b"]);
        (await store.ListSystemReleaseStatesAsync("/repo/a", default)).OrderBy(r => r.State).ShouldBe(
        [
            new DesktopLegacyReleaseState(older.Id, WorktreeRetirementState.Claimed, null),
            new DesktopLegacyReleaseState(retired.Id, WorktreeRetirementState.Complete, At.AddDays(-40)),
        ], ignoreOrder: true);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = (await store.FindActiveReleaseAsync(older.Id, 1, default)).ShouldNotBeNull();
        tracked.Id.ShouldBe(active.Id);
        (await store.FindActiveReleaseAsync(older.Id, 2, default)).ShouldBeNull();
        (await store.GetRetirementAsync(active.Id, default)).ShouldBeSameAs(tracked);
        var cursors = await store.ListCursorsAsync(["desktop-legacy:a", "desktop-legacy:missing"], default);
        cursors.ShouldHaveSingleItem().CandidateKey.ShouldBe("desktop-legacy:a");
        db.Entry(cursors[0]).State.ShouldBe(EntityState.Unchanged);

        var run = new WorktreeResidueRun { Id = Guid.NewGuid(), StartedAt = At, Scope = "desktop-legacy-release" };
        store.AddRun(run);
        store.AddRunCandidate(new WorktreeResidueRunCandidate
        {
            Id = Guid.NewGuid(), RunId = run.Id, Lane = "DesktopLegacyPolicy", Outcome = "Held", ReasonCode = "x", EvaluatedAt = At,
        });
        store.AddCursor(new WorktreeResidueCandidateCursor { Id = Guid.NewGuid(), CandidateKey = "desktop-legacy:c", LastEvaluatedAt = At });
        tracked.State = WorktreeRetirementState.Complete;
        cursors[0].LastOutcomeKey = "changed";
        store.DetachFailedWork();
        db.Entry(tracked).State.ShouldBe(EntityState.Detached);
        db.ChangeTracker.Entries().Select(e => e.Entity.GetType().Name).Order()
            .ShouldBe(["WorktreeResidueCandidateCursor", "WorktreeResidueCandidateCursor", "WorktreeResidueRun", "WorktreeResidueRunCandidate"]);
        await db.SaveChangesAsync();
        (await store.ListCursorsAsync(["desktop-legacy:c"], default)).ShouldHaveSingleItem();
    }

    [Test]
    public async Task Second_cursor_insert_returns_the_stored_row_and_keeps_a_later_outcome()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var first = new AppDbContext(options);
        var key = "desktop-legacy:" + Guid.NewGuid().ToString("N");
        var inserted = await new DesktopLegacyReleaseStore(first).AddOrLoadCursorAsync(
            new WorktreeResidueCandidateCursor { Id = Guid.NewGuid(), CandidateKey = key, LastEvaluatedAt = At }, default);
        inserted.LastOutcomeKey = "first";
        await first.SaveChangesAsync();

        await using var second = new AppDbContext(options);
        var proposedId = Guid.NewGuid();
        var loaded = await new DesktopLegacyReleaseStore(second).AddOrLoadCursorAsync(new WorktreeResidueCandidateCursor
        {
            Id = proposedId, CandidateKey = key, LastEvaluatedAt = At.AddMinutes(1), LastOutcomeKey = "proposed-lost",
        }, default);
        loaded.Id.ShouldBe(inserted.Id);
        loaded.LastOutcomeKey.ShouldBe("first");
        loaded.LastEvaluatedAt.ShouldBe(At);
        loaded.LastOutcomeKey = "second";
        await second.SaveChangesAsync();

        await using var check = new AppDbContext(options);
        var stored = await check.WorktreeResidueCandidateCursors.AsNoTracking().SingleAsync(c => c.CandidateKey == key);
        stored.Id.ShouldBe(inserted.Id);
        stored.LastOutcomeKey.ShouldBe("second");
        stored.LastEvaluatedAt.ShouldBe(At);
        proposedId.ShouldNotBe(stored.Id);
    }
}
