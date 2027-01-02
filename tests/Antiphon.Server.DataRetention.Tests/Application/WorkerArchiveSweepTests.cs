using System.IO.Compression;
using System.Text.Json;
using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner.Contracts;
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
public sealed class WorkerArchiveSweepTests
{
    private static readonly DateTime Now = new(2027, 1, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Old = Now.AddDays(-60);
    private readonly FakeTimeProvider _clock = new(Now);

    [Test]
    public async Task Off_by_default_then_dry_run_names_each_decision_without_writes(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Seed(db, "quiet");
        Seed(db, "review").Agent.WorkerArchiveMarkedAt = Now.AddDays(-6);
        Seed(db, "due").Agent.WorkerArchiveMarkedAt = Now.AddDays(-7);
        Seed(db, "busy").Task.Status = AgentTaskStatus.Blocked;
        Seed(db, "unknown").Session.ExitCode = null;
        Seed(db, "recent").Agent.UpdatedAt = Old.AddSeconds(1);
        Seed(db, "shared").Task.Workspace = WorkspaceMode.Shared;
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var settings = new RetentionSettings { SessionRetentionDays = 0 };
        settings.WorkerArchiveBatchSize.ShouldBe(200);
        var service = TaskRetentionPasses.Service(db, settings, _clock);
        var off = await service.RunOnceAsync(ct);
        off.Passes!.Single(p => p.Pass == "WorkerArchive").Status.ShouldBe(DataRetentionPassStatus.Skipped);
        off.WorkerArchive.ShouldBeNull();
        settings.WorkerArchiveMode = WorkerArchiveMode.DryRun;
        var report = (await service.RunOnceAsync(ct)).WorkerArchive.ShouldNotBeNull();
        report.Eligible.ShouldBe(3);
        report.Marked.ShouldBe(2);
        report.Due.ShouldBe(1);
        report.Changed.ShouldBe(0);
        report.Rows.Select(r => r.Name + " " + r.Decision).Order().ShouldBe(new[]
        {
            "busy task_open", "due archive", "quiet mark", "recent recent", "review review",
            "shared work_unproved", "unknown exit_unknown",
        });
        foreach (var row in report.Rows)
            Console.WriteLine($"DRY {row.Name} {row.Decision}");
        (await db.Agents.CountAsync(a => a.WorkerArchiveMarkedAt != null, ct)).ShouldBe(2);
        (await db.Agents.AnyAsync(a => a.WorkerArchivedAt != null, ct)).ShouldBeFalse();
    }

    [Test]
    public void Invalid_settings_cannot_enable_or_disable_archiving()
    {
        var validator = new RetentionSettingsValidator();
        validator.Validate(null, new RetentionSettings { WorkerArchiveBatchSize = 0 }).Failed.ShouldBeTrue();
        validator.Validate(null, new RetentionSettings { WorkerArchiveMode = (WorkerArchiveMode)99 }).Failed.ShouldBeTrue();
    }

    [Test]
    public async Task Unreadable_archive_is_reported_and_a_later_tree_is_still_backfilled(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var broken = Guid.NewGuid();
        var good = Guid.NewGuid();
        foreach (var root in new[] { broken, good })
        {
            var row = JsonSerializer.Serialize(new
            {
                Id = root, RootTaskId = root, Status = AgentTaskStatus.Succeeded, CompletedAt = Old, Workspace = WorkspaceMode.ReadOnly,
            });
            string[] tasks = [root == broken ? null! : row];
            using var bytes = new MemoryStream();
            using (var zip = new GZipStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
                JsonSerializer.Serialize(zip, new { AgentTasks = tasks });
            db.TaskRetentionArchives.Add(new TaskRetentionArchive
            {
                RootTaskId = root, ArchivedAt = root == broken ? Old : Now, Members = 1, Rows = 1, Payload = bytes.ToArray(),
                Manifest = JsonSerializer.Serialize(new { AgentTasks = TaskTreeArchive.Entry(tasks) }),
            });
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var service = TaskRetentionPasses.Service(db, new RetentionSettings(), _clock);
        var pass = (await service.RunOnceAsync(ct)).Passes!.Single(p => p.Pass == "WorkerTaskEnds");
        pass.Status.ShouldBe(DataRetentionPassStatus.Completed);
        (await db.TaskRetentionArchives.SingleAsync(a => a.RootTaskId == broken, ct)).WorkerEndsRecorded.ShouldBe(false);
        (await db.WorkerTaskEnds.SingleAsync(ct)).TaskId.ShouldBe(good);
    }

    [Test]
    public async Task Both_boundaries_are_inclusive_and_review_does_not_touch_updated_at(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var exact = Seed(db, "exact");
        Seed(db, "session").Session.LastSeenAt = Old.AddSeconds(1);
        Seed(db, "exit").Session.EndedAt = Old.AddSeconds(1);
        Seed(db, "task").Task.CompletedAt = Old.AddSeconds(1);
        Seed(db, "tokens").Session.CodexTokenCountAt = Old.AddSeconds(1);
        await ExecuteAsync(db, ct);
        (await db.Agents.SingleAsync(a => a.WorkerArchiveMarkedAt != null, ct)).Id.ShouldBe(exact.Agent.Id);
        _clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));
        await ExecuteAsync(db, ct);
        (await db.Agents.AnyAsync(a => a.WorkerArchivedAt != null, ct)).ShouldBeFalse();
        _clock.Advance(TimeSpan.FromSeconds(1));
        await ExecuteAsync(db, ct);
        var archived = await db.Agents.SingleAsync(a => a.WorkerArchivedAt != null, ct);
        archived.Id.ShouldBe(exact.Agent.Id);
        archived.WorkerArchivedAt.ShouldBe(Now.AddDays(7));
        archived.UpdatedAt.ShouldBe(Old);
        (await db.AgentTasks.CountAsync(ct)).ShouldBe(5);
        (await db.AgentSessions.CountAsync(ct)).ShouldBe(5);
    }

    [Test]
    public async Task Interruption_clears_a_due_mark_and_starts_a_whole_new_review(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var worker = Seed(db, "replied");
        worker.Agent.WorkerArchiveMarkedAt = Now.AddDays(-7);
        worker.Task.Status = AgentTaskStatus.Working;
        await ExecuteAsync(db, ct);
        var held = await db.Agents.SingleAsync(ct);
        held.WorkerArchiveMarkedAt.ShouldBeNull();
        held.WorkerArchivedAt.ShouldBeNull();
        var task = await db.AgentTasks.SingleAsync(ct);
        task.Status = AgentTaskStatus.Succeeded;
        await ExecuteAsync(db, ct);
        var marked = await db.Agents.SingleAsync(ct);
        marked.WorkerArchiveMarkedAt.ShouldBe(Now);
        marked.WorkerArchivedAt.ShouldBeNull();
    }

    [Test]
    public async Task Batch_skips_locked_rows_and_in_review_rows_in_id_order(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        foreach (var name in new[] { "one", "two", "three" }) Seed(db, name);
        await db.SaveChangesAsync(ct);
        var ids = await db.Agents.OrderBy(a => a.Id).Select(a => a.Id).ToListAsync(ct);
        await using var other = new AppDbContext(options);
        await using (var tx = await other.Database.BeginTransactionAsync(ct))
        {
            await other.Database.ExecuteSqlAsync($"""SELECT FROM "Agents" WHERE "Id" = {ids[0]} FOR UPDATE""", ct);
            await ExecuteAsync(db, ct, 1);
            (await db.Agents.SingleAsync(a => a.WorkerArchiveMarkedAt != null, ct)).Id.ShouldBe(ids[1]);
            await tx.RollbackAsync(ct);
        }
        await ExecuteAsync(db, ct, 1);
        (await db.Agents.SingleAsync(a => a.WorkerArchiveMarkedAt == null, ct)).Id.ShouldBe(ids[2]);
        await ExecuteAsync(db, ct, 1);
        (await db.Agents.CountAsync(a => a.WorkerArchiveMarkedAt == Now, ct)).ShouldBe(3);
    }

    [Test]
    public async Task Standing_reserved_pinned_and_recovering_agents_stay_visible(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Seed(db, "clean");
        Seed(db, "standing").Agent.AlwaysOn = true;
        Seed(db, "warm").Agent.PoolIdleSince = Old;
        Seed(db, "reserved").Agent.PoolReservedForRootTaskId = Guid.NewGuid();
        Seed(db, "running").Agent.Status = AgentStatus.Running;
        Seed(db, "manual").Agent.IsPoolDelegate = false;
        Seed(db, "kill").Agent.PoolKillRetries = 1;
        var pinned = Seed(db, "pinned");
        db.AgentPinnedInstructions.Add(new AgentPinnedInstruction
        {
            AgentId = pinned.Agent.Id, Text = "keep", CreatedAt = Old,
        });
        var recovery = Seed(db, "recovery");
        db.AgentSupervisionStates.Add(new AgentSupervisionState { AgentId = recovery.Agent.Id, ContinuityHeldAt = Old });
        await AssertMarkedAsync(db, ct, "clean");
    }

    [Test]
    public async Task Ownership_includes_session_links_children_parks_and_unreleased_seats(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Seed(db, "clean");
        var signal = Seed(db, "signal").Session;
        signal.Status = SessionStatus.Failed;
        signal.ExitCode = null;
        signal.ExitSignal = 15;
        var runner = Seed(db, "runner").Session;
        runner.ExitCode = null;
        runner.RunnerId = "test";
        runner.RunnerStoreId = Guid.NewGuid();
        runner.RunnerCwd = ".";
        db.RunnerSeatReleases.Add(new RunnerSeatRelease
        {
            SessionId = runner.Id, RunnerId = "test", RunnerStoreId = runner.RunnerStoreId.Value, AcceptedStartedAt = Old,
            State = RunnerSeatReleaseState.Confirmed, ConfirmedAt = Old,
        });
        var via = Seed(db, "via");
        var linked = Seed(db, "linked");
        linked.Task.AgentSessionId = via.Session.Id;
        linked.Task.Status = AgentTaskStatus.Blocked;
        var parent = Seed(db, "parent");
        var child = Seed(db, "child");
        child.Task.RootTaskId = parent.Task.Id;
        child.Task.ParentTaskId = parent.Task.Id;
        child.Task.Depth = 1;
        child.Task.CompletedAt = null;
        var parked = Seed(db, "parked");
        db.AgentTaskParks.Add(new AgentTaskPark
        {
            TaskId = parked.Task.Id, AgentId = parked.Agent.Id, SessionId = parked.Session.Id,
            State = AgentTaskParkState.ResumePending, Attempt = 1, BlockEventId = Guid.NewGuid(),
        });
        var owed = Seed(db, "owed");
        db.RunnerSeatReleases.Add(new RunnerSeatRelease
        {
            SessionId = owed.Session.Id, AcceptedStartedAt = Old, State = RunnerSeatReleaseState.Unresolved,
        });
        var question = Seed(db, "question");
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            AgentSessionId = question.Session.Id, Kind = TranscriptKinds.ToolCall, ToolName = "AskUserQuestion", Sequence = 1,
        });
        var input = Seed(db, "input");
        db.SessionQueuedMessages.Add(new SessionQueuedMessage { AgentSessionId = input.Session.Id, Status = QueuedMessageStatus.Pending });
        var uncertain = Seed(db, "uncertain");
        db.AgentIncidents.Add(new AgentIncident
        {
            SessionId = uncertain.Session.Id, Kind = AgentIncidentKind.DelegateReleaseUnresolved, CreatedAt = Old,
        });
        await AssertMarkedAsync(db, ct, "clean", "runner", "signal");
    }

    [Test]
    public async Task Exact_prune_receipts_only_and_restored_rows_always_win(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        foreach (var name in new[] { "pruned", "missing", "unproved", "young", "restored", "stale", "no-task" })
        {
            var (agent, task, session) = Seed(db, name);
            if (name != "no-task")
                db.WorkerTaskEnds.Add(new WorkerTaskEnd
                {
                    TaskId = task.Id, AgentId = name == "stale" ? Guid.NewGuid() : agent.Id, SessionId = session.Id,
                    CompletedAt = Old, WorkCleared = name is not ("unproved" or "stale"),
                    PrunedSessionLastActivityAt = name == "missing" ? null : name == "young" ? Now : Old,
                });
            if (name == "restored") task.Status = AgentTaskStatus.Working;
            if (name is not ("restored" or "stale")) db.AgentTasks.Remove(task);
            if (name != "stale") db.AgentSessions.Remove(session);
        }
        await AssertMarkedAsync(db, ct, "pruned", "stale");
    }

    [Test]
    public async Task Work_needs_attempt_bound_clearance_and_no_remaining_debt(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        foreach (var name in new[] { "retired", "stale" })
        {
            var task = Seed(db, name).Task;
            task.Workspace = WorkspaceMode.Worktree;
            db.TaskWorktreeRetirements.Add(new TaskWorktreeRetirement
            {
                TaskId = task.Id, TaskAttempt = name == "stale" ? 1 : 2, TaskCompletedAt = Old,
                State = WorktreeRetirementState.Complete, RetirementCompletedAt = Old,
            });
        }
        foreach (var name in new[] { "landed", "present", "previous", "pending" })
        {
            var task = Seed(db, name).Task;
            task.Workspace = WorkspaceMode.Worktree;
            var landing = new AgentTaskLanding
            {
                Id = Guid.NewGuid(), TaskId = task.Id, CreatedAt = name == "previous" ? Old.AddDays(-1) : Old,
                Publication = name == "present" ? LandPublicationOutcome.AlreadyPresent : LandPublicationOutcome.Landed,
                Cleanup = name == "pending" ? LandCleanupStatus.Pending : LandCleanupStatus.Complete,
            };
            db.AgentTaskLandings.Add(landing);
            await db.SaveChangesAsync(ct);
            task.ActiveLandingId = landing.Id;
        }
        Seed(db, "pending-land").Task.LandRequestedAt = Old;
        Seed(db, "slot").Task.RemoteWorkspaceSlotId = "owed";
        Seed(db, "residue").Task.RemoteWorktreeResidue = "unknown";
        Seed(db, "path").Task.RemoteWorktreePath = "remote";
        var sync = Seed(db, "sync");
        db.AgentTaskSyncDebts.Add(new AgentTaskSyncDebt
        {
            TaskId = sync.Task.Id, SettlementEventId = Guid.NewGuid(), Attempt = 2, State = AgentTaskSyncDebtState.Held,
        });
        await AssertMarkedAsync(db, ct, "landed", "present", "retired");
    }

    private async Task AssertMarkedAsync(AppDbContext db, CancellationToken ct, params string[] expected)
    {
        await ExecuteAsync(db, ct);
        (await db.Agents.Where(a => a.WorkerArchiveMarkedAt != null).Select(a => a.Name).ToListAsync(ct))
            .ShouldBe(expected, ignoreOrder: true);
    }

    private async Task ExecuteAsync(AppDbContext db, CancellationToken ct, int limit = 200)
    {
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var result = await TaskRetentionPasses.Service(db, new RetentionSettings
        {
            WorkerArchiveMode = WorkerArchiveMode.Execute, WorkerArchiveBatchSize = limit, SessionRetentionDays = 0,
        }, _clock).RunOnceAsync(ct);
        result.Passes!.ShouldNotContain(p => p.Pass == "WorkerArchive" && p.Status == DataRetentionPassStatus.Failed);
    }

    private static (Agent Agent, AgentTask Task, AgentSession Session) Seed(AppDbContext db, string name)
    {
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), Status = SessionStatus.Stopped, CreatedAt = Old, StartedAt = Old,
            LastSeenAt = Old, EndedAt = Old, ExitCode = 0,
        };
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = name, Slug = name, IsPoolDelegate = true,
            Status = AgentStatus.Stopped, PersistentSessionId = session.Id.ToString(), CreatedAt = Old, UpdatedAt = Old,
        };
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Attempt = 2, AgentId = agent.Id, AgentSessionId = session.Id,
            Title = name, Goal = "test", WorkingDirectory = ".", Status = AgentTaskStatus.Succeeded,
            Workspace = WorkspaceMode.ReadOnly, CreatedAt = Old, CompletedAt = Old,
        };
        db.AddRange(agent, session, task);
        return (agent, task, session);
    }
}
