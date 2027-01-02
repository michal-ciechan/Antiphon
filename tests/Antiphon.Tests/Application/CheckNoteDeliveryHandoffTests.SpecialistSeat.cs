using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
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

public partial class CheckNoteDeliveryHandoffTests
{
    [Test]
    [Arguments(AgentTaskRole.Check)]
    [Arguments(AgentTaskRole.Distill)]
    [Arguments(AgentTaskRole.Diagnose)]
    [Arguments(AgentTaskRole.Code)]
    public async Task C2946_Exhausted_brief_releases_only_specialist_work(AgentTaskRole role)
    {
        var runner = new ListedInventoryRunner();
        await using var h = await Handoff.CreateAsync(withInterpreter: true,
            configureServices: services => services.AddSingleton<ISessionRunnerClient>(runner),
            inlineCheckNote: true);
        await h.EnsureInterpreterAsync();
        var id = Guid.NewGuid();
        var sessionId = h.InterpreterSessionId;
        var dispatched = SessionGeneration.Normalize(DateTime.UtcNow.AddMinutes(-11));
        await using var db = h.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
        session.StartedAt = dispatched.AddMinutes(-1);
        runner.Sessions.Add(new SessionRunnerSessionDto(sessionId, 1, session.StartedAt,
            "Running", null, AgentExitReason.Unknown, 1, AcceptedStartedAt: session.StartedAt));
        // Same seat, title and reply policy for every role, including the ordinary control.
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, AgentId = h.InterpreterAgentId, AgentSessionId = sessionId,
            Title = "Retained input", Goal = "Read the facts.", WorkingDirectory = session.Cwd,
            Kind = AgentTaskKind.Worker, Workspace = WorkspaceMode.Shared, ReplyTo = AgentTaskReplyTo.None,
            Role = role, Status = AgentTaskStatus.Dispatched, CreatedAt = dispatched, DispatchedAt = dispatched,
        });
        var body = DelegationReportFormatter.TaskMarker(id) + "\nRead the facts.";
        var messageId = Guid.NewGuid();
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = messageId, AgentSessionId = sessionId, ExecutionTaskId = id, Body = body,
            CreatedAt = dispatched, Sequence = 1, Origin = QueuedMessageOrigin.Delegation,
            Status = QueuedMessageStatus.Pending, DeliveryAttempts = 3,
            LastDeliveryGeneration = session.StartedAt, LastDeliveryStartedAt = dispatched.AddMinutes(1),
        });
        await db.SaveChangesAsync();

        var dispatcher = h.Resolve<AgentTaskDispatcher>();
        var failed = await dispatcher.FailNeverStartedAsync(default);
        (await dispatcher.FailNeverStartedAsync(default)).ShouldBe(0);
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id);
        task.FailureReason.ShouldBe(AgentTaskDispatcher.DispatchBriefRecoveryHeldReason);
        var ordinary = role == AgentTaskRole.Code;
        task.Status.ShouldBe(ordinary ? AgentTaskStatus.Blocked : AgentTaskStatus.Failed);
        failed.ShouldBe(ordinary ? 0 : 1);
        task.CompletedAt.HasValue.ShouldBe(!ordinary);
        (await db.AgentTaskEvents.Where(e => e.AgentTaskId == id).Select(e => e.Type).ToListAsync())
            .ShouldBe([ordinary ? AgentTaskEventType.Blocked : AgentTaskEventType.Failed]);
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Running);
        runner.Inputs.ShouldBe(0);
        runner.Kills.ShouldBe(0);
        runner.GenerationStops.ShouldBe(0);
        h.InterpreterAdapter.Inputs.ShouldBeEmpty();
        var retained = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == sessionId);
        retained.Id.ShouldBe(messageId);
        retained.Body.ShouldBe(body);
        retained.Status.ShouldBe(QueuedMessageStatus.Pending);
        retained.DeliveryAttempts.ShouldBe(3);
        retained.LastDeliveryGeneration.ShouldBe(session.StartedAt);
        if (role != AgentTaskRole.Check) return;

        await h.H.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var subject = await SeedCheckedDelegateAsync(h);
        var run = h.Resolve<AgentTaskCheckService>().RunCheckAsync(subject, default);
        var next = await WaitForInterpretationAsync(h, id);
        await h.Resolve<AgentTaskDispatcher>().DispatchQueuedAsync(default);
        var placed = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == next.Id);
        placed.Status.ShouldBe(AgentTaskStatus.Dispatched);
        placed.AgentSessionId.ShouldBe(sessionId);
        var brief = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.ExecutionTaskId == next.Id);
        brief.Body.ShouldContain(DelegationReportFormatter.TaskMarker(next.Id));
        await h.H.Queue.FlushSessionAsync(sessionId, default);
        h.InterpreterAdapter.Inputs.Count(input => input.Contains(DelegationReportFormatter.TaskMarker(next.Id)))
            .ShouldBe(1);
        h.InterpreterAdapter.Inputs.ShouldNotContain(input => input.Contains(DelegationReportFormatter.TaskMarker(id)));
        (await h.PromptsAsync(sessionId)).ShouldHaveSingleItem().Trim().ShouldBe(brief.Body.Trim());
        h.InterpreterAdapter.SubmittedBodies.Count.ShouldBe(1);
        await SettleInterpretationAsync(h, next.Id, Reading);
        (await run).ShouldBe(AgentTaskCheckService.CheckOutcome.Delivered);
        await AssertNoteArrivedWholeAsync(h, subject, Reading);
    }
}
