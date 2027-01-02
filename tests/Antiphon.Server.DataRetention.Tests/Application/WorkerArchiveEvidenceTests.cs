using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class WorkerArchiveEvidenceTests
{
    private static readonly DateTime Now = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Old = Now.AddDays(-180);

    [Test]
    public async Task Delete_records_each_member_and_only_cleared_work_for_the_same_attempt(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var root = Member(db);
        var shared = Member(db, root, WorkspaceMode.Shared);
        var retired = Member(db, root, WorkspaceMode.Worktree);
        var stale = Member(db, root, WorkspaceMode.Worktree);
        var residue = Member(db, root);
        residue.RemoteWorktreeResidue = "pending";
        foreach (var task in new[] { retired, stale })
            db.TaskWorktreeRetirements.Add(new TaskWorktreeRetirement
            {
                Id = Guid.NewGuid(), TaskId = task.Id, TaskAttempt = task == retired ? 2 : 1,
                State = WorktreeRetirementState.Complete, TaskCompletedAt = Old, RetirementCompletedAt = Old,
            });
        await DeleteAsync(db, 5, ct);

        var ends = await db.WorkerTaskEnds.AsNoTracking().ToDictionaryAsync(e => e.TaskId, ct);
        ends.Count.ShouldBe(5);
        ends[root.Id].AgentId.ShouldBe(root.AgentId);
        ends[root.Id].SessionId.ShouldBe(root.AgentSessionId);
        ends[root.Id].CompletedAt.ShouldBe(Old);
        ends[root.Id].PrunedSessionLastActivityAt.ShouldBeNull();
        ends.Values.Where(e => e.WorkCleared).Select(e => e.TaskId).Order()
            .ShouldBe(new[] { root.Id, retired.Id }.Order());
        ends[shared.Id].AgentId.ShouldBe(shared.AgentId);
        ends[stale.Id].WorkCleared.ShouldBeFalse();
        (await db.TaskRetentionArchives.SingleAsync(ct)).WorkerEndsRecorded.ShouldBe(true);
    }

    [Test]
    public async Task Failed_evidence_write_rolls_back_archive_and_task_delete(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var root = Member(db);
        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION refuse_end() RETURNS trigger LANGUAGE plpgsql AS $f$
            BEGIN RAISE foreign_key_violation USING CONSTRAINT = 'refuse_end'; END $f$;
            CREATE TRIGGER refuse_end BEFORE INSERT ON "WorkerTaskEnds" FOR EACH ROW EXECUTE FUNCTION refuse_end();
            """, ct);

        (await PruneAsync(db, ct)).ShouldBe(0);
        (await db.AgentTasks.SingleAsync(ct)).Id.ShouldBe(root.Id);
        (await db.TaskRetentionArchives.AnyAsync(ct)).ShouldBeFalse();
        (await db.WorkerTaskEnds.AnyAsync(ct)).ShouldBeFalse();
    }

    [Test]
    public async Task Only_committed_session_pruning_stamps_matching_ends_and_expiry_keeps_them(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var root = Member(db);
        var child = Member(db, root);
        child.AgentSessionId = root.AgentSessionId;
        var other = Member(db, root);
        var id = root.AgentSessionId!.Value;
        db.AgentSessions.Add(new AgentSession
        {
            Id = id, Status = SessionStatus.Stopped, CreatedAt = Old, StartedAt = Old,
            LastSeenAt = Old.AddHours(1), EndedAt = Old.AddHours(2), ExitCode = 0,
        });
        await DeleteAsync(db, 3, ct);
        var store = new DataRetentionStore(db, new EfUnitOfWork(db));
        (await store.DeleteEligibleSessionAsync(id, Now, [id], ct)).ShouldBe(0);
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            (await store.DeleteEligibleSessionAsync(id, Now, [], ct)).ShouldBe(1);
            (await db.WorkerTaskEnds.CountAsync(e => e.PrunedSessionLastActivityAt != null, ct)).ShouldBe(2);
            await tx.RollbackAsync(ct);
        }
        (await db.WorkerTaskEnds.AnyAsync(e => e.PrunedSessionLastActivityAt != null, ct)).ShouldBeFalse();
        (await store.DeleteEligibleSessionAsync(id, Now, [], ct)).ShouldBe(1);
        var archive = await db.TaskRetentionArchives.SingleAsync(ct);
        (await store.DeleteTaskRetentionArchivesAsync([archive.Id], Now.AddDays(1), Now, ct)).ShouldBe(1);
        var ends = await db.WorkerTaskEnds.ToDictionaryAsync(e => e.TaskId, ct);
        ends[root.Id].PrunedSessionLastActivityAt.ShouldBe(Old.AddHours(2));
        ends[child.Id].PrunedSessionLastActivityAt.ShouldBe(Old.AddHours(2));
        ends[other.Id].PrunedSessionLastActivityAt.ShouldBeNull();
    }

    [Test]
    public async Task Backfill_checks_manifest_once_and_never_invents_missing_session_history(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var good = Member(db);
        var damaged = Member(db);
        var live = Member(db);
        await DeleteAsync(db, 3, ct);
        // Recreate the predecessor state with real compressed trees, one corrupt and one superseded.
        await db.WorkerTaskEnds.ExecuteDeleteAsync(ct);
        await db.TaskRetentionArchives.ExecuteUpdateAsync(u => u.SetProperty(a => a.WorkerEndsRecorded, (bool?)null), ct);
        await db.TaskRetentionArchives.Where(a => a.RootTaskId == damaged.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Manifest, "{}"), ct);
        db.AgentTasks.Add(live);
        await db.SaveChangesAsync(ct);
        var service = TaskRetentionPasses.Service(db, new RetentionSettings { SessionRetentionDays = 0 }, new FakeTimeProvider(Now));
        await service.RunOnceAsync(ct);

        var end = await db.WorkerTaskEnds.AsNoTracking().SingleAsync(ct);
        end.TaskId.ShouldBe(good.Id);
        end.WorkCleared.ShouldBeTrue();
        end.PrunedSessionLastActivityAt.ShouldBeNull();
        (await db.TaskRetentionArchives.SingleAsync(a => a.RootTaskId == damaged.Id, ct)).WorkerEndsRecorded.ShouldBe(false);
        await db.WorkerTaskEnds.ExecuteUpdateAsync(u => u.SetProperty(e => e.WorkCleared, false), ct);
        await service.RunOnceAsync(ct);
        (await db.WorkerTaskEnds.SingleAsync(ct)).WorkCleared.ShouldBeFalse();
    }

    [Test]
    public async Task Restore_preview_keeps_evidence_commit_replaces_it_with_live_rows_without_reviving_worker(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var root = Member(db);
        Member(db, root);
        await DeleteAsync(db, 2, ct);
        db.Agents.Add(new Agent
        {
            Id = root.AgentId!.Value, Name = "worker", Slug = "worker", IsPoolDelegate = true,
            Status = AgentStatus.Stopped, WorkerArchivedAt = Old, WorkerArchiveMarkedAt = Old.AddDays(-7),
        });
        await db.SaveChangesAsync(ct);
        var service = TaskRetentionPasses.Service(db, new RetentionSettings(), new FakeTimeProvider(Now));
        (await service.RestoreTaskTreeAsync(root.Id, null, true, false, "operator", ct)).Status
            .ShouldBe(TaskRetentionRestoreStatus.WouldRestore);
        (await db.WorkerTaskEnds.CountAsync(ct)).ShouldBe(2);
        (await service.RestoreTaskTreeAsync(root.Id, null, false, false, "operator", ct)).Status
            .ShouldBe(TaskRetentionRestoreStatus.Restored);
        (await db.AgentTasks.CountAsync(ct)).ShouldBe(2);
        (await db.WorkerTaskEnds.AnyAsync(ct)).ShouldBeFalse();
        (await db.Agents.AsNoTracking().SingleAsync(ct)).WorkerArchivedAt.ShouldBe(Old);
    }

    private static AgentTask Member(AppDbContext db, AgentTask? parent = null, WorkspaceMode workspace = WorkspaceMode.ReadOnly)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = parent?.Id ?? id, ParentTaskId = parent?.Id, Depth = parent is null ? 0 : 1,
            AgentId = Guid.NewGuid(), AgentSessionId = Guid.NewGuid(), Attempt = 2, Title = "worker", Goal = "test",
            WorkingDirectory = ".", Status = AgentTaskStatus.Succeeded, CreatedAt = Old, CompletedAt = Old, Workspace = workspace,
        };
        db.AgentTasks.Add(task);
        return task;
    }

    private static async Task DeleteAsync(AppDbContext db, int count, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        (await PruneAsync(db, ct)).ShouldBe(count);
        db.ChangeTracker.Clear();
    }

    private static Task<int> PruneAsync(AppDbContext db, CancellationToken ct) =>
        TaskRetentionPasses.PruneAsync(db, new RetentionSettings { TaskRetentionDays = 90 }, new FakeTimeProvider(Now), ct: ct);
}
