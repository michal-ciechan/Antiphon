using System.Globalization;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class AgentTaskReplyIntegrationTests
{
    /// <summary>
    /// CARD-2719 item 3 (CARD-0731): a task that settles while a refinement sent to it is still
    /// queued tells its caller so, in the completion note's header block. A refinement the delegate
    /// did receive is not mentioned.
    /// </summary>
    [Test]
    public async Task C2719_settling_with_an_unread_refinement_says_so_in_the_completion()
    {
        using var workspace = new TempWorkspace();
        var parent = await SeedSessionAsync(workspace.Path);
        var now = DateTime.UtcNow;
        var unread = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc).AddMinutes(-14);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent,
            t => t.DispatchedAt = unread.AddMinutes(-11));
        await using (var db = CreateContext())
        {
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session, Sequence = 1, Origin = QueuedMessageOrigin.Delegation,
                ConversationKey = MidTurnInterruptPolicy.ConversationKey(task.Id, Guid.NewGuid()),
                Body = "an earlier refinement", Status = QueuedMessageStatus.Sent, SentAt = unread.AddMinutes(-9),
                CreatedAt = unread.AddMinutes(-10), DeliveryVerdict = DeliveryVerdict.Delivered, DeliveryAttempts = 1,
            });
            // An ordinary refinement shares the task-input key with replies; its Refined event names it.
            var refined = new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, AgentSessionId = session, Type = AgentTaskEventType.Refined,
                Detail = "Caller refined the running task: use multiple runner ids", At = unread,
            };
            db.AgentTaskEvents.Add(refined);
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session, Sequence = 2, Origin = QueuedMessageOrigin.Delegation,
                ConversationKey = AgentTaskInputService.ConversationKey(task.Id, refined.Id),
                Body = "use multiple runner ids", Status = QueuedMessageStatus.Pending, CreatedAt = unread,
            });
            // A pending reply on the same key shape is not a refinement.
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session, Sequence = 3, Origin = QueuedMessageOrigin.Delegation,
                ConversationKey = AgentTaskInputService.ConversationKey(task.Id, Guid.NewGuid()),
                Body = "an answer", Status = QueuedMessageStatus.Pending, CreatedAt = unread.AddMinutes(1),
            });
            await db.SaveChangesAsync();
        }

        using var factory = NewDeliveryFactory();
        await SeedEntryAsync(session, TranscriptKinds.UserPrompt, "an earlier refinement", unread.AddMinutes(-9));
        await SeedTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.", "Plan written.");
        await CreateService(factory).OnTurnEndAsync(session, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Succeeded);
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parent);
        var stamp = unread.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        note.NoteHeader.ShouldNotBeNull().ShouldContain($"A refinement sent at {stamp} was not read before this task settled");
        note.Body.ShouldContain($"A refinement sent at {stamp} was not read before this task settled");
        note.Body.ShouldNotContain(unread.AddMinutes(-10).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        note.Body.ShouldNotContain(unread.AddMinutes(1).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        (await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == session && m.Sequence == 3))
            .Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode, "done", AgentTaskStatus.Succeeded)]
    [Arguments(AgentKind.Codex, "blocked", AgentTaskStatus.Blocked)]
    [Arguments(AgentKind.Grok, "failed", AgentTaskStatus.Failed)]
    public async Task C0731_same_turn_correction_survives_restart_and_stays_queued_only_while_blocked(
        AgentKind kind, string verdict, AgentTaskStatus expected)
    {
        using var workspace = new TempWorkspace();
        var parent = await SeedSessionAsync(workspace.Path);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent, t => t.AgentKind = kind);
        await using (var db = CreateContext())
        {
            (await db.AgentSessions.SingleAsync(s => s.Id == session)).AgentKind = kind;
            db.TranscriptEntries.Add(NewEntry(session, 1, TranscriptKinds.UserPrompt, DelegationReportFormatter.TaskMarker(task.Id)));
            await db.SaveChangesAsync();
        }
        using (var before = NewDeliveryFactory())
            await CreateService(before).RefineAsync(task.Id, "Use multiple runner IDs.", default);

        using var restarted = NewDeliveryFactory();
        var terminal = AttachTerminal(restarted, session);
        var report = "One runner.\n--- next stage ---\nnext: review\nhandoff: Check the design.";
        await SeedEntryAsync(session, TranscriptKinds.AssistantText,
            report + "\n" + DelegationReportFormatter.ReportToken(task.Id, verdict), DateTime.UtcNow);
        await SeedEntryAsync(session, TranscriptKinds.TurnEnd, null, DateTime.UtcNow);
        await CreateService(restarted).OnTurnEndAsync(session, default);
        if (expected != AgentTaskStatus.Blocked)
            await Queue(restarted).FlushSessionAsync(session, default);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(expected);
        settled.NextStage.ShouldBe(PipelineHandoffKind.Review);
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parent);
        note.Body.Split('\n')[0].ShouldContain("refines=1 undelivered");
        note.NoteHeader!.Split('\n')[0].ShouldContain("next=review (stale-brief)");
        note.Body.ShouldContain("was not read");
        terminal.SubmittedBodies.ShouldBeEmpty();
        (await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == session))
            .Status.ShouldBe(expected == AgentTaskStatus.Blocked ? QueuedMessageStatus.Pending : QueuedMessageStatus.Canceled);
        await AssertRefinementCountAsync(settled, 1);
    }

    [Test]
    [Arguments(WorkspaceMode.Worktree, false)]
    [Arguments(WorkspaceMode.Shared, false)]
    [Arguments(WorkspaceMode.Shared, true)]
    public async Task C0731_reply_to_a_question_only_clears_a_correction_seen_before_done(
        WorkspaceMode mode, bool seenAfterReply)
    {
        using var workspace = new TempWorkspace();
        using var factory = new TestScopeFactory(freshScopes: true);
        var service = CreateService(factory);
        var parent = await SeedSessionAsync(workspace.Path);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent, t =>
        {
            t.Workspace = mode;
            if (mode == WorkspaceMode.Worktree)
                t.WorktreePath = Path.Combine(workspace.Path, "missing-worktree");
        });
        await SeedEntryAsync(session, TranscriptKinds.UserPrompt, DelegationReportFormatter.TaskMarker(task.Id), DateTime.UtcNow);
        await service.RefineAsync(task.Id, "Use multiple runner IDs.", default);
        await SeedEntryAsync(session, TranscriptKinds.AssistantText,
            "Which branch?\n" + DelegationReportFormatter.ReportToken(task.Id, "blocked"), DateTime.UtcNow);
        await SeedEntryAsync(session, TranscriptKinds.TurnEnd, null, DateTime.UtcNow);
        await service.OnTurnEndAsync(session, default);

        await using var db = CreateContext();
        var blocked = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        blocked.Status.ShouldBe(AgentTaskStatus.Blocked);
        await AssertRefinementCountAsync(blocked, 1);
        var inputs = db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == session);
        var first = await inputs.SingleAsync();
        await service.AnswerAsync(task.Id, "Use master.", default);
        var answer = await inputs.SingleAsync(m => m.Id != first.Id);
        answer.Body.ShouldNotContain("multiple runner IDs");
        await SeedEntryAsync(session, TranscriptKinds.UserPrompt, answer.Body, DateTime.UtcNow);
        if (seenAfterReply)
            await SeedEntryAsync(session, TranscriptKinds.QueuedUserPrompt, first.Body, DateTime.UtcNow);
        else if (mode == WorkspaceMode.Shared)
        {
            await service.RefineAsync(task.Id, "Use separate paths.", default);
            var second = await inputs.SingleAsync(m => m.Id != first.Id && m.Id != answer.Id);
            await SeedEntryAsync(session, TranscriptKinds.QueuedUserPrompt, second.Body, DateTime.UtcNow);
        }
        await SeedEntryAsync(session, TranscriptKinds.AssistantText,
            "Plan written.\n--- next stage ---\nnext: review\nhandoff: Check it.\n"
            + DelegationReportFormatter.ReportToken(task.Id, "done"), DateTime.UtcNow);
        await SeedEntryAsync(session, TranscriptKinds.TurnEnd, null, DateTime.UtcNow);
        await service.OnTurnEndAsync(session, default);

        var done = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        done.Status.ShouldBe(AgentTaskStatus.Succeeded);
        done.NextStage.ShouldBe(PipelineHandoffKind.Review);
        if (mode == WorkspaceMode.Worktree)
            TaskProgressJson.TryReadEvidence(done.CompletionProgressEvidenceJson).ShouldNotBeNull();
        await AssertRefinementCountAsync(done, seenAfterReply ? 0 : 1);
        var note = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == parent)
            .OrderByDescending(m => m.Sequence).FirstAsync();
        if (seenAfterReply)
            note.Body.ShouldNotContain("stale-brief");
        else
        {
            note.NoteHeader.ShouldNotBeNull().ShouldContain("next=review (stale-brief)");
            TaskProgressJson.UndeliveredRefinements(done.CompletionProgressEvidenceJson, done.Attempt)
                .ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(first.CreatedAt);
        }
        (await inputs.SingleAsync(m => m.Id == first.Id)).Status.ShouldBe(
            seenAfterReply ? QueuedMessageStatus.Sent : QueuedMessageStatus.Canceled);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C0731_worktree_progress_keeps_a_previous_miss_without_a_queue_row(bool anotherSeen)
    {
        using var workspace = new TempWorkspace();
        using var factory = new TestScopeFactory(freshScopes: true);
        var service = CreateService(factory);
        var missed = DateTime.UtcNow.AddMinutes(-1);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.Workspace = WorkspaceMode.Worktree;
            t.WorktreePath = Path.Combine(workspace.Path, "missing-worktree");
            t.DispatchedAt = missed.AddMinutes(-1);
            t.CompletionProgressEvidenceJson = TaskProgressJson.RecordRefinements(null, t.Attempt, [missed]);
        });
        var prompt = DelegationReportFormatter.TaskMarker(task.Id);
        if (anotherSeen)
        {
            await SeedEntryAsync(session, TranscriptKinds.UserPrompt, prompt, DateTime.UtcNow);
            await service.RefineAsync(task.Id, "Use separate paths.", default);
            prompt = DelegationReportFormatter.BuildRefinement(task, "Use separate paths.");
        }
        await SeedTurnAsync(session, prompt, "Plan written.");
        await service.OnTurnEndAsync(session, default);

        await using var db = CreateContext();
        var done = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        done.Status.ShouldBe(AgentTaskStatus.Succeeded);
        TaskProgressJson.TryReadEvidence(done.CompletionProgressEvidenceJson).ShouldNotBeNull()
            .Refinements.ShouldNotBeNull().UndeliveredAt.ShouldHaveSingleItem().ShouldBe(missed);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task C0731_one_prompt_joined_with_a_draft_confirms_only_one_correction(int submissions)
    {
        using var workspace = new TempWorkspace();
        using var factory = new TestScopeFactory(freshScopes: true);
        var service = CreateService(factory);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path);
        await SeedEntryAsync(session, TranscriptKinds.UserPrompt, DelegationReportFormatter.TaskMarker(task.Id), DateTime.UtcNow);
        const string correction = "Use multiple runner IDs.";
        for (var i = 0; i < submissions; i++)
            await service.RefineAsync(task.Id, correction, default);
        await SeedTurnAsync(session, "An operator draft\n" + DelegationReportFormatter.BuildRefinement(task, correction),
            "Plan written.\n" + DelegationReportFormatter.ReportToken(task.Id, "done"));
        await service.OnTurnEndAsync(session, default);

        await using var db = CreateContext();
        var done = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        done.Status.ShouldBe(AgentTaskStatus.Succeeded);
        await AssertRefinementCountAsync(done, submissions - 1);
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode, TranscriptKinds.QueuedUserPrompt, false)]
    [Arguments(AgentKind.Codex, TranscriptKinds.UserPrompt, false)]
    [Arguments(AgentKind.Grok, TranscriptKinds.UserPrompt, false)]
    [Arguments(AgentKind.ClaudeCode, TranscriptKinds.UserPrompt, true)]
    public async Task C0731_only_matching_prompts_before_the_report_count_even_if_queue_verdicts_disagree(
        AgentKind kind, string promptKind, bool includeLate)
    {
        using var workspace = new TempWorkspace();
        var parent = await SeedSessionAsync(workspace.Path);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent, t =>
        {
            t.Attempt = 2;
            t.AgentKind = kind;
        });
        var seen = DelegationReportFormatter.BuildRefinement(task, "Use multiple runner IDs.");
        var late = DelegationReportFormatter.BuildRefinement(task, "Use separate paths.");
        await using (var db = CreateContext())
        {
            (await db.AgentSessions.SingleAsync(s => s.Id == session)).AgentKind = kind;
            void Add(int sequence, string body, QueuedMessageStatus status, DateTime at, DeliveryVerdict? verdict = null) =>
                db.SessionQueuedMessages.Add(new SessionQueuedMessage
                {
                    Id = Guid.NewGuid(), AgentSessionId = session, Sequence = sequence, Origin = QueuedMessageOrigin.Delegation,
                    ConversationKey = MidTurnInterruptPolicy.ConversationKey(task.Id, Guid.NewGuid()),
                    Body = body, Status = status, CreatedAt = at, DeliveryAttempts = 1,
                    LastDeliveryBaselineSequence = 1, DeliveryVerdict = verdict,
                });
            Add(1, "previous attempt", QueuedMessageStatus.Sent, task.DispatchedAt!.Value.AddMinutes(-1));
            Add(2, "withdrawn", QueuedMessageStatus.Canceled, DateTime.UtcNow);
            Add(3, seen, QueuedMessageStatus.Sent, DateTime.UtcNow);
            db.TranscriptEntries.Add(NewEntry(session, 1, TranscriptKinds.UserPrompt, DelegationReportFormatter.TaskMarker(task.Id)));
            db.TranscriptEntries.Add(NewEntry(session, 2, promptKind, seen));
            db.TranscriptEntries.Add(NewEntry(session, 3, TranscriptKinds.AssistantText,
                "Plan written.\n" + DelegationReportFormatter.ReportToken(task.Id, "done")));
            var end = NewEntry(session, 4, TranscriptKinds.TurnEnd, null);
            end.StopReason = "end_turn";
            db.TranscriptEntries.Add(end);
            if (includeLate)
            {
                Add(4, late, QueuedMessageStatus.Sent, DateTime.UtcNow, DeliveryVerdict.Delivered);
                db.TranscriptEntries.Add(NewEntry(session, 5, TranscriptKinds.UserPrompt, late));
            }
            await db.SaveChangesAsync();
        }

        using var factory = NewDeliveryFactory();
        await CreateService(factory).OnTurnEndAsync(session, default);
        await using var verify = CreateContext();
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parent);
        if (includeLate)
            note.Body.Split('\n')[0].ShouldContain("refines=1 undelivered");
        else
        {
            note.Body.ShouldNotContain("stale-brief");
            note.Body.ShouldNotContain("not read");
            note.Body.ShouldNotContain("undelivered");
        }
        await AssertRefinementCountAsync(await verify.AgentTasks.SingleAsync(t => t.Id == task.Id), includeLate ? 1 : 0);
    }

    private static async Task AssertRefinementCountAsync(AgentTask task, int expected)
    {
        using var reader = NewDeliveryFactory();
        var summary = await reader.ServiceProvider.GetRequiredService<AgentTaskService>().GetSummaryAsync(task, [task]);
        var json = JsonSerializer.SerializeToElement(summary, TaskProgressJson.Options);
        json.TryGetProperty("undeliveredRefinements", out var count).ShouldBeTrue();
        count.GetInt32().ShouldBe(expected);
    }
}
