using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class AgentTaskReplyIntegrationTests
{
    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2802_normal_answer_turn_settles_immediately(AgentKind kind)
    {
        using var workspace = new TempWorkspace();
        using var factory = new TestScopeFactory(freshScopes: true);
        var service = CreateService(factory);
        var (task, session) = await AskAsync(workspace.Path, kind, service, refine: false);
        await service.AnswerAsync(task.Id, "Use master.", default);
        await using var db = CreateContext();
        var answer = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == session);
        await SeedTurnAsync(session, answer.Body, "Used master.");
        await service.OnTurnEndAsync(session, default);
        var done = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        done.Status.ShouldBe(AgentTaskStatus.Succeeded);
        done.Result.ShouldBe("Used master.");
        var note = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == task.ParentSessionId)
            .OrderByDescending(m => m.Sequence).FirstAsync();
        note.Body.ShouldNotContain("answer was not confirmed");
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2802_correction_turn_cannot_finish_before_the_answer_turn(AgentKind kind)
    {
        using var workspace = new TempWorkspace();
        using var before = new TestScopeFactory(freshScopes: true);
        var service = CreateService(before);
        var (task, session) = await AskAsync(workspace.Path, kind, service, refine: true);
        await service.AnswerAsync(task.Id, "Use master.", default);

        // The Blocked flush was deferred. Drain the real queue after a server restart.
        using var restarted = NewDeliveryFactory();
        var terminal = AttachTerminal(restarted, session);
        terminal.OnSubmitted = body => SeedEntryAsync(session, TranscriptKinds.UserPrompt, body, DateTime.UtcNow);
        var queue = Queue(restarted);
        await queue.FlushSessionAsync(session, default);
        await using var db = CreateContext();
        var inputs = await db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == session)
            .OrderBy(m => m.Sequence).ToListAsync();
        inputs.Count.ShouldBe(2);
        terminal.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(inputs[0].Body);
        inputs[1].Status.ShouldBe(QueuedMessageStatus.Pending);

        var replies = CreateService(restarted);
        await FinishAsync(replies, task, session, "Correction only.");
        var tasks = db.AgentTasks.AsNoTracking().Where(t => t.Id == task.Id);
        (await tasks.SingleAsync()).Status.ShouldBe(AgentTaskStatus.Working);
        (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Completed))
            .ShouldBeFalse();

        await queue.FlushSessionAsync(session, default);
        terminal.SubmittedBodies.Last().ShouldBe(inputs[1].Body);
        // Replaying the old boundary after delivery still cannot settle it.
        await replies.OnTurnEndAsync(session, default);
        (await tasks.SingleAsync()).Status.ShouldBe(AgentTaskStatus.Working);
        await FinishAsync(replies, task, session, "Used master.");
        var done = await tasks.SingleAsync();
        done.Status.ShouldBe(AgentTaskStatus.Succeeded);
        done.Result.ShouldBe("Used master.");
        await queue.FlushSessionAsync(session, default);
        terminal.SubmittedBodies.Count.ShouldBe(2);
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode, TranscriptKinds.QueuedUserPrompt)]
    [Arguments(AgentKind.Codex, TranscriptKinds.UserPrompt)]
    [Arguments(AgentKind.Grok, TranscriptKinds.UserPrompt)]
    public async Task C2802_each_question_needs_its_own_answer_even_with_identical_text(AgentKind kind, string promptKind)
    {
        using var workspace = new TempWorkspace();
        using var factory = new TestScopeFactory(freshScopes: true);
        var service = CreateService(factory);
        var (task, session) = await AskAsync(workspace.Path, kind, service, refine: false);
        await using var db = CreateContext();
        var tasks = db.AgentTasks.AsNoTracking().Where(t => t.Id == task.Id);
        var inputs = db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == session);
        await service.AnswerAsync(task.Id, "Yes.", default);
        var first = await inputs.SingleAsync();
        await SeedEntryAsync(session, promptKind, first.Body, DateTime.UtcNow);
        await FinishAsync(service, task, session, "Should I include the tests?", "blocked");
        var blocked = await tasks.SingleAsync();
        blocked.Status.ShouldBe(AgentTaskStatus.Blocked);
        blocked.Result.ShouldBe("Should I include the tests?");

        await service.AnswerAsync(task.Id, "Yes.", default);
        var second = await inputs.SingleAsync(m => m.Id != first.Id);
        await SeedTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id), "Still on the first answer.");
        await service.OnTurnEndAsync(session, default);
        (await tasks.SingleAsync()).Status.ShouldBe(AgentTaskStatus.Working);
        await SeedEntryAsync(session, promptKind, second.Body, DateTime.UtcNow);
        await FinishAsync(service, task, session, "Included tests.");
        var done = await tasks.SingleAsync();
        done.Status.ShouldBe(AgentTaskStatus.Succeeded);
        done.Result.ShouldBe("Included tests.");
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2802_undeliverable_answer_expires_with_a_visible_warning_and_no_late_typing(AgentKind kind)
    {
        using var workspace = new TempWorkspace();
        using var factory = new TestScopeFactory(freshScopes: true);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var settings = new DelegationSettings();
        var service = CreateService(factory, settings, clock);
        var (task, session) = await AskAsync(workspace.Path, kind, service, refine: true);
        await service.AnswerAsync(task.Id, "Use master.", default);
        await using var db = CreateContext();
        var inputs = db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == session);
        var correction = await inputs.OrderBy(m => m.Sequence).FirstAsync();
        await SeedTurnAsync(session, correction.Body, "Correction only.");
        await service.OnTurnEndAsync(session, default);
        var tasks = db.AgentTasks.AsNoTracking().Where(t => t.Id == task.Id);
        (await tasks.SingleAsync()).Status.ShouldBe(AgentTaskStatus.Working);

        clock.Advance(TimeSpan.FromMinutes(settings.DeliveryFailTimeoutMinutes + 1));
        await service.OnTurnEndAsync(session, default);
        var done = await tasks.SingleAsync();
        done.Status.ShouldBe(AgentTaskStatus.Succeeded);
        done.Result.ShouldBe("Correction only.");
        var note = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == task.ParentSessionId)
            .OrderByDescending(m => m.Sequence).FirstAsync();
        note.Body.ShouldContain("answer was not confirmed");
        (await inputs.SingleAsync(m => m.Id != correction.Id)).Status.ShouldBe(QueuedMessageStatus.Canceled);
        using var later = NewDeliveryFactory();
        var terminal = AttachTerminal(later, session);
        await Queue(later).FlushSessionAsync(session, default);
        terminal.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2802_cancel_retires_unsent_corrections_before_session_reuse(AgentKind kind)
    {
        using var workspace = new TempWorkspace();
        using var factory = new TestScopeFactory(freshScopes: true);
        var (task, session) = await AskAsync(workspace.Path, kind, CreateService(factory), refine: true);
        await using var db = CreateContext();
        var correction = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == session);
        correction.Status.ShouldBe(QueuedMessageStatus.Pending);
        await factory.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(task.Id, default);
        var recipient = await db.AgentSessions.SingleAsync(s => s.Id == session);
        recipient.Status.ShouldBe(SessionStatus.Stopped);
        recipient.Status = SessionStatus.Running;
        recipient.StartedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        using var relaunched = NewDeliveryFactory();
        var terminal = AttachTerminal(relaunched, session);
        await Queue(relaunched).FlushSessionAsync(session, default);
        terminal.SubmittedBodies.ShouldBeEmpty();
        (await db.SessionQueuedMessages.SingleAsync(m => m.Id == correction.Id)).Status.ShouldBe(QueuedMessageStatus.Canceled);
    }

    private static async Task<(AgentTask Task, Guid Session)> AskAsync(
        string path, AgentKind kind, AgentTaskReplyService service, bool refine)
    {
        var parent = await SeedSessionAsync(path);
        var (task, session) = await SeedDispatchedTaskAsync(path, parent, t => t.AgentKind = kind);
        await using var db = CreateContext();
        (await db.AgentSessions.SingleAsync(s => s.Id == session)).AgentKind = kind;
        db.TranscriptEntries.Add(NewEntry(session, 1, TranscriptKinds.UserPrompt, DelegationReportFormatter.TaskMarker(task.Id)));
        await db.SaveChangesAsync();
        if (refine) await service.RefineAsync(task.Id, "Use separate paths.", default);
        await FinishAsync(service, task, session, "Which branch?", "blocked");
        (await db.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Blocked);
        return (task, session);
    }

    private static async Task FinishAsync(AgentTaskReplyService service, AgentTask task, Guid session, string body, string verdict = "done")
    {
        await SeedEntryAsync(session, TranscriptKinds.AssistantText,
            body + "\n" + DelegationReportFormatter.ReportToken(task.Id, verdict), DateTime.UtcNow);
        await SeedEntryAsync(session, TranscriptKinds.TurnEnd, null, DateTime.UtcNow);
        await service.OnTurnEndAsync(session, default);
    }
}
