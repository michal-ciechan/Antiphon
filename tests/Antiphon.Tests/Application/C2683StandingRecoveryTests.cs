using System.Data.Common;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Messaging.Slack;
using Antiphon.Messaging.Tests.FakeSlack;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using Reason = Antiphon.Server.Domain.Enums.StandingContinuityReason;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ClassDataSource<C2683StandingRecoveryTests.Receiver>(Shared = SharedType.PerClass)]
public class C2683StandingRecoveryTests(C2683StandingRecoveryTests.Receiver receiver)
{
    private static CancellationToken Ct => TestContext.Current!.Execution.CancellationToken;
    private static string Marker(Agent a) => $"standing-recovery:{a.Id:N}";
    private static string Link(Agent a) => $"/agents?agent={a.Id:D}";
    private const string Native = "Native conversation history missing";
    private const string Repair = "Retry after repair";
    private const string Refusal = "Inspect outstanding work and deliveries";
    private const string Canary = "CANARY-private-evidence";

    [Test]
    [Arguments("continuity", "RepeatedResumeFailure", "fresh")]
    [Arguments("suspended", "suspended", "/start")]
    [Arguments("blocked", "Blocked", "delegate reply")]
    [Arguments("working", "Working", "delegate status")]
    [Arguments("adopted", "adopted", "/stop")]
    public async Task Standing_wait_reaches_one_caller_and_clears_on_release(string cause, string state, string remedy)
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var start = f.Now;
        var caller = f.Session(f.Add(AgentStatus.Running), SessionStatus.Running);
        var seat = f.Add(AgentStatus.Idle);
        var live = f.Session(seat, cause is "continuity" or "suspended" ? SessionStatus.Stopped : SessionStatus.Running);
        var task = Waiter(f, seat, caller);
        var blocker = cause is "working" or "blocked" ? Waiter(f, seat, null) : null;
        SessionQueuedMessage? input = null;
        if (blocker != null)
        {
            blocker.AgentSessionId = live.Id;
            blocker.DispatchedAt = start.AddMinutes(-1);
            blocker.Status = cause == "blocked" ? AgentTaskStatus.Blocked : AgentTaskStatus.Working;
        }
        if (cause == "suspended") f.State(seat).Suspended = true;
        if (cause == "adopted")
        {
            task.Status = AgentTaskStatus.Dispatched;
            task.AgentSessionId = live.Id;
            task.DispatchedAt = start;
            input = f.Db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = live.Id, ExecutionTaskId = task.Id,
                Status = QueuedMessageStatus.Pending, Origin = QueuedMessageOrigin.Delegation,
                Body = Canary, Sequence = 1, CreatedAt = start, WithholdCount = 1, FirstWithheldAt = start,
            }).Entity;
            f.Db.Alerts.Add(new Alert { Id = Guid.NewGuid(), AgentId = seat.Id, SessionId = live.Id,
                CreatedAt = start, DedupKey = "supervisor:session-deaf:fixture" });
        }
        else
        {
            f.Db.AgentTaskEvents.Add(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id,
                Type = AgentTaskEventType.Held, At = start.AddHours(-1), Detail = DispatchHoldDetails.ConcurrencyCap(1) });
            Hold(f, task, blocker == null ? DispatchHoldDetails.StandingAgentNoSession(seat.Name)
                : DispatchHoldDetails.StandingAgentBusy(seat.Name, DelegationReportFormatter.Short(blocker.Id), blocker.Status));
        }
        await f.Db.SaveChangesAsync(Ct);
        if (cause == "continuity") await f.HoldAsync(seat, live.Id, Reason.RepeatedResumeFailure);

        f.Clock.Advance(TimeSpan.FromSeconds(299));
        await f.TickAsync();
        await AssertGenericOnlyAsync();
        (await f.Db.TaskSupervisionNotices.CountAsync(Ct)).ShouldBe(0);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await f.TickAsync();
        var notice = (await f.Db.TaskSupervisionNotices.AsNoTracking().ToListAsync(Ct)).ShouldHaveSingleItem();
        notice.TaskId.ShouldBe(task.Id);
        notice.RecipientSessionId.ShouldBe(caller.Id);
        notice.RecipientStartedAt.ShouldBe(caller.StartedAt);
        notice.State.ShouldBe(TaskSupervisionNoticeState.Pending);
        notice.Body.ShouldContain($"{start:O}");
        var item = (await FeedAsync()).ShouldHaveSingleItem();
        item.SinceUtc.ShouldBe(start);
        item.AgentId.ShouldBe(seat.Id);
        foreach (var text in new[] { item.Headline, notice.Body })
        {
            text.ShouldContain(seat.Name);
            text.ShouldContain(state);
            text.ShouldContain(remedy);
            text.ShouldNotContain(Canary);
            if (blocker != null) text.ShouldContain(DelegationReportFormatter.Short(blocker.Id));
        }
        var store = new TaskSupervisionNoticeStore(f.Db);
        (await TaskSupervisionNoticeService.CanSendAsync(store, notice, Ct)).ShouldBeTrue();
        await f.RestartAsync();
        f.Clock.Advance(TimeSpan.FromMinutes(15));
        await f.TickAsync();
        (await f.Db.TaskSupervisionNotices.SingleAsync(Ct)).Id.ShouldBe(notice.Id);
        (await FeedAsync()).ShouldHaveSingleItem().ConditionKey.ShouldBe(item.ConditionKey);
        if (cause != "continuity") (await f.ErrorsAsync(seat)).ShouldBeEmpty();
        (await f.Db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id, Ct)).Status.ShouldBe(task.Status);

        if (blocker != null) blocker.Status = AgentTaskStatus.Succeeded;
        if (input != null) input.Status = QueuedMessageStatus.Sent;
        if (cause == "continuity") StandingContinuityState.Clear((await f.Db.AgentSupervisionStates.FindAsync(seat.Id))!);
        if (cause == "suspended") (await f.Db.AgentSupervisionStates.FindAsync(seat.Id))!.Suspended = false;
        live.Status = SessionStatus.Running;
        await f.Db.SaveChangesAsync(Ct);
        await AssertGenericOnlyAsync();
        (await TaskSupervisionNoticeService.CanSendAsync(store, notice, Ct)).ShouldBeFalse();
        notice.State.ShouldBe(TaskSupervisionNoticeState.Superseded);
        task.Status = AgentTaskStatus.Dispatched;
        await f.Db.SaveChangesAsync(Ct);
        (await FeedAsync()).ShouldBeEmpty();

        async Task AssertGenericOnlyAsync()
        {
            // Only the queued cases have an older cap wait. It remains visible until dispatch,
            // without charging its age to the standing wait or suggesting standing recovery.
            var items = await FeedAsync();
            if (cause == "adopted") items.ShouldBeEmpty();
            else
            {
                var generic = items.ShouldHaveSingleItem();
                generic.SinceUtc.ShouldBe(start.AddHours(-1));
                generic.Headline.ShouldStartWith("Queued and held");
                generic.Actions.ShouldBe([AttentionAction.OpenDrawer]);
            }
        }

        async Task<AttentionItemDto[]> FeedAsync() => (await f.FeedAsync()).Items
            .Where(i => i.Kind == AttentionKind.DispatchHeld && i.TaskId == task.Id).ToArray();
    }

    [Test]
    public async Task Interleaved_cap_keeps_the_first_standing_hold_since_dispatch()
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var caller = f.Session(f.Add(AgentStatus.Running), SessionStatus.Running);
        var seat = f.Add(AgentStatus.Idle);
        var task = Waiter(f, seat, caller);
        var standing = DispatchHoldDetails.StandingAgentNoSession(seat.Name);
        Hold(f, task, standing);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        f.Db.AgentTaskEvents.Add(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id,
            Type = AgentTaskEventType.Dispatched, At = f.Now });
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        Hold(f, task, DispatchHoldDetails.ConcurrencyCap(1));
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        var first = Hold(f, task, standing);
        f.Clock.Advance(TimeSpan.FromMinutes(4));
        Hold(f, task, DispatchHoldDetails.ConcurrencyCap(1));
        await f.Db.SaveChangesAsync(Ct);
        var store = new AgentSupervisorStore(f.Db);
        (await store.ListStandingWaitsAsync(Ct)).ShouldBeEmpty();
        f.Clock.Advance(TimeSpan.FromSeconds(10));
        Hold(f, task, standing);
        await f.Db.SaveChangesAsync(Ct);
        f.Clock.Advance(TimeSpan.FromSeconds(50));
        await f.TickAsync();
        var item = (await f.FeedAsync()).Items.Where(i => i.Kind == AttentionKind.DispatchHeld
            && i.TaskId == task.Id).ShouldHaveSingleItem();
        item.SinceUtc.ShouldBe(first.At);
        item.Headline.ShouldContain(seat.Name);
        (await f.Db.TaskSupervisionNotices.SingleAsync(Ct)).SourceEventId.ShouldBe(first.Id);
    }

    [Test]
    [Arguments("unchanged")]
    [Arguments("restart")]
    [Arguments("source")]
    [Arguments("cap")]
    [Arguments("different caller")]
    public async Task Queued_caller_gets_the_withholding_session_once(string change)
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var caller = f.Session(f.Add(AgentStatus.Running), SessionStatus.Running);
        var seat = f.Add(AgentStatus.Idle);
        var live = f.Session(seat, SessionStatus.Running);
        var busy = Waiter(f, seat, null);
        busy.Status = AgentTaskStatus.Dispatched;
        busy.AgentSessionId = live.Id;
        busy.DispatchedAt = f.Now;
        var task = Waiter(f, seat, caller);
        var held = Hold(f, task, DispatchHoldDetails.StandingAgentBusy(seat.Name, DelegationReportFormatter.Short(busy.Id), busy.Status));
        f.Db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = live.Id, ExecutionTaskId = busy.Id,
            Status = QueuedMessageStatus.Pending, Origin = QueuedMessageOrigin.Delegation,
            Body = Canary, Sequence = 1, CreatedAt = f.Now, WithholdCount = 1, FirstWithheldAt = f.Now,
        });
        await f.Db.SaveChangesAsync(Ct);
        await using var recipient = await BridgeQueueHarness.CreateAsync(new()
        {
            ConnectionString = f.ConnectionString, PreserveDatabaseOnDispose = true, ClaudeDialogObservation = true,
            AttachSessionId = caller.Id, AttachAgentId = caller.StandingAgentId,
        });
        await recipient.MarkWorkingAsync();
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        await f.TickAsync();
        await TaskSupervisionReceiptTests.RecoverAsync(recipient, f.Clock);
        var notice = await NoticeAsync();
        var message = await f.Db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == caller.Id, Ct);
        message.SourceTaskSupervisionNoticeId.ShouldBe(notice.Id);
        message.DeliveryAttempts.ShouldBe(0);
        notice.State.ShouldBe(TaskSupervisionNoticeState.Pending);
        notice.SourceEventId.ShouldBe(held.Id);
        message.Body.ShouldContain($"/api/sessions/{live.Id:D}/messages");
        message.Body.ShouldNotContain(Canary);
        var rows = (await f.FeedAsync()).Items.Where(i => i.Kind == AttentionKind.DispatchHeld).ToList();
        rows.Single(i => i.TaskId == task.Id).HoldingTaskId.ShouldBe(busy.Id);
        rows.Single(i => i.TaskId == busy.Id).HoldingTaskId.ShouldBeNull();

        f.Clock.Advance(TimeSpan.FromMinutes(1));
        if (change == "restart")
        {
            caller.StartedAt = f.Now;
            recipient.Adapter.AcceptedStartedAt = caller.StartedAt;
            await recipient.MarkWorkingAsync();
        }
        if (change == "source")
        {
            // The next standing observation has a different source after event retention.
            f.Db.AgentTaskEvents.Remove(held);
            Hold(f, task, held.Detail);
        }
        if (change == "cap") Hold(f, task, DispatchHoldDetails.ConcurrencyCap(1));
        if (change == "different caller")
            task.ParentSessionId = f.Session(f.Add(AgentStatus.Running), SessionStatus.Running).Id;
        await f.Db.SaveChangesAsync(Ct);
        await TaskSupervisionReceiptTests.RecoverAsync(recipient, f.Clock);
        recipient.Adapter.SubmittedBodies.ShouldBeEmpty();
        var pending = await NoticeAsync();
        pending.Id.ShouldBe(notice.Id);
        pending.RecipientSessionId.ShouldBe(caller.Id);
        if (change == "different caller")
        {
            pending.State.ShouldBe(TaskSupervisionNoticeState.Superseded);
            await recipient.MarkIdleAsync();
            await recipient.Queue.OnTurnEndAsync(caller.Id, Ct);
            await f.TickAsync();
            await TaskSupervisionReceiptTests.RecoverAsync(recipient, f.Clock);
            (await NoticeAsync()).Id.ShouldBe(notice.Id);
            recipient.Adapter.SubmittedBodies.ShouldBeEmpty();
            (await f.Db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == task.ParentSessionId, Ct)).ShouldBeFalse();
            return;
        }
        pending.State.ShouldBe(TaskSupervisionNoticeState.Pending);
        pending.RecipientStartedAt.ShouldBe(caller.StartedAt);
        pending.ParentStartedAt.ShouldBe(caller.StartedAt);
        if (change == "restart") pending.RecipientFloor.ShouldBe(await recipient.CurrentTranscriptMaxSequenceAsync());
        pending.QueueMessageId.ShouldBe(message.Id);
        await recipient.MarkIdleAsync();
        if (change == "cap")
        {
            await recipient.Queue.OnTurnEndAsync(caller.Id, Ct);
            recipient.Adapter.SubmittedBodies.ShouldBeEmpty();
            f.Clock.Advance(TimeSpan.FromSeconds(10));
            Hold(f, task, held.Detail);
            await f.Db.SaveChangesAsync(Ct);
        }
        await recipient.Queue.OnTurnEndAsync(caller.Id, Ct);
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        await f.TickAsync();
        await TaskSupervisionReceiptTests.RecoverAsync(recipient, f.Clock);
        var receipt = await f.Db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == caller.Id
            && t.Kind == TranscriptKinds.UserPrompt, Ct);
        receipt.Text.ShouldContain(notice.Body);
        receipt.Sequence.ShouldBeGreaterThan(pending.RecipientFloor);
        var told = await NoticeAsync();
        told.Id.ShouldBe(notice.Id);
        told.State.ShouldBe(TaskSupervisionNoticeState.Told);
        told.ConfirmingPromptSequence.ShouldBe(receipt.Sequence);
        (await f.Db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskSupervisionNoticeId == notice.Id, Ct))
            .LastDeliveryGeneration.ShouldBe(caller.StartedAt);

        Task<TaskSupervisionNotice> NoticeAsync() => f.Db.TaskSupervisionNotices.AsNoTracking().SingleAsync(Ct);
    }

    [Test]
    public async Task Short_lived_checks_page_once_for_the_whole_hold()
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var agent = f.Add(AgentStatus.Idle);
        await f.Db.SaveChangesAsync(Ct);
        await f.HoldAsync(agent, null, Reason.RepeatedResumeFailure);
        await f.TickAsync();
        var original = (await f.ErrorsAsync(agent)).ShouldHaveSingleItem();
        for (var i = 0; i < 3; i++)
        {
            var check = Waiter(f, agent, null);
            Hold(f, check, DispatchHoldDetails.StandingAgentNoSession(agent.Name));
            await f.Db.SaveChangesAsync(Ct);
            await f.TickAsync();
            f.Clock.Advance(TimeSpan.FromMinutes(1));
            check.Status = AgentTaskStatus.Canceled;
            await f.Db.SaveChangesAsync(Ct);
        }
        var page = (await f.ErrorsAsync(agent)).Where(a => a.Id != original.Id).ShouldHaveSingleItem();
        page.Detail.ShouldContain("waiting");
        f.Clock.Advance(TimeSpan.FromDays(31));
        await f.PruneAsync();
        await f.RestartAsync();
        Hold(f, Waiter(f, agent, null), DispatchHoldDetails.StandingAgentNoSession(agent.Name));
        await f.Db.SaveChangesAsync(Ct);
        await f.TickAsync();
        var after = await f.ErrorsAsync(agent);
        after.Single(a => a.Detail!.Contains("waiting")).Id.ShouldBe(page.Id);
        after.Single(a => a.CreatedAt == f.Now).DedupKey.ShouldEndWith(":day:31");
    }

    [Test]
    public async Task Held_agent_pages_when_a_check_waits_then_daily_until_cleared()
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var agent = f.Add(AgentStatus.Idle);
        await f.Db.SaveChangesAsync(Ct);
        await f.HoldAsync(agent, null, Reason.RepeatedResumeFailure);
        await f.TickAsync();
        (await f.ErrorsAsync(agent)).Count.ShouldBe(1);
        var check = Waiter(f, agent, null);
        Hold(f, check, DispatchHoldDetails.StandingAgentNoSession(agent.Name));
        await f.Db.SaveChangesAsync(Ct);
        await f.TickAsync();
        await f.TickAsync();
        var waiting = await f.ErrorsAsync(agent);
        waiting.Count.ShouldBe(2);
        waiting.Single(a => a.Detail!.Contains(DelegationReportFormatter.Short(check.Id))).Detail!.ShouldContain("/start");
        f.Clock.Advance(TimeSpan.FromSeconds(86399));
        await f.TickAsync();
        (await f.ErrorsAsync(agent)).Count.ShouldBe(2);
        (await f.FeedAsync()).Items.ShouldContain(i => i.TaskId == check.Id && i.Headline.Contains(agent.Name));
        (await f.Db.TaskSupervisionNotices.CountAsync(Ct)).ShouldBe(0, "ReplyTo=None has no session recipient");
        check.Status = AgentTaskStatus.Canceled;
        await f.Db.SaveChangesAsync(Ct);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await f.TickAsync();
        await f.RestartAsync();
        await f.TickAsync();
        var dayOne = await f.ErrorsAsync(agent);
        dayOne.Count.ShouldBe(3);
        dayOne.Single(a => a.CreatedAt == f.Now).Detail!.ShouldContain("fresh");
        f.Clock.Advance(TimeSpan.FromDays(1));
        await f.TickAsync();
        (await f.ErrorsAsync(agent)).Count.ShouldBe(4);
        StandingContinuityState.Clear((await f.Db.AgentSupervisionStates.FindAsync(agent.Id))!);
        await f.Db.SaveChangesAsync(Ct);
        f.Clock.Advance(TimeSpan.FromDays(1));
        await f.TickAsync();
        (await f.ErrorsAsync(agent)).Count.ShouldBe(4);
    }

    private static AgentTask Waiter(Scenario f, Agent seat, AgentSession? parent)
    {
        var id = Guid.NewGuid();
        return f.Db.AgentTasks.Add(new AgentTask { Id = id, RootTaskId = id, AgentId = seat.Id,
            Title = "queued", Goal = "work", CreatedAt = f.Now, WorkingDirectory = f.Root,
            Role = parent == null ? AgentTaskRole.Check : AgentTaskRole.Code,
            ParentSessionId = parent?.Id, ReplyTo = parent == null ? AgentTaskReplyTo.None : AgentTaskReplyTo.Session }).Entity;
    }

    private static AgentTaskEvent Hold(Scenario f, AgentTask task, string detail) => f.Db.AgentTaskEvents.Add(
        new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Held, At = f.Now, Detail = detail }).Entity;

    [Test]
    public async Task FailedWithoutState()
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var failed = f.Add();
        var suspended = f.Add();
        f.State(suspended).Suspended = true;
        var pool = f.Add();
        pool.IsPoolDelegate = true;
        var off = f.Add();
        off.AlwaysOn = false;
        var idle = f.Add(AgentStatus.Idle);
        var capacity = f.Add(AgentStatus.Idle);
        f.State(capacity).CapacityWaitId = Guid.NewGuid();
        var pending = f.Add(AgentStatus.Idle);
        var due = f.Now.AddMinutes(3);
        f.State(pending).NextRestartAt = due;
        var retry = f.Add();
        retry.PersistentSessionId = "malformed";
        f.State(retry).NextRestartAt = due;
        var latch = f.Add(AgentStatus.Idle);
        f.State(latch).LivenessLatchedAt = f.Now.AddDays(-1);
        await f.Db.SaveChangesAsync(Ct);

        var rows = (await f.FeedAsync()).Items;
        rows.Count(r => r.AgentId == failed.Id).ShouldBe(1);
        rows.Count(r => r.ConditionKey == Marker(suspended)).ShouldBe(0);
        var row = rows.Single(r => r.AgentId == failed.Id);
        row.Kind.ToString().ShouldBe("StandingAgentUnavailable");
        ((int)row.Kind).ShouldBe(75);
        Enum.GetValues<AttentionKind>().Count(k => (int)k == 75).ShouldBe(1);
        ((int)AttentionKind.BlockedAged).ShouldBe(74);
        row.ConditionKey.ShouldBe(Marker(failed));
        row.Severity.ShouldBe(AlertSeverity.Error);
        row.SinceUtc.ShouldBe(failed.UpdatedAt);
        row.Actions.ShouldBe([AttentionAction.OpenAgent]);
        row.SessionId.ShouldBeNull();
        row.Headline.ShouldContain("Failed");
        row.Headline.ShouldContain("no recorded hold");
        row.Headline.ShouldContain("Inspect Incidents");
        row.Headline.ShouldContain("before Start");
        var summaries = await f.SummariesAsync();
        summaries[failed.Id].ShouldBe(row.Headline);
        foreach (var quiet in new[] { suspended, pool, off, idle, capacity, pending })
        {
            rows.ShouldNotContain(r => r.ConditionKey == Marker(quiet));
            summaries[quiet.Id].ShouldBeNull();
        }
        var scheduled = rows.Single(r => r.ConditionKey == Marker(retry));
        scheduled.Actions.ShouldBe([AttentionAction.OpenAgent]);
        scheduled.Headline.ShouldContain($"{due:yyyy-MM-dd HH:mm:ss} UTC");
        scheduled.Headline.ShouldContain("attempt first");
        summaries[retry.Id].ShouldBe(scheduled.Headline);
        var legacy = rows.Single(r => r.ConditionKey == Marker(latch));
        legacy.Kind.ShouldBe(row.Kind);
        legacy.Headline.ShouldContain("boot hold");
        legacy.Headline.ShouldContain("verify the session");
        summaries[latch.Id].ShouldBe(legacy.Headline);
    }

    [Test]
    public async Task HeldReasonsAndSummary()
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var native = f.Add();
        var target = Guid.NewGuid();
        var both = f.Add();
        var disabled = f.Add();
        disabled.AlwaysOn = false;
        var herdr = f.Add(AgentStatus.Idle);
        var bothState = f.State(both);
        bothState.LivenessLatchedAt = f.Now;
        foreach (var state in new[] { bothState, f.State(herdr), f.State(disabled) })
        {
            state.HerdrFailureHeldAt = f.Now;
            state.HerdrConsecutiveFailures = 3;
            state.LastHerdrFailureKind = HerdrSupervisionFailureKind.DetectTimeout;
        }
        var cases = new (Reason? Reason, string Action)[]
        {
            (Reason.TargetMissing, "Resume previous conversation"),
            (Reason.TargetIncompatible, "agent kind and working directory"),
            (Reason.OwnershipUnproven, "Verify ownership"),
            (Reason.RepeatedResumeFailure, "repair the repeated failure"),
            (Reason.AutomaticFreshRefused, Refusal),
            (null, "verify its history"),
            ((Reason)999, "verify its history"),
        };
        var others = cases.Select(c => (Agent: f.Add(AgentStatus.Idle), c.Reason, c.Action)).ToList();
        await f.Db.SaveChangesAsync(Ct);
        await f.HoldAsync(native, target);
        await f.HoldAsync(both, target);
        await f.HoldAsync(disabled);
        foreach (var (agent, reason, _) in others)
        {
            if (reason is { } value)
                await f.HoldAsync(agent, null, value);
            else
                f.State(agent).ContinuityHeldAt = f.Now;
        }
        await f.Db.SaveChangesAsync(Ct);
        await f.Db.AgentIncidents.ExecuteDeleteAsync(Ct);
        f.Counter.Reset();
        for (var read = 0; read < 2; read++)
        {
            var summaries = await f.SummariesAsync();
            var text = summaries[native.Id];
            (text?.Contains(Native) == true && text.Contains(Repair)).ShouldBeTrue();
            var rows = (await f.FeedAsync()).Items;
            foreach (var agent in others.Select(x => x.Agent).Append(native).Append(both).Append(herdr))
            {
                var row = rows.Single(r => r.ConditionKey == Marker(agent));
                row.Headline.ShouldBe(summaries[agent.Id]);
                row.Headline.ShouldNotContain(Canary);
                row.Severity.ShouldBe(AlertSeverity.Error);
                row.Actions.ShouldContain(AttentionAction.OpenAgent);
                row.Actions.Contains(AttentionAction.OpenDrawer).ShouldBe(agent == native || agent == both);
            }
            foreach (var (agent, reason, action) in others)
            {
                summaries[agent.Id].ShouldContain(action);
                if (reason is { } value && Enum.IsDefined(value))
                    summaries[agent.Id].ShouldContain(value.ToString());
            }
            var primary = rows.Single(r => r.ConditionKey == Marker(native));
            primary.SessionId.ShouldBe(target);
            primary.Evidence.ShouldContain(Canary);
            rows.Count(r => r.AgentId == both.Id).ShouldBe(2);
            var selected = rows.Single(r => r.ConditionKey == Marker(both));
            selected.Kind.ShouldBe(AttentionKind.StandingContinuityDecision);
            selected.Headline.ShouldContain(Native);
            selected.Headline.ShouldContain("Herdr");
            var other = rows.Single(r => r.AgentId == both.Id && r.Kind == AttentionKind.HerdrSupervisionHeld);
            other.Headline.ShouldContain("3 of 3 attempts failed (DetectTimeout)");
            other.Evidence.ShouldBe(other.Headline);
            other.Actions.ShouldBe([AttentionAction.OpenAgent]);
            summaries[herdr.Id].ShouldContain("Retry and resume");
            summaries[disabled.Id].ShouldBeNull();
            rows.Count(r => r.AgentId == disabled.Id && r.ConditionKey == null).ShouldBe(2);
            await using var scope = f.Harness.Provider.CreateAsyncScope();
            var detail = await scope.ServiceProvider.GetRequiredService<AgentService>().GetByIdAsync(both.Id, Ct);
            detail.Supervision!.ContinuityReason.ShouldBe(Reason.NativeSessionMissing);
            detail.Supervision.HerdrConsecutiveFailures.ShouldBe(3);
            detail.Supervision.ContinuityEvidence.ShouldContain(Canary);
        }
        f.CheckReadOnly();
        (await f.Db.Alerts.CountAsync(Ct)).ShouldBe(0);
        StandingContinuityState.Clear(bothState);
        await CheckAfterClearAsync("Herdr");
        bothState.HerdrFailureHeldAt = null;
        await CheckAfterClearAsync("boot hold");
        bothState.LivenessLatchedAt = null;
        await CheckAfterClearAsync("Failed");
        both.Status = AgentStatus.Idle;
        await CheckAfterClearAsync(null);
        await CheckCombinedStartsAsync(f);

        async Task CheckAfterClearAsync(string? expected)
        {
            await f.Db.SaveChangesAsync(Ct);
            var rows = (await f.FeedAsync()).Items.Where(r => r.AgentId == both.Id).ToArray();
            var summary = (await f.SummariesAsync())[both.Id];
            if (expected is null)
            {
                rows.ShouldBeEmpty();
                summary.ShouldBeNull();
                return;
            }
            var row = rows.ShouldHaveSingleItem();
            row.ConditionKey.ShouldBe(Marker(both));
            row.Headline.ShouldContain(expected);
            row.Headline.ShouldBe(summary);
        }
    }

    private static async Task CheckCombinedStartsAsync(Scenario f)
    {
        // Both continuity choices, every pair of holds and all three together.
        var cases = new (Reason? Reason, bool Herdr, bool Latch)[]
        {
            (Reason.NativeSessionMissing, true, false),
            (Reason.TargetMissing, true, true),
            (Reason.NativeSessionMissing, false, true),
            (null, true, true),
        };
        var starts = cases.Select(c =>
        {
            var agent = f.Add();
            var session = f.Session(agent, SessionStatus.Failed);
            var state = f.State(agent);
            if (c.Herdr) state.HerdrFailureHeldAt = f.Now;
            if (c.Latch) state.LivenessLatchedAt = f.Now;
            if (c.Reason != null)
            {
                state.ContinuityHeldAt = f.Now;
                state.ContinuityReason = c.Reason;
                if (c.Reason == Reason.TargetMissing) agent.PersistentSessionId = null;
                else state.ContinuitySessionId = session.Id;
            }
            return (agent, session, c.Reason, c.Herdr, adapter: new FakeAgentProtocolAdapter());
        }).ToArray();
        await f.Db.SaveChangesAsync(Ct);
        var summaries = await f.SummariesAsync();
        await using var launch = AgentSupervisionHarness.BuildHarness(f.Root, starts.Select(s => s.adapter).ToArray(),
            definitionKind: "ClaudeCode", connectionString: f.ConnectionString);
        var retry = new StartAgentRequest(RetryContinuity: true);
        var refused = await Should.ThrowAsync<ConflictException>(() => launch.Control.StartAsync(starts[0].agent.Id, retry, Ct));
        refused.Code.ShouldBe("herdr_supervision_held");
        foreach (var (agent, session, reason, herdr, adapter) in starts)
        {
            var guidance = summaries[agent.Id]!;
            StartAgentRequest request;
            if (herdr && reason != null)
            {
                const string post = "POST /api/agents/{id}/start ";
                guidance.ShouldContain(post);
                (guidance + " " + Link(agent)).Length.ShouldBeLessThan(200);
                var body = guidance.Split(post).Last().Replace("<owned-id>", session.Id.ToString("D"));
                request = JsonSerializer.Deserialize<StartAgentRequest>(body, JsonSerializerOptions.Web)!;
                request.ShouldBe(reason == Reason.TargetMissing
                    ? new StartAgentRequest(ResumeSessionId: session.Id, ResetHerdrFailureHold: true)
                    : retry with { ResetHerdrFailureHold = true });
            }
            else
            {
                guidance.ShouldContain(herdr ? "Retry and resume" : Repair);
                request = herdr ? new StartAgentRequest(ResetHerdrFailureHold: true) : retry;
            }
            await using var scope = launch.Provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AgentControlService>().StartAsync(agent.Id, request, Ct);
            await launch.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), Ct);
            adapter.StartedSessionId.ShouldBe(session.Id);
            var saved = await f.Db.AgentSupervisionStates.AsNoTracking().SingleAsync(s => s.AgentId == agent.Id, Ct);
            saved.ContinuityHeldAt.ShouldBeNull();
            saved.HerdrFailureHeldAt.ShouldBeNull();
            saved.LivenessLatchedAt.ShouldBeNull();
        }
    }

    [Test]
    public async Task RecoveryRanksFirstWithinError()
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var native = f.Add();
        var critical = Incident(-4, AlertSeverity.Critical);
        var older = Incident(-3, AlertSeverity.Error);
        var tied = Incident(-2, AlertSeverity.Error);
        await f.Db.SaveChangesAsync(Ct);
        await f.HoldAsync(native);
        var first = await f.MeasuredFeedAsync();
        first.Items.First(r => r.Severity == AlertSeverity.Error).AgentId.ShouldBe(native.Id);
        f.CheckCandidates();
        await CheckSummaryAsync();
        var off = f.Add();
        off.AlwaysOn = false;
        f.State(off).ContinuityHeldAt = f.Now.AddHours(-2);
        await f.Db.SaveChangesAsync(Ct);
        var full = await f.MeasuredFeedAsync();
        f.CheckCandidates();
        full.Items.Select(r => r.AgentId).ShouldBe(new Guid?[] { critical.Id, native.Id, older.Id, tied.Id, off.Id });
        var floor = await f.MeasuredFeedAsync(AlertSeverity.Critical);
        f.CheckCandidates();
        floor.Items.ShouldHaveSingleItem().AgentId.ShouldBe(critical.Id);
        floor.KindCounts!.Sum(k => k.Count).ShouldBe(5);
        floor.KindCounts!.Single(k => k.Kind == AttentionKind.StandingContinuityDecision).Count.ShouldBe(2);
        await CheckSummaryAsync();

        Agent Incident(int hours, AlertSeverity severity)
        {
            var owner = f.Add(AgentStatus.Idle);
            f.Db.AgentIncidents.Add(new AgentIncident { Id = Guid.NewGuid(), AgentId = owner.Id,
                Severity = severity, Kind = AgentIncidentKind.Crash, Message = "Crash", CreatedAt = f.Now.AddHours(hours) });
            return owner;
        }

        async Task CheckSummaryAsync()
        {
            f.Counter.Reset();
            (await f.SummariesAsync())[native.Id].ShouldContain(Repair);
            f.Counter.Commands.Count(sql => sql.Contains("\"AgentSupervisionStates\"")).ShouldBe(1);
            f.CheckReadOnly();
        }
    }

    [Test]
    public async Task ExistingHoldRoutesOnce()
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var native = f.Add(AgentStatus.Stopped);
        var session = f.Session(native, SessionStatus.Stopped);
        session.EndedAt = f.Now;
        await f.Db.SaveChangesAsync(Ct);
        await f.HoldAsync(native, session.Id);
        var missing = new FakeAgentProtocolAdapter { ReadyResult = false,
            StartupOutput = "No conversation found with session ID: synthetic missing history" };
        await using (var launch = AgentSupervisionHarness.BuildHarness(f.Root, [missing], new SupervisionSettings(),
            definitionKind: "ClaudeCode", connectionString: f.ConnectionString))
        {
            await launch.Control.StartAsync(native.Id, new StartAgentRequest(RetryContinuity: true), Ct);
            await launch.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(15), Ct);
            missing.StartedSessionId.ShouldBe(session.Id);
        }
        f.Db.ChangeTracker.Clear();
        var failed = await f.Db.AgentSessions.SingleAsync(Ct);
        failed.Status.ShouldBe(SessionStatus.Failed);
        failed.RestartFailureKind.ShouldBe(RestartFailureKind.ContinuityUnavailable);
        var state = await f.Db.AgentSupervisionStates.SingleAsync(Ct);
        state.ContinuityReason.ShouldBe(Reason.NativeSessionMissing);
        state.ContinuitySessionId.ShouldBe(session.Id);
        state.NextRestartAt.ShouldBeNull();
        (await f.Db.Agents.SingleAsync(Ct)).Status.ShouldBe(AgentStatus.Failed);
        (await f.ErrorsAsync(native)).ShouldBeEmpty();
        var held = state.ContinuityHeldAt!.Value;
        f.Clock.SetUtcNow(held);
        var sink = f.Sink(AlertSeverity.Error);
        await f.Db.SaveChangesAsync(Ct);
        f.Clock.Advance(TimeSpan.FromSeconds(f.Settings.TickSeconds));
        f.Counter.Reset();
        await f.TickAsync();
        var first = await f.ErrorsAsync(native);
        first.Count.ShouldBe(1);
        f.CheckSweep();
        var alert = first.Single();
        alert.Source.ShouldBe("supervisor");
        alert.CreatedAt.ShouldBeInRange(held, held.AddSeconds(120));
        alert.SessionId.ShouldBe(session.Id);
        alert.DedupKey.ShouldStartWith($"supervisor:standing-recovery:{native.Id:N}:");
        alert.DedupKey.ShouldContain(held.Ticks.ToString());
        alert.DedupKey.ShouldContain(Reason.NativeSessionMissing.ToString());
        alert.DedupKey.ShouldContain(session.Id.ToString("N"));
        f.Events(native).ShouldBe([alert.Id]);
        f.Probes.ShouldBe(1);
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        (await f.SummariesAsync())[native.Id].ShouldContain(Repair);
        var pin = (await f.FeedAsync()).Items.Single(r => r.ConditionKey == Marker(native));
        pin.Kind.ShouldBe(AttentionKind.StandingContinuityDecision);
        pin.Headline.ShouldContain(Native);
        await f.FlushAsync();
        var line = f.Lines(sink, native).ShouldHaveSingleItem();
        line.ShouldContain(Repair);
        line.ShouldContain(Native);
        line.ShouldContain(native.Name);
        line.ShouldContain(Link(native));
        line.ShouldNotContain(f.Root);
        line.ShouldNotContain(Canary);
        alert.Title.ShouldContain(native.Id.ToString("D"));
        alert.Detail.ShouldContain(pin.Headline);
        await CheckNativeAsync();

        var busy = f.Add();
        busy.Name = "busy\n" + new string('x', 180);
        await f.Db.SaveChangesAsync(Ct);
        await f.HoldAsync(busy);
        await f.TickAsync();
        f.Clock.Advance(TimeSpan.FromSeconds(299));
        await f.FlushAsync();
        f.Lines(sink, busy).ShouldBeEmpty();
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        f.Producer.Reject = true;
        await f.FlushAsync();
        f.Producer.Attempts.ShouldBe(2);
        f.Lines(sink, busy).ShouldBeEmpty();
        (await f.ErrorsAsync(busy)).Single().RoutedAt.ShouldBeNull();
        f.Producer.Reject = false;
        f.Clock.Advance(TimeSpan.FromSeconds(15));
        await f.FlushAsync();
        var second = (await f.ErrorsAsync(busy)).Single();
        second.RoutedAt.ShouldNotBeNull();
        second.Title.Length.ShouldBeLessThan(150);
        second.Title.ShouldNotContain("\n");
        second.Detail.ShouldNotContain(Canary);
        var busyLine = f.Lines(sink, busy).ShouldHaveSingleItem();
        busyLine.ShouldContain("busy");
        busyLine.ShouldContain(Repair);
        busyLine.ShouldContain(Link(busy));
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        await f.TickAsync();
        await f.FlushAsync();
        await CheckNativeAsync();
        await f.RestartAsync();
        await f.TickAsync();
        await f.FlushAsync();
        await CheckNativeAsync();
        var persisted = await f.Db.AgentSupervisionStates.AsNoTracking().SingleAsync(s => s.AgentId == native.Id, Ct);
        persisted.ContinuityHeldAt.ShouldBe(held);
        persisted.NextRestartAt.ShouldBeNull();
        persisted.UpdatedAt.ShouldBe(state.UpdatedAt);
        (await f.Db.AgentSessions.AsNoTracking().SingleAsync(Ct)).Id.ShouldBe(session.Id);
        (await f.Db.Agents.CountAsync(Ct)).ShouldBe(2);
        var owner = await f.Db.Agents.SingleAsync(a => a.Id == native.Id, Ct);
        owner.PersistentSessionId.ShouldBe(session.Id.ToString("D"));
        owner.Status = AgentStatus.Idle;
        StandingContinuityState.Clear(state);
        await f.Db.SaveChangesAsync(Ct);
        var summaries = await f.SummariesAsync();
        summaries[native.Id].ShouldBeNull();
        summaries[busy.Id].ShouldContain(Repair);
        var current = (await f.FeedAsync()).Items;
        current.ShouldNotContain(r => r.ConditionKey == Marker(native));
        current.ShouldContain(r => r.ConditionKey == Marker(busy));
        await f.TickAsync();
        await f.FlushAsync();
        await CheckNativeAsync();
        f.Lines(sink, busy).ShouldHaveSingleItem();

        async Task CheckNativeAsync()
        {
            var saved = (await f.ErrorsAsync(native)).ShouldHaveSingleItem();
            saved.Id.ShouldBe(alert.Id);
            saved.RoutedAt.ShouldNotBeNull();
            f.Events(native).ShouldBe([alert.Id]);
            f.Lines(sink, native).ShouldBe([line]);
        }
    }

    [Test]
    public async Task RetentionAndRearm()
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var failed = f.Add();
        var held = f.Add(AgentStatus.Idle);
        var failure = f.State(failed);
        var expired = new Alert { Id = Guid.NewGuid(), CreatedAt = f.Now, DedupKey = "expired" };
        var disk = new Alert { Id = Guid.NewGuid(), CreatedAt = f.Now, DedupKey = "disk" };
        f.Db.Alerts.AddRange(expired, disk);
        f.Db.WorkspaceDiskAlertStates.Add(new WorkspaceDiskAlertState { RunnerId = "fixture", VolumePath = "/fixture",
            Severity = AlertSeverity.Critical, PendingAlertId = disk.Id });
        await f.Db.SaveChangesAsync(Ct);
        await f.HoldAsync(held, Guid.NewGuid());
        var hold = (await f.Db.AgentSupervisionStates.FindAsync(held.Id))!;
        var original = hold.ContinuityHeldAt;
        f.Counter.Reset();
        await f.TickAsync();
        var h = (await f.ErrorsAsync(held)).ShouldHaveSingleItem();
        var first = (await f.ErrorsAsync(failed)).ShouldHaveSingleItem();
        first.DedupKey.ShouldStartWith($"supervisor:standing-recovery:{failed.Id:N}:");
        f.CheckSweep();
        f.Clock.Advance(TimeSpan.FromDays(31));
        failure.RestartBackoffFailures = 3;
        failure.ConsecutiveFailures = 2;
        failure.NextRestartAt = f.Now.AddMinutes(1);
        hold.UpdatedAt = failure.UpdatedAt = failed.UpdatedAt = f.Now;
        await f.Db.SaveChangesAsync(Ct);
        await f.RestartAsync();
        await f.TickAsync();
        await f.PruneAsync();
        (await f.Db.Alerts.CountAsync(a => a.Id == h.Id, Ct)).ShouldBe(1);
        (await f.Db.Alerts.CountAsync(a => a.Id == first.Id, Ct)).ShouldBe(1);
        (await f.Db.Alerts.AnyAsync(a => a.Id == expired.Id, Ct)).ShouldBeFalse();
        (await f.Db.Alerts.AnyAsync(a => a.Id == disk.Id, Ct)).ShouldBeTrue();
        f.Counter.Reset();
        await f.TickAsync();
        f.CheckSweep();
        f.Events(failed).ShouldBe([first.Id]);
        var reminder = (await f.ErrorsAsync(held)).Single(a => a.Id != h.Id);
        reminder.DedupKey.ShouldEndWith(":day:31");
        f.Events(held).ShouldBe([h.Id, reminder.Id]);
        failed.Status = AgentStatus.Running;
        var session = f.Session(failed, SessionStatus.Running);
        await f.Db.SaveChangesAsync(Ct);
        f.Harness.Runner.ListOverride = null;
        await f.TickAsync();
        await f.Db.Entry(failure).ReloadAsync(Ct);
        failure.LastHealthyAt.ShouldBe(f.Now);
        failed.Status = AgentStatus.Failed;
        session.Status = SessionStatus.Failed;
        await f.Db.SaveChangesAsync(Ct);
        f.RefuseRunner();
        await f.TickAsync();
        var failedAgain = await f.ErrorsAsync(failed);
        failedAgain.Select(a => a.DedupKey).Distinct().Count().ShouldBe(2);
        failedAgain.Single(a => a.Id != first.Id).DedupKey.ShouldContain(f.Now.Ticks.ToString());
        var target = Guid.NewGuid();
        await ChangeAsync(Reason.NativeSessionMissing, 2);
        await ChangeAsync(Reason.TargetMissing, 3);
        hold.ContinuityHeldAt.ShouldBe(original);
        StandingContinuityState.Clear(hold);
        await f.Db.SaveChangesAsync(Ct);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        await ChangeAsync(Reason.TargetMissing, 4);
        hold.ContinuityHeldAt.ShouldBe(f.Now);
        f.Clock.Advance(TimeSpan.FromDays(31));
        failed.Status = AgentStatus.Idle;
        await f.Db.SaveChangesAsync(Ct);
        await f.PruneAsync();
        (await f.ErrorsAsync(failed)).ShouldBeEmpty();
        (await f.ErrorsAsync(held)).ShouldHaveSingleItem().DedupKey.ShouldContain(hold.ContinuityHeldAt!.Value.Ticks.ToString());
        StandingContinuityState.Clear(hold);
        await f.Db.SaveChangesAsync(Ct);
        await f.PruneAsync();
        (await f.ErrorsAsync(held)).ShouldBeEmpty();

        async Task ChangeAsync(Reason reason, int expected)
        {
            await f.HoldAsync(held, target, reason);
            await f.TickAsync();
            await f.TickAsync();
            var all = await f.ErrorsAsync(held);
            all.Count.ShouldBe(expected + 1);
            var errors = all.Where(a => a.Id != reminder.Id).ToList();
            errors.Count.ShouldBe(expected);
            errors.Select(a => a.DedupKey).Distinct().Count().ShouldBe(expected);
            errors.ShouldAllBe(a => a.DedupKey.Length <= Alert.DedupKeyMaxLength);
        }
    }

    [Test]
    public async Task NoDestinations()
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var native = f.Add();
        var sink = f.Sink(null);
        sink.DigestEnabled = true;
        var critical = f.Sink(AlertSeverity.Critical);
        await f.Db.SaveChangesAsync(Ct);
        await f.HoldAsync(native);
        f.Settings.Enabled = false;
        await f.TickAsync();
        (await f.Db.Alerts.CountAsync(Ct)).ShouldBe(0);
        f.Probes.ShouldBe(0);
        f.Settings.Enabled = true;
        await f.TickAsync();
        var first = (await f.ErrorsAsync(native)).ShouldHaveSingleItem();
        await f.FlushAsync();
        await f.TickAsync();
        (await f.Db.Alerts.CountAsync(a => a.DedupKey == first.DedupKey, Ct)).ShouldBe(1);
        await f.FlushAsync();
        f.Events(native).ShouldBe([first.Id]);
        await CheckSettingsAsync(null, true);
        sink.AlertMinSeverity = AlertSeverity.Error;
        await f.Db.SaveChangesAsync(Ct);
        await f.TickAsync();
        await f.FlushAsync();
        await CheckSettingsAsync(AlertSeverity.Error, true);
        f.Routing.RoutingEnabled = false;
        await f.HoldAsync(native, Guid.NewGuid());
        await f.TickAsync();
        await f.FlushAsync();
        (await f.ErrorsAsync(native)).Count.ShouldBe(2);
        await CheckSettingsAsync(AlertSeverity.Error, false);
        f.Routing.RoutingEnabled = true;
        await using (var scope = f.Harness.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IAlertService>().RaiseAsync(
                new AlertRaise(AlertSeverity.Warning, "ordinary", "warning"), Ct);
        (await f.Db.Alerts.SingleAsync(a => a.Source == "ordinary", Ct)).Severity.ShouldBe(AlertSeverity.Warning);

        var faulted = f.Add();
        var peer = f.Add();
        await f.Db.SaveChangesAsync(Ct);
        f.WriteFault.AgentId = faulted.Id;
        await f.TickAsync();
        f.WriteFault.Attempts.ShouldBe(2);
        (await f.ErrorsAsync(faulted)).ShouldBeEmpty();
        f.Events(faulted).ShouldBeEmpty();
        (await f.ErrorsAsync(peer)).ShouldHaveSingleItem();
        f.WriteFault.AgentId = null;
        await f.TickAsync();
        f.Events(faulted).ShouldBe([(await f.ErrorsAsync(faulted)).ShouldHaveSingleItem().Id]);
        (await f.ErrorsAsync(peer)).ShouldHaveSingleItem();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => f.TickAsync(canceled.Token));

        await f.RestartAsync();
        foreach (var failLookup in new[] { true, false })
        {
            var lost = f.Add();
            await f.Db.SaveChangesAsync(Ct);
            f.SinkFault.Enabled = failLookup;
            await f.TickAsync();
            var before = (await f.ErrorsAsync(lost)).ShouldHaveSingleItem();
            f.SinkFault.Attempts.ShouldBe(1);
            var pending = f.Harness.Provider.GetRequiredService<AlertThrottle>().Reserve(sink.Id, f.Now,
                TimeSpan.FromMinutes(f.Routing.MinMinutesBetweenSends), f.Routing.CriticalBypassWindow);
            if (failLookup) pending.ShouldBeNull();
            else pending.ShouldNotBeNull().ShouldHaveSingleItem().ExemplarAlertId.ShouldBe(before.Id);
            f.SinkFault.Enabled = false;
            await f.RestartAsync();
            await f.TickAsync();
            await f.FlushAsync();
            var after = (await f.ErrorsAsync(lost)).ShouldHaveSingleItem();
            after.Id.ShouldBe(before.Id);
            after.RoutedAt.ShouldBeNull();
            f.Events(lost).ShouldBe([before.Id]);
            f.Lines(sink, lost).ShouldBeEmpty();
            (await f.SummariesAsync())[lost.Id].ShouldContain("Failed");
            (await f.FeedAsync()).Items.ShouldContain(r => r.ConditionKey == Marker(lost));
        }
        await CheckSettingsAsync(AlertSeverity.Error, true);

        async Task CheckSettingsAsync(AlertSeverity? threshold, bool global)
        {
            var channels = await f.Db.ChatChannels.AsNoTracking().ToDictionaryAsync(c => c.Id, Ct);
            channels[sink.Id].AlertMinSeverity.ShouldBe(threshold);
            channels[sink.Id].DigestEnabled.ShouldBeTrue();
            channels[critical.Id].AlertMinSeverity.ShouldBe(AlertSeverity.Critical);
            channels[critical.Id].DigestEnabled.ShouldBeFalse();
            f.Routing.RoutingEnabled.ShouldBe(global);
            f.Routing.MinMinutesBetweenSends.ShouldBe(5);
            f.Producer.Attempts.ShouldBe(0);
            (await f.ErrorsAsync(native)).ShouldAllBe(a => a.RoutedAt == null);
        }
    }

    // CARD-2693 D-1: a cancellation the caller did not ask for is an ordinary failure of one step.
    [Test]
    public async Task StrayCancellationDoesNotAbortTheTick()
    {
        await using var f = await Scenario.CreateAsync(receiver);
        var faulted = f.Add();
        var peer = f.Add();
        await f.Db.SaveChangesAsync(Ct);
        f.SinkFault.CancelOn = "\"ContinuityHeldAt\"";
        await f.TickAsync();
        f.Probes.ShouldBe(1);
        (await f.Db.Alerts.CountAsync(Ct)).ShouldBe(0);

        f.SinkFault.CancelOn = null;
        f.WriteFault.AgentId = faulted.Id;
        f.WriteFault.Failure = () => new TaskCanceledException("fixture deadline elapsed");
        await f.TickAsync();
        f.Probes.ShouldBe(2);
        (await f.ErrorsAsync(faulted)).ShouldBeEmpty();
        (await f.ErrorsAsync(peer)).ShouldHaveSingleItem();

        f.WriteFault.AgentId = null;
        await f.TickAsync();
        (await f.ErrorsAsync(faulted)).ShouldHaveSingleItem();
        (await f.ErrorsAsync(peer)).ShouldHaveSingleItem();
    }

    [Test]
    public async Task FreshHasOneOwner()
    {
        await using var f = await Scenario.CreateAsync(receiver);
        f.Harness.Runner.ListOverride = null;
        var sink = f.Sink(AlertSeverity.Error);
        var owner = f.Add(AgentStatus.Idle);
        var session = f.Session(owner, SessionStatus.Failed);
        var state = f.State(owner);
        state.AutomaticResumeFailures = 3;
        state.ContinuityResumeFailures = state.RestartBackoffFailures = 4;
        state.LastAutomaticResumeSessionId = state.LastObservedRestartSessionId = session.Id;
        state.LastAutomaticResumeStartedAt = state.LastObservedRestartStartedAt = session.StartedAt;
        state.NextRestartAt = f.Now.AddSeconds(-1);
        var message = new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = session.Id, Body = Canary,
            Sequence = 7, CreatedAt = session.CreatedAt, Origin = QueuedMessageOrigin.Ui, DeliveryAttempts = 1,
            LastDeliveryBaselineSequence = 42 };
        f.Db.SessionQueuedMessages.Add(message);
        var exhausted = f.Add(AgentStatus.Idle);
        var exhaustedSession = f.Session(exhausted, SessionStatus.Failed);
        f.State(exhausted).AutomaticFreshConsumed = true;
        var marked = f.Add();
        var markedState = f.State(marked);
        markedState.AutomaticFreshAlertedHoldAt = markedState.ContinuityHeldAt = f.Now;
        markedState.ContinuityReason = Reason.AutomaticFreshRefused;
        await f.Db.SaveChangesAsync(Ct);
        await f.HoldAsync(exhausted, exhaustedSession.Id, Reason.RepeatedResumeFailure);
        await f.TickAsync();
        var refusal = (await f.ErrorsAsync(owner)).ShouldHaveSingleItem();
        refusal.Detail![..Math.Min(199, refusal.Detail.Length)].ShouldContain(Refusal);
        await f.TickAsync();
        (await f.ErrorsAsync(owner)).Count.ShouldBe(1);
        await f.FlushAsync();
        await f.RestartAsync();
        f.Harness.Runner.ListOverride = null;
        await f.TickAsync();
        await f.FlushAsync();
        await VerifyAsync(owner, session, Refusal);
        await VerifyAsync(exhausted, exhaustedSession, "repair the repeated failure");
        (await f.ErrorsAsync(marked)).ShouldBeEmpty();
        f.Lines(sink, marked).ShouldBeEmpty();
        (await f.Db.AgentSessions.CountAsync(Ct)).ShouldBe(2);
        var stored = await f.Db.SessionQueuedMessages.AsNoTracking().SingleAsync(Ct);
        stored.Id.ShouldBe(message.Id);
        stored.AgentSessionId.ShouldBe(session.Id);
        stored.Status.ShouldBe(QueuedMessageStatus.Pending);
        stored.Body.ShouldBe(Canary);
        stored.DeliveryAttempts.ShouldBe(1);
        stored.LastDeliveryBaselineSequence.ShouldBe(42);
        await CheckLargeRefusalAsync(f, 100);
        await CheckLargeRefusalAsync(f, 113);

        async Task VerifyAsync(Agent agent, AgentSession previous, string action)
        {
            var current = await f.Db.AgentSupervisionStates.AsNoTracking().SingleAsync(s => s.AgentId == agent.Id, Ct);
            current.ContinuityHeldAt.ShouldNotBeNull();
            current.AutomaticFreshAlertedHoldAt.ShouldBe(current.ContinuityHeldAt);
            var audit = await f.Db.AgentIncidents.SingleAsync(i => i.AgentId == agent.Id
                && i.Kind == AgentIncidentKind.StandingAutomaticFreshRefused, Ct);
            audit.Severity.ShouldBe(AlertSeverity.Error);
            audit.SessionId.ShouldBe(previous.Id);
            audit.Message.ShouldContain(previous.Id.ToString("D"));
            if (agent == owner) audit.Message.ShouldContain(message.Id.ToString("D"));
            var alert = (await f.ErrorsAsync(agent)).ShouldHaveSingleItem();
            alert.DedupKey.ShouldBe($"supervisor:StandingAutomaticFreshRefused:{agent.Id:N}:{current.ContinuityHeldAt:O}");
            alert.SessionId.ShouldBe(previous.Id);
            alert.Detail.ShouldContain(audit.Message);
            alert.Detail.ShouldNotContain(Canary);
            alert.RoutedAt.ShouldNotBeNull();
            f.Events(agent).ShouldBe([alert.Id]);
            var line = f.Lines(sink, agent).ShouldHaveSingleItem();
            line.ShouldContain(Link(agent));
            line.ShouldContain(action);
            line.ShouldNotContain(Canary);
        }
    }

    private static async Task CheckLargeRefusalAsync(Scenario f, int count)
    {
        var agent = f.Add(AgentStatus.Idle);
        var session = f.Session(agent, SessionStatus.Failed);
        var messages = Enumerable.Range(1, count).Select(i => new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = i, Body = Canary,
            CreatedAt = session.CreatedAt, DeliveryAttempts = 1, LastDeliveryBaselineSequence = 42,
        }).ToArray();
        f.Db.SessionQueuedMessages.AddRange(messages);
        await f.Db.SaveChangesAsync(Ct);
        await f.HoldAsync(agent, session.Id, Reason.AutomaticFreshRefused);
        await f.TickAsync();
        var alert = (await f.ErrorsAsync(agent)).ShouldHaveSingleItem();
        var incident = await f.Db.AgentIncidents.AsNoTracking().SingleAsync(i => i.AgentId == agent.Id
            && i.Kind == AgentIncidentKind.StandingAutomaticFreshRefused, Ct);
        var stored = await f.Db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == session.Id)
            .OrderBy(m => m.Sequence).ToListAsync(Ct);
        stored.Select(m => (m.Id, m.Sequence)).ShouldBe(messages.Select(m => (m.Id, m.Sequence)));
        stored.ShouldAllBe(m => m.Status == QueuedMessageStatus.Pending && m.Body == Canary
            && m.DeliveryAttempts == 1 && m.LastDeliveryBaselineSequence == 42);
        var preview = alert.Detail![..199];
        preview.ShouldContain(Refusal);
        preview.ShouldContain(Link(agent));
        foreach (var text in new[] { incident.Message, alert.Detail })
        {
            text.ShouldContain(agent.Id.ToString("D"));
            text.ShouldContain(session.Id.ToString("D"));
            text.ShouldNotContain(Canary);
            if (count == 100)
            {
                text.ShouldContain(messages[^1].Id.ToString("D"));
                text.ShouldContain(string.Join(",", messages.Select(m => m.Id)));
            }
            else
            {
                // The first 112 fit without hyphens. Mark the omitted tail after a whole ID.
                text.ShouldContain(string.Join(",", messages.Take(112).Select(m => m.Id.ToString("N"))) + ",…");
            }
            text.ShouldContain("prior conversation retained");
        }
    }

    // Share only the loopback HTTP endpoint. Each clone owns its channel, queue and clock.
    public sealed class Receiver : IAsyncDisposable
    {
        private readonly FakeSlackServer _server = new();
        private readonly HttpClient _http = new();
        private readonly Lazy<Task<SlackChannelAdapter>> _adapter;
        public Receiver() => _adapter = new(StartAsync);
        public IReadOnlyList<SlackSentMessage> Messages => _server.SentMessages;

        private async Task<SlackChannelAdapter> StartAsync()
        {
            await _server.StartAsync();
            return new SlackChannelAdapter(_http, new SlackSettings { ApiBaseUrl = _server.ApiBaseUrl,
                BotToken = _server.BotToken, AppToken = _server.AppToken }, NullLogger<SlackChannelAdapter>.Instance);
        }

        public async Task ForwardAsync(ChannelReply reply, CancellationToken ct)
        {
            var adapter = await _adapter.Value;
            if (!(await adapter.SendAsync(reply, ct)).Ok) throw new IOException("loopback send failed");
        }

        public async ValueTask DisposeAsync()
        {
            if (_adapter.IsValueCreated) await (await _adapter.Value).DisposeAsync();
            _http.Dispose();
            await _server.DisposeAsync();
        }
    }

    private sealed class Producer(Receiver receiver) : IAntiphonMessagingProducer
    {
        private readonly FakeAntiphonMessagingClient _capture = new();
        public bool Reject { get; set; }
        public int Attempts { get; private set; }

        public async Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (Reject) throw new IOException("enqueue refused");
            await _capture.SendAsync(reply, cancellationToken);
            await receiver.ForwardAsync(reply, cancellationToken);
        }

        public string[] Lines(ChatChannel sink, Agent agent) =>
            receiver.Messages.Where(m => m.Channel == sink.ExternalId).SelectMany(m => m.Text!.Split('\n'))
                .Where(line => line.Contains(agent.Id.ToString("D"))).ToArray();
    }

    private sealed class WriteFailure : SaveChangesInterceptor
    {
        public Guid? AgentId { get; set; }
        public Func<Exception> Failure { get; set; } = () => new IOException("fixture alert save failed");
        public int Attempts { get; private set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (AgentId != null && eventData.Context!.ChangeTracker.Entries<Alert>()
                    .Any(e => e.State == EntityState.Added && e.Entity.AgentId == AgentId))
            {
                Attempts++;
                throw Failure();
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class SinkFailure : DbCommandInterceptor
    {
        public bool Enabled { get; set; }
        public string? CancelOn { get; set; }
        public int Attempts { get; private set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (CancelOn is not null && command.CommandText.Contains(CancelOn))
                throw new TaskCanceledException("fixture deadline elapsed");
            if (Enabled && command.CommandText.Contains("FROM \"ChatChannels\""))
            {
                Attempts++;
                throw new IOException("fixture sink lookup failed");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly IsolatedTestSchema _schema;
        private readonly List<MockEventBus> _buses = [];
        private readonly FakeAgentProtocolAdapter _forbidden = new();
        public string Root { get; } = Directory.CreateTempSubdirectory("c2683-").FullName;
        public string ConnectionString => _schema.ConnectionString;
        public AppDbContext Db { get; }
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero));
        public DateTime Now => Clock.GetUtcNow().UtcDateTime;
        public SupervisionSettings Settings { get; } = new();
        public AlertsSettings Routing { get; } = new();
        public Producer Producer { get; }
        public FullCommandCounter Counter { get; } = new();
        public WriteFailure WriteFault { get; } = new();
        public SinkFailure SinkFault { get; } = new();
        public AgentSupervisionHarness.Harness Harness { get; private set; }
        public int Probes { get; private set; }

        public static async Task<Scenario> CreateAsync(Receiver receiver) =>
            new(await TestDbFixture.CreateIsolatedSchemaAsync(), receiver);

        private Scenario(IsolatedTestSchema schema, Receiver receiver)
        {
            _schema = schema;
            Db = new AppDbContext(TestDbFixture.CreateDbContextOptions(ConnectionString));
            Producer = new Producer(receiver);
            Harness = Build();
            RefuseRunner();
        }

        private AgentSupervisionHarness.Harness Build()
        {
            var harness = AgentSupervisionHarness.BuildHarness(Root, [_forbidden], Settings, definitionKind: "ClaudeCode",
                connectionString: ConnectionString, configureDb: options => options.AddInterceptors(Counter, WriteFault, SinkFault),
                configure: services => services.AddSingleton<TimeProvider>(Clock)
                    .AddSingleton(Options.Create(Routing))
                    .AddSingleton<IAntiphonMessagingProducer>(Producer)
                    .AddSingleton<AlertThrottle>()
                    .AddScoped<IChannelAlertStore, ChannelAlertStore>()
                    .AddScoped<IAlertRouter, ChannelAlertRouter>()
                    .AddScoped<AlertDigestFlusher>());
            _buses.Add(harness.EventBus);
            return harness;
        }

        public void RefuseRunner() => Harness.Runner.ListOverride = _ =>
        {
            Probes++;
            throw new HttpRequestException("fixture runner unavailable");
        };

        public async Task RestartAsync()
        {
            await Harness.DisposeAsync();
            Harness = Build();
            RefuseRunner();
        }

        public Agent Add(AgentStatus status = AgentStatus.Failed)
        {
            var id = Guid.NewGuid();
            return Db.Agents.Add(new Agent { Id = id, Name = $"agent-{id:N}", Slug = $"agent-{id:N}",
                WorkingDirectory = Root, AlwaysOn = true, Status = status, CreatedAt = Now, UpdatedAt = Now }).Entity;
        }

        public AgentSupervisionState State(Agent agent) =>
            Db.AgentSupervisionStates.Add(new AgentSupervisionState { AgentId = agent.Id, UpdatedAt = Now }).Entity;

        public AgentSession Session(Agent agent, SessionStatus status)
        {
            var generation = Now.AddMinutes(-10);
            var id = Guid.NewGuid();
            agent.PersistentSessionId = id.ToString("D");
            return Db.AgentSessions.Add(new AgentSession { Id = id, StandingAgentId = agent.Id, Cwd = Root,
                AgentKind = AgentKind.ClaudeCode, DefinitionName = "fake", Status = status, CreatedAt = generation,
                StartedAt = generation, LastSeenAt = generation }).Entity;
        }

        public Task HoldAsync(Agent agent, Guid? target = null, Reason reason = Reason.NativeSessionMissing) =>
            new StandingContinuityState(new StandingContinuityStore(Db), new EfUnitOfWork(Db), Clock)
                .HoldAsync(agent.Id, target, reason, Canary, Ct);

        public ChatChannel Sink(AlertSeverity? min) => Db.ChatChannels.Add(new ChatChannel { Id = Guid.NewGuid(),
            ExternalId = $"C{Guid.NewGuid():N}", Provider = "slack", Kind = ChatChannelKind.Group,
            Enabled = true, Title = "fixture", AlertMinSeverity = min, CreatedAt = Now, UpdatedAt = Now }).Entity;

        public async Task<Dictionary<Guid, string?>> SummariesAsync()
        {
            await using var scope = Harness.Provider.CreateAsyncScope();
            var rows = await scope.ServiceProvider.GetRequiredService<AgentService>().GetAllAsync(Ct);
            return rows.ToDictionary(a => a.Id, a => JsonSerializer.SerializeToElement(a, JsonSerializerOptions.Web)
                .TryGetProperty("standingRecovery", out var text) ? text.GetString() : null);
        }

        public async Task<AttentionDto> FeedAsync(AlertSeverity? floor = null)
        {
            await using var scope = Harness.Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var probes = 0;
            var runner = new FakeSessionRunnerClient { ListOverride = _ =>
            {
                probes++;
                return Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);
            } };
            var result = await AttentionServiceFixture.BuildService(runner, db: db, timeProvider: Clock)
                .GetAsync(Ct, minSeverity: floor);
            probes.ShouldBe(1);
            db.ChangeTracker.Entries<AgentSupervisionState>().ShouldBeEmpty();
            return result;
        }

        public async Task<AttentionDto> MeasuredFeedAsync(AlertSeverity? floor = null)
        {
            Counter.Reset();
            var result = await FeedAsync(floor);
            CheckReadOnly();
            return result;
        }

        public void CheckReadOnly() => Counter.Commands.ShouldNotContain(sql =>
            sql.StartsWith("INSERT") || sql.StartsWith("UPDATE") || sql.StartsWith("DELETE"));

        public void CheckCandidates() => Counter.Commands.Count(sql => sql.Contains("\"AgentSupervisionStates\"")
            && sql.Contains("\"Agents\"") && sql.Contains("\"ContinuityHeldAt\"")).ShouldBe(1, Counter.Roster());

        public void CheckSweep()
        {
            CheckCandidates();
            Counter.Commands.Count(sql => sql.Contains("FROM \"Alerts\"") && sql.Contains("\"DedupKey\"")
                && sql.Split("WHERE").Last().Contains("\"DedupKey\"")).ShouldBe(1, Counter.Roster());
        }

        public async Task PruneAsync()
        {
            await using var scope = Harness.Provider.CreateAsyncScope();
            Counter.Reset();
            await AlertDigestFlushHostedService.PruneExpiredAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(),
                Now.AddDays(-30), Ct);
            CheckCandidates();
        }

        public async Task TickAsync(CancellationToken? token = null)
        {
            await using var scope = Harness.Provider.CreateAsyncScope();
            (await scope.ServiceProvider.GetRequiredService<AgentSupervisorService>().TickAsync(token ?? Ct))
                .ShouldBe(0, string.Join("\n", Harness.SupervisorLog));
            _forbidden.Started.ShouldBeFalse();
        }

        public async Task FlushAsync()
        {
            await using var scope = Harness.Provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AlertDigestFlusher>().FlushDueAsync(Ct);
        }

        public Task<List<Alert>> ErrorsAsync(Agent agent) => Db.Alerts.AsNoTracking()
            .Where(a => a.AgentId == agent.Id && a.Severity == AlertSeverity.Error).ToListAsync(Ct);

        public Guid[] Events(Agent agent) => _buses.SelectMany(b => b.PublishedEvents)
            .Where(e => e.EventName == "AlertRaised").Select(e => JsonSerializer.SerializeToElement(e.Payload))
            .Where(e => e.GetProperty("agentId").GetString() == agent.Id.ToString("D"))
            .Select(e => e.GetProperty("id").GetGuid()).ToArray();

        public string[] Lines(ChatChannel sink, Agent agent) => Producer.Lines(sink, agent);

        public async ValueTask DisposeAsync()
        {
            await Harness.DisposeAsync();
            await Db.DisposeAsync();
            await _schema.DisposeAsync();
            Directory.Delete(Root, recursive: true);
        }
    }
}
