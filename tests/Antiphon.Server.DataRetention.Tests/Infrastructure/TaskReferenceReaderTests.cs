using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-2896 S1. The reference reader generated from <see cref="TaskReferenceInventory"/> finds every reason to keep a
/// task tree, including the five ways review 93a332e2 found to delete a task that is still needed.
/// </summary>
[Category("Integration")]
public sealed class TaskReferenceReaderTests
{
    private static readonly DateTime Now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Cutoff = Now.AddDays(-90);

    [Test]
    public async Task Every_generated_query_runs_on_an_empty_schema()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

        (await Read(db)).ShouldBeEmpty();
    }

    [Test]
    public async Task A_review_subject_is_kept_by_the_review_that_names_it()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var subject = TaskRow(db, 181);
        var review = TaskRow(db, 0);
        review.ReviewSubjectTaskId = subject.Id;
        await db.SaveChangesAsync();

        (await Read(db)).ShouldContain(new TaskRetentionReference("AgentTasks.ReviewSubjectTaskId", review.Id, subject.Id));
    }

    [Test]
    [Arguments("--- review evidence ---")]
    [Arguments("--- Review Evidence ---")]
    public async Task A_stored_review_report_keeps_its_subject_whatever_the_heading_case(string heading)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var card = OpenCard(db);
        var subject = TaskRow(db, 181);
        subject.CardId = card.Id;
        subject.Workspace = WorkspaceMode.Worktree;
        var review = TaskRow(db, 0);
        review.CardId = card.Id;
        review.Role = AgentTaskRole.Review;
        review.Stage = OrchestrationStage.Review;
        review.Workspace = WorkspaceMode.Worktree;
        review.VerificationProfileVersion = 1;
        review.VerificationRound = VerificationRound.Final;
        review.Result = $"""
            {heading}
            subjectTaskId: {subject.Id}
            reviewedSourceSha: {new string('a', 40)}
            reviewedSourceClean: true
            ordinaryScopeCompleted: Full
            [antiphon-finding:{Server.Application.Services.DelegationReportFormatter.Short(review.Id)} clean]
            """;
        db.StageOutcomes.Add(new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
            Source = StageOutcomeSource.Delegate, StageTaskId = review.Id, RecordedAt = Now,
        });
        await db.SaveChangesAsync();

        (await Read(db)).ShouldContain(new TaskRetentionReference("AgentTasks.Result", review.Id, subject.Id));
    }

    [Test]
    public async Task Open_settlement_sync_debt_keeps_its_task_over_all_attempts()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var byState = Enum.GetValues<AgentTaskSyncDebtState>().ToDictionary(state => state, _ => TaskRow(db, 181));
        foreach (var (state, task) in byState)
        {
            db.AgentTaskSyncDebts.Add(new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(), TaskId = task.Id, Attempt = 3, SettlementEventId = Guid.NewGuid(), State = state,
                Attempts = 40, CreatedAt = Now.AddDays(-181), UpdatedAt = Now.AddDays(-181),
            });
        }
        await db.SaveChangesAsync();

        var held = (await Read(db)).Where(r => r.Entry == "AgentTaskSyncDebts.TaskId").Select(r => r.TargetTaskId).ToList();
        held.ShouldBe([byState[AgentTaskSyncDebtState.Pending].Id, byState[AgentTaskSyncDebtState.Ready].Id,
            byState[AgentTaskSyncDebtState.Held].Id], ignoreOrder: true);
    }

    [Test]
    public async Task A_succeeded_code_sibling_is_kept_until_its_card_is_done()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var open = OpenCard(db);
        var done = OpenCard(db);
        done.Status = CardStatus.Done;
        var sibling = TaskRow(db, 181);
        sibling.CardId = open.Id;
        sibling.Role = AgentTaskRole.Code;
        var finished = TaskRow(db, 181);
        finished.CardId = done.Id;
        finished.Role = AgentTaskRole.Code;
        var recent = TaskRow(db, 10);
        recent.CardId = open.Id;
        recent.Role = AgentTaskRole.Code;
        var canceled = OpenCard(db);
        canceled.Status = CardStatus.Canceled;
        var reopenable = TaskRow(db, 181);
        reopenable.CardId = canceled.Id;
        reopenable.Role = AgentTaskRole.Code;
        await db.SaveChangesAsync();

        var held = (await Read(db)).Where(r => r.Entry == "unlanded_sibling").Select(r => r.TargetTaskId).ToList();
        held.ShouldBe([sibling.Id, reopenable.Id], ignoreOrder: true,
            "only old terminal tasks are candidates; a done card's siblings no longer decide, a canceled card can be reopened");
    }

    [Test]
    public async Task An_enabled_or_disabled_delegate_schedule_keeps_the_tasks_it_names_by_full_or_short_id()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var subject = TaskRow(db, 181);
        var followed = TaskRow(db, 181, Guid.Parse("abcdef01-0000-4000-8000-000000000001"));
        var twin = TaskRow(db, 181, Guid.Parse("abcdef01-ffff-4000-8000-000000000002"));
        var other = TaskRow(db, 181, Guid.Parse("abcdef02-0000-4000-8000-000000000003"));
        var enabled = Schedule(db, enabled: true, $$"""{"goal":"g","reviewSubjectTaskId":"{{subject.Id}}","followUpOnTask":"ABCDEF01"}""");
        var disabled = Schedule(db, enabled: false, $$"""{"goal":"g","worktreeBaseTask":"{{other.Id}}"}""");
        Schedule(db, enabled: true, "not json");
        await db.SaveChangesAsync();

        var references = await Read(db);
        references.ShouldContain(new TaskRetentionReference("Schedules.DelegateRequestJson:reviewSubjectTaskId", null, subject.Id));
        references.Where(r => r.Entry == "Schedules.DelegateRequestJson:followUpOnTask").Select(r => r.TargetTaskId)
            .ShouldBe([followed.Id, twin.Id], ignoreOrder: true, "an ambiguous short id keeps every task it can name");
        references.ShouldContain(new TaskRetentionReference("Schedules.DelegateRequestJson:worktreeBaseTask", null, other.Id));
        enabled.Enabled.ShouldBeTrue();
        disabled.Enabled.ShouldBeFalse();
    }

    [Test]
    public async Task A_preview_source_inside_json_is_an_edge_and_bad_json_is_skipped()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var source = TaskRow(db, 181);
        var continuation = TaskRow(db, 0);
        continuation.WorktreeBasePreviewJson = $$$"""{"decision":{"SourceTaskId":"{{{source.Id}}}"}}""";
        TaskRow(db, 0).WorktreeBasePreviewJson = "{broken";
        TaskRow(db, 0).VerificationAdmissionJson = """{"subjectTaskId":"not-a-uuid"}""";
        await db.SaveChangesAsync();

        (await Read(db)).ShouldBe([new TaskRetentionReference("AgentTasks.WorktreeBasePreviewJson:decision.SourceTaskId", continuation.Id, source.Id)]);
    }

    [Test]
    public async Task A_finished_land_note_holds_nothing_and_an_outstanding_one_holds_its_task()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var finished = TaskRow(db, 181);
        var outstanding = TaskRow(db, 181);
        Note(db, finished, LandNotificationState.Confirmed);
        Note(db, outstanding, LandNotificationState.AwaitingReceipt);
        await db.SaveChangesAsync();

        (await Read(db)).Where(r => r.Entry == "AgentTaskLandNotifications.TaskId").Select(r => r.TargetTaskId)
            .ShouldBe([outstanding.Id]);
    }

    [Test]
    public async Task The_newest_owner_of_an_agent_is_kept_by_dispatch_order_as_well_as_by_creation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var agent = new Agent { Id = Guid.NewGuid(), Name = "seat", Slug = $"seat-{Guid.NewGuid():N}", WorkingDirectory = ".", CreatedAt = Now, UpdatedAt = Now };
        db.Agents.Add(agent);
        // Review finding 2: A was created first but dispatched last, so the failed-owner readers see A as newest.
        var a = TaskRow(db, 200);
        a.AgentId = agent.Id;
        a.Status = AgentTaskStatus.Failed;
        a.DispatchedAt = Now.AddDays(-100);
        a.CompletedAt = Now.AddDays(-100);
        var b = TaskRow(db, 150);
        b.AgentId = agent.Id;
        b.DispatchedAt = Now.AddDays(-140);
        b.CompletedAt = Now.AddDays(-140);
        await db.SaveChangesAsync();

        (await Read(db)).Where(r => r.Entry == "seat_latest_owner").Select(r => r.TargetTaskId).ShouldBe([a.Id, b.Id], ignoreOrder: true);
    }

    [Test]
    public async Task A_dead_session_failure_without_a_next_check_is_kept_for_its_note()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var dead = TaskRow(db, 181);
        dead.Status = AgentTaskStatus.Failed;
        dead.ReplyTo = AgentTaskReplyTo.Session;
        dead.ParentSessionId = Guid.NewGuid();
        dead.FailureReason = "Session died before the task settled: runner lost";
        var noted = TaskRow(db, 181);
        noted.Status = AgentTaskStatus.Failed;
        noted.ReplyTo = AgentTaskReplyTo.Session;
        noted.ParentSessionId = Guid.NewGuid();
        noted.FailureReason = "Session died before the task settled: runner lost";
        noted.CompletionNoteQueuedAt = Now.AddDays(-181);
        await db.SaveChangesAsync();

        (await Read(db)).Where(r => r.Entry == "failure_reminder").Select(r => r.TargetTaskId).ShouldBe([dead.Id]);
    }

    [Test]
    public async Task A_ref_only_runner_worktree_is_kept_until_retired()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var remote = TaskRow(db, 181);
        remote.RemoteWorktreePath = "/srv/antiphon/worktrees/ref-only";
        await db.SaveChangesAsync();

        (await Read(db)).ShouldContain(new TaskRetentionReference("worktree_not_retired", null, remote.Id));
    }

    [Test]
    public async Task A_runner_folder_is_kept_after_the_desktop_retirement_completes()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        // Review round 3 finding 1: the retirement leaves the runner folder on purpose, and the runner mirror still lists it.
        var both = TaskRow(db, 200);
        both.WorktreePath = "C:/w/desk";
        both.RemoteWorktreePath = "/srv/antiphon/worktrees/both";
        Retired(db, both);
        var desktopOnly = TaskRow(db, 200);
        desktopOnly.WorktreePath = "C:/w/desk-only";
        Retired(db, desktopOnly);
        await db.SaveChangesAsync();

        (await Read(db)).Where(r => r.Entry == "worktree_not_retired").Select(r => r.TargetTaskId).ShouldBe([both.Id]);
    }

    [Test]
    public async Task A_worktree_named_again_after_normalizing_is_kept()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        // Each pair is equal to WorkspaceReservationKey.NormalizeRef or PathsEqual: the old task is held while the recent one exists.
        (string? Branch, string? Path, string? OtherBranch, string? OtherPath)[] pairs =
        [
            ("feat/a", null, "refs/heads/feat/a", null),
            (null, @"C:\Work\Tree\", null, "c:/work/tree"),
            (null, "/w//q2", null, "/w/q2"),
            (null, "/w/./q3", null, "/w/q3"),
            (null, "/w/x/../q4", null, "/w/q4"),
            (null, "/w/q5", null, "/w/y/z/../../q5"),
            (null, "/w/q6\t", null, "/w/q6"),
            ("feat/b7\r\n", null, "feat/b7", null),
        ];
        var held = new List<Guid>();
        foreach (var (branch, path, otherBranch, otherPath) in pairs)
        {
            var old = TaskRow(db, 181);
            old.WorktreeBranch = branch;
            old.WorktreePath = path;
            held.Add(old.Id);
            var recent = TaskRow(db, 1);
            recent.WorktreeBranch = otherBranch;
            recent.WorktreePath = otherPath;
        }
        // A '..' left over after resolving cannot be compared, so the path is held.
        var escaping = TaskRow(db, 181);
        escaping.WorktreePath = "/w/../../q8";
        held.Add(escaping.Id);
        var alone = TaskRow(db, 181);
        alone.WorktreeBranch = "feat/other";
        alone.WorktreePath = "/w/other";
        await db.SaveChangesAsync();

        (await Read(db)).Where(r => r.Entry == "worktree_identity_ambiguity").Select(r => r.TargetTaskId).ShouldBe(held, ignoreOrder: true);
    }

    [Test]
    public async Task The_worktree_identity_hold_scales_to_20000_tasks()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        // Half old (candidates), half recent (the other side of the identity join), no identity shared.
        var template = TaskRow(db, 181);
        template.WorktreeBranch = "feat/b-0";
        template.WorktreePath = "C:/w/0";
        await db.SaveChangesAsync();
        var identity = TaskReferenceInventory.ExistenceDependencies.Where(d => d.Name == "worktree_identity_ambiguity").ToList();
        var sql = TaskReferenceQuery.BuildExistenceHolds(db.Model, identity);

        var seeded = 1;
        foreach (var size in new[] { 2_000, 20_000 })
        {
            seeded += await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AgentTasks"
                SELECT r.*
                FROM "AgentTasks" t
                CROSS JOIN (SELECT gen_random_uuid() AS id, n FROM generate_series({seeded}, {size - 1}) AS n) g
                CROSS JOIN LATERAL jsonb_populate_record(t, jsonb_build_object('Id', g.id, 'RootTaskId', g.id,
                    'WorktreeBranch', 'feat/b-' || g.n, 'WorktreePath', 'C:/w/' || g.n,
                    'CreatedAt', CASE WHEN g.n % 2 = 0 THEN {Now.AddDays(-181)} ELSE {Now.AddDays(-1)} END,
                    'CompletedAt', CASE WHEN g.n % 2 = 0 THEN {Now.AddDays(-181)} ELSE {Now.AddDays(-1)} END)) r
                WHERE t."Id" = {template.Id}
                """);
            seeded.ShouldBe(size);
            // Production tables have statistics (autovacuum); without them the planner guesses one row and loops.
            await db.Database.ExecuteSqlRawAsync("""ANALYZE "AgentTasks" """);

            var plans = await db.Database.SqlQueryRaw<string>("EXPLAIN (ANALYZE, TIMING OFF, FORMAT JSON) " + sql,
                new Npgsql.NpgsqlParameter("retention_cutoff", Cutoff)).ToListAsync();
            using var document = JsonDocument.Parse(plans.Single());
            var plan = document.RootElement[0].GetProperty("Plan");
            plan.GetProperty("Actual Rows").GetDouble().ShouldBe(0, "no two tasks share a worktree identity");

            // Allow several scans plus hash or sort steps. The old OR join tested every task against every recent task.
            var visits = PlanRowVisits(plan);
            Console.WriteLine($"identity hold over {size} tasks: {visits} plan row visits");
            visits.ShouldBeInRange(size, 32 * size, "worktree identity checks should scale linearly with task count");
        }
    }

    private static double PlanRowVisits(JsonElement node)
    {
        // EXPLAIN reports per-loop averages. Count rejected pairs even when the join returns nothing.
        double Removed(string name) => node.TryGetProperty(name, out var value) ? value.GetDouble() : 0;
        var rows = node.GetProperty("Actual Rows").GetDouble() + Removed("Rows Removed by Filter") + Removed("Rows Removed by Join Filter");
        var visits = rows * node.GetProperty("Actual Loops").GetDouble();
        return visits + (node.TryGetProperty("Plans", out var children) ? children.EnumerateArray().Sum(PlanRowVisits) : 0);
    }

    private static void Retired(AppDbContext db, AgentTask task) => db.TaskWorktreeRetirements.Add(new TaskWorktreeRetirement
    {
        Id = Guid.NewGuid(),
        TaskId = task.Id,
        TaskAttempt = task.Attempt,
        TerminalStatus = task.Status,
        TaskCompletedAt = task.CompletedAt!.Value,
        ReleasedTaskRevision = Guid.NewGuid(),
        ReleasedAt = task.CompletedAt!.Value.AddHours(1),
        State = WorktreeRetirementState.Complete,
        Active = false,
        UpdatedAt = task.CompletedAt!.Value.AddHours(2),
        SourceSha = new string('a', 40),
        SourceFullRef = "refs/heads/feat/retired",
        WorktreePath = task.WorktreePath ?? "C:/w/retired",
        RepositoryPath = "C:/w",
        CommonDirectory = "C:/w",
        GitDirectory = "C:/w/.git",
    });

    /// <summary>
    /// CARD-2896 S3. The fresh check reads for a batch only. For any set of targets it must give exactly what the whole-table read
    /// gives for them: a column, a JSON id in any form <see cref="Guid.TryParse(string?, out Guid)"/> reads, a short id, and holds.
    /// </summary>
    [Test]
    public async Task C2896_A_read_for_some_targets_equals_the_whole_read_for_them()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var subject = TaskRow(db, 181);
        var reviewer = TaskRow(db, 0);
        reviewer.ReviewSubjectTaskId = subject.Id;
        var followed = TaskRow(db, 181, Guid.Parse("abcdef01-0000-4000-8000-000000000001"));
        var twin = TaskRow(db, 181, Guid.Parse("abcdef01-ffff-4000-8000-000000000002"));
        var padded = TaskRow(db, 181);
        var braced = TaskRow(db, 181);
        var bare = TaskRow(db, 181);
        Schedule(db, enabled: true, $$"""{"goal":"g","followUpOnTask":"ABCDEF01","reviewSubjectTaskId":"  {{padded.Id}}\t"}""");
        Schedule(db, enabled: true, $$"""{"goal":"g","worktreeBaseTask":"{{braced.Id.ToString("B").ToUpperInvariant()}}","repairSourceTaskId":"{{bare.Id:N}}"}""");
        // Spellings .NET reads back (Trim, Guid.TryParse) that a SQL text filter misses: Unicode padding and the X form.
        var nbsp = TaskRow(db, 181);
        var narrow = TaskRow(db, 181);
        var nextLine = TaskRow(db, 181);
        var hex = TaskRow(db, 181);
        Schedule(db, enabled: true, "{\"goal\":\"g\",\"followUpOnTask\":\"\u00A0" + nbsp.Id + "\",\"reviewSubjectTaskId\":\"\u202F" + narrow.Id
            + "\",\"worktreeBaseTask\":\"" + nextLine.Id + "\u0085\",\"repairSourceTaskId\":\"" + hex.Id.ToString("X") + "\"}");
        var source = TaskRow(db, 181);
        TaskRow(db, 0).WorktreeBasePreviewJson = $$$"""{"decision":{"SourceTaskId":"{{{source.Id}}}"}}""";
        var open = OpenCard(db);
        var sibling = TaskRow(db, 181);
        sibling.CardId = open.Id;
        sibling.Role = AgentTaskRole.Code;
        var renamed = TaskRow(db, 181);
        renamed.WorktreePath = @"C:\Work\Tree\";
        TaskRow(db, 1).WorktreePath = "c:/work/tree";
        var unrelated = TaskRow(db, 181);
        await db.SaveChangesAsync();
        var store = new DataRetentionStore(db, new EfUnitOfWork(db));
        var whole = await store.ReadTaskRetentionReferencesAsync(Cutoff, default);
        foreach (var named in new[] { subject, followed, twin, padded, braced, bare, nbsp, narrow, nextLine, hex, source, sibling, renamed })
            whole.Select(r => r.TargetTaskId).ShouldContain(named.Id, "every kind of reference is present");

        Guid[][] batches =
        [
            [subject.Id, followed.Id, padded.Id, renamed.Id, nbsp.Id, hex.Id],
            [narrow.Id, nextLine.Id],
            [twin.Id, braced.Id, bare.Id, source.Id, sibling.Id, unrelated.Id],
            [unrelated.Id],
        ];
        foreach (var batch in batches)
        {
            var scoped = await store.ReadTaskRetentionReferencesForAsync(batch, Cutoff, default);
            scoped.Select(r => r.ToString()).Order(StringComparer.Ordinal).ShouldBe(
                whole.Where(r => batch.Contains(r.TargetTaskId)).Select(r => r.ToString()).Order(StringComparer.Ordinal));
        }
    }

    private static Task<List<TaskRetentionReference>> Read(AppDbContext db) =>
        new DataRetentionStore(db, new EfUnitOfWork(db)).ReadTaskRetentionReferencesAsync(Cutoff, default);

    private static AgentTask TaskRow(AppDbContext db, int days, Guid? id = null)
    {
        var taskId = id ?? Guid.NewGuid();
        var at = Now.AddDays(-days);
        var task = new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = "retention", Goal = "report", WorkingDirectory = ".",
            Status = AgentTaskStatus.Succeeded, CreatedAt = at, CompletedAt = at,
        };
        db.AgentTasks.Add(task);
        return task;
    }

    private static Card OpenCard(AppDbContext db)
    {
        var project = new Project { Id = Guid.NewGuid(), Name = $"retention-{Guid.NewGuid():N}", CreatedAt = Now, UpdatedAt = Now };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "retention", CreatedAt = Now, UpdatedAt = Now };
        var column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "backlog", Name = "Backlog",
            CardStatus = CardStatus.Backlog, CreatedAt = Now, UpdatedAt = Now };
        var card = new Card { Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id,
            Identifier = $"CARD-{Random.Shared.Next(1000, 9999)}", Title = "retention", CreatedAt = Now, UpdatedAt = Now };
        db.AddRange(project, board, column, card);
        return card;
    }

    private static Schedule Schedule(AppDbContext db, bool enabled, string request)
    {
        var schedule = new Schedule
        {
            Id = Guid.NewGuid(), Name = $"delegate-{Guid.NewGuid():N}", Kind = ScheduleKind.Delegate, Repeat = ScheduleRepeat.Once,
            TimeZoneId = "UTC", Enabled = enabled, DelegateRequestJson = request, CreatedAt = Now, UpdatedAt = Now,
        };
        db.Schedules.Add(schedule);
        return schedule;
    }

    private static void Note(AppDbContext db, AgentTask task, LandNotificationState state) =>
        db.AgentTaskLandNotifications.Add(new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = AddEvent(db, task), Kind = LandNotificationKind.TaskCompletion,
            State = state, Body = "report", ContentDigest = Server.Application.Services.DelegationNoteDigest.Compute("report"),
            ReplyTo = AgentTaskReplyTo.Session, CreatedAt = Now.AddDays(-181), NextAttemptAt = Now.AddDays(-181),
            ConfirmedAt = state == LandNotificationState.Confirmed ? Now.AddDays(-181) : null,
            ConfirmingPromptSequence = state == LandNotificationState.Confirmed ? 21 : null,
        });

    private static Guid AddEvent(AppDbContext db, AgentTask task)
    {
        var id = Guid.NewGuid();
        db.AgentTaskEvents.Add(new AgentTaskEvent { Id = id, AgentTaskId = task.Id, Type = AgentTaskEventType.Created, At = task.CreatedAt });
        return id;
    }
}
