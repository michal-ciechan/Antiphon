using Antiphon.Server.Application.Core;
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
    public async Task C2802_sweep_cannot_expire_the_answer_during_a_second_correction()
    {
        using var workspace = new TempWorkspace();
        using var factory = new TestScopeFactory(freshScopes: true);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var settings = new DelegationSettings();
        var replies = CreateService(factory, settings, clock);
        var (task, session) = await AskAsync(workspace.Path, AgentKind.ClaudeCode, replies, refine: true, secondCorrection: true);
        await replies.AnswerAsync(task.Id, "Use master.", default);

        await using var db = CreateContext();
        var tasks = db.AgentTasks.AsNoTracking().Where(t => t.Id == task.Id);
        var inputs = await db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == session)
            .OrderBy(m => m.Sequence).ToListAsync();
        inputs.Count.ShouldBe(3);
        using var delivery = NewDeliveryFactory();
        var terminal = AttachTerminal(delivery, session);
        terminal.OnSubmitted = body => SeedEntryAsync(session, TranscriptKinds.UserPrompt, body, DateTime.UtcNow);
        var queue = Queue(delivery);
        await queue.FlushSessionAsync(session, default);
        await FinishAsync(replies, task, session, "First correction only.");
        (await tasks.SingleAsync()).Status.ShouldBe(AgentTaskStatus.Working);
        var end = await db.TranscriptEntries.Where(t => t.AgentSessionId == session).MaxAsync(t => t.Sequence);
        await queue.FlushSessionAsync(session, default);
        terminal.SubmittedBodies.ShouldBe(new[] { inputs[0].Body, inputs[1].Body });

        clock.Advance(TimeSpan.FromMinutes(settings.DeliveryFailTimeoutMinutes + 1));
        await using var provider = AgentTaskSettlementRaceTests.BuildHarness(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(replies);
        }, ReplyConnection);
        await using var sweep = provider.CreateAsyncScope();
        await sweep.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().SettleDeferredReportsAsync(default);
        provider.GetRequiredService<DeferredReportSweepMarks>().ShouldHandOff(session, end, null, clock.GetUtcNow().UtcDateTime, 60)
            .ShouldBeFalse("the sweep must have handed the first report back to settlement");
        (await tasks.SingleAsync()).Status.ShouldBe(AgentTaskStatus.Working);
        (await db.SessionQueuedMessages.SingleAsync(m => m.Id == inputs[2].Id)).Status.ShouldBe(QueuedMessageStatus.Pending);

        // The ordinary seeder stamps CreatedAt from the wall clock. This turn ended eleven minutes later.
        var secondEnd = NewEntry(session, end + 3, TranscriptKinds.TurnEnd, null);
        secondEnd.CreatedAt = clock.GetUtcNow().UtcDateTime;
        secondEnd.StopReason = TranscriptKinds.StopReasons.EndTurn;
        db.TranscriptEntries.Add(NewEntry(session, end + 2, TranscriptKinds.AssistantText,
            "Second correction only.\n" + DelegationReportFormatter.ReportToken(task.Id, "done")));
        db.TranscriptEntries.Add(secondEnd);
        await db.SaveChangesAsync();
        await replies.OnTurnEndAsync(session, default);
        (await tasks.SingleAsync()).Status.ShouldBe(AgentTaskStatus.Working);
        await queue.FlushSessionAsync(session, default);
        terminal.SubmittedBodies.Last().ShouldBe(inputs[2].Body);
        await FinishAsync(replies, task, session, "Used master.");
        (await tasks.SingleAsync()).Result.ShouldBe("Used master.");
    }

    [Test]
    [Arguments(TranscriptKinds.QueuedUserPrompt)]
    [Arguments(TranscriptKinds.ToolResult)]
    public async Task C2802_new_prompt_or_work_without_a_prompt_prevents_expiry(string kind)
    {
        using var workspace = new TempWorkspace();
        using var factory = new TestScopeFactory(freshScopes: true);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var settings = new DelegationSettings();
        var replies = CreateService(factory, settings, clock);
        var (task, session) = await AskAsync(workspace.Path, AgentKind.ClaudeCode, replies, refine: true);
        await replies.AnswerAsync(task.Id, "Use master.", default);
        await using var db = CreateContext();
        var inputs = db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == session).OrderBy(m => m.Sequence);
        await SeedTurnAsync(session, (await inputs.FirstAsync()).Body, "Correction only.");
        await SeedEntryAsync(session, kind, "More work.", DateTime.UtcNow);
        clock.Advance(TimeSpan.FromMinutes(settings.DeliveryFailTimeoutMinutes + 1));
        await replies.OnTurnEndAsync(session, default);
        (await db.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Working);
        (await inputs.LastAsync()).Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    public async Task C2802_nudge_after_the_delivery_window_leaves_the_answer_deliverable()
    {
        using var workspace = new TempWorkspace();
        using var factory = new TestScopeFactory(freshScopes: true);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var settings = new DelegationSettings();
        var replies = CreateService(factory, settings, clock);
        var (task, session) = await AskAsync(workspace.Path, AgentKind.ClaudeCode, replies, refine: true);
        await replies.AnswerAsync(task.Id, "Use master.", default);
        await using var db = CreateContext();
        var inputs = db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == session);
        var answer = await inputs.OrderBy(m => m.Sequence).LastAsync();
        using var delivery = NewDeliveryFactory();
        var terminal = AttachTerminal(delivery, session);
        terminal.OnSubmitted = body => SeedEntryAsync(session, TranscriptKinds.UserPrompt, body, DateTime.UtcNow);
        await Queue(delivery).FlushSessionAsync(session, default);
        await SeedEntryAsync(session, TranscriptKinds.AssistantText, "Correction only.", DateTime.UtcNow);
        await SeedEntryAsync(session, TranscriptKinds.TurnEnd, null, DateTime.UtcNow);
        await replies.OnTurnEndAsync(session, default);
        clock.Advance(TimeSpan.FromMinutes(settings.DeliveryFailTimeoutMinutes + 1));
        await replies.OnTurnEndAsync(session, default);
        var open = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        open.Status.ShouldBe(AgentTaskStatus.Working);
        open.ReportNudgeMessageId.ShouldNotBeNull();
        (await inputs.SingleAsync(m => m.Id == answer.Id)).Status.ShouldBe(QueuedMessageStatus.Pending);
        await Queue(delivery).FlushSessionAsync(session, default);
        terminal.SubmittedBodies.Last().ShouldBe(answer.Body);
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
    [Arguments(AgentKind.ClaudeCode, false)]
    [Arguments(AgentKind.Codex, false)]
    [Arguments(AgentKind.Grok, false)]
    [Arguments(AgentKind.ClaudeCode, true)]
    public async Task C2802_undeliverable_answer_expires_with_a_visible_warning_and_no_late_typing(AgentKind kind, bool restart)
    {
        using var workspace = new TempWorkspace();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var factory = new TestScopeFactory(freshScopes: true, configureServices: services =>
            services.AddSingleton<TimeProvider>(clock));
        var settings = new DelegationSettings();
        var service = CreateService(factory, settings, clock);
        var (task, session) = await AskAsync(workspace.Path, kind, service, refine: true, clock: clock);
        await service.AnswerAsync(task.Id, "Use master.", default);
        await using var db = CreateContext();
        var inputs = db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == session);
        var correction = await inputs.OrderBy(m => m.Sequence).FirstAsync();
        correction.CreatedAt.ShouldBeGreaterThanOrEqualTo(task.DispatchedAt.ShouldNotBeNull());
        await SeedTurnAsync(session, correction.Body, "Correction only.");
        await service.OnTurnEndAsync(session, default);
        var tasks = db.AgentTasks.AsNoTracking().Where(t => t.Id == task.Id);
        (await tasks.SingleAsync()).Status.ShouldBe(AgentTaskStatus.Working);

        clock.Advance(TimeSpan.FromMinutes(settings.DeliveryFailTimeoutMinutes + 1));
        using var restarted = new TestScopeFactory(freshScopes: true, configureServices: services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(new ServerBootClock(clock.GetUtcNow().UtcDateTime, TimeSpan.Zero));
        });
        if (restart)
        {
            service = CreateService(restarted, settings, clock);
            await service.OnTurnEndAsync(session, default);
            (await tasks.SingleAsync()).Status.ShouldBe(AgentTaskStatus.Working);
            (await inputs.SingleAsync(m => m.Id != correction.Id)).Status.ShouldBe(QueuedMessageStatus.Pending);
            clock.Advance(TimeSpan.FromMinutes(settings.DeliveryFailTimeoutMinutes));
        }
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
        using var factory = new TestScopeFactory(freshScopes: true, registerReplies: true);
        var replies = factory.ServiceProvider.GetRequiredService<AgentTaskReplyService>();
        var (task, session) = await AskAsync(workspace.Path, kind, replies, refine: true);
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
        string path, AgentKind kind, AgentTaskReplyService service, bool refine, bool secondCorrection = false,
        FakeTimeProvider? clock = null)
    {
        var parent = await SeedSessionAsync(path);
        var (task, session) = await SeedDispatchedTaskAsync(path, parent, t => t.AgentKind = kind);
        await using var db = CreateContext();
        (await db.AgentSessions.SingleAsync(s => s.Id == session)).AgentKind = kind;
        db.TranscriptEntries.Add(NewEntry(session, 1, TranscriptKinds.UserPrompt, DelegationReportFormatter.TaskMarker(task.Id)));
        await db.SaveChangesAsync();
        // The dispatch seed uses wall time. A correction from before dispatch belongs to a different attempt.
        clock?.SetUtcNow(DateTimeOffset.UtcNow);
        if (refine) await service.RefineAsync(task.Id, "Use separate paths.", default);
        if (secondCorrection) await service.RefineAsync(task.Id, "Check both paths.", default);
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
