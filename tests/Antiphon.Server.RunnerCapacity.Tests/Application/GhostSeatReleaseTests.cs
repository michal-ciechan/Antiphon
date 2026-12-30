using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using System.Data.Common;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1719. A Failed task with a clean, origin-equal mirror loses its runner seat after the
/// janitor idle bound. A dirty, unpushed or unknown mirror keeps the seat and one attention
/// row. Blocked, standing and warm-pool sessions are left alone. Release is the operator slot
/// primitive, not a raw kill. The qualified terminal-seat coordinator stays off in this harness,
/// which is the production default of TerminalRunnerSeatRelease:AutomaticEnabled.
/// </summary>
[Category("Integration")]
[NotInParallel]
public sealed class GhostSeatReleaseTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    [Test]
    [Arguments("d48eb581")]
    [Arguments("failed report")]
    [Arguments("parent read")]
    [Arguments("no report")]
    public async Task C2857_Failed_worker_releases_after_delivery_and_tells_the_caller_once(string scenario, CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        var remote = await world.SeedRemoteAsync();
        await using var db = world.Open();
        var task = await db.AgentTasks.SingleAsync(ct);
        var session = await db.AgentSessions.SingleAsync(ct);
        var now = Now.UtcDateTime;
        var caller = new AgentSession
        {
            Id = Guid.NewGuid(), Status = SessionStatus.Running, DefinitionName = "caller", Cwd = "/caller",
            CreatedAt = now, StartedAt = now, LastSeenAt = now,
        };
        db.AgentSessions.Add(caller);
        task.ParentSessionId = caller.Id;
        task.ReplyTo = AgentTaskReplyTo.Session;
        task.RemoteWorktreePath = session.RunnerCwd;
        task.WorktreePath = "/desktop/checkout";
        task.FailureReason = "Ran 1h00m against the 60-minute ceiling for role Review.";
        var failed = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Failed, At = now };
        db.AgentTaskEvents.Add(failed);
        db.TaskSupervisionNotices.Add(new TaskSupervisionNotice
        {
            Id = Guid.NewGuid(), TaskId = task.Id, Attempt = task.Attempt, SourceEventId = failed.Id,
            Purpose = TaskSupervisionNoticePurpose.FailureDelegate, RecipientSessionId = session.Id,
            State = TaskSupervisionNoticeState.Told, ToldAt = now,
        });
        var reportedFailed = scenario is "failed report" or "parent read";
        if (scenario == "d48eb581")
        {
            // The Blocked report and its receipt predate the Reply. The later ceiling has no new report.
            task.Role = AgentTaskRole.Review;
            task.Result = "I need more time from you to finish the push.";
            task.ReportEvidence = AgentTaskReportEvidence.Marked;
            task.RepliedAt = now.AddMinutes(-15);
            var block = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id,
                Type = AgentTaskEventType.Blocked, At = now.AddMinutes(-18) };
            db.AgentTaskEvents.Add(block);
            task.ReceivedReportCompletedAt = block.At;
            task.ReceivedReportSessionId = caller.Id;
            task.CompletionProgressEvidenceJson = TaskProgressJson.RecordReportSettlement(null,
                new(task.Attempt, block.Id, null, null, task.ReportEvidence));
            db.TaskSupervisionNotices.Add(new TaskSupervisionNotice
            {
                Id = Guid.NewGuid(), TaskId = task.Id, Attempt = task.Attempt, SourceEventId = failed.Id,
                Purpose = TaskSupervisionNoticePurpose.LateFailedParent, RecipientSessionId = caller.Id,
                State = TaskSupervisionNoticeState.Pending,
            });
        }
        else if (reportedFailed)
        {
            task.Result = task.FailureReason = "The build failed.";
            task.ReportEvidence = AgentTaskReportEvidence.Marked;
            task.CompletionProgressEvidenceJson = TaskProgressJson.RecordReportSettlement(null,
                new(task.Attempt, failed.Id, null, null, task.ReportEvidence));
            task.ReceivedReportCompletedAt = now.AddMinutes(-5);
            task.ReceivedReportSessionId = caller.Id;
            db.AgentTaskLandNotifications.Add(new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = failed.Id, ParentSessionId = caller.Id,
                Kind = LandNotificationKind.TaskCompletion, State = LandNotificationState.AwaitingReceipt,
            });
        }
        await db.SaveChangesAsync(ct);
        await world.RetireAsync();
        world.Advance(TimeSpan.FromSeconds(155));
        if (reportedFailed)
        {
            await world.RetireAsync();
            remote.Stops.ShouldBe(0, "a stale receipt cannot stand for the failed report");
            if (scenario == "parent read")
                task.ReceivedReportCompletedAt = task.CompletedAt;
            else
            {
                var completion = await db.AgentTaskLandNotifications.SingleAsync(ct);
                completion.State = LandNotificationState.Confirmed;
                completion.ConfirmedAt = now.AddMinutes(2);
                completion.ConfirmingPromptSequence = 7;
            }
            await db.SaveChangesAsync(ct);
            world.Advance(TimeSpan.FromSeconds(30));
        }
        await world.RetireAsync();
        await world.RetireAsync();
        remote.Stops.ShouldBe(1);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
        (await world.TaskStatusAsync()).ShouldBe(AgentTaskStatus.Failed);
        var audit = await db.AgentTaskEvents.SingleAsync(e => e.Type == AgentTaskEventType.Warning, ct);
        audit.AgentTaskId.ShouldBe(task.Id);
        audit.Detail.ShouldContain(session.Id.ToString());
        audit.Detail.ShouldContain(reportedFailed ? "185 seconds" : "155 seconds");
        audit.Detail.ShouldContain(session.RunnerCwd!);
        audit.Detail.ShouldContain("not inspected");
        audit.Detail.ShouldNotContain("\n");
        var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.SourceEventId == audit.Id, ct);
        note.Body.ShouldBe(audit.Detail);
        note.ParentSessionId.ShouldBe(caller.Id);
        await using var scope = world.CreateScope();
        var delivery = scope.ServiceProvider.GetRequiredService<AgentTaskLandNotificationService>();
        await delivery.ReconcileAsync(note.Id, ct);
        await delivery.ReconcileAsync(note.Id, ct);
        var line = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == caller.Id, ct);
        line.Body.ShouldBe(audit.Detail);
    }

    [Test]
    [Arguments("blocked")]
    [Arguments("child working")]
    [Arguments("child blocked")]
    [Arguments("parent task only")]
    [Arguments("queued")]
    [Arguments("unconfirmed")]
    [Arguments("reserved")]
    [Arguments("standing")]
    [Arguments("requeued")]
    [Arguments("other task")]
    [Arguments("recent")]
    [Arguments("future")]
    [Arguments("store")]
    [Arguments("restart busy")]
    [Arguments("reply")]
    [Arguments("notice")]
    public async Task C2857_One_hold_protects_an_otherwise_idle_remote_worker(string scenario, CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        var remote = await world.SeedRemoteAsync();
        await world.RetireAsync();
        world.Advance(TimeSpan.FromSeconds(155));
        await using var db = world.Open();
        var task = await db.AgentTasks.SingleAsync(ct);
        var session = await db.AgentSessions.SingleAsync(ct);
        var agent = await db.Agents.SingleAsync(ct);
        switch (scenario)
        {
            case "blocked": task.Status = AgentTaskStatus.Blocked; break;
            case "child working" or "child blocked" or "parent task only":
                db.AgentTasks.Add(new AgentTask { Id = Guid.NewGuid(), Title = "child", Goal = "reply",
                    ParentTaskId = task.Id, ParentSessionId = scenario == "parent task only" ? null : session.Id,
                    Status = scenario == "child blocked" ? AgentTaskStatus.Blocked : AgentTaskStatus.Working });
                break;
            case "queued" or "unconfirmed":
                db.SessionQueuedMessages.Add(new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = session.Id,
                    Body = "continue", CreatedAt = Now.UtcDateTime, Origin = QueuedMessageOrigin.Ui, Sequence = 1,
                    Status = scenario == "queued" ? QueuedMessageStatus.Pending : QueuedMessageStatus.Sent });
                break;
            case "reserved": agent.PoolReservedForRootTaskId = task.Id; break;
            case "standing": session.StandingAgentId = agent.Id; break;
            case "requeued": task.Status = AgentTaskStatus.Queued; break;
            case "other task": await world.SeedOlderOpenOwnerAsync(task, AgentTaskStatus.Working); break;
            case "recent": session.LastSeenAt = Now.UtcDateTime.AddMinutes(2); break;
            case "future": session.LastSeenAt = Now.UtcDateTime.AddDays(1); break;
            case "store": world.Directory.StoreId = Guid.NewGuid(); break;
            case "restart busy": await world.RestartAsync(); remote.Busy = true; break;
            case "reply": task.RepliedAt = Now.UtcDateTime.AddMinutes(2); break;
            case "notice":
                db.TaskSupervisionNotices.Add(new TaskSupervisionNotice
                {
                    Id = Guid.NewGuid(), TaskId = task.Id, Attempt = task.Attempt, SourceEventId = Guid.NewGuid(),
                    Purpose = TaskSupervisionNoticePurpose.FailureDelegate, RecipientSessionId = session.Id,
                    RecipientStartedAt = session.StartedAt, State = TaskSupervisionNoticeState.Pending,
                });
                break;
        }
        await db.SaveChangesAsync(ct);
        await world.RetireAsync();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        remote.Stops.ShouldBe(scenario == "restart busy" ? 1 : 0);
        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await db.AgentTaskEvents.AnyAsync(e => e.Type == AgentTaskEventType.Warning, ct)).ShouldBeFalse();
        (await db.AgentTaskLandNotifications.AnyAsync(ct)).ShouldBeFalse();
    }

    [Test]
    [Arguments("idle")]
    [Arguments("working")]
    [Arguments("replacement")]
    [Arguments("draft")]
    [Arguments("wrong reply")]
    public async Task C2857_Deadline_without_a_report_releases_only_its_proven_idle_remote_seat(string scenario, CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(0, null, null, kind: AgentKind.Codex);
        await world.ListFreshDispatchAsync();
        await using var db = world.Open();
        var session = await db.AgentSessions.SingleAsync(ct);
        var generation = session.StartedAt;
        await db.AgentTasks.ExecuteUpdateAsync(u => u.SetProperty(t => t.FailureReason, "overdue-task deadline"), ct);
        await db.TranscriptEntries.Where(t => t.Sequence == 2)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.CreatedAt, Now.UtcDateTime.AddSeconds(-1)), ct);
        var remote = world.Directory.Remote = new DesktopRunner
        {
            Store = session.RunnerStoreId!.Value,
            Live = world.Directory.Listed.Single(),
            Captured = true,
        };
        await world.RetireAsync();
        remote.Stops.ShouldBe(0);
        world.Advance(TimeSpan.FromMinutes(3));
        if (scenario == "working") remote.Busy = true;
        if (scenario == "replacement") remote.Live = remote.Live with { AcceptedStartedAt = generation.AddMinutes(1) };
        if (scenario == "draft") await world.Runtime.SendInteractiveInputAsync(session.Id, "draft", ct);
        if (scenario == "wrong reply") remote.WrongGeneration = true;
        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.TaskStatusAsync()).ShouldBe(AgentTaskStatus.Failed);
        remote.Stops.ShouldBe(scenario is "idle" or "working" or "wrong reply" ? 1 : 0);
        (await world.SessionStatusAsync()).ShouldBe(scenario == "idle" ? SessionStatus.Stopped : SessionStatus.Running);
        (await world.AgentStatusAsync()).ShouldBe(scenario == "idle" ? AgentStatus.Stopped : AgentStatus.Idle);
    }

    [Test]
    [MatrixDataSource]
    public async Task C2773_Navigation_alone_allows_used_seat_release(
        [Matrix(AgentTaskStatus.Failed, AgentTaskStatus.Succeeded)] AgentTaskStatus status,
        [Matrix("\u001b[A", "\u001b[5~", "\u001b[Z", "\u001bOA", PtyInputEncoding.PasteStart + PtyInputEncoding.PasteEnd)] string input,
        [Matrix(false, true)] bool split, CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(60, Mirror("equal", false), failure: null, status: status);
        if (split)
        {
            foreach (var ch in input)
                await world.Runtime.SendInteractiveInputAsync(world.SessionId, ch.ToString(), ct);
        }
        else
            await world.Runtime.SendInteractiveInputAsync(world.SessionId, input, ct);

        await world.RetireAsync();
        if (status == AgentTaskStatus.Failed)
            world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(world.SessionId);
        else
            world.Stopper.Killed.ShouldBe([world.SessionId]);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
    }

    [Test]
    [Arguments(AgentTaskStatus.Failed, "draft", "\u0003")]
    [Arguments(AgentTaskStatus.Succeeded, "draft", "\u0003")]
    [Arguments(AgentTaskStatus.Canceled, "draft", "\u0003")]
    [Arguments(AgentTaskStatus.Failed, "draft\u001b[A", "\u0015")]
    [Arguments(AgentTaskStatus.Succeeded, "draft\u001b[A", "\b\b\b\b\u007f")]
    [Arguments(AgentTaskStatus.Failed, PtyInputEncoding.PasteStart + "x\n" + PtyInputEncoding.PasteEnd, "\b\b")]
    [Arguments(AgentTaskStatus.Succeeded, PtyInputEncoding.PasteStart + "x\n" + PtyInputEncoding.PasteEnd, "\r")]
    public async Task C2773_Unsent_terminal_text_keeps_a_used_seat(
        AgentTaskStatus status, string draft, string clear, CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(60, Mirror("equal", false), failure: null, status: status);
        foreach (var ch in draft)
            await world.Runtime.SendInteractiveInputAsync(world.SessionId, ch.ToString(), ct, trackManualTurn: false);
        world.Runtime.HasPendingTerminalInput(world.SessionId).ShouldBeTrue();

        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);

        await world.Runtime.SendInteractiveInputAsync(world.SessionId, clear, ct, trackManualTurn: false);
        world.Runtime.HasPendingTerminalInput(world.SessionId).ShouldBeFalse();
        if (status != AgentTaskStatus.Failed)
            world.Advance(TimeSpan.FromMinutes(60));
        await world.RetireAsync();
        if (status == AgentTaskStatus.Failed)
            world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(world.SessionId);
        else
            world.Stopper.Killed.ShouldBe([world.SessionId]);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
    }

    [Test]
    [Arguments(AgentTaskStatus.Failed, AgentKind.Codex)]
    [Arguments(AgentTaskStatus.Succeeded, AgentKind.Codex)]
    [Arguments(AgentTaskStatus.Succeeded, AgentKind.Grok)]
    public async Task C2813_A_queued_prompt_whose_Enter_was_lost_releases_a_used_seat(
        AgentTaskStatus status, AgentKind kind, CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(60, Mirror("equal", false), failure: null, status: status, kind: kind);
        await world.Runtime.SendInputAsync(world.SessionId, "a queued prompt", ct, trackManualTurn: false);
        world.Runner.InputFailure = new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused");
        await Should.ThrowAsync<HttpRequestException>(() =>
            world.Runtime.SendInputAsync(world.SessionId, "\r", ct, trackManualTurn: false));

        await world.RetireAsync();

        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
    }

    /// <summary>The read of the output sequence before a key can be slower than that of the next key.</summary>
    [Test]
    public async Task C2813_The_mark_follows_the_order_in_which_the_runner_gets_the_keys(CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(60, Mirror("equal", false), failure: null);
        var (slow, reading) = (new TaskCompletionSource(), new TaskCompletionSource());
        world.Runner.BeforeGet = () => { reading.TrySetResult(); return slow.Task; };
        var letter = world.Runtime.SendInteractiveInputAsync(world.SessionId, "a", ct, trackManualTurn: false);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        world.Runner.BeforeGet = null;
        await world.Runtime.SendInteractiveInputAsync(world.SessionId, "\r", ct, trackManualTurn: false);
        slow.SetResult();
        await letter;

        world.Runner.SentInputs.ShouldBe(["\r", "a"]);
        world.Runtime.HasPendingTerminalInput(world.SessionId).ShouldBeTrue();
    }

    [Test]
    [Arguments(AgentTaskStatus.Failed)]
    [Arguments(AgentTaskStatus.Succeeded)]
    public async Task C2813_A_draft_whose_Enter_was_refused_keeps_a_used_seat(AgentTaskStatus status, CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(60, Mirror("equal", false), failure: null, status: status);
        await world.Runtime.SendInteractiveInputAsync(world.SessionId, "draft", ct, trackManualTurn: false);
        world.Runner.InputFailure = new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused");
        await Should.ThrowAsync<HttpRequestException>(() =>
            world.Runtime.SendInteractiveInputAsync(world.SessionId, "\r", ct, trackManualTurn: false));

        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
    }

    [Test]
    [Arguments(AgentKind.Codex, false)]
    [Arguments(AgentKind.Codex, true)]
    [Arguments(AgentKind.Grok, false)]
    [Arguments(AgentKind.Grok, true)]
    public async Task C2773_Provider_without_reader_progress_releases_after_draft_clears(
        AgentKind kind, bool fresh, CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress, kind: kind);
        if (fresh)
            await world.ListFreshDispatchAsync();
        var id = world.SessionId;
        world.Transcripts[id] = world.Transcripts[id] with { Readiness = null };

        await world.Runtime.SendInteractiveInputAsync(id, "draft", ct);
        world.Runtime.HasPendingTerminalInput(id).ShouldBeTrue();
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);

        await world.Runtime.SendInteractiveInputAsync(id, "\u0003", ct);
        world.Runtime.HasPendingTerminalInput(id).ShouldBeFalse();
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(id);
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
    }

    [Test]
    public async Task C2773_Codex_completed_turn_without_stored_prompt_still_qualifies_for_ghost_release()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(30, Mirror("equal", false), failure: null, kind: AgentKind.Codex);
        await world.ListFreshDispatchAsync();
        await using var db = world.Open();
        var first = await db.TranscriptEntries.SingleAsync(t => t.Sequence == 1);
        first.Kind = TranscriptKinds.AssistantText;
        await db.SaveChangesAsync();
        var snapshot = world.Transcripts[world.SessionId];
        world.Transcripts[world.SessionId] = snapshot with
        {
            Readiness = null,
            Entries = [snapshot.Entries[0] with { Kind = TranscriptKinds.AssistantText }, snapshot.Entries[1]],
        };

        await world.RetireAsync();
        world.Runner.TranscriptPulls.ShouldBe(1);
        world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(world.SessionId);
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
    }

    [Test]
    [Arguments("unreachable")]
    [Arguments("behind")]
    [Arguments("refused")]
    [Arguments("fresh dispatch")]
    public async Task C2773_Unconfirmed_pull_keeps_a_failed_seat_visible_until_next_sweep(string scenario)
    {
        await using var world = await World.StartAsync();
        var task = await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        var snapshot = world.Transcripts[world.SessionId];
        if (scenario == "fresh dispatch")
            await world.ListFreshDispatchAsync();
        world.Runner.Transcript = _ => world.Runner.TranscriptPulls > 1 ? snapshot
            : scenario == "behind" ? snapshot with { Readiness = new("Behind", "binding", 20, 40) }
            : scenario == "refused" ? new(world.SessionId, [], 0, PageRefusal: TranscriptPage.TooLarge)
            : throw new HttpRequestException("transcript unavailable");

        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        world.Runner.TranscriptPulls.ShouldBe(1);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        var held = (await world.HeldAsync()).ShouldHaveSingleItem();
        held.TaskId.ShouldBe(task.Id);
        held.Evidence.ShouldContain("mirror=clean-equal");

        await world.RetireAsync();
        world.Runner.TranscriptPulls.ShouldBe(2);
        world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(world.SessionId);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
        (await world.HeldAsync()).ShouldBeEmpty();
    }

    [Test]
    [Arguments(AgentTaskStatus.Succeeded)]
    [Arguments(AgentTaskStatus.Canceled)]
    public async Task C2767_Used_warm_seat_retires_at_the_pool_idle_limit(AgentTaskStatus status)
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(59, Mirror("equal", false), failure: null, status: status);
        await world.RetireAsync();
        world.Stopper.Killed.ShouldBeEmpty();

        world.Advance(TimeSpan.FromMinutes(1));
        await world.RetireAsync();
        world.Stopper.Killed.ShouldBe([world.SessionId]);
        world.Client.SlotReleases.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task C2767_Used_failed_seat_still_qualifies_for_clean_mirror_release(int messages)
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        await using var db = world.Open();
        var session = await db.AgentSessions.SingleAsync();
        world.Directory.StoreId = session.RunnerStoreId!.Value;
        var task = await db.AgentTasks.SingleAsync();
        task.DispatchedAt = session.StartedAt;
        for (var i = 1; i <= messages; i++)
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = i,
                Origin = QueuedMessageOrigin.Delegation, ExecutionTaskId = task.Id,
                Body = i == 1 ? task.Goal : "Include the closing line.",
                CreatedAt = session.StartedAt, Status = QueuedMessageStatus.Sent, DeliveryAttempts = 1,
            });
        await db.SaveChangesAsync();

        await world.RetireAsync();
        world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(session.Id);
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
    }

    [Test]
    [Arguments("transcript")]
    [Arguments("session")]
    [Arguments("codex")]
    public async Task Completed_followup_resets_idle_until_ten_minutes_after_last_activity(string activity)
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        await world.ActivityAsync(activity, minutesAgo: 9);

        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty("V-1: a completed followup restarts the idle clock");
        world.Advance(TimeSpan.FromMinutes(1));
        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(1, "V-1: release at the activity idle bound");
        world.Stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task Failed_owner_temporarily_blocked_during_candidate_read_keeps_the_seat()
    {
        var boundary = new CandidateReadBoundary();
        await using var world = await World.StartAsync(boundary);
        var task = await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        boundary.BeforeRead = () => world.ChangeStatusAsync(task.Id, AgentTaskStatus.Blocked);
        boundary.OnRead = () => world.ChangeStatusAsync(task.Id, AgentTaskStatus.Failed);

        await world.RetireAsync();

        boundary.BeforeCalls.ShouldBe(1, "G05: change status after owner and busy snapshots, before candidate SQL");
        boundary.Calls.ShouldBe(1, "restore Failed only after the candidate SQL snapshot is fixed");
        boundary.MaterializedStatuses.ShouldBe([AgentTaskStatus.Blocked]);
        (await world.TaskStatusAsync()).ShouldBe(AgentTaskStatus.Failed,
            "later guards see Failed, so they cannot mask a missing candidate-status guard");
        world.Client.SlotReleases.ShouldBeEmpty("G05: the materialized Blocked candidate cannot authorize release");
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        world.Stopper.Killed.ShouldBeEmpty();

        await world.RetireAsync();
        world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(world.SessionId,
            "a fresh Failed snapshot releases the otherwise eligible seat on the next sweep");
    }

    [Test]
    [Arguments(AgentTaskStatus.Queued)]
    [Arguments(AgentTaskStatus.Dispatched)]
    [Arguments(AgentTaskStatus.Working)]
    [Arguments(AgentTaskStatus.Blocked)]
    public async Task Older_open_owner_closed_after_busy_snapshot_keeps_the_seat_for_this_sweep(AgentTaskStatus status)
    {
        var boundary = new CandidateReadBoundary();
        await using var world = await World.StartAsync(boundary);
        var failed = await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        var older = await world.SeedOlderOpenOwnerAsync(failed, status);
        boundary.OnRead = () => world.ChangeStatusAsync(older, AgentTaskStatus.Succeeded);

        await world.RetireAsync();

        boundary.Calls.ShouldBe(1, "G07: the newer Failed task remains the current owner and reaches candidate loading");
        boundary.MaterializedStatuses.ShouldBe([AgentTaskStatus.Failed]);
        (await world.StatusAsync(older)).ShouldBe(AgentTaskStatus.Succeeded,
            "the later open-task query cannot mask a missing busy-snapshot guard");
        world.Client.SlotReleases.ShouldBeEmpty("G07: an agent busy in this sweep's snapshot keeps its seat");
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        world.Stopper.Killed.ShouldBeEmpty();

        await world.RetireAsync();
        world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(world.SessionId,
            "the next sweep observes the closed older owner and releases the eligible seat");
    }

    [Test]
    [Arguments("dirty")]
    [Arguments("unpushed")]
    [Arguments("unknown")]
    public async Task Mirror_changed_after_candidate_read_keeps_the_seat(string shape)
    {
        var boundary = new CandidateReadBoundary();
        await using var world = await World.StartAsync(boundary);
        var task = await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        boundary.OnRead = () => world.ChangeMirrorAsync(task.Id, shape switch
        {
            "dirty" => Mirror("equal", true),
            "unpushed" => Mirror("descends", false),
            _ => null,
        });

        await world.RetireAsync();

        boundary.Calls.ShouldBe(1, "V-2: change the record after the candidate snapshot was taken");
        world.Client.SlotReleases.ShouldBeEmpty("V-2: stale clean evidence cannot authorize release");
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task One_sweep_releases_at_most_five_seats_and_the_next_sweep_drains_the_remainder()
    {
        await using var world = await World.StartAsync();
        for (var i = 0; i < 7; i++)
            await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);

        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(5, "V-3: runner API calls are bounded per sweep");
        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(7, "V-3: deferred seats remain eligible next sweep");
        world.Client.SlotReleases.Select(r => r.SessionId).Distinct().Count().ShouldBe(7);
        world.Stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task C2078_Repeated_ghost_sweeps_keep_only_one_intent_for_a_lost_reply()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        world.Client.ReleaseSlotOverride = () => throw new HttpRequestException("runner response lost");
        for (var i = 0; i < 3; i++)
            await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(3);

        world.Directory.Offline = true;
        await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        var neverSent = world.SessionId;
        for (var i = 0; i < 3; i++)
        {
            world.Advance(TimeSpan.FromSeconds(5));
            await world.RetireAsync();
        }

        world.Client.SlotReleases.Count.ShouldBe(3, "no request reached the offline runner");
        world.Directory.OfflineResolves.ShouldBe(6, "both seats reached release on all three offline sweeps");
        var intents = await world.PendingReleaseIntentsAsync();
        intents.ShouldBe([world.Client.SlotReleases[0].SessionId],
            "both lost replies and offline sweeps preserve only the one outstanding obligation");
        intents.ShouldNotContain(neverSent);

        world.Directory.Offline = false;
        world.Client.ReleaseSlotOverride = null;
        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(5, "the next eligible sweep releases both seats");
        (await world.PendingReleaseIntentsAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Held_attention_describes_conditional_release_and_preservation()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(9, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);

        var row = (await world.HeldAsync()).ShouldHaveSingleItem();
        row.Evidence.ShouldContain("10 idle minutes");
        row.Evidence.ShouldContain("dirty, unpushed or unknown");
        row.Evidence.ShouldContain("two minutes");
        row.Evidence.ShouldContain("checkout");
        row.Evidence.ShouldNotContain("never killed");
        row.Evidence.ShouldContain("mirror=clean-equal");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Automatic_coordinator_owns_both_hold_and_release_without_force_fallback(bool held)
    {
        await using var f = await RunnerSeatReleaseFixture.CreateAsync(AgentTaskStatus.Failed);
        await f.EditAsync((task, agent) =>
        {
            task.CompletedAt = f.Now.AddMinutes(-30);
            task.CompletionProgressEvidenceJson = Mirror("equal", false);
            agent.PoolIdleSince = f.Now.AddMinutes(-30);
        });
        if (held)
            f.Wire.Qualified = f.Wire.Qualified with { Status = TerminalSeatQualificationStatus.Working, Token = null };
        using (var scope = f.Harness.Provider.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IOptions<TerminalRunnerSeatReleaseOptions>>()
                .Value.AutomaticEnabled.ShouldBeTrue();
            scope.ServiceProvider.GetRequiredService<TerminalRunnerSeatReleaseService>()
                .OwnsAutomaticPath(await f.TaskAsync()).ShouldBeTrue();
        }

        await f.SweepAsync(janitor: true);
        await f.SweepAsync(janitor: true);

        f.Wire.ForceCommands.ShouldBe(0, "V-5: the ghost janitor never falls through the coordinator");
        f.Wire.ConditionalCommands.ShouldBe(held ? 0 : 1, "V-5: no gap and no double release");
        f.RecordedStops.Killed.ShouldBeEmpty();
        await using var db = f.Db();
        var release = await db.RunnerSeatReleases.SingleAsync();
        if (held)
            release.ReasonCode.ShouldBe("Working");
        else
        {
            release.State.ShouldBe(RunnerSeatReleaseState.Confirmed);
            release.OutcomeCode.ShouldBe(nameof(TerminalSeatReleaseOutcome.Released));
        }
    }

    [Test]
    public async Task Clean_equal_failed_seat_is_released_after_the_idle_bound()
    {
        await using var world = await World.StartAsync();
        var task = await world.SeedFailedAsync(idleMinutes: 9, mirror: Mirror("equal", dirty: false),
            failure: AgentTaskFailureCode.CompletedWithoutProgress);

        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);

        world.Advance(TimeSpan.FromMinutes(1));
        await world.RetireAsync();

        world.Client.SlotReleases.Count.ShouldBe(1);
        world.Client.SlotReleases[0].SessionId.ShouldBe(world.SessionId);
        world.Client.KillCalls.ShouldBe(0);
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
        (await world.IncidentCountAsync(AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(1);

        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(1);
    }

    [Test]
    public async Task Other_failed_code_with_a_clean_equal_mirror_is_released_after_the_bound()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(idleMinutes: 10, mirror: Mirror("equal", dirty: false),
            failure: AgentTaskFailureCode.AuthenticationRequired);

        await world.RetireAsync();

        world.Client.SlotReleases.Count.ShouldBe(1);
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
    }

    [Test]
    public async Task Dirty_mirror_keeps_the_seat_and_one_attention_item()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(idleMinutes: 30, mirror: Mirror("equal", dirty: true),
            failure: AgentTaskFailureCode.CompletedWithoutProgress);

        await world.RetireAsync();
        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        var rows = await world.HeldAsync();
        rows.Count.ShouldBe(1);
        rows[0].Evidence.ShouldContain("mirror=dirty");
        (await world.IncidentCountAsync(AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(0);
    }

    [Test]
    public async Task Unpushed_mirror_keeps_the_seat_and_one_attention_item()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(idleMinutes: 30, mirror: Mirror("descends", dirty: false),
            failure: AgentTaskFailureCode.CompletedWithoutProgress);

        await world.RetireAsync();
        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        var rows = await world.HeldAsync();
        rows.Count.ShouldBe(1);
        rows[0].Evidence.ShouldContain("mirror=unpushed");
    }

    [Test]
    [Arguments("absent")]
    [Arguments("inspection")]
    public async Task Unknown_mirror_keeps_the_seat(string shape)
    {
        await using var world = await World.StartAsync();
        var mirror = shape == "inspection"
            ? Mirror("equal", dirty: false, inspection: "inspection_unavailable")
            : null;
        await world.SeedFailedAsync(idleMinutes: 30, mirror: mirror,
            failure: AgentTaskFailureCode.CompletedWithoutProgress);

        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        var rows = await world.HeldAsync();
        rows.Count.ShouldBe(1);
        rows[0].Evidence.ShouldContain("mirror=unknown");
    }

    [Test]
    public async Task Blocked_task_is_untouched()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(idleMinutes: 30, mirror: Mirror("equal", dirty: false),
            failure: null, status: AgentTaskStatus.Blocked);

        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        (await world.TaskStatusAsync()).ShouldBe(AgentTaskStatus.Blocked);
        (await world.HeldAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Standing_agent_is_untouched()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(idleMinutes: 30, mirror: Mirror("equal", dirty: false),
            failure: AgentTaskFailureCode.CompletedWithoutProgress, alwaysOn: true);

        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task Warm_pooled_session_is_unchanged()
    {
        await using var world = await World.StartAsync();
        await world.SeedWarmOnlyAsync(idleMinutes: 15);
        await world.SeedTranscriptAsync();

        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Client.KillCalls.ShouldBe(0);
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        (await world.AgentStatusAsync()).ShouldBe(AgentStatus.Idle);
    }

    private static string Mirror(string relation, bool dirty, string? inspection = null) =>
        TaskProgressJson.SerializeEvidence(new CompletionProgressEvidence(
            1,
            CompletionProgressAssessment.NoAttributedProgress,
            "runner_reported_commit_not_pushed",
            RemoteSync: new RemoteSyncEvidence(
                1,
                RemoteSettlementSyncState.Synchronized,
                "refs/heads/feat/card-task-ghost",
                ObservedSha: new string('a', 40),
                ConfirmedSha: new string('a', 40),
                MirrorSha: new string('a', 40),
                MirrorRelation: relation,
                MirrorDirty: dirty,
                MirrorInspection: inspection)));

    [Test]
    [Arguments("4cb7da54", AgentTaskStatus.Failed)]
    [Arguments("7438fe05", AgentTaskStatus.Failed)]
    [Arguments("db58308e", AgentTaskStatus.Failed)]
    [Arguments("canceled", AgentTaskStatus.Canceled)]
    [Arguments("success", AgentTaskStatus.Succeeded)]
    public async Task C2808_finished_desktop_work_survives_server_restart_then_retires(string scenario, AgentTaskStatus status)
    {
        await using var world = await World.StartAsync();
        await world.SeedDesktopAsync(scenario, status);
        await world.RetireAsync();
        await world.RestartAsync();
        await world.SweepUntilQualifiedAsync();

        world.Desktop.Stops.ShouldBe(1);
        world.Stopper.Killed.ShouldBeEmpty();
        world.Client.SlotReleases.ShouldBeEmpty();
        await using var db = world.Open();
        var session = await db.AgentSessions.SingleAsync();
        session.Status.ShouldBe(SessionStatus.Stopped);
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        session.EndedAt.ShouldNotBeNull();
        (await world.TaskStatusAsync()).ShouldBe(status);
        (await world.AgentStatusAsync()).ShouldBe(AgentStatus.Stopped);
    }

    /// <summary>CARD-2870: the process has ended but its rows could not be saved. The sweep's own last save must not write
    /// them without the locks: it wrote a stopped agent with a fresh idle time, which holds its worktree for good.</summary>
    [Test]
    public async Task A_release_that_could_not_be_saved_is_not_written_with_the_rest_of_the_sweep()
    {
        var fault = new ReleaseSaveFault();
        await using var world = await World.StartAsync(saves: fault);
        await world.SeedDesktopAsync("first", AgentTaskStatus.Failed);
        await world.SweepUntilQualifiedAsync();

        world.Desktop.Stops.ShouldBe(1);
        await using (var db = world.Open())
        {
            var session = await db.AgentSessions.SingleAsync();
            (session.Status, session.EndedAt).ShouldBe((SessionStatus.Running, null), "reconciliation finds the ended process");
            var agent = await db.Agents.SingleAsync();
            agent.Status.ShouldBe(AgentStatus.Idle);
            session.Status = SessionStatus.Stopped;
            session.EndedAt = world.CurrentTime;
            await db.SaveChangesAsync();
        }

        await world.RetireAsync();
        await using var verify = world.Open();
        (await verify.Agents.CountAsync(a => a.PoolIdleSince != null)).ShouldBe(0, "nothing holds the worktree any more");
        fault.CouldBeCanceled.ShouldBe(false, "the release budget must not cut the record of an ended process");
    }

    /// <summary>CARD-2870: reconciliation and the next pool sweep finish a release whose rows were not saved, or whose
    /// commit succeeded while its answer was lost. In every shape nothing holds the worktree afterwards.</summary>
    [Test]
    [Arguments("exited 0", "save")]
    [Arguments("exited 1", "save")]
    [Arguments("missing", "save")]
    [Arguments("exited 0", "commit")]
    public async Task A_release_that_was_not_confirmed_is_finished_by_reconciliation_and_the_pool(string runner, string shape)
    {
        IInterceptor fault = shape == "save" ? new ReleaseSaveFault() : new LostCommitAnswer();
        await using var world = await World.StartAsync(saves: fault);
        await world.SeedDesktopAsync("first", AgentTaskStatus.Failed);
        await world.SweepUntilQualifiedAsync();
        world.Desktop.Stops.ShouldBe(1);
        var live = world.Desktop.Live;
        SessionRunnerSessionDto? gone = runner == "missing" ? null
            : live with { Status = "Exited", ExitCode = runner.EndsWith('0') ? 0 : 1, ExitReason = AgentExitReason.KilledByRequest };
        world.Desktop.Live = gone ?? live with { SessionId = Guid.NewGuid(), Status = "Exited" };
        world.Directory.Listed = gone is null ? [] : [gone];
        await using (var db = world.Open())
            await new SessionReconciliationService(new SessionReconciliationStore(db), new EfUnitOfWork(db), new EfRowLocks(db),
                HerdrLane.ForContext(new HerdrLaneStore(db)), world.Desktop, new MockEventBus(), new NoAlerts(),
                new RunnerReachabilityState(), new SessionReAdoptionState(), new SessionGenerationCompatState(),
                new PtyHostCensusProbe(), new PtyHostCensusAlertState(), Options.Create(new SessionReconciliationSettings { CensusAlertEnabled = false }),
                new FakeTimeProvider(new DateTimeOffset(world.CurrentTime, TimeSpan.Zero)),
                NullLogger<SessionReconciliationService>.Instance).ScanAsync(default);
        await world.RetireAsync();
        await using var verify = world.Open();
        (await verify.AgentSessions.SingleAsync()).Status.ShouldNotBe(SessionStatus.Running);
        (await verify.Agents.CountAsync(a => a.PoolIdleSince != null)).ShouldBe(0);
    }

    private sealed class NoAlerts : IAlertService
    {
        public Task RaiseAsync(AlertRaise raise, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class LostCommitAnswer : DbTransactionInterceptor
    {
        private bool _done;

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (_done || !eventData.Context!.ChangeTracker.Entries<AgentSession>().Any(e => e.Entity.Status == SessionStatus.Stopped))
                return Task.CompletedTask;
            _done = true;
            throw new InvalidOperationException("connection lost after the commit");
        }
    }

    private sealed class ReleaseSaveFault : SaveChangesInterceptor
    {
        public bool? CouldBeCanceled { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (CouldBeCanceled is null && eventData.Context!.ChangeTracker.Entries<AgentSession>()
                    .Any(e => e.State == EntityState.Modified && e.Entity.Status == SessionStatus.Stopped))
            {
                CouldBeCanceled = cancellationToken.CanBeCanceled;
                throw new DbUpdateException("release save");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Test]
    [Arguments("blocked")]
    [Arguments("working")]
    [Arguments("standing")]
    [Arguments("reserved")]
    [Arguments("pinned")]
    [Arguments("other task")]
    [Arguments("other agent")]
    [Arguments("open child")]
    [Arguments("land note")]
    [Arguments("no transcript record")]
    [Arguments("accepted answer")]
    [Arguments("human")]
    [Arguments("draft")]
    [Arguments("attempt")]
    [Arguments("generation")]
    [Arguments("no owner")]
    [Arguments("turn")]
    [Arguments("question")]
    [Arguments("offline")]
    [Arguments("unreadable")]
    [Arguments("exact day")]
    [Arguments("session")]
    [Arguments("codex")]
    [Arguments("transcript")]
    [Arguments("origin")]
    [Arguments("folder")]
    [Arguments("branch")]
    [Arguments("busy at stop")]
    [Arguments("stale receipt")]
    public async Task C2808_one_hold_keeps_the_process(string scenario, CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        await world.SeedDesktopAsync(scenario, scenario is "open child" or "land note" or "no transcript record" or "accepted answer"
            ? AgentTaskStatus.Succeeded : AgentTaskStatus.Failed);
        await using var db = world.Open();
        var task = await db.AgentTasks.SingleAsync();
        var session = await db.AgentSessions.SingleAsync();
        var agent = await db.Agents.SingleAsync();
        var runner = world.Desktop;
        var live = runner.Live;
        switch (scenario)
        {
            case "blocked": task.Status = AgentTaskStatus.Blocked; break;
            case "working": task.Status = AgentTaskStatus.Working; break;
            case "standing": session.StandingAgentId = agent.Id; break;
            case "reserved": agent.PoolReservedForRootTaskId = task.Id; break;
            case "pinned": task.Ephemeral = false; break;
            case "other task": await world.SeedOlderOpenOwnerAsync(task, AgentTaskStatus.Blocked); break;
            case "open child":
                db.AgentTasks.Add(new AgentTask { Id = Guid.NewGuid(), Title = "child", Goal = "answer parent",
                    ParentSessionId = session.Id, Status = AgentTaskStatus.Queued, CreatedAt = session.StartedAt });
                break;
            case "land note":
                var source = Guid.NewGuid();
                db.AgentTaskEvents.Add(new AgentTaskEvent { Id = source, AgentTaskId = task.Id,
                    Type = AgentTaskEventType.Completed, At = task.CompletedAt!.Value });
                db.AgentTaskLandNotifications.Add(new AgentTaskLandNotification { Id = Guid.NewGuid(), TaskId = task.Id,
                    SourceEventId = source, ParentSessionId = session.Id, State = LandNotificationState.AwaitingReceipt });
                break;
            case "no transcript record":
                db.SessionQueuedMessages.Add(new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = session.Id,
                    Body = "follow-up", CreatedAt = session.StartedAt, Origin = QueuedMessageOrigin.Delegation,
                    Status = QueuedMessageStatus.Sent, Sequence = 1, DeliveryVerdict = DeliveryVerdict.NoTranscriptRecord });
                break;
            case "accepted answer":
                task.ReleasedSeatAnswerId = Guid.NewGuid();
                task.ReleasedSeatAnswerTargetAttempt = task.Attempt;
                break;
            case "other agent":
                db.Agents.Add(new Agent { Id = Guid.NewGuid(), Name = "adopter", Slug = "adopter",
                    PersistentSessionId = agent.PersistentSessionId, WorkingDirectory = session.Cwd });
                break;
            case "human":
                db.SessionQueuedMessages.Add(new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = session.Id,
                    Body = "continue", CreatedAt = session.StartedAt, Origin = QueuedMessageOrigin.Ui,
                    Status = QueuedMessageStatus.Sent, Sequence = 1 });
                break;
            case "draft": await world.Runtime.SendInteractiveInputAsync(session.Id, "unfinished", ct); break;
            case "attempt": task.Attempt++; break;
            case "generation": runner.Live = live with { AcceptedStartedAt = session.StartedAt.AddSeconds(1) }; break;
            case "no owner": runner.Live = live with { TaskConversations = null }; break;
            case "turn":
            case "question":
                db.TranscriptEntries.Add(new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = session.Id,
                    Sequence = 3, CreatedAt = task.CompletedAt!.Value, Kind = TranscriptKinds.ToolCall,
                    ToolName = scenario == "turn" ? "Read" : "AskUserQuestion", ToolUseId = "call" });
                break;
            case "offline": world.Directory.Offline = true; break;
            case "unreadable": world.Runner.TranscriptFault = new IOException(); break;
            case "exact day": await world.ActivityAsync("transcript", 23 * 60); break;
            case "session":
            case "codex":
            case "transcript": await world.ActivityAsync(scenario, 60); break;
            case "origin": world.Git.OriginConfigured = false; break;
            case "folder": world.Git.BeforeCommand = (_, args) => args[0] == "status" ? new(1, "", "unreadable") : null; break;
            case "branch": world.Git.LocalRefs.Clear(); break;
            case "busy at stop": runner.Busy = true; break;
            case "stale receipt": runner.Stale = true; break;
        }
        await db.SaveChangesAsync();
        await world.SweepUntilQualifiedAsync();
        world.Stopper.Killed.ShouldBeEmpty();
        world.Client.SlotReleases.ShouldBeEmpty();
        runner.Stops.ShouldBe(scenario is "busy at stop" or "stale receipt" ? 1 : 0);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
    }

    [Test]
    [Arguments(AgentTaskStatus.Failed, 60)]
    [Arguments(AgentTaskStatus.Canceled, 60)]
    [Arguments(AgentTaskStatus.Failed, 1500)]
    [Arguments(AgentTaskStatus.Canceled, 1500)]
    [Arguments(AgentTaskStatus.Working, 60)]
    public async Task C2808_retry_or_wall_leaves_an_unclaimed_seat_for_ttl_after_one_failed_kill(
        AgentTaskStatus status, int minutes, CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        await world.SeedDesktopAsync("relinquished", status);
        world.Stopper.Throws = new HttpRequestException("runner restarting");
        await using (var scope = world.CreateScope())
        {
            var tasks = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var task = await db.AgentTasks.SingleAsync(ct);
            if (status == AgentTaskStatus.Working)
            {
                task.CompletedAt = null;
                task.Complexity = TaskComplexity.Hard; // Empty chain blocks without a scheduled resume.
                var result = await tasks.RerouteOnWallAsync(task, "claude", "usage wall", false, ct);
                result.Kind.ShouldBe(AgentTaskService.WallRerouteKind.Blocked);
            }
            else
            {
                var retried = await tasks.RetryAsync(task.Id, ct);
                retried.Status.ShouldBe(AgentTaskStatus.Queued);
            }
            task.AgentId.ShouldBeNull();
            task.AgentSessionId.ShouldBeNull();
        }
        world.Stopper.Throws = null;
        world.Advance(TimeSpan.FromMinutes(59));
        await world.RetireAsync();
        world.Stopper.Killed.ShouldBe([world.SessionId]);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);

        world.Advance(TimeSpan.FromMinutes(minutes - 59));
        await world.RetireAsync();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
        world.Stopper.Killed.ShouldBe([world.SessionId, world.SessionId]);
        world.Desktop.Stops.ShouldBe(0);
    }

    [Test]
    public async Task C2808_five_failing_remotes_cannot_starve_a_due_desktop_stop()
    {
        await using var world = await World.StartAsync();
        await world.SeedDesktopAsync("ready", AgentTaskStatus.Failed);
        await world.RetireAsync();
        world.Advance(TimeSpan.FromMinutes(30));
        await world.RetireAsync(); // The next matching observation qualifies.
        for (var i = 0; i < 5; i++)
            await world.SeedFailedAsync(30, Mirror("equal", false), failure: null);
        world.Client.ReleaseSlotOverride = () => throw new HttpRequestException("runner response lost");

        world.Advance(TimeSpan.FromMinutes(30));
        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(5);
        world.Advance(TimeSpan.FromSeconds(5));
        await world.RetireAsync();
        world.Desktop.Stops.ShouldBe(1);
        world.Client.SlotReleases.Count.ShouldBe(9);
    }

    [Test]
    [Arguments("detached")]
    [Arguments("unknown agent")]
    [Arguments("exit reported")]
    [Arguments("wrong store")]
    public async Task C2808_ambiguous_owner_cannot_fall_back_to_a_ttl_stop(string scenario)
    {
        await using var world = await World.StartAsync();
        await world.SeedDesktopAsync(scenario, AgentTaskStatus.Succeeded);
        await using var db = world.Open();
        switch (scenario)
        {
            case "detached": (await db.AgentTasks.SingleAsync()).AgentSessionId = null; break;
            case "unknown agent": (await db.AgentTasks.SingleAsync()).AgentId = null; break;
            case "exit reported": world.Desktop.Live = world.Desktop.Live with { ExitCode = 0 }; break;
            case "wrong store": world.Desktop.Store = Guid.Empty; break;
        }
        await db.SaveChangesAsync();
        await world.SweepUntilQualifiedAsync();
        world.Stopper.Killed.ShouldBeEmpty();
        world.Desktop.Stops.ShouldBe(0);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2808_reused_session_waits_a_full_day_from_the_later_completion(bool lastDispatchFinishedLast)
    {
        await using var world = await World.StartAsync();
        await world.SeedDesktopAsync("reused", AgentTaskStatus.Succeeded);
        await using var db = world.Open();
        var task = await db.AgentTasks.SingleAsync();
        var earlier = new AgentTask { Id = Guid.NewGuid(), Title = "previous", Goal = "earlier turn",
            AgentId = task.AgentId, AgentSessionId = task.AgentSessionId, Status = AgentTaskStatus.Failed,
            CreatedAt = task.CreatedAt, DispatchedAt = task.DispatchedAt, CompletedAt = task.CompletedAt };
        db.AgentTasks.Add(earlier);
        task.DispatchedAt = task.CompletedAt;
        (lastDispatchFinishedLast ? task : earlier).CompletedAt = Now.UtcDateTime.AddDays(4).AddHours(1);
        await db.SaveChangesAsync();

        await world.SweepUntilQualifiedAsync();
        world.Desktop.Stops.ShouldBe(0);
        world.Stopper.Killed.ShouldBeEmpty();
        world.Advance(TimeSpan.FromMinutes(30));
        await world.SweepUntilQualifiedAsync();
        world.Desktop.Stops.ShouldBe(1);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
    }

    [Test]
    public async Task C2808_held_seat_waits_thirty_minutes_before_any_runner_or_git_probe()
    {
        await using var world = await World.StartAsync();
        await world.SeedDesktopAsync("local", AgentTaskStatus.Failed);
        world.Git.RemoteRefs[World.Branch] = World.Parent;
        await world.SweepUntilQualifiedAsync();
        world.Git.ObserveCalls.ShouldBe(1);
        var reads = world.Desktop.Reads;
        world.Git.Trace.Clear();
        world.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1));
        await world.RetireAsync();
        world.Desktop.Reads.ShouldBe(reads);
        world.Git.Trace.ShouldBeEmpty();
        world.Advance(TimeSpan.FromSeconds(1));
        await world.RetireAsync();
        world.Git.ObserveCalls.ShouldBe(2);
    }

    [Test]
    public async Task C2808_only_one_due_desktop_seat_per_tick()
    {
        await using var world = await World.StartAsync();
        await world.SeedDesktopAsync("first", AgentTaskStatus.Failed);
        await world.SeedDesktopAsync("second", AgentTaskStatus.Failed);
        world.Directory.Offline = true;
        await world.RetireAsync();
        world.Directory.OfflineResolves.ShouldBe(1);
        await world.RetireAsync();
        world.Directory.OfflineResolves.ShouldBe(2);
        await world.RetireAsync();
        world.Directory.OfflineResolves.ShouldBe(2);
    }

    [Test]
    [Arguments("dirty", AgentTaskStatus.Failed)]
    [Arguments("local", AgentTaskStatus.Failed)]
    [Arguments("dirty", AgentTaskStatus.Succeeded)]
    [Arguments("local", AgentTaskStatus.Canceled)]
    [Arguments("folder", AgentTaskStatus.Canceled)]
    [Arguments("branch", AgentTaskStatus.Succeeded)]
    [Arguments("origin", AgentTaskStatus.Canceled)]
    public async Task C2808_unpublished_work_has_one_attention_item_until_published(string scenario, AgentTaskStatus status)
    {
        await using var world = await World.StartAsync();
        await world.SeedDesktopAsync(scenario, status);
        switch (scenario)
        {
            case "dirty": world.Git.BeforeCommand = (_, args) => args[0] == "status" ? new(0, "?? keep.txt", "") : null; break;
            case "local": world.Git.RemoteRefs[World.Branch] = World.Parent; break;
            case "folder": world.Git.BeforeCommand = (_, args) => args[0] == "status" ? new(1, "", "unreadable") : null; break;
            case "branch": world.Git.LocalRefs.Clear(); break;
            case "origin": world.Git.BeforeCommand = (_, args) => args[0] == "ls-remote" ? new(1, "", "offline") : null; break;
        }
        await world.SweepUntilQualifiedAsync();
        await world.RestartAsync();
        await world.SweepUntilQualifiedAsync();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        world.Stopper.Killed.ShouldBeEmpty();
        world.Desktop.Stops.ShouldBe(0);
        var items = (await world.HeldAsync(all: true)).Where(i => i.SessionId == world.SessionId);
        if (scenario == "origin") items.ShouldBeEmpty();
        else items.ShouldHaveSingleItem().Evidence.ShouldContain("unpublished");
        (await world.IncidentCountAsync(AgentIncidentKind.DelegateReleaseUnresolved)).ShouldBe(scenario == "origin" ? 0 : 1);
        world.Git.BeforeCommand = null;
        world.Git.LocalRefs[World.Branch] = World.Tip;
        world.Git.RemoteRefs[World.Branch] = World.Tip;
        world.Advance(TimeSpan.FromMinutes(30));
        await world.RetireAsync();
        world.Desktop.Stops.ShouldBe(1);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
        (await world.HeldAsync(all: true)).ShouldNotContain(i => i.SessionId == world.SessionId);
    }

    // A new server loses the binding hint. The runner still requires its own observations and
    // may refuse a token at signal time, even when all stored evidence says idle.
    private sealed class DesktopRunner : ISessionRunnerClient
    {
        public Guid Store { get; set; } = Guid.NewGuid();
        public SessionRunnerSessionDto Live { get; set; } = null!;
        public bool Busy, Stale;
        public bool Captured, WrongGeneration;
        public int Stops, Reads;
        private bool _observed;

        public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
            Task.FromResult<RunnerCapabilitiesDto?>(new("pty", "pty", "", false,
                Features: Captured ? [RunnerCapabilityFeatures.TerminalSeatReleaseV1, RunnerCapabilityFeatures.TerminalSeatDeliveryEvidenceV1]
                    : [RunnerCapabilityFeatures.TerminalSeatReleaseV1], RunnerStoreId: Store));
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Live);
        }
        public Task<TerminalSeatObservation> ObserveTerminalSeatAsync(Guid id, TerminalSeatObservationRequest request, CancellationToken ct)
        {
            var matches = id == Live.SessionId && Live.ExitCode is null && request.ExpectedRunnerStoreId == Store
                && request.ExpectedAcceptedStartedAt == Live.AcceptedStartedAt
                && (Captured ? request.UseCapturedDeliveryEvidence : request.PromptBindingIdentity == "native");
            var ready = matches && _observed;
            _observed = matches;
            return Task.FromResult(new TerminalSeatObservation(ready ? TerminalSeatQualificationStatus.Qualified
                : matches ? TerminalSeatQualificationStatus.Waiting : TerminalSeatQualificationStatus.Unknown,
                new(TerminalTranscriptReadStatus.Success, TerminalTranscriptVerdict.Idle, "native", "file", 40, 2, 2, 1),
                ready ? "proof" : null, ready && Captured ? TimeSpan.FromMinutes(2) : default));
        }
        public Task<TerminalSeatReleaseResult> ReleaseTerminalSeatAsync(Guid id, TerminalSeatReleaseRequest request, CancellationToken ct)
        {
            Stops++;
            return Task.FromResult(new TerminalSeatReleaseResult(id, Stale ? Guid.NewGuid() : request.ActionId,
                Busy ? TerminalSeatReleaseOutcome.Working : request.Token == "proof" && _observed
                    ? TerminalSeatReleaseOutcome.Released : TerminalSeatReleaseOutcome.StaleObservation,
                WrongGeneration ? Live.AcceptedStartedAt?.AddMinutes(1) : Live.AcceptedStartedAt));
        }
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([Live]);
        public Task<SessionRunnerSessionDto> StartAsync(Guid id, AgentLaunchSpec spec, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task SendInputAsync(Guid id, string input, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(Guid id, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> KillAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly IsolatedTestSchema _schema;
        private ServiceProvider _provider;
        private readonly string _connectionString;
        private readonly FakeTimeProvider _clock;
        public FakeSessionRunnerClient Client { get; }
        public AgentSessionRuntime Runtime => _provider.GetRequiredService<AgentSessionRuntime>();
        public ListedInventoryRunner Runner => (ListedInventoryRunner)_provider.GetRequiredService<ISessionRunnerClient>();
        public Dictionary<Guid, SessionRunnerTranscriptDto> Transcripts { get; } = [];
        public SlotDirectory Directory { get; }
        public RecordingSessionStopper Stopper { get; }
        public Guid SessionId { get; private set; }
        public Guid AgentId { get; private set; }
        private Guid _taskId;

        public const string Branch = "refs/heads/feat/card-task-ghost";
        public static readonly string Tip = new('a', 40);
        public static readonly string Parent = new('b', 40);
        public FakeTaskProgressGit Git => (FakeTaskProgressGit)_provider.GetRequiredService<ITaskProgressGit>();
        public DesktopRunner Desktop => Directory.Desktop!;
        private DirectoryInfo? _root;
        private IServiceCollection _services = null!;

        public async Task RestartAsync()
        {
            var previous = Runtime;
            await _provider.DisposeAsync();
            _provider = _services.BuildServiceProvider();
            Runtime.ShouldNotBeSameAs(previous);
        }

        public async Task SweepUntilQualifiedAsync()
        {
            for (var i = 0; i < 3; i++)
            {
                if (i > 0) Advance(TimeSpan.FromMinutes(30));
                await RetireAsync();
            }
        }

        public async Task SeedDesktopAsync(string scenario, AgentTaskStatus status)
        {
            var kind = scenario == "db58308e" ? AgentKind.Codex : AgentKind.ClaudeCode;
            await SeedFailedAsync(30, null, scenario == "7438fe05" ? AgentTaskFailureCode.CompletedWithoutProgress : null, status, kind: kind);
            _root ??= System.IO.Directory.CreateTempSubdirectory("idle-delegate-");
            var path = Path.Combine(_root.FullName, "card-task-" + _taskId.ToString("N")[..8]);
            if (scenario != "db58308e")
            {
                System.IO.Directory.CreateDirectory(path);
                if (scenario != "4cb7da54") File.WriteAllText(Path.Combine(path, ".git"), "modeled checkout");
            }
            Git.AddCommit(Parent);
            Git.AddCommit(Tip, Parent);
            Git.LocalRefs[Branch] = Git.HeadsByPath[path] = Tip;
            Git.SymbolicHeads[path] = Branch;
            Git.RemoteRefs[Branch] = Tip;
            await using var db = Open();
            var task = await db.AgentTasks.SingleAsync(t => t.Id == _taskId);
            var session = await db.AgentSessions.SingleAsync(s => s.Id == SessionId);
            var agent = await db.Agents.SingleAsync(a => a.Id == AgentId);
            session.RunnerId = session.RunnerCwd = null;
            session.RunnerStoreId = null;
            task.RunnerId = "desktop";
            task.RepoPath = _root.FullName;
            task.WorktreePath = session.Cwd = agent.WorkingDirectory = path;
            task.DispatchedAt = session.StartedAt;
            if (scenario == "4cb7da54")
                task.RepliedAt = task.CompletedAt!.Value.AddSeconds(-5);
            if (scenario == "7438fe05")
            {
                Git.RemoteRefs.Remove(Branch);
                Git.RemoteRefs["refs/heads/master"] = Tip;
                Git.LocalRefs[Branch] = Git.HeadsByPath[path] = Parent;
            }
            if (scenario == "db58308e")
                db.SessionQueuedMessages.Add(new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = session.Id,
                    ExecutionTaskId = task.Id, Sequence = 1, Origin = QueuedMessageOrigin.Delegation,
                    CreatedAt = session.StartedAt, Status = QueuedMessageStatus.Pending, Body = task.Goal, DeliveryAttempts = 2 });
            await db.SaveChangesAsync();
            Directory.Desktop = new DesktopRunner
            {
                Live = new(SessionId, 42, session.StartedAt, "Running", null, AgentExitReason.Unknown, 2,
                    TranscriptBound: true, AcceptedStartedAt: session.StartedAt,
                    TaskConversations: [new(task.Id, task.Attempt, session.StartedAt, "native")]),
            };
            Advance(scenario is "unknown agent" or "relinquished" ? TimeSpan.FromHours(2) : TimeSpan.FromDays(5));
        }

        private World(IsolatedTestSchema schema, ServiceProvider provider, string connectionString,
            FakeTimeProvider clock, FakeSessionRunnerClient client, SlotDirectory directory, RecordingSessionStopper stopper)
        {
            _schema = schema;
            _provider = provider;
            Runner.Transcript = id => Transcripts[id];
            _connectionString = connectionString;
            _clock = clock;
            Client = client;
            Directory = directory;
            Stopper = stopper;
        }

        public static async Task<World> StartAsync(CandidateReadBoundary? boundary = null, IInterceptor? saves = null)
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var clock = new FakeTimeProvider(Now);
            var client = new FakeSessionRunnerClient();
            var directory = new SlotDirectory(client);
            var stopper = new RecordingSessionStopper { StopsSessionsIn = schema.ConnectionString };
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o =>
            {
                o.UseNpgsql(schema.ConnectionString);
                if (boundary is not null) o.AddInterceptors(boundary);
                if (saves is not null) o.AddInterceptors(saves);
            });
            services.AddSingleton<IEventBus, MockEventBus>();
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(Options.Create(new SupervisionSettings()));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            services.AddSingleton(Options.Create(new DelegationSettings
            {
                PoolReservedForCallerMinutes = 2,
                PoolIdleRetireMinutes = 60,
                PoolMaxIdlePerDirectory = 3,
                MaxConcurrentTasks = 512,
            }));
            services.AddOptions<AgentRegistrySettings>().Configure(s =>
            {
                s.DefaultDefinition = "claude";
                s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" };
            });
            services.AddSingleton<AgentRegistry>();
            services.AddSingleton<AgentSessionLaunchQueue>();
            services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddSingleton<AgentSessionRuntime>();
            services.AddSingleton<ISessionRunnerClient>(new ListedInventoryRunner());
            services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.AddSingleton(Options.Create(new SessionStateSettings()));
            services.AddSingleton<ISessionStateLoader, SessionStateLoader>();
            services.AddSingleton<SessionStateStore>();
            services.AddScoped<ISessionRuntimeActionStore, SessionRuntimeActionStore>();
            services.AddSingleton<SessionRuntimeActionCoordinator>();
            services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
            services.AddSingleton<SessionMessageQueueService>();
            services.AddSingleton<IDelegateSessionStopper>(stopper);
            services.AddSingleton<ISessionRunnerDirectory>(directory);
            services.AddSingleton<DelegationWorkspaceResolver>();
            services.AddDelegationWorktreeGraph(new GitSettings
            {
                WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-c1719-wt"),
            });
            services.AddSingleton(new SeatOccupancyState());
            services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<IComplexityChainStore, ComplexityChainStore>();
            services.AddScoped<ComplexityRoutingService>();
            services.AddScoped<AgentTaskService>();
            services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
            services.AddSingleton<AgentTaskReplyService>();
            services.AddPhase9DispatcherStore();
            services.AddScoped<AgentTaskDispatcher>();
            services.AddSingleton<ITaskProgressGit>(new FakeTaskProgressGit());
            var provider = services.BuildServiceProvider();
            return new World(schema, provider, schema.ConnectionString, clock, client, directory, stopper) { _services = services };
        }

        public DateTime CurrentTime => _clock.GetUtcNow().UtcDateTime;

        public AsyncServiceScope CreateScope() => _provider.CreateAsyncScope();

        public async Task RetireAsync()
        {
            await using var scope = _provider.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
            await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);
        }

        public async Task ListFreshDispatchAsync()
        {
            await using var db = Open();
            var session = await db.AgentSessions.SingleAsync();
            (await db.AgentTasks.SingleAsync()).DispatchedAt = session.StartedAt;
            await db.SaveChangesAsync();
            Directory.StoreId = session.RunnerStoreId;
            Directory.Listed = [new(session.Id, 1, session.StartedAt, "Running", null,
                AgentExitReason.Unknown, 2, TranscriptBound: true, AcceptedStartedAt: session.StartedAt)];
        }

        public async Task<DesktopRunner> SeedRemoteAsync()
        {
            await SeedFailedAsync(0, null, null, durationMinutes: 63);
            await ListFreshDispatchAsync();
            return Directory.Remote = new DesktopRunner
            {
                Store = Directory.StoreId!.Value, Live = Directory.Listed.Single(), Captured = true,
            };
        }

        public async Task<AgentTask> SeedFailedAsync(
            int idleMinutes, string? mirror, AgentTaskFailureCode? failure,
            AgentTaskStatus status = AgentTaskStatus.Failed, bool alwaysOn = false, AgentKind kind = AgentKind.ClaudeCode,
            int durationMinutes = 1)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            SessionId = Guid.NewGuid();
            AgentId = Guid.NewGuid();
            _taskId = Guid.NewGuid();
            var cardId = Guid.NewGuid();
            var directory = "/work/worktrees/task-ghost";
            await using var db = Open();
            var projectId = Guid.NewGuid();
            var boardId = Guid.NewGuid();
            var columnId = Guid.NewGuid();
            db.Projects.Add(new Project { Id = projectId, Name = "c1719-" + projectId.ToString("N"), CreatedAt = now, UpdatedAt = now });
            db.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "c1719", CreatedAt = now, UpdatedAt = now });
            db.BoardColumns.Add(new BoardColumn
            {
                Id = columnId,
                BoardId = boardId,
                Name = "Doing",
                StateKey = "doing",
                CardStatus = CardStatus.InProgress,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
            });
            db.Cards.Add(new Card
            {
                Id = cardId,
                BoardId = boardId,
                BoardColumnId = columnId,
                Identifier = "C1719-" + cardId.ToString("N")[..8],
                Title = "CARD-1719",
                CreatedAt = now,
                UpdatedAt = now,
            });
            db.AgentSessions.Add(new AgentSession
            {
                Id = SessionId,
                DefinitionName = "fake",
                AgentKind = kind,
                Status = SessionStatus.Running,
                RunnerId = "server2",
                RunnerStoreId = Guid.NewGuid(),
                RunnerCwd = directory,
                Cwd = directory,
                Cols = 120,
                Rows = 30,
                CreatedAt = now.AddMinutes(-idleMinutes - durationMinutes),
                StartedAt = now.AddMinutes(-idleMinutes - durationMinutes),
                LastSeenAt = now.AddMinutes(-idleMinutes),
            });
            db.Agents.Add(new Agent
            {
                Id = AgentId,
                Name = "task-ghost",
                Slug = "task-ghost-" + AgentId.ToString("N"),
                WorkingDirectory = directory,
                Details = "Ghost seat delegate.",
                Status = AgentStatus.Idle,
                Kind = kind,
                ModelLevel = AgentModelLevel.Medium,
                PoolClaudeEffort = kind == AgentKind.ClaudeCode ? ClaudeLaunchArgs.Effort(AgentModelLevel.Medium) : null,
                IsPoolDelegate = true,
                AlwaysOn = alwaysOn,
                PoolIdleSince = now.AddMinutes(-idleMinutes),
                PersistentSessionId = SessionId.ToString("D"),
                LaunchEnvJson = "{}",
                CreatedAt = now,
                UpdatedAt = now,
            });
            var task = new AgentTask
            {
                Id = _taskId,
                RootTaskId = _taskId,
                Title = "CARD-1719 ghost",
                Goal = "the ghost seat",
                Role = AgentTaskRole.Code,
                AgentKind = kind,
                ModelLevel = AgentModelLevel.Medium,
                Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = directory,
                WorktreePath = directory,
                WorktreeBranch = "feat/card-task-ghost",
                RunnerId = "server2",
                AgentId = AgentId,
                AgentSessionId = SessionId,
                Status = status,
                CardId = cardId,
                FailureCode = failure,
                FailureReason = "runner_reported_commit_not_pushed",
                CompletionProgressEvidenceJson = mirror,
                Attempt = 1,
                CreatedAt = now.AddMinutes(-idleMinutes - durationMinutes),
                DispatchedAt = now.AddMinutes(-idleMinutes),
                CompletedAt = status == AgentTaskStatus.Blocked ? null : now.AddMinutes(-idleMinutes),
            };
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            await SeedTranscriptAsync();
            Transcripts[SessionId] = new(SessionId,
                [new(SessionId, 1, TranscriptKinds.UserPrompt, "prompt", null, null, null, "Keep working", null, null, null, null, null),
                 new(SessionId, 2, TranscriptKinds.TurnEnd, "end", null, null, null, null, null, null, null, null, "end_turn")],
                2, AcceptedStartedAt: task.CreatedAt, Readiness: new("Ready", "binding", 40, 40));
            return task;
        }

        public async Task SeedWarmOnlyAsync(int idleMinutes)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            SessionId = Guid.NewGuid();
            AgentId = Guid.NewGuid();
            var directory = "/work/worktrees/task-warm";
            await using var db = Open();
            db.AgentSessions.Add(new AgentSession
            {
                Id = SessionId,
                DefinitionName = "fake",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                RunnerId = "server2",
                RunnerStoreId = Guid.NewGuid(),
                RunnerCwd = directory,
                Cwd = directory,
                Cols = 120,
                Rows = 30,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
            });
            db.Agents.Add(new Agent
            {
                Id = AgentId,
                Name = "task-warm",
                Slug = "task-warm",
                WorkingDirectory = directory,
                Details = "Warm pool delegate.",
                Status = AgentStatus.Idle,
                Kind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium,
                PoolClaudeEffort = ClaudeLaunchArgs.Effort(AgentModelLevel.Medium),
                IsPoolDelegate = true,
                PoolIdleSince = now.AddMinutes(-idleMinutes),
                PoolReservedForRootTaskId = Guid.NewGuid(),
                PersistentSessionId = SessionId.ToString("D"),
                LaunchEnvJson = "{}",
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        public async Task SeedTranscriptAsync()
        {
            var at = _clock.GetUtcNow().UtcDateTime.AddMinutes(-20);
            await using var db = Open();
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = SessionId,
                Sequence = 1,
                Uuid = "prompt",
                Kind = TranscriptKinds.UserPrompt,
                Text = "Keep working",
                CreatedAt = at,
            });
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = SessionId,
                Sequence = 2,
                Uuid = "end",
                Kind = TranscriptKinds.TurnEnd,
                StopReason = "end_turn",
                CreatedAt = at.AddMinutes(1),
            });
            await db.SaveChangesAsync();
        }

        public void Advance(TimeSpan elapsed) => _clock.Advance(elapsed);

        public async Task ActivityAsync(string activity, int minutesAgo)
        {
            await using var db = Open();
            var at = _clock.GetUtcNow().UtcDateTime.AddMinutes(-minutesAgo);
            if (activity == "session")
            {
                await db.AgentSessions.Where(s => s.Id == SessionId)
                    .ExecuteUpdateAsync(s => s.SetProperty(s => s.LastSeenAt, at));
                return;
            }
            if (activity == "codex")
            {
                await db.AgentSessions.Where(s => s.Id == SessionId)
                    .ExecuteUpdateAsync(s => s.SetProperty(s => s.CodexTokenCountAt, at));
                return;
            }
            db.TranscriptEntries.Add(new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = SessionId,
                Sequence = 3, Kind = TranscriptKinds.UserPrompt, Text = "operator followup", CreatedAt = at.AddSeconds(-1) });
            db.TranscriptEntries.Add(new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = SessionId,
                Sequence = 4, Kind = TranscriptKinds.TurnEnd, StopReason = "end_turn", CreatedAt = at });
            await db.SaveChangesAsync();
        }

        public async Task ChangeMirrorAsync(Guid taskId, string? evidence)
        {
            await using var db = Open();
            await db.AgentTasks.Where(t => t.Id == taskId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CompletionProgressEvidenceJson, evidence));
        }

        public async Task<Guid> SeedOlderOpenOwnerAsync(AgentTask failed, AgentTaskStatus status)
        {
            await using var db = Open();
            var older = new AgentTask
            {
                Id = Guid.NewGuid(), Title = "older open owner", Goal = "keep the agent busy",
                AgentId = AgentId, AgentSessionId = SessionId, Status = status,
                CreatedAt = failed.CreatedAt.AddMinutes(-1),
                DispatchedAt = failed.DispatchedAt!.Value.AddMinutes(-1),
            };
            db.AgentTasks.Add(older);
            await db.SaveChangesAsync();
            return older.Id;
        }

        public async Task ChangeStatusAsync(Guid taskId, AgentTaskStatus status)
        {
            await using var db = Open();
            await db.AgentTasks.Where(t => t.Id == taskId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, status));
        }

        public async Task<AgentTaskStatus> StatusAsync(Guid taskId)
        {
            await using var db = Open();
            return await db.AgentTasks.Where(t => t.Id == taskId).Select(t => t.Status).SingleAsync();
        }

        public async Task<SessionStatus> SessionStatusAsync()
        {
            await using var db = Open();
            return (await db.AgentSessions.SingleAsync(s => s.Id == SessionId)).Status;
        }

        public async Task<AgentTaskStatus> TaskStatusAsync()
        {
            await using var db = Open();
            return (await db.AgentTasks.SingleAsync(t => t.Id == _taskId)).Status;
        }

        public async Task<AgentStatus> AgentStatusAsync()
        {
            await using var db = Open();
            return (await db.Agents.SingleAsync(a => a.Id == AgentId)).Status;
        }

        public async Task<int> IncidentCountAsync(AgentIncidentKind kind)
        {
            await using var db = Open();
            return await db.AgentIncidents.CountAsync(i => i.Kind == kind && i.SessionId == SessionId);
        }

        public async Task<Guid?[]> PendingReleaseIntentsAsync()
        {
            await using var db = Open();
            return await db.AgentIncidents.Where(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent
                    && i.FailureReason == "pending:server2")
                .Select(i => i.SessionId).ToArrayAsync();
        }

        public async Task<List<AttentionItemDto>> HeldAsync(bool all = false)
        {
            await using var db = Open();
            var attention = await new AttentionService(new AttentionStore(db),
                new AttentionServiceFixture.FakeRunnerClient(),
                Options.Create(new SupervisionSettings()),
                Options.Create(new DelegationSettings { PoolIdleRetireMinutes = 60 }),
                _clock,
                NullLogger<AttentionService>.Instance,
                attention: Options.Create(new AttentionSettings { SeatWatchEnabled = true }))
                .GetAsync(CancellationToken.None, includeProgressProbe: false);
            return attention.Items.Where(i => all || i.Kind == AttentionKind.FailedTaskSessionHeld).ToList();
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _schema.DisposeAsync();
            _root?.Delete(recursive: true);
        }

        public AppDbContext Open() => new(TestDbFixture.CreateDbContextOptions(_connectionString));
    }

    // A real database read returns the old candidate snapshot while another writer commits
    // new settlement evidence. No production hook or timing race is needed for this witness.
    private sealed class CandidateReadBoundary : DbCommandInterceptor, IMaterializationInterceptor
    {
        public Func<Task>? BeforeRead { get; set; }
        public Func<Task>? OnRead { get; set; }
        public int BeforeCalls { get; private set; }
        public int Calls { get; private set; }
        public List<AgentTaskStatus> MaterializedStatuses { get; } = [];
        private bool _captureMaterialization;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (BeforeRead is { } callback && IsCandidateRead(command))
            {
                BeforeRead = null;
                BeforeCalls++;
                await callback();
            }
            return result;
        }

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (_captureMaterialization && entity is AgentTask task)
                MaterializedStatuses.Add(task.Status);
            return entity;
        }

        // ListTasksByIdsAsync binds "ids". Earlier retire queries do too, so this is the
        // AgentTasks primary-key read (the old dispatcher local was "ownerIds").
        private static bool IsCandidateRead(DbCommand command)
        {
            var sql = command.CommandText;
            if (!sql.Contains("\"AgentTasks\"", StringComparison.Ordinal)
                || !sql.Contains(".\"Id\"", StringComparison.Ordinal))
                return false;
            return command.Parameters.Cast<DbParameter>()
                .Any(p => ParameterStem(p.ParameterName) is "ids" or "ownerIds");
        }

        private static string ParameterStem(string name)
        {
            var core = name.TrimStart('@');
            if (core.StartsWith("__", StringComparison.Ordinal))
                core = core[2..];
            var end = 0;
            while (end < core.Length && char.IsLetter(core[end]))
                end++;
            return core[..end];
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            _captureMaterialization = IsCandidateRead(command);
            if (OnRead is { } callback && _captureMaterialization)
            {
                OnRead = null;
                Calls++;
                await callback();
            }
            return result;
        }
    }

    private sealed class SlotDirectory(FakeSessionRunnerClient client) : ISessionRunnerDirectory
    {
        public bool Offline { get; set; }
        public int OfflineResolves { get; private set; }
        public DesktopRunner? Desktop { get; set; }
        public DesktopRunner? Remote { get; set; }
        public ISessionRunnerClient Local => (ISessionRunnerClient?)Desktop ?? client;
        public ISessionRunnerClient Resolve(string? runnerId)
        {
            if (!Offline)
                return runnerId is null ? Local : (ISessionRunnerClient?)Remote ?? client;
            OfflineResolves++;
            throw new ServiceUnavailableException("Runner is offline.", PhoneHomeProblemTypes.Unavailable);
        }
        public IReadOnlyList<string> KnownRunnerIds => ["server2"];
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
        public IReadOnlyList<SessionRunnerSessionDto> Listed { get; set; } = [];
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(new RunnerInventory.Available(Listed));
        public Guid? StoreId { get; set; }
        public Guid? GetLiveStoreId(string? runnerId) => StoreId;
    }
}
