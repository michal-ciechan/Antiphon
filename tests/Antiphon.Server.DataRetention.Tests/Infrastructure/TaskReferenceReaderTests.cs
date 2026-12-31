using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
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
