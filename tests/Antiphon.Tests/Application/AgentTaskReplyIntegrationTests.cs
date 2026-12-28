using Antiphon.Server.Composition;
using Antiphon.Server.Application.Dtos;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Tests.Application;

/// <summary>
/// The reply path: a delegate's finished turn becomes the task's result and a note for its parent.
///
/// The load-bearing behaviour here is the MARKER gate. Correlation matches the
/// <c>[antiphon-task:id]</c> marker carried in the brief, never prompt text — so a human typing in
/// a delegate's terminal can never be mistaken for that task finishing.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public partial class AgentTaskReplyIntegrationTests
{
    // The hold upsert and overdue sweep are database-wide. Keep the clone on the TUnit case
    // so static seed helpers, terminal callbacks and every recreated provider use the same store.
    // Other classes also call the helpers and retain their own explicit or default store.
    private const string CaseKey = nameof(AgentTaskReplyIntegrationTests);
    private static AgentTaskReplyIntegrationTests? CurrentCase =>
        TestContext.Current?.StateBag.Items.GetValueOrDefault(CaseKey) as AgentTaskReplyIntegrationTests;

    private IsolatedTestSchema? _database;
    private readonly TempWorkspace _worktrees = new();
    private static IsolatedTestSchema? ReplyDatabase => CurrentCase?._database;

    private static string ReplyConnection => ReplyDatabase?.ConnectionString ?? TestDbFixture.ConnectionString;

    [Before(Test)]
    public async Task CreateDatabaseAsync()
    {
        _database = await TestDbFixture.CreateIsolatedSchemaAsync();
        TestContext.Current!.StateBag[CaseKey] = this;
    }

    [After(Test)]
    public async Task DropDatabaseAsync()
    {
        _worktrees.Dispose();
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [Test]
    public async Task a_failed_api_error_task_names_session_liveness()
    {
        using var workspace = new TempWorkspace();
        var parent = await SeedSessionAsync(workspace.Path);
        var agent = await SeedAgentAsync(workspace.Path, $"c492-{Guid.NewGuid():N}");
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent, t => t.AgentId = agent);
        using var factory = NewDeliveryFactory();
        var terminal = AttachTerminal(factory, parent);
        await SeedParentHistoryAsync(parent);
        await SeedApiErrorStubTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id),
            errorText: "Please log in", apiErrorClass: "authentication_failed", apiErrorStatus: 401);
        await CreateService(factory).OnTurnEndAsync(session, CancellationToken.None);
        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Failed);
        stored.FailureReason.ShouldNotBeNull().ShouldContain("At settlement that session was live and idle");
        (await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parent))
            .Body.Split('\n')[0].ShouldContain("session=live-idle");
        await Queue(factory).FlushSessionAsync(parent, CancellationToken.None);
        var (note, receipt) = await AssertParentReceivedNoteAsync(parent, task, stored.FailureReason!);
        terminal.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(note.Body);
        receipt.Text.ShouldNotBeNull().ShouldContain("session=live-idle");
    }

    [Test]
    public async Task releasing_a_shared_task_whose_session_is_mid_turn_pools_it_and_warns()
    {
        using var workspace = new TempWorkspace();
        var agent = await SeedAgentAsync(workspace.Path, $"c492-{Guid.NewGuid():N}");
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.AgentId = agent;
            t.Status = AgentTaskStatus.Failed;
        });
        await using var db = CreateContext();
        db.TranscriptEntries.Add(NewEntry(session, 1, TranscriptKinds.UserPrompt, "Still working"));
        await db.SaveChangesAsync();
        using var factory = new TestScopeFactory();
        var logger = new SettlementLogger();
        var service = CreateService(factory, logger: logger);
        // Exercise release directly: a real later prompt now prevents stale-stub failure.
        var release = typeof(AgentTaskReplyService).GetMethod("ReleaseDelegateAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)release.Invoke(service,
            [factory.ServiceProvider, new AgentTaskReplyStore(db), task, DateTime.UtcNow, CancellationToken.None, true])!;
        await db.SaveChangesAsync();
        await using var verify = CreateContext();
        var stored = await verify.Agents.SingleAsync(a => a.Id == agent);
        stored.Status.ShouldBe(AgentStatus.Idle);
        stored.PoolIdleSince.ShouldNotBeNull();
        factory.Stopper.Killed.ShouldBeEmpty();
        logger.Warnings.ShouldContain(e => e.Message.Contains("pooled warm while session"));
    }

    [Test]
    public Task a_transient_stub_with_a_later_prompt_does_not_fail_the_task() =>
        AssertResumedStubAsync(TranscriptKinds.UserPrompt);

    [Test]
    public Task a_transient_stub_with_a_later_queued_prompt_does_not_fail_the_task() =>
        AssertResumedStubAsync(TranscriptKinds.QueuedUserPrompt);

    [Test]
    public Task a_needs_human_stub_with_a_later_prompt_does_not_fail_the_task() =>
        AssertResumedStubAsync(TranscriptKinds.UserPrompt, needsHuman: true);

    [Test]
    public Task the_skip_arm_records_the_death_once_on_the_timeline() =>
        AssertResumedStubAsync(TranscriptKinds.UserPrompt, repeat: true);

    private static async Task AssertResumedStubAsync(string kind, bool needsHuman = false, bool repeat = false)
    {
        using var workspace = new TempWorkspace();
        var parent = await SeedSessionAsync(workspace.Path);
        var agent = await SeedAgentAsync(workspace.Path, $"c492-{Guid.NewGuid():N}");
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent, t => t.AgentId = agent);
        await SeedApiErrorStubTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id),
            errorText: "API error", apiErrorClass: needsHuman ? "authentication_failed" : "server_error",
            apiErrorStatus: needsHuman ? 401 : 500);
        await using (var db = CreateContext())
        {
            db.ApiErrorRecoveries.Add(new ApiErrorRecovery
            {
                Id = Guid.NewGuid(), AgentSessionId = session, StubSequence = 3,
                Classification = needsHuman ? ApiErrorClassification.NeedsHuman : ApiErrorClassification.Transient,
                DetectedAt = DateTime.UtcNow, ResolvedAt = DateTime.UtcNow,
                ResolvedReason = needsHuman ? ApiErrorRecoveryReasons.NeedsHuman : ApiErrorRecoveryReasons.Superseded,
            });
            db.TranscriptEntries.Add(NewEntry(session, 4, kind, "Continue"));
            db.TranscriptEntries.Add(NewEntry(session, 5, TranscriptKinds.AssistantText, "Still implementing."));
            await db.SaveChangesAsync();
        }
        using var factory = new TestScopeFactory();
        var service = CreateService(factory);
        await service.OnTurnEndAsync(session, CancellationToken.None);
        if (repeat)
            await service.OnTurnEndAsync(session, CancellationToken.None);
        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Working);
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Failed)).ShouldBe(0);
        (await verify.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == parent)).ShouldBe(0);
        (await verify.Agents.SingleAsync(a => a.Id == agent)).Status.ShouldBe(AgentStatus.Running);
        factory.Stopper.Killed.ShouldBeEmpty();
        var ev = (await verify.AgentTaskEvents.Where(e => e.AgentTaskId == task.Id
            && e.Type == AgentTaskEventType.ApiErrorDeferred).ToListAsync()).ShouldHaveSingleItem();
        ev.Detail.ShouldContain("resumed at seq 4");
        ev.Detail.ShouldContain("(seq 3)");
    }

    [Test]
    public async Task a_housekeeping_record_after_the_stub_is_not_a_resume()
    {
        using var workspace = new TempWorkspace();
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path);
        await SeedApiErrorStubTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id),
            errorText: "API error", apiErrorClass: "server_error", apiErrorStatus: 500);
        await using (var db = CreateContext())
        {
            db.TranscriptEntries.Add(NewEntry(session, 4, TranscriptKinds.UserPrompt,
                "<command-name>/compact</command-name>"));
            await db.SaveChangesAsync();
        }
        await CreateService().OnTurnEndAsync(session, CancellationToken.None);
        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Working);
        var ev = (await verify.AgentTaskEvents.Where(e => e.AgentTaskId == task.Id
            && e.Type == AgentTaskEventType.ApiErrorDeferred).ToListAsync()).ShouldHaveSingleItem();
        ev.Detail.ShouldContain("resume scheduled");
        ev.Detail.ShouldNotContain("resumed at");
    }

    [Test]
    public async Task the_resumed_turns_marked_report_settles_the_task()
    {
        using var workspace = new TempWorkspace();
        var parent = await SeedSessionAsync(workspace.Path);
        var agent = await SeedAgentAsync(workspace.Path, $"c492-{Guid.NewGuid():N}");
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent, t => t.AgentId = agent);
        await SeedApiErrorStubTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id),
            errorText: "API error", apiErrorClass: "server_error", apiErrorStatus: 500);
        using var factory = NewDeliveryFactory();
        var terminal = AttachTerminal(factory, session);
        terminal.OnSubmitted = submitted => SeedEntryAsync(
            session, TranscriptKinds.UserPrompt, submitted, DateTime.UtcNow);
        var service = CreateService(factory);
        await service.OnTurnEndAsync(session, CancellationToken.None);
        var recoveryDb = factory.ServiceProvider.GetRequiredService<AppDbContext>();
        var recovery = await recoveryDb.ApiErrorRecoveries.SingleAsync(r => r.AgentSessionId == session);
        recovery.NextAttemptAt = DateTime.UtcNow.AddSeconds(-1);
        await recoveryDb.SaveChangesAsync();
        await factory.ServiceProvider.GetRequiredService<ApiErrorRecoveryService>().SweepAsync(CancellationToken.None);
        await Queue(factory).FlushSessionAsync(session, CancellationToken.None);
        await using (var receipt = CreateContext())
        {
            var resume = await receipt.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == session
                && m.Origin == QueuedMessageOrigin.Supervision);
            resume.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
            var prompt = await receipt.TranscriptEntries.SingleAsync(t => t.AgentSessionId == session
                && t.Kind == TranscriptKinds.UserPrompt && t.Sequence > 3);
            prompt.Text.ShouldBe(resume.Body);
        }
        // The actual recovery prompt is now the owning prompt. No hand-seeded marker can mask
        // a producer regression: removing FireOne's prefix must strand this report too (R-5).
        await service.OnTurnEndAsync(session, CancellationToken.None);
        await using (var db = CreateContext())
        {
            var seq = await db.TranscriptEntries.Where(t => t.AgentSessionId == session).MaxAsync(t => t.Sequence);
            var apiCallId = $"msg_{Guid.NewGuid():N}";
            db.TranscriptEntries.Add(NewEntry(session, ++seq, TranscriptKinds.AssistantText, "Continuing the implementation."));
            var final = NewEntry(session, ++seq, TranscriptKinds.AssistantText,
                "Implemented and verified the change.\n" + DelegationReportFormatter.ReportToken(task.Id, "done"));
            final.ApiCallId = apiCallId;
            db.TranscriptEntries.Add(final);
            var end = NewEntry(session, ++seq, TranscriptKinds.TurnEnd, null);
            end.ApiCallId = apiCallId;
            end.StopReason = "end_turn";
            db.TranscriptEntries.Add(end);
            await db.SaveChangesAsync();
        }
        await service.OnTurnEndAsync(session, CancellationToken.None);
        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Succeeded);
        stored.Result.ShouldBe("Implemented and verified the change.");
        stored.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
        (await verify.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == parent)).ShouldBe(1);
        (await verify.Agents.SingleAsync(a => a.Id == agent)).Status.ShouldBe(AgentStatus.Idle);
    }

    [Test]
    public async Task a_second_stub_on_the_resumed_turn_defers_on_its_own_row()
    {
        using var workspace = new TempWorkspace();
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path);
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        await SeedApiErrorStubTurnAsync(session, marker, errorText: "First API error",
            apiErrorClass: "server_error", apiErrorStatus: 500);
        var service = CreateService();
        await service.OnTurnEndAsync(session, CancellationToken.None);
        await using (var db = CreateContext())
        {
            var recovery = await db.ApiErrorRecoveries.SingleAsync(r => r.AgentSessionId == session);
            recovery.ResolvedAt = DateTime.UtcNow;
            recovery.ResolvedReason = ApiErrorRecoveryReasons.Superseded;
            await db.SaveChangesAsync();
        }
        await SeedApiErrorStubTurnAsync(session, marker + " " + new ApiErrorRecoverySettings().TransientPrompt,
            errorText: "Second API error", apiErrorClass: "server_error", apiErrorStatus: 500);
        await service.OnTurnEndAsync(session, CancellationToken.None);
        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Working);
        (await verify.ApiErrorRecoveries.CountAsync(r => r.AgentSessionId == session && r.StubSequence == 6)).ShouldBe(1);
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Failed)).ShouldBe(0);
        (await verify.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == task.Id
            && e.Type == AgentTaskEventType.ApiErrorDeferred && e.Detail.Contains("(seq 6)")))
            .Detail.ShouldContain("resume scheduled");
    }

    [Test]
    public async Task an_unmarked_resumed_turn_is_still_uncorrelated()
    {
        using var workspace = new TempWorkspace();
        var agent = await SeedAgentAsync(workspace.Path, $"c492-{Guid.NewGuid():N}");
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, configure: t => t.AgentId = agent);
        await SeedApiErrorStubTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id),
            errorText: "API error", apiErrorClass: "server_error", apiErrorStatus: 500);
        var service = CreateService();
        await service.OnTurnEndAsync(session, CancellationToken.None);
        await SeedCodexTurnAsync(session, new ApiErrorRecoverySettings().TransientPrompt,
            "Continuing.", "Finished.\n" + DelegationReportFormatter.ReportToken(task.Id, "done"));
        await service.OnTurnEndAsync(session, CancellationToken.None);
        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Working);
        (await verify.AgentIncidents.CountAsync(i => i.SessionId == session
            && i.Kind == AgentIncidentKind.DelegateReportUncorrelated)).ShouldBe(1);
    }

    // ---- CARD-0417 V-5: the parent's note is only reported when the PARENT actually receives it ----
    //
    // Review f42b6b25 rejected a V-5 that stopped at the SessionQueuedMessages row. A row is an
    // INTENT to deliver: the note still has to survive the queue's claim, the typing, the submit
    // and CARD-0055's transcript-confirm gate before the parent has it, and every one of those can
    // fail on its own. These tests therefore run the real SessionMessageQueueService against a
    // registered terminal whose submitted bodies become UserPrompt records — the same ground truth
    // the JSONL tailer persists in production — and judge delivery where it lands: a matching,
    // complete UserPrompt in the PARENT's transcript, correlated back to the task that produced it.

    /// <summary>
    /// CARD-0417 V-5. A Phone-style parent must still receive its delegate's report WHOLE — the
    /// worker table, the caveat and the stage handoff are for the parent, whose audience is not the
    /// channel Phone trims for — and must receive it in the transcript, not merely in the queue.
    /// </summary>
    [Test]
    [Arguments(AgentReplyStyle.Normal)]
    [Arguments(AgentReplyStyle.Phone)]
    public async Task Phone_parent_preserves_worker_table_and_stage_handoff(AgentReplyStyle style)
    {
        using var workspace = new TempWorkspace();
        var factory = NewDeliveryFactory();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var terminal = AttachTerminal(factory, parentSessionId);
        await SeedParentHistoryAsync(parentSessionId);
        var parentId = await SeedAgentAsync(workspace.Path, $"phone-parent-{Guid.NewGuid():N}", poolDelegate: false);
        var workerId = await SeedAgentAsync(workspace.Path, $"phone-worker-{Guid.NewGuid():N}");
        await using (var db = CreateContext())
        {
            await db.Agents.Where(a => a.Id == parentId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.PersistentSessionId, parentSessionId.ToString())
                .SetProperty(a => a.ReplyStyle, style));
            if (style == AgentReplyStyle.Phone)
            {
                await db.Agents.Where(a => a.Id == workerId)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.ReplyStyle, AgentReplyStyle.Phone));
            }
        }
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t =>
        {
            t.Role = AgentTaskRole.Code;
            t.AgentId = workerId;
        });
        var report = """
            Phone support implemented; live acceptance remains pending.

            dotnet run --project tests/Antiphon.Tests --property:OutputPath=bin-card0417/

            | Check | Passed | Failed |
            | --- | --- | --- |
            | V-1 | 6 | 0 |
            | R-1 | 1 | 0 |
            | PC-1 | 1 | 0 |

            Caveat: real channel replies still need a reviewer before any fleet rollout can proceed safely.

            --- next stage ---
            next: review
            handoff: verify all evidence before accepting channel rollout
            artifact: docs/superpowers/plans/2026-09-07-card-0417-channel-reply-conciseness-plan.md
            """.ReplaceLineEndings("\n");
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using (var verify = CreateContext())
        {
            var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
            settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
            settled.Result.ShouldBe(report);
            settled.NextStage.ShouldBe(PipelineHandoffKind.Review);
            settled.NextHandoff.ShouldBe("verify all evidence before accepting channel rollout");
            PipelineHandoff.TryParse(settled.Result).ArtifactPath.ShouldBe(
                "docs/superpowers/plans/2026-09-07-card-0417-channel-reply-conciseness-plan.md");

            // The recipient is already eligible — idle, live, nothing queued ahead of it — and the
            // note STILL waits for the flush machinery (CARD-0312 S2: a settle must not spend its
            // own thread on a delivery's verification budget). Eligible is not the same as sent,
            // which is exactly why asserting this row is not asserting a delivery.
            var enqueued = await verify.SessionQueuedMessages.SingleAsync(
                m => m.AgentSessionId == parentSessionId && m.Origin == QueuedMessageOrigin.Delegation);
            enqueued.Status.ShouldBe(QueuedMessageStatus.Pending);
            enqueued.DeliveryAttempts.ShouldBe(0);
            enqueued.Body.ShouldContain("next=review");
            enqueued.Body.ShouldContain(report);
            terminal.Inputs.ShouldBeEmpty("settling a delegate must not type into the parent's terminal");
        }

        await Queue(factory).FlushSessionAsync(parentSessionId, CancellationToken.None);

        var (note, prompt) = await AssertParentReceivedNoteAsync(parentSessionId, task, report);
        terminal.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(note.Body);
        var delivered = prompt.Text.ShouldNotBeNull();
        delivered.ShouldContain("| V-1 | 6 | 0 |",
            customMessage: "Phone must not trim the worker table out of a parent note");
        delivered.ShouldContain("Caveat: real channel replies still need a reviewer");
        delivered.ShouldContain("next: review");
        delivered.ShouldContain(
            "artifact: docs/superpowers/plans/2026-09-07-card-0417-channel-reply-conciseness-plan.md");

        await using var styles = CreateContext();
        (await styles.Agents.SingleAsync(a => a.Id == parentId)).ReplyStyle.ShouldBe(style);
        (await styles.Agents.SingleAsync(a => a.Id == workerId)).ReplyStyle.ShouldBe(
            style == AgentReplyStyle.Phone ? AgentReplyStyle.Phone : AgentReplyStyle.Normal);
    }

    /// <summary>
    /// CARD-0417 V-5, busy recipient. A parent mid-turn must not be cut into — and must not lose the
    /// note either. The turn-end flush is the handoff between the two: held while working, typed on
    /// the boundary, and typed exactly once.
    /// </summary>
    [Test]
    [Arguments(AgentReplyStyle.Normal)]
    [Arguments(AgentReplyStyle.Phone)]
    public async Task Phone_note_waits_for_a_busy_parent_and_lands_on_its_turn_end(AgentReplyStyle style)
    {
        using var workspace = new TempWorkspace();
        var factory = NewDeliveryFactory();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var terminal = AttachTerminal(factory, parentSessionId);
        await SeedParentHistoryAsync(parentSessionId);
        var parentId = await SeedAgentAsync(workspace.Path, $"busy-parent-{Guid.NewGuid():N}", poolDelegate: false);
        await using (var db = CreateContext())
        {
            await db.Agents.Where(a => a.Id == parentId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.PersistentSessionId, parentSessionId.ToString())
                .SetProperty(a => a.ReplyStyle, style));
        }
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t => t.Role = AgentTaskRole.Code);
        const string report = "Slice done. 12 passed, 0 failed.\n\n--- next stage ---\nnext: review\nhandoff: check the queue path\nartifact: docs/testing-and-build.md";

        // Assistant text with no turn-end after it is what "working" means to the queue.
        await SeedEntryAsync(parentSessionId, TranscriptKinds.AssistantText, "mid-turn on something else", DateTime.UtcNow);
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);
        await Queue(factory).FlushSessionAsync(parentSessionId, CancellationToken.None);

        terminal.Inputs.ShouldBeEmpty("a working parent is not interrupted by a completion note");
        await using (var held = CreateContext())
        {
            var waiting = await held.SessionQueuedMessages.AsNoTracking().SingleAsync(
                m => m.AgentSessionId == parentSessionId && m.Origin == QueuedMessageOrigin.Delegation);
            waiting.Status.ShouldBe(QueuedMessageStatus.Pending);
            waiting.DeliveryAttempts.ShouldBe(0, "a held note has not been typed, so it has not been attempted");
            (await held.TranscriptEntries.CountAsync(t =>
                t.AgentSessionId == parentSessionId && t.Kind == TranscriptKinds.UserPrompt
                && t.Text != null && t.Text.Contains(report))).ShouldBe(0);
        }

        await SeedEntryAsync(parentSessionId, TranscriptKinds.TurnEnd, null, DateTime.UtcNow);
        await Queue(factory).OnTurnEndAsync(parentSessionId, CancellationToken.None);

        var (note, _) = await AssertParentReceivedNoteAsync(parentSessionId, task, report);
        note.DeliveryAttempts.ShouldBe(1, "the boundary delivers it once, not once per flush that ran");
        terminal.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(note.Body);
    }

    /// <summary>
    /// CARD-0417 V-5, failure and recovery. A transport that dies before the terminal accepts the
    /// write must leave the note recoverable and still identifiable — and the redelivery must land
    /// exactly one prompt in the parent, not a second copy of a report a human is reading.
    /// </summary>
    [Test]
    public async Task Phone_note_survives_a_failed_delivery_and_is_redelivered_exactly_once()
    {
        using var workspace = new TempWorkspace();
        var factory = NewDeliveryFactory();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var terminal = AttachTerminal(factory, parentSessionId);
        await SeedParentHistoryAsync(parentSessionId);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t => t.Role = AgentTaskRole.Code);
        const string report = "Recovery slice done. 4 passed, 0 failed.\n\n--- next stage ---\nnext: review\nhandoff: confirm the redelivery\nartifact: docs/testing-and-build.md";

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        // The runner 503s before a byte reaches the pty — the shape CARD-0186 S3 measured.
        terminal.ThrowOnSend = new InvalidOperationException("runner unreachable");
        await Queue(factory).FlushSessionAsync(parentSessionId, CancellationToken.None);

        Guid noteId;
        long baseline;
        await using (var failed = CreateContext())
        {
            var reverted = await failed.SessionQueuedMessages.AsNoTracking().SingleAsync(
                m => m.AgentSessionId == parentSessionId && m.Origin == QueuedMessageOrigin.Delegation);
            reverted.Status.ShouldBe(QueuedMessageStatus.Pending, "a note the terminal never saw goes back in the queue");
            reverted.DeliveryAttempts.ShouldBe(1, "the attempt happened and is charged; that is what stops an endless retry");
            reverted.SentAt.ShouldBeNull();
            reverted.SourceTaskId.ShouldBe(task.Id, "a failed attempt must not cost the note its identity");
            reverted.ContentDigest.ShouldBe(DelegationNoteDigest.Compute(report));
            reverted.ConversationKey.ShouldBe($"task:{task.RootTaskId:N}");
            reverted.LastDeliveryBaselineSequence.ShouldNotBeNull(
                "the retry reads this floor before it retypes — it is the anti-duplicate keystone");
            noteId = reverted.Id;
            baseline = reverted.LastDeliveryBaselineSequence!.Value;
            (await failed.TranscriptEntries.CountAsync(t =>
                t.AgentSessionId == parentSessionId && t.Kind == TranscriptKinds.UserPrompt
                && t.Text != null && t.Text.Contains(report))).ShouldBe(
                0, "the write never reached the terminal, so nothing can be in the transcript");
        }

        terminal.ThrowOnSend = null;
        await Queue(factory).FlushSessionAsync(parentSessionId, CancellationToken.None);

        var (note, prompt) = await AssertParentReceivedNoteAsync(parentSessionId, task, report);
        note.Id.ShouldBe(noteId, "the SAME row is redelivered — a second row would be a second note");
        note.DeliveryAttempts.ShouldBe(2);
        prompt.Sequence.ShouldBeGreaterThan(baseline);
        terminal.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(note.Body);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Grok_rules_refresh_with_task_marker_neither_settles_nor_nudges(bool late)
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        var id = Guid.NewGuid();
        var prompt = GrokRulesRefreshService.Header(id) + "\n" + DelegationReportFormatter.TaskMarker(task.Id);
        await using var db = CreateContext();
        db.SessionQueuedMessages.Add(new SessionQueuedMessage { Id = id, AgentSessionId = sessionId,
            Sequence = 1, Origin = QueuedMessageOrigin.System, Status = QueuedMessageStatus.Sent,
            CreatedAt = DateTime.UtcNow, SentAt = DateTime.UtcNow, DeliveryAttempts = 1,
            RulesRefreshKey = "launch:" + Guid.NewGuid().ToString("N"), Body = prompt });
        await db.SaveChangesAsync();
        var response = "ANTIPHON_RULES_ACK marker-like rules prose\n[antiphon-report:" + DelegationReportFormatter.Short(task.Id) + " done]";
        await SeedTurnAsync(sessionId, prompt, late ? null : response, closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);
        if (late)
        {
            var seq = await db.TranscriptEntries.Where(e => e.AgentSessionId == sessionId).MaxAsync(e => e.Sequence);
            db.TranscriptEntries.Add(NewEntry(sessionId, seq + 1, TranscriptKinds.AssistantText, response));
            await db.SaveChangesAsync();
            await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);
        }
        var unchanged = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        unchanged.Status.ShouldBe(AgentTaskStatus.Dispatched);
        unchanged.Result.ShouldBeNull();
        (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == sessionId)).ShouldBe(1, "no report nudge for internal refresh");
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "genuine task report");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Succeeded);
    }

    [Test]
    public async Task a_marked_turn_settles_the_task_and_stores_the_report_verbatim()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        const string report = "Added Fizz(int) in Numbers.cs (+11 lines). 142 passed, 0 failed.";

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.", report);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(report, "the report is the deliverable — it is stored untouched");
        settled.CompletedAt.ShouldNotBeNull();
    }

    [Test]
    public async Task an_unmarked_turn_leaves_the_task_running()
    {
        // A human typed in the delegate's terminal. Without the marker gate this would end the task
        // with the wrong text and send that to the caller as the result.
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(sessionId, "what files are in this directory?", "Here's the listing: ...");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Dispatched, "a human's turn is not the delegate's report");
        stored.Result.ShouldBeNull();
    }

    [Test]
    public async Task another_tasks_marker_does_not_settle_this_task()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(Guid.NewGuid()) + "\n\nA different task entirely.",
            "Did the other thing.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
    }

    // ---- CARD-0159: a cancelled boundary is never a report; a report closes with a verdict line ----

    [Test]
    public async Task a_cancelled_turn_end_does_not_settle_the_task_and_says_so()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        const string narration =
            "I'll read the full brief first, then follow its instructions exactly.";

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            narration, stopReason: TranscriptKinds.StopReasons.Cancelled, closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Dispatched, "a cancelled boundary is idle, not a report");
        stored.Result.ShouldBeNull();

        var warning = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning);
        warning.Detail.ShouldContain("Turn interrupted (cancelled)");
        warning.Detail.ShouldContain("not a report");
        warning.Detail.ShouldContain("stays Working");
    }

    [Test]
    public async Task a_prior_internal_continue_does_not_make_a_cancelled_turn_a_report()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        await SeedPriorInternalContinueAsync(task.Id, sessionId);

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            "Continuing the local repair.", stopReason: TranscriptKinds.StopReasons.Cancelled,
            closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Dispatched);
        stored.Result.ShouldBeNull();
        stored.CompletedAt.ShouldBeNull();
        (await verify.AgentTaskDecisionQuestions.CountAsync(q => q.AgentTaskId == task.Id)).ShouldBe(1);
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id
            && e.Type == AgentTaskEventType.Completed)).ShouldBe(0);
    }

    [Test]
    public async Task the_interrupted_warning_is_written_once_per_boundary()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        var service = CreateService();

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            "narration", stopReason: TranscriptKinds.StopReasons.Cancelled, closingVerdict: false);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTaskEvents.CountAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning))
            .ShouldBe(1);
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .Status.ShouldBe(AgentTaskStatus.Dispatched);
    }

    [Test]
    public async Task the_next_end_turn_after_a_cancel_settles_normally()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        var service = CreateService();
        var marker = DelegationReportFormatter.TaskMarker(task.Id);

        await SeedTurnAsync(
            sessionId, marker, "I'll start by reading the spec.",
            stopReason: TranscriptKinds.StopReasons.Cancelled, closingVerdict: false);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        const string report = "Added Fizz(int) in Numbers.cs. 142 passed, 0 failed.";
        await SeedTurnAsync(sessionId, marker, report);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(report);
        settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
    }

    [Test]
    public async Task an_end_turn_without_the_closing_line_is_nudged_once_not_settled()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        const string narration = "Proceeding with S1 and S2: applying the config changes.";

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), narration, closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Dispatched, "unmarked narration is not a report");
        stored.Result.ShouldBeNull();
        stored.ReportNudgedAt.ShouldNotBeNull();

        var queued = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == sessionId);
        queued.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
        queued.Body.ShouldContain(DelegationReportFormatter.TaskMarker(task.Id));
        queued.Body.ShouldContain(DelegationReportFormatter.ReportToken(task.Id, "done"));
        queued.Body.ShouldContain("Your turn ended without the closing report line");

        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning
                && e.Detail.Contains("closing report line")))
            .ShouldBeTrue();
    }

    [Test]
    public async Task a_prior_internal_continue_does_not_turn_unmarked_narration_into_completion()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        await SeedPriorInternalContinueAsync(task.Id, sessionId);

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            "The local repair is under way.", closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Dispatched);
        stored.Result.ShouldBeNull();
        stored.ReportNudgedAt.ShouldNotBeNull();
        (await verify.AgentTaskDecisionQuestions.CountAsync(q => q.AgentTaskId == task.Id)).ShouldBe(1);
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id
            && e.Type == AgentTaskEventType.Completed)).ShouldBe(0);
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode, false)]
    [Arguments(AgentKind.ClaudeCode, true)]
    [Arguments(AgentKind.Codex, false)]
    [Arguments(AgentKind.Codex, true)]
    [Arguments(AgentKind.Grok, false)]
    [Arguments(AgentKind.Grok, true)]
    public async Task a_narrow_policy_does_not_infer_design_approval_from_report_prose(
        AgentKind provider, bool hasPolicy)
    {
        using var workspace = new TempWorkspace();
        var policy = InternalDecisionPolicy.Normalize(InternalDecisionFixtures.Sample(
                categories: [InternalDecisionCategory.BuildTestHarness], paths: ["tests/helper.cs"]),
            AgentTaskRole.Docs, WorkspaceMode.Shared,
            InternalDecisionFixtures.ManualGrantor(), InternalDecisionFixtures.GrantedAt)!;
        var policyJson = InternalDecisionPolicy.Serialize(policy);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.StandingAuthority = "Start the remaining epics one after another.";
            t.AutoContinueOnWait = false;
            if (hasPolicy)
            {
                t.InternalDecisionPolicyJson = policyJson;
                t.InternalDecisionPolicyHash = InternalDecisionPolicy.Hash(policyJson);
            }
        });
        await using (var setup = CreateContext())
        {
            (await setup.AgentSessions.SingleAsync(s => s.Id == sessionId)).AgentKind = provider;
            await setup.SaveChangesAsync();
        }
        const string approval = "Please approve this internal design and I'll begin the recorded TDD cycles. Yes (Recommended).";
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), approval,
            closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Dispatched);
        stored.Result.ShouldBeNull();
        stored.ReportNudgedAt.ShouldNotBeNull();
        stored.AutoContinuedAt.ShouldBeNull();
        (await verify.AgentTaskDecisionQuestions.CountAsync(q => q.AgentTaskId == task.Id)).ShouldBe(0);
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id
            && e.Type == AgentTaskEventType.Replied)).ShouldBe(0);

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            "Please approve this internal design? Yes (Recommended).\n"
            + DelegationReportFormatter.ReportToken(task.Id, "blocked"), closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);
        await using var blockedDb = CreateContext();
        var blocked = await blockedDb.AgentTasks.SingleAsync(t => t.Id == task.Id);
        blocked.Status.ShouldBe(AgentTaskStatus.Blocked);
        blocked.AutoContinuedAt.ShouldBeNull();
        (await blockedDb.AgentTaskDecisionQuestions.CountAsync(q => q.AgentTaskId == task.Id)).ShouldBe(0);
    }

    private static async Task SeedPriorInternalContinueAsync(Guid taskId, Guid sessionId)
    {
        await using var db = CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        db.AgentTaskDecisionQuestions.Add(new AgentTaskDecisionQuestion
        {
            Id = Guid.NewGuid(), AgentTaskId = taskId, Attempt = task.Attempt,
            AgentSessionId = sessionId, RequestId = Guid.NewGuid(),
            CanonicalPayloadJson = "{}", PayloadHash = new string('a', 64),
            GrantId = "repair", Disposition = InternalDecisionDisposition.Continue,
            Reason = "dispatch_grant", Answer = "Proceed with repair.", CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task the_first_unmarked_end_notifies_the_parent_as_well_as_nudging_the_child()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId);
        const string narration = "Please approve this design and I'll begin the recorded TDD cycles.";
        var shortId = DelegationReportFormatter.Short(task.Id);

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), narration, closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Dispatched);
        stored.ReportNudgedAt.ShouldNotBeNull();

        var childNudge = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == sessionId);
        childNudge.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
        childNudge.Body.ShouldContain("Your turn ended without the closing report line");

        var parentNote = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId);
        parentNote.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
        parentNote.SourceTaskId.ShouldBe(task.Id);
        parentNote.ConversationKey.ShouldBe($"task-wait:{task.Id:N}");
        parentNote.ConversationKey.ShouldNotBe($"task:{task.RootTaskId:N}");
        parentNote.Body.ShouldContain($"[task {shortId} waiting]");
        parentNote.Body.ShouldNotContain($"[task {shortId} done]");
        parentNote.Status.ShouldBe(QueuedMessageStatus.Pending);
        parentNote.Body.ShouldNotContain("authority on file");
    }

    [Test]
    public async Task the_waiting_note_names_authority_only_when_it_is_set()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t =>
            t.StandingAuthority = "start the remaining Coesite downloader epics one after another");
        const string narration = "Please approve this design and I'll begin the recorded TDD cycles.";
        var shortId = DelegationReportFormatter.Short(task.Id);

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), narration, closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var parentNote = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId);
        parentNote.Body.ShouldContain($"[task {shortId} waiting]");
        parentNote.Body.ShouldContain($"authority on file — `continue {shortId}`");
    }

    [Test]
    public async Task block_unmarked_waiting_then_answer_resumes_the_same_session()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId);
        const string narration = "Please approve this design and I'll begin the recorded TDD cycles.";

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), narration, closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);
        await using (var db = CreateContext())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
            row.ReportNudgedAt = DateTime.UtcNow.AddMinutes(-6);
            await db.SaveChangesAsync();
        }

        await CreateService().BlockUnmarkedWaitingAsync(sessionId, CancellationToken.None);

        await using (var blockedDb = CreateContext())
        {
            var blocked = await blockedDb.AgentTasks.SingleAsync(t => t.Id == task.Id);
            blocked.Status.ShouldBe(AgentTaskStatus.Blocked);
            blocked.ReportEvidence.ShouldBe(AgentTaskReportEvidence.UnmarkedWaiting);
            blocked.Result.ShouldBe(narration);
            blocked.AgentSessionId.ShouldBe(sessionId);
            (await blockedDb.AgentSessions.SingleAsync(s => s.Id == sessionId))
                .Status.ShouldBe(SessionStatus.Running);
        }

        await CreateService().AnswerAsync(task.Id, "continue", CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .Status.ShouldBe(AgentTaskStatus.Working);
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        var reply = (await verify.SessionQueuedMessages
                .Where(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending)
                .ToListAsync())
            .Single(m => m.Body.Contains(marker) && m.Body.Contains("\n\ncontinue"));
    }

    /// <summary>
    /// CARD-1486 S1 (G-4): the Block canceled the never-typed ask, so the reopened turn gets one
    /// fresh ask instead of waiting forever on a row that can never be typed, and a second
    /// unmarked turn after that ask settles with its own body.
    /// </summary>
    [Test]
    public async Task unmarked_waiting_answer_then_unmarked_turns_settle_with_the_new_report()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId);
        var marker = DelegationReportFormatter.TaskMarker(task.Id);

        await SeedTurnAsync(sessionId, marker, "Please approve this design first.", closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);
        Guid firstAsk;
        await using (var db = CreateContext())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
            firstAsk = row.ReportNudgeMessageId.ShouldNotBeNull("fixture: the first ask is recorded");
            row.ReportNudgedAt = DateTime.UtcNow.AddMinutes(-6);
            await db.SaveChangesAsync();
        }
        await CreateService().BlockUnmarkedWaitingAsync(sessionId, CancellationToken.None);
        await using (var db = CreateContext())
        {
            (await db.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Blocked, "fixture");
            var canceled = await db.SessionQueuedMessages.SingleAsync(m => m.Id == firstAsk);
            canceled.Status.ShouldBe(QueuedMessageStatus.Canceled, "fixture: the Block cancels the never-typed ask");
            canceled.SentAt.ShouldBeNull("fixture");
        }

        await CreateService().AnswerAsync(task.Id, "continue", CancellationToken.None);
        await using (var db = CreateContext())
        {
            var answer = await db.SessionQueuedMessages.SingleAsync(
                m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending);
            await SeedTurnAsync(sessionId, answer.Body, "Acknowledged, continuing.", closingVerdict: false);
        }
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using (var db = CreateContext())
        {
            var asked = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
            asked.Status.ShouldBe(AgentTaskStatus.Working, "one unmarked turn after the Answer only asks");
            var secondAsk = asked.ReportNudgeMessageId.ShouldNotBeNull("the reopened turn records its own ask");
            secondAsk.ShouldNotBe(firstAsk, "the canceled, never-typed ask is not the reopened turn's ask");
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == secondAsk);
            row.Status.ShouldBe(QueuedMessageStatus.Pending);
            row.Body.ShouldContain("Your turn ended without the closing report line");
        }

        await MarkNudgeDeliveredAsync(task.Id, DateTime.UtcNow.AddSeconds(-1));
        const string report = "Design approved and implemented; no closing line though.";
        await SeedTurnAsync(sessionId, marker, report, closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.UnmarkedAfterNudge);
        settled.Result.ShouldBe(report, "the second unmarked turn is the new report");
    }

    [Test]
    public async Task the_nudged_delegates_marked_reply_settles_with_marked_evidence()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        var service = CreateService();
        var marker = DelegationReportFormatter.TaskMarker(task.Id);

        await SeedTurnAsync(sessionId, marker, "I'll start.", closingVerdict: false);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        const string report = "Shipped Fizz. 142 passed, 0 failed.";
        await SeedTurnAsync(
            sessionId, marker,
            report + "\n" + DelegationReportFormatter.ReportToken(task.Id, "done"),
            closingVerdict: false);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(report);
        settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
    }

    [Test]
    public async Task a_second_unmarked_end_turn_settles_as_unmarked_after_nudge()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        var service = CreateService();
        var marker = DelegationReportFormatter.TaskMarker(task.Id);

        await SeedTurnAsync(sessionId, marker, "I'll start.", closingVerdict: false);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await MarkNudgeDeliveredAsync(task.Id, DateTime.UtcNow.AddSeconds(-1));

        const string report = "I think this is done, no closing line though.";
        await SeedTurnAsync(sessionId, marker, report, closingVerdict: false);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(report);
        settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.UnmarkedAfterNudge);

        var completed = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Completed);
        completed.Detail.ShouldContain("no closing line; settled after one nudge");
    }

    [Test]
    [Arguments(AgentTaskRole.Check)]
    [Arguments(AgentTaskRole.Distill)]
    [Arguments(AgentTaskRole.Diagnose)]
    public async Task a_specialist_role_task_is_never_nudged(AgentTaskRole role)
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.Role = role);

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            "LOOKS FINE — last tool 2m ago.", closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Exempt);
        settled.ReportNudgedAt.ShouldBeNull();
        (await verify.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == sessionId))
            .ShouldBe(0);
    }

    [Test]
    [Arguments(AgentTaskRole.Check)]
    [Arguments(AgentTaskRole.Distill)]
    [Arguments(AgentTaskRole.Diagnose)]
    public async Task a_specialist_role_looks_stuck_blocked_token_settles_succeeded_exempt(AgentTaskRole role)
    {
        // CARD-0302 S1 / CARD-0352: LOOKS STUCK is the reading; the generic `blocked` token must
        // not Block the specialist row. Role is the gate — this does not parse LOOKS STUCK as English.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"check-s1-{Guid.NewGuid():N}"[..24],
            poolDelegate: false);
        await using (var db = CreateContext())
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
            agent.AlwaysOn = true;
            agent.Status = AgentStatus.Running;
            await db.SaveChangesAsync();
        }

        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.Role = role;
            t.ReplyTo = AgentTaskReplyTo.None;
            t.AgentId = agentId;
        });
        await BindAgentSessionAsync(agentId, sessionId);

        const string reading = "LOOKS STUCK — session idle 28m.";
        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            reading + "\n" + DelegationReportFormatter.ReportToken(task.Id, "blocked"),
            closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Exempt);
        settled.Result.ShouldBe(reading);
        settled.AgentSessionId.ShouldBe(sessionId);

        var events = await verify.AgentTaskEvents
            .Where(e => e.AgentTaskId == task.Id)
            .Select(e => e.Type)
            .ToListAsync();
        events.ShouldContain(AgentTaskEventType.Completed);
        events.ShouldNotContain(AgentTaskEventType.Blocked);

        (await verify.Agents.SingleAsync(a => a.Id == agentId)).ShouldNotBeNull();
        (await verify.AgentSessions.SingleAsync(s => s.Id == sessionId))
            .Status.ShouldBe(SessionStatus.Running);
        (await verify.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == sessionId))
            .ShouldBe(0);
    }

    [Test]
    [Arguments(AgentTaskRole.Check)]
    [Arguments(AgentTaskRole.Distill)]
    [Arguments(AgentTaskRole.Diagnose)]
    public async Task a_specialist_role_trailing_question_settles_succeeded_exempt(AgentTaskRole role)
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t =>
            {
                t.Role = role;
                t.ReplyTo = AgentTaskReplyTo.None;
            });

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            "AMBIGUOUS — the bundle does not say whether the delegate is waiting?",
            closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Exempt);
    }

    [Test]
    [Arguments(AgentTaskRole.Check)]
    [Arguments(AgentTaskRole.Distill)]
    [Arguments(AgentTaskRole.Diagnose)]
    public async Task a_specialist_role_failed_token_still_fails_the_task(AgentTaskRole role)
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.Role = role);
        const string report = "Could not produce a reading: the digest was empty.";

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            report + "\n" + DelegationReportFormatter.ReportToken(task.Id, "failed"),
            closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Failed);
        settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
        settled.FailureReason.ShouldBe("Could not produce a reading: the digest was empty.");
        settled.Result.ShouldBe(report);
    }

    [Test]
    public async Task a_non_check_blocked_token_still_blocks_marked()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        const string report = "Need a decision on the retry bound.";

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            report + "\n" + DelegationReportFormatter.ReportToken(task.Id, "blocked"),
            closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Blocked);
        settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
        settled.Result.ShouldBe(report);
    }

    [Test]
    public async Task continue_replays_standing_authority_on_a_question_block()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        const string authority = "start the remaining Coesite downloader epics one after another";
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t =>
            t.StandingAuthority = authority);
        const string report = "Added Fizz(int).\n\nBuzz throws on negatives — should Fizz match that?";

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        var summary = await CreateService().ContinueWithAuthorityAsync(
            task.Id, AnswerOrigin.Cli, CancellationToken.None);

        summary.Status.ShouldBe(AgentTaskStatus.Working);
        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Working);
        var queued = (await verify.SessionQueuedMessages
                .Where(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending)
                .ToListAsync())
            .Single(m => m.Body.Contains(DelegationReportFormatter.TaskMarker(task.Id))
                && m.Body.Contains(authority));
        // CARD-1465: the raw literal carries the checkout's line ending (CRLF under autocrlf); the body is LF-normalised.
        queued.Body.ShouldContain(BlockedNote.ContinueMessage(authority).ReplaceLineEndings("\n"));
        var replied = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Replied);
        replied.Detail.ShouldStartWith("continued with standing authority — ");
        replied.Detail.ShouldContain("Answered via Cli");

        var parentNote = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId && m.SourceTaskId == task.Id
                && m.ConversationKey == $"task:{task.RootTaskId:N}");
        parentNote.Body.ShouldContain("reason: question-line");
        parentNote.Body.ShouldContain("asks: Buzz throws on negatives — should Fizz match that?");
        parentNote.Body.ShouldContain($"authority: \"{authority}\"");
        parentNote.Body.ShouldContain($"scripts/antiphon delegate continue {DelegationReportFormatter.Short(task.Id)}");
    }

    [Test]
    public async Task continue_refuses_a_task_that_is_not_blocked()
    {
        using var workspace = new TempWorkspace();
        var (task, _) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
            t.StandingAuthority = "go ahead");

        var refused = await Should.ThrowAsync<ConflictException>(() =>
            CreateService().ContinueWithAuthorityAsync(task.Id, AnswerOrigin.Web, CancellationToken.None));
        refused.Code.ShouldBe("not_blocked");
    }

    [Test]
    public async Task continue_refuses_a_merge_conflict()
    {
        using var workspace = new TempWorkspace();
        var (task, _) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.StandingAuthority = "go ahead";
            t.Status = AgentTaskStatus.Blocked;
            t.FailureReason = "Rebase onto master conflicted in 2 file(s).";
        });
        await using (var db = CreateContext())
        {
            db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = task.Id,
                Type = AgentTaskEventType.Conflicted,
                Detail = "Conflicts: a.cs, b.cs",
                At = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var refused = await Should.ThrowAsync<ConflictException>(() =>
            CreateService().ContinueWithAuthorityAsync(task.Id, AnswerOrigin.Web, CancellationToken.None));
        refused.Code.ShouldBe("not_a_question");
    }

    [Test]
    public async Task continue_refuses_when_there_is_no_authority()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            "Added Fizz(int).\n\nBuzz throws on negatives — should Fizz match that?");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        var refused = await Should.ThrowAsync<ConflictException>(() =>
            CreateService().ContinueWithAuthorityAsync(task.Id, AnswerOrigin.Web, CancellationToken.None));
        refused.Code.ShouldBe("no_authority");
        refused.Message.ShouldContain("Answer it with reply instead.");
    }

    [Test]
    public async Task unmarked_waiting_parent_note_carries_the_structured_blocked_lines()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        const string authority = "start the remaining Coesite downloader epics one after another";
        const string narration = "Please approve this design and I'll begin the recorded TDD cycles.";
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t =>
            t.StandingAuthority = authority);

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), narration, closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);
        await using (var db = CreateContext())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
            row.ReportNudgedAt = DateTime.UtcNow.AddMinutes(-6);
            await db.SaveChangesAsync();
        }

        await CreateService().BlockUnmarkedWaitingAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var shortId = DelegationReportFormatter.Short(task.Id);
        var parentNote = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId
                && m.ConversationKey == $"task:{task.RootTaskId:N}");
        parentNote.Body.ShouldContain($"[task {shortId} blocked]");
        parentNote.Body.ShouldContain("reason: waiting-unmarked");
        parentNote.Body.ShouldContain($"asks: {narration}");
        parentNote.Body.ShouldContain($"authority: \"{authority}\"");
        parentNote.Body.ShouldContain($"scripts/antiphon delegate continue {shortId}");
    }

    [Test]
    public async Task a_marked_blocked_parent_note_uses_reason_marked_blocked()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId);
        const string report = "Need a decision on the retry bound.";

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            report + "\n" + DelegationReportFormatter.ReportToken(task.Id, "blocked"),
            closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var parentNote = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId && m.SourceTaskId == task.Id);
        parentNote.Body.ShouldContain("reason: marked-blocked");
        parentNote.Body.ShouldContain($"asks: {report}");
        parentNote.Body.ShouldContain("authority: none given at dispatch");
        parentNote.Body.ShouldContain("next: reply ");
        parentNote.Body.ShouldNotContain("delegate continue");
    }

    [Test]
    public async Task a_failed_verdict_fails_the_task_with_the_first_line_as_reason()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        const string report = "Could not apply S1: the helper is missing.\nSee AgentTaskReplyService.cs.";

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            report + "\n" + DelegationReportFormatter.ReportToken(task.Id, "failed"),
            closingVerdict: false);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Failed);
        settled.FailureReason.ShouldBe("Could not apply S1: the helper is missing.");
        settled.Result.ShouldBe(report);
        settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
    }

    [Test]
    public async Task the_completion_header_carries_report_marked()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId);
        const string report = "Shipped.";

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var note = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId);
        note.Body.ShouldContain("report=marked");
        note.NoteHeader.ShouldContain("report=marked");
    }

    /// <summary>
    /// The 2026-08-11 live miss, replayed end to end: three delegates ran, did real work and
    /// reported, and their tasks sat Dispatched overnight because the brief reached them with its
    /// HEAD missing — and the correlation marker was only ever at the head.
    ///
    /// Aligning what was queued against what each delegate recorded put the cut at byte 1024n-2
    /// with only the FINAL chunk surviving: a 1 420-character brief arrived as its last 380
    /// characters. The prior investigation had concluded head and tail always survive; these four
    /// deliveries are the counter-example, and the tail is the only fragment that survived all of
    /// them. Hence a marker at BOTH ends. Red before that change: no marker anywhere in the
    /// prompt, so every turn-end failed the gate and nothing ever settled the task.
    /// </summary>
    [Test]
    public async Task a_brief_that_lost_its_head_in_the_pty_still_settles_the_task()
    {
        using var workspace = new TempWorkspace();
        // A goal the size of the ones that actually stranded: their briefs came to 1 384-2 338
        // characters, which is one chunk boundary in and squarely inside the ceiling — this is
        // ordinary delegation, not an oversized body anything already guards against.
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
            t.Goal = "Delegated tasks never settle. "
                + string.Join(" ", Enumerable.Range(0, 110).Select(i => $"context{i:D3}")));

        var brief = DelegationReportFormatter.BuildBrief(task, new DelegationSettings());
        brief.Length.ShouldBeGreaterThan(1024, "the loss only happens to a brief past the first chunk");
        brief.Length.ShouldBeLessThan(
            new DelegationSettings().PtyInlineSafeChars,
            "and this is a brief every existing size guard considers safe");
        var arrived = DropEverythingBeforeTheFinalPtyChunk(brief);

        arrived.ShouldNotContain(
            "role=", customMessage: "the head — metadata line and its marker — must really be gone");
        arrived.Length.ShouldBeLessThan(brief.Length);

        await SeedTurnAsync(sessionId, arrived, "Fixed it in Numbers.cs. 142 passed, 0 failed.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(
            AgentTaskStatus.Succeeded,
            "a delegate that reported must settle even when only the tail of its brief arrived");
        settled.Result.ShouldBe("Fixed it in Numbers.cs. 142 passed, 0 failed.");
    }

    /// <summary>
    /// The other half of the same miss (CARD-0003): when a turn CANNOT be correlated, that has to
    /// leave a mark. It was logged at Debug under an Information file sink, so the single event
    /// explaining three dead tasks was written precisely nowhere.
    /// </summary>
    [Test]
    public async Task a_report_that_cannot_be_correlated_raises_an_incident()
    {
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.AgentId = agentId);

        // A finished-looking turn whose prompt carries no marker at all.
        await SeedTurnAsync(sessionId, "the brief, with its head eaten", "Done — here is the report.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .Status.ShouldBe(AgentTaskStatus.Dispatched, "it still must not settle on an unmarked turn");

        var incident = await verify.AgentIncidents
            .SingleAsync(i => i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.DelegateReportUncorrelated);
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.Message.ShouldContain(DelegationReportFormatter.Short(task.Id));
    }

    [Test]
    public async Task the_uncorrelated_incident_is_raised_once_not_once_per_turn()
    {
        // A stranded delegate keeps ending turns. One finding repeated on every one of them is
        // noise that buries the first.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.AgentId = agentId);
        var service = CreateService();

        await SeedTurnAsync(sessionId, "headless brief", "First report.");
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await SeedTurnAsync(sessionId, "headless brief", "Second report.");
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentIncidents.CountAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateReportUncorrelated))
            .ShouldBe(1);
    }

    [Test]
    public async Task two_tasks_on_one_session_each_get_their_own_uncorrelated_incident()
    {
        // CARD-0117 S1: the recorder's once-per-session dedup used to swallow a later task's
        // finding. One incident per task; a different, later task gets its own row.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (first, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.AgentId = agentId);
        var service = CreateService();

        await SeedTurnAsync(sessionId, "headless brief", "First report.");
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using (var db = CreateContext())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == first.Id);
            row.Status = AgentTaskStatus.Failed;
            row.CompletedAt = DateTime.UtcNow;
            // Stamp the first incident in the past so the later task's DispatchedAt is strictly
            // after it — equal timestamps would let S1's `>= DispatchedAt` window pick it up.
            var incident = await db.AgentIncidents.SingleAsync(
                i => i.SessionId == sessionId
                    && i.Kind == AgentIncidentKind.DelegateReportUncorrelated);
            incident.CreatedAt = DateTime.UtcNow.AddMinutes(-5);
            await db.SaveChangesAsync();
        }

        var second = await SeedFollowUpTaskAsync(workspace.Path, sessionId, agentId);
        await SeedTurnAsync(sessionId, "headless brief two", "Second report.");
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var incidents = await verify.AgentIncidents
            .Where(i => i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.DelegateReportUncorrelated)
            .ToListAsync();
        incidents.Count.ShouldBe(2, "each task gets its own incident row");
        incidents.ShouldContain(i => i.Message.Contains(DelegationReportFormatter.Short(first.Id)));
        incidents.ShouldContain(i => i.Message.Contains(DelegationReportFormatter.Short(second.Id)));
    }

    /// <summary>
    /// The measured shape of the 2026-08-11 loss: everything before the last whole 1024-byte chunk
    /// is dropped, cutting at byte 1024n-2. Nudged off a UTF-8 continuation byte so the surviving
    /// fragment is still text — em-dashes are why the character offsets read 986 where the byte
    /// offset was 1022.
    /// </summary>
    private static string DropEverythingBeforeTheFinalPtyChunk(string body)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
        const int chunk = 1024;
        if (bytes.Length <= chunk)
            return body;

        var cut = bytes.Length / chunk * chunk - 2;
        while (cut < bytes.Length && (bytes[cut] & 0xC0) == 0x80)
            cut++;
        return System.Text.Encoding.UTF8.GetString(bytes, cut, bytes.Length - cut);
    }

    [Test]
    public async Task a_turn_with_no_assistant_text_yet_leaves_the_task_running()
    {
        // Claude sometimes writes the turn's stop marker BEFORE its reply text. Settling here would
        // record an empty report; the AssistantText's own arrival re-triggers settlement.
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), assistantText: null);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Dispatched);
        stored.Result.ShouldBeNull();
    }

    // ---- CARD-0046: settle on the response that ENDED the turn, not on the record that announced it ----

    /// <summary>
    /// The root defect, verbatim. Claude Code writes ONE API response as several JSONL records — a
    /// signature-only <c>thinking</c> record, then the <c>text</c> record — and stamps EVERY one of
    /// them with the response's <c>stop_reason</c>. The thinking record's text is empty in all 1 936
    /// thinking blocks on this machine, so it normalizes to a BARE TurnEnd and nothing else, and
    /// settlement fired on it while the report was still 0.01-1.2 s from being persisted.
    ///
    /// Six delegates lost their verdicts that way on 2026-08-13/14 (4 573-6 296 characters each) and
    /// their callers received the mid-turn preamble instead. Nothing had stopped early; the reports
    /// are still in TranscriptEntries.
    ///
    /// Closed by IDENTITY — the two records share one <c>message.id</c>, persisted as
    /// <c>ApiCallId</c> — never by timing.
    /// </summary>
    [Test]
    public async Task a_turn_end_whose_own_response_has_not_written_its_text_does_not_settle()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedSplitTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            narration: "I'll start by reading the spec.",
            finalMessage: null);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(
            AgentTaskStatus.Dispatched,
            "the turn-ending response has not written its text yet — its narration is not the report");
        stored.Result.ShouldBeNull();
    }

    [Test]
    public async Task the_final_messages_arrival_settles_the_task_with_the_report()
    {
        // The other half: deferring is only correct because the text record's own arrival
        // re-triggers settlement (AgentSessionRuntime :219 → :350). Nothing else has to happen.
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        var service = CreateService();

        var apiCallId = await SeedSplitTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            narration: "I'll start by reading the spec.",
            finalMessage: null);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await AppendFinalMessageAsync(
            sessionId, apiCallId, "Verdict: keep as is. 142 passed, 0 failed.",
            promptForVerdict: DelegationReportFormatter.TaskMarker(task.Id));
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldContain(
            "Verdict: keep as is.", customMessage: "the verdict is what the caller was owed");
    }

    [Test]
    public async Task a_turn_end_with_no_api_call_id_settles_as_it_always_did()
    {
        // The explicit regression guard for the legacy/synthetic path: a SessionRestartBoundary, an
        // older row, a fake that emits no message.id. There is no response identity to wait for, so
        // there is nothing to defer on — and the other 25 tests in this file take the same route.
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.", turnEndApiCallId: null);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe("Done.");
    }

    /// <summary>
    /// The backstop the deferral must have: a response CAN end a turn having written no text at all
    /// — 1 in 180 in the measured corpus (opus session cefed08a, a lone thinking record with
    /// <c>end_turn</c> followed 106 ms later by "API Error: Connection lost mid-response"). Without
    /// the grace that task sits Dispatched until the 10-minute delivery watchdog kills it.
    /// </summary>
    [Test]
    public async Task a_response_that_never_writes_text_settles_after_the_grace_window()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, parentSessionId, configure: t => t.AgentId = agentId);
        var settings = new DelegationSettings { ReplyInlineMaxChars = 20_000, FinalMessageGraceSeconds = 120 };
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);

        await SeedSplitTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            narration: "I'll start by reading the spec.",
            finalMessage: null);

        var service = CreateService(settings: settings, timeProvider: clock);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await using (var midGrace = CreateContext())
        {
            (await midGrace.AgentTasks.SingleAsync(t => t.Id == task.Id))
                .Status.ShouldBe(AgentTaskStatus.Dispatched, "inside the grace it is still waiting");
        }

        clock.Advance(TimeSpan.FromSeconds(121));
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(
            AgentTaskStatus.Dispatched,
            "CARD-0248: past the grace the same unmarked boundary is nudged, not settled on preamble");
        stored.ReportNudgedAt.ShouldNotBeNull();
        stored.Result.ShouldBeNull();
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Completed))
            .ShouldBeFalse();
    }

    /// <summary>
    /// CARD-0116's measured Codex shape: commentary is a null-attributed thread item, then the
    /// final_answer and task_complete share payload.turn_id 65 ms apart. The generic identity gate
    /// must settle immediately on the final answer without treating the commentary as a report.
    /// </summary>
    [Test]
    public async Task a_Codex_final_answer_with_the_turn_identity_settles_cleanly_without_a_warning()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, parentSessionId, configure: t => t.AgentId = agentId);
        const string narration = "I'll start by reading the spec.";
        const string finalMessage = "Implemented the fix. 42 tests passed, 0 failed.";

        await SeedCodexTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            narration, finalMessage);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(finalMessage, "the final_answer is the caller's report");

        var completed = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Completed);
        completed.Detail.ShouldContain($"{narration.Length:N0} characters of mid-turn narration not included");
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning)).ShouldBeFalse();
        (await verify.AgentIncidents.AnyAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateFinalMessageMissing))
            .ShouldBeFalse();

        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parentSessionId);
        note.Body.ShouldNotContain("may be PREAMBLE");
    }

    /// <summary>
    /// The identity stamp corrects attribution, not the warning policy. A Codex-shaped turn that
    /// really ends after commentary without a final_answer must still warn once the grace expires.
    /// </summary>
    [Test]
    public async Task a_Codex_turn_with_no_final_answer_still_warns_after_the_grace_window()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, parentSessionId, configure: t => t.AgentId = agentId);
        const string narration = "I'll start by reading the spec.";
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var settings = new DelegationSettings { ReplyInlineMaxChars = 20_000, FinalMessageGraceSeconds = 120 };
        var service = CreateService(settings: settings, timeProvider: clock);

        await SeedCodexTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            narration, finalMessage: null);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await using (var insideGrace = CreateContext())
        {
            (await insideGrace.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        }

        clock.Advance(TimeSpan.FromSeconds(121));
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(
            AgentTaskStatus.Dispatched,
            "CARD-0248: a Codex commentary-only turn past the grace is nudged, not settled on narration");
        stored.ReportNudgedAt.ShouldNotBeNull();
        stored.Result.ShouldBeNull();
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning
                && e.Detail.Contains("closing report line")))
            .ShouldBeTrue();
    }

    /// <summary>
    /// An out-of-order tail is still safe: the boundary first defers, then the later final_answer
    /// with that boundary's turn id settles cleanly when persistence retriggers the service.
    /// </summary>
    [Test]
    public async Task a_Codex_final_answer_that_arrives_after_its_turn_end_settles_cleanly()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        var service = CreateService();
        const string narration = "I'll start by reading the spec.";
        const string finalMessage = "Implemented the fix after backfill.";

        var turnId = await SeedCodexTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            narration, finalMessage: null);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await using (var deferred = CreateContext())
        {
            (await deferred.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        }

        await SeedEntryAsync(
            sessionId, TranscriptKinds.AssistantText,
            ApplyClosingVerdict(DelegationReportFormatter.TaskMarker(task.Id), finalMessage, true),
            DateTime.UtcNow, turnId);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(finalMessage);
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning
                && e.Detail.Contains("final message"))).ShouldBeFalse();
    }

    /// <summary>
    /// The other half of the backstop, and the one the spec argues hardest about: a turn that
    /// produced NO text at all must FAIL, not succeed with an empty report and not sit Dispatched.
    /// This is the cefed08a shape — a lone <c>end_turn</c> thinking record followed 106 ms later by
    /// "API Error: Connection lost mid-response". Failing is the correct verdict for it; Succeeded
    /// would tell the caller the work is done and hand it nothing.
    /// </summary>
    [Test]
    public async Task a_turn_with_no_text_at_all_at_grace_fails_the_task()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, parentSessionId, configure: t => t.AgentId = agentId);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var service = CreateService(timeProvider: clock);

        // Prompt, then a TurnEnd carrying a response id and nothing else. No narration anywhere.
        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            assistantText: null, turnEndApiCallId: $"msg_{Guid.NewGuid():N}");

        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await using (var midGrace = CreateContext())
        {
            (await midGrace.AgentTasks.SingleAsync(t => t.Id == task.Id))
                .Status.ShouldBe(AgentTaskStatus.Dispatched, "inside the grace it is still waiting");
        }

        clock.Advance(TimeSpan.FromSeconds(121));
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.Result.ShouldBeNull("there was never a report to store");
        failed.FailureReason.ShouldNotBeNull();
        failed.FailureReason!.ShouldContain("no report at all");
        failed.FailureReason.ShouldContain(
            sessionId.ToString(), customMessage: "the work may be real — name where to read it");
        failed.CompletedAt.ShouldNotBeNull();

        (await verify.AgentTaskEvents.CountAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Failed)).ShouldBe(1);

        // The caller must HEAR about it, not discover it on the board.
        var note = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == parentSessionId)
            .SingleAsync();
        note.Body.ShouldContain("no report at all");

        (await verify.AgentIncidents.CountAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateFinalMessageMissing))
            .ShouldBe(1);

        // The response died; the SESSION did not. A live Shared delegate is as reusable as after any
        // success — and something has to free it, or it leaks Busy forever.
        (await verify.Agents.SingleAsync(a => a.Id == agentId)).Status.ShouldBe(AgentStatus.Idle);
    }

    [Test]
    public async Task the_final_message_missing_incident_is_raised_once_per_session()
    {
        // Same reason the uncorrelated one is deduped: a delegate in this state keeps ending turns,
        // and the same finding on every one of them buries the first.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (first, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.AgentId = agentId);

        await SeedSplitTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(first.Id),
            narration: "Reading the spec now.", finalMessage: null);
        // Grace is measured from TurnEnd.CreatedAt (real clock) against the fake provider.
        // Starting the fake clock after the seed, then advancing past FinalMessageGraceSeconds,
        // is what makes the first OnTurnEnd a nudge rather than CARD-0046 deferral (CARD-0336).
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var service = CreateService(timeProvider: clock);
        clock.Advance(TimeSpan.FromSeconds(121));
        await SettleTextlessAfterNudgeAsync(service, sessionId, first.Id);

        // The warm delegate takes a SECOND task in the same session and does it again.
        var second = await SeedFollowUpTaskAsync(workspace.Path, sessionId, agentId);
        await SeedSplitTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(second.Id),
            narration: "Reading the other spec now.", finalMessage: null);
        clock.Advance(TimeSpan.FromSeconds(121));
        await SettleTextlessAfterNudgeAsync(service, sessionId, second.Id);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == second.Id))
            .Status.ShouldBe(AgentTaskStatus.Succeeded, "the second task still settles");
        (await verify.AgentIncidents.CountAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateFinalMessageMissing))
            .ShouldBe(1);
    }

    /// <summary>
    /// The live shape, replayed from the real JSONL: session 7f9d06a5 (task ff320d72), response
    /// <c>msg_011Ce2Xog1xCJs9P</c>, whose thinking record is stamped 11:05:43 and whose 5 850-char
    /// report is stamped 11:06:01 — both written to the file together at the end of the response.
    /// Settlement fired 0.73 s before the report row was persisted and the caller received 289
    /// characters of "I'll start by…" instead.
    ///
    /// Driven through the three invocations the runtime really makes, in arrival order: the bare
    /// TurnEnd, then the text record, then the text record's own TurnEnd sibling. Exactly one
    /// settlement may come out of it.
    /// </summary>
    [Test]
    public async Task the_live_split_response_tail_settles_once_with_the_report()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        var (apiCallId, finalMessage) = LiveSplitResponseFixture();
        finalMessage.Length.ShouldBe(5_850, "the report that was discarded, verbatim");
        var service = CreateService();

        // seq 97: the thinking record's bare TurnEnd. Nothing may settle here.
        await SeedLiveSplitTailAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), apiCallId);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await using (var midTurn = CreateContext())
        {
            (await midTurn.AgentTasks.SingleAsync(t => t.Id == task.Id))
                .Status.ShouldBe(AgentTaskStatus.Dispatched);
        }

        // seq 98-99: the text record (re-triggers settlement) and its duplicate TurnEnd sibling.
        await AppendFinalMessageAsync(
            sessionId, apiCallId, finalMessage,
            promptForVerdict: DelegationReportFormatter.TaskMarker(task.Id));
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(
            finalMessage,
            "the report IS the final message — the three 'I'll start by…' sentences ff320d72's caller "
            + "actually received are narration, and they are not part of it");
        var completed = await verify.AgentTaskEvents
            .Where(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Completed)
            .ToListAsync();
        completed.Count.ShouldBe(1, "the duplicate TurnEnd sibling must not settle the task a second time");
        completed[0].Detail.ShouldContain(
            "of mid-turn narration not included",
            customMessage: "what the report left out is on the record, never silent");
    }

    /// <summary>
    /// The two real JSONL lines of <c>msg_011Ce2Xog1xCJs9P</c>, through the production normalizer:
    /// the signature-only thinking record yields a bare TurnEnd, the text record yields the report.
    /// Reading them rather than restating them is what keeps this test honest about the shape.
    /// </summary>
    private static (string ApiCallId, string FinalMessage) LiveSplitResponseFixture()
    {
        var lines = File.ReadAllLines(
                Path.Combine(AppContext.BaseDirectory, "Agents", "Fixtures", "split-final-response.jsonl"))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();
        var parts = lines.SelectMany(Antiphon.SessionRunner.TranscriptNormalizer.Normalize).ToList();

        var bare = parts.Where(p => p.Kind == TranscriptKinds.TurnEnd).ToList();
        bare.Count.ShouldBe(2, "both records of one response carry its stop_reason");
        var text = parts.Single(p => p.Kind == TranscriptKinds.AssistantText);
        bare.ShouldAllBe(p => p.ApiCallId == text.ApiCallId);
        return (text.ApiCallId!, text.Text!);
    }

    /// <summary>seq 97's shape: the marked brief, mid-turn narration, then the bare TurnEnd.</summary>
    private static async Task SeedLiveSplitTailAsync(Guid sessionId, string marker, string apiCallId)
    {
        await using var db = CreateContext();
        var seq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence) ?? 0;

        db.TranscriptEntries.Add(NewEntry(
            sessionId, ++seq, TranscriptKinds.UserPrompt, marker + "\n\nPlan CARD-0046."));
        // ff320d72's stored Result was literally these three sentences joined.
        foreach (var narration in new[]
        {
            "I'll start by reading the card.",
            "I'll now measure the record shapes.",
            "I'll write the plan.",
        })
        {
            var chatter = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText, narration);
            chatter.ApiCallId = $"msg_{Guid.NewGuid():N}";
            db.TranscriptEntries.Add(chatter);
        }

        var bareEnd = NewEntry(sessionId, ++seq, TranscriptKinds.TurnEnd, null);
        bareEnd.StopReason = "end_turn";
        bareEnd.ApiCallId = apiCallId;
        db.TranscriptEntries.Add(bareEnd);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// The report is the FINAL MESSAGE, not a join of everything the delegate said while working
    /// (CARD-0046 slice 2). Joining the whole turn is what put "I'll start by reading the spec." at
    /// the top of six callers' reports — and it is also what the head+tail excerpt excerpted, and
    /// what <c>LooksLikeAQuestion</c> read the last line of.
    /// </summary>
    [Test]
    public async Task the_report_is_the_turn_ending_responses_own_text()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        const string finalMessage = "Verdict: the ceiling is correct. 142 passed, 0 failed.";

        await SeedSplitTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            narration: "I'll start by reading the spec.",
            finalMessage: finalMessage);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(finalMessage);
        settled.Result.ShouldNotContain(
            "I'll start by", customMessage: "narration under a DIFFERENT api call is not the report");

        // The discarded narration is named, so a delegate that front-loads its findings is visible
        // rather than silently trimmed.
        var completed = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Completed);
        completed.Detail.ShouldBe(
            $"Delegate reported {finalMessage.Length:N0} characters (final message; "
            + "31 characters of mid-turn narration not included) (verdict: done).");
    }

    /// <summary>
    /// One API response can carry several text blocks, and they are all the final message. Order is
    /// the sequence they were written in — a report reassembled backwards is a corrupted report.
    /// </summary>
    [Test]
    public async Task a_response_split_over_several_text_blocks_is_joined_in_order()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        var apiCallId = await SeedSplitTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            narration: "I'll start by reading the spec.",
            finalMessage: null);
        await AppendFinalMessageAsync(sessionId, apiCallId, "Outcome: shipped.");
        await AppendFinalMessageAsync(
            sessionId, apiCallId, "Files: Numbers.cs (+11).",
            promptForVerdict: DelegationReportFormatter.TaskMarker(task.Id));
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .Result.ShouldBe("Outcome: shipped.\n\nFiles: Numbers.cs (+11).");
    }

    [Test]
    public async Task a_delegate_that_asks_a_question_comes_back_blocked_not_finished()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            "Added Fizz(int).\n\nBuzz throws on negatives — should Fizz match that?");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var blocked = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        blocked.Status.ShouldBe(AgentTaskStatus.Blocked, "it needs an answer, not a retry");
        blocked.ReportEvidence.ShouldBe(AgentTaskReportEvidence.QuestionHeuristic);
    }

    [Test]
    public async Task a_report_under_the_ceiling_is_not_spilled_to_a_file()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), new string('x', 18_000));
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.ResultFilePath.ShouldBeNull();
        settled.Result!.Length.ShouldBe(18_000);
        Directory.Exists(Path.Combine(workspace.Path, ".antiphon")).ShouldBeFalse();
    }

    [Test]
    public async Task a_settled_report_stores_the_first_resolving_markdown_deliverable()
    {
        using var workspace = new TempWorkspace();
        var deliverable = Path.Combine(workspace.Path, "docs", "superpowers", "plans", "plan.md");
        Directory.CreateDirectory(Path.GetDirectoryName(deliverable)!);
        await File.WriteAllTextAsync(deliverable, "# Plan\n");
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            "Missing `docs/superpowers/plans/nope.md`; delivered `docs/superpowers/plans/plan.md`.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.DeliverablePath.ShouldBe("docs/superpowers/plans/plan.md");
        settled.DeliverableRef.ShouldBeNull("a disk hit survives worktree cleanup without retaining a branch");
    }

    [Test]
    public async Task a_custom_role_worktree_task_that_names_four_docs_writes_a_source_bundle()
    {
        using var workspace = new TempWorkspace();
        var feature = Path.Combine(workspace.Path, "docs", "features", "001-kalshi-ref-data-downloader");
        Directory.CreateDirectory(feature);
        foreach (var name in new[] { "01-requirements.md", "02-design.md", "03-api.md", "04-test.md" })
            await File.WriteAllTextAsync(Path.Combine(feature, name), $"# {name}\n");
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.Role = AgentTaskRole.Custom;
            t.Workspace = WorkspaceMode.Worktree;
            t.WorktreePath = workspace.Path;
            t.RepoPath = workspace.Path;
        });

        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            "Wrote `docs/features/001-kalshi-ref-data-downloader/01-requirements.md`, "
            + "`docs/features/001-kalshi-ref-data-downloader/02-design.md`, "
            + "`docs/features/001-kalshi-ref-data-downloader/03-api.md`, "
            + "`docs/features/001-kalshi-ref-data-downloader/04-test.md`.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.DeliverableBundleDir.ShouldBe(
            Path.Combine(workspace.Path, ".antiphon", "deliverables", DelegationReportFormatter.Short(task.Id)));
        settled.DeliverableFileCount.ShouldBe(4);
        Directory.GetFiles(settled.DeliverableBundleDir!, "*.md").Length.ShouldBe(4);
        settled.DeliverablePdfPath.ShouldBeNull();
        settled.DeliverableRenderError.ShouldBeNull();
        File.Exists(Path.Combine(settled.DeliverableBundleDir!, "source-manifest.json")).ShouldBeTrue();
        File.Exists(Path.Combine(settled.DeliverableBundleDir!, "render.log")).ShouldBeFalse();
    }

    [Test]
    public async Task a_document_task_completion_note_ends_with_the_deliverable_attach_block()
    {
        using var workspace = new TempWorkspace();
        var feature = Path.Combine(workspace.Path, "docs", "features", "001-kalshi-ref-data-downloader");
        Directory.CreateDirectory(feature);
        await File.WriteAllTextAsync(Path.Combine(feature, "01-requirements.md"), "# req\n");
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t =>
        {
            t.Role = AgentTaskRole.Docs;
            t.RepoPath = workspace.Path;
        });

        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            "Wrote `docs/features/001-kalshi-ref-data-downloader/01-requirements.md`.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var note = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId && m.Origin == QueuedMessageOrigin.Delegation);
        note.Body.ShouldContain("deliverable=1 md");
        note.Body.ShouldContain("--- deliverable ---");
        note.Body.ShouldContain("[[attach: ");
        note.Body.ShouldContain("01-requirements.md]]");
        var reportAt = note.Body.IndexOf("Wrote `docs/features", StringComparison.Ordinal);
        var blockAt = note.Body.IndexOf("--- deliverable ---", StringComparison.Ordinal);
        blockAt.ShouldBeGreaterThan(reportAt);
    }

    [Test]
    [Arguments(AgentTaskRole.Plan, false, 4)]
    [Arguments(AgentTaskRole.Plan, false, 6)]
    [Arguments(AgentTaskRole.Plan, true, 4)]
    [Arguments(AgentTaskRole.Plan, true, 6)]
    [Arguments(AgentTaskRole.Docs, false, 4)]
    [Arguments(AgentTaskRole.Docs, false, 6)]
    [Arguments(AgentTaskRole.Docs, true, 4)]
    [Arguments(AgentTaskRole.Docs, true, 6)]
    [Arguments(AgentTaskRole.Custom, false, 4)]
    [Arguments(AgentTaskRole.Custom, false, 6)]
    [Arguments(AgentTaskRole.Custom, true, 4)]
    [Arguments(AgentTaskRole.Custom, true, 6)]
    public async Task completed_sources_reach_the_parent_as_exact_inline_or_zip_attachments(
        AgentTaskRole role, bool secondProject, int count)
    {
        using var workspace = new TempWorkspace();
        var feature = Path.Combine(workspace.Path, "docs", "features", "completion");
        Directory.CreateDirectory(feature);
        var names = Enumerable.Range(1, count).Select(i => $"source-{i}.md").ToArray();
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var bytes = System.Text.Encoding.Unicode.GetPreamble()
                .Concat(System.Text.Encoding.Unicode.GetBytes($"# {name}\r\nZażółć ✨  \r\n"))
                .ToArray();
            expected.Add(name, bytes);
            await File.WriteAllBytesAsync(Path.Combine(feature, name), bytes);
        }
        var report = "Wrote " + string.Join(", ", names.Select(n => $"`docs/features/completion/{n}`")) + ".";
        var parent = await SeedSessionAsync(workspace.Path);
        var projectId = Guid.NewGuid();
        await using (var seed = CreateContext())
        {
            seed.Projects.Add(new Project
            {
                Id = projectId,
                Name = (secondProject ? "Q-" : "P-") + projectId.ToString("N"),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent, t =>
        {
            t.Role = role;
            t.ProjectId = projectId;
            t.RepoPath = workspace.Path;
        });
        using var factory = NewDeliveryFactory();
        var terminal = AttachTerminal(factory, parent);
        await SeedParentHistoryAsync(parent);

        await SeedTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(factory).OnTurnEndAsync(session, CancellationToken.None);
        await Queue(factory).FlushSessionAsync(parent, CancellationToken.None);

        var (note, prompt) = await AssertParentReceivedNoteAsync(parent, task, report);
        terminal.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(note.Body);
        prompt.Text.ShouldBe(note.Body);
        note.Body.ShouldContain($"deliverable={count} md" + (count == 6 ? ", sources zip" : ""));
        note.Body.ShouldNotContain("[antiphon-report:");
        note.Body.ShouldNotContain("[antiphon-task:");
        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        settled.DeliverableFileCount.ShouldBe(count);
        settled.DeliverablePdfPath.ShouldBeNull();
        settled.DeliverableRenderError.ShouldBeNull();
        settled.ProjectId.ShouldBe(projectId);
        Directory.GetFiles(settled.DeliverableBundleDir!, "*.pdf").ShouldBeEmpty();
        File.Exists(Path.Combine(settled.DeliverableBundleDir!, "render.log")).ShouldBeFalse();
        var manifest = System.Text.Json.JsonSerializer.Deserialize<SourceManifest>(
            await File.ReadAllTextAsync(Path.Combine(settled.DeliverableBundleDir!,
                DeliverableBundleService.SourceManifestName)),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        manifest.Complete.ShouldBeTrue();
        manifest.Omitted.ShouldBeEmpty();
        manifest.Sources.Count.ShouldBe(count);
        foreach (var member in manifest.Sources)
        {
            var bytes = expected[Path.GetFileName(member.OriginalRelativePath)];
            member.Length.ShouldBe(bytes.LongLength);
            member.Sha256.ShouldBe(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
                .ToLowerInvariant());
        }
        var attached = DeliverableBundleService.ListAttachableFiles(settled);
        attached.Count.ShouldBe(count == 6 ? 1 : count);
        foreach (var path in attached)
            note.Body.ShouldContain($"[[attach: {path}]]");
        if (count == 6)
        {
            using var archive = System.IO.Compression.ZipFile.OpenRead(attached.Single());
            archive.Entries.Count.ShouldBe(count);
            foreach (var entry in archive.Entries)
            {
                await using var stream = entry.Open();
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                copy.ToArray().ShouldBe(expected[Path.GetFileName(entry.FullName)]);
            }
        }
        else
        {
            foreach (var path in attached)
                (await File.ReadAllBytesAsync(path)).ShouldBe(expected[Path.GetFileName(path)]);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task completion_receipt_respects_legacy_renderer_keys_and_source_kill_switch(bool enabled)
    {
        using var workspace = new TempWorkspace();
        var feature = Path.Combine(workspace.Path, "docs", "features", "legacy");
        Directory.CreateDirectory(feature);
        var relative = "docs/features/legacy/spec.md";
        var bytes = System.Text.Encoding.UTF8.GetBytes("# Legacy config source\r\nZażółć ✨  \r\n");
        await File.WriteAllBytesAsync(Path.Combine(feature, "spec.md"), bytes);
        var browserLog = Path.Combine(workspace.Path, "browser-called.txt");
        var browser = Path.Combine(workspace.Path,
            OperatingSystem.IsWindows() ? "fake-browser.cmd" : "fake-browser.sh");
        await File.WriteAllTextAsync(browser, OperatingSystem.IsWindows()
            ? $"@echo off\r\necho invoked > \"{browserLog}\"\r\nexit /b 1\r\n"
            : $"#!/bin/sh\nprintf invoked > '{browserLog}'\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(browser, UnixFileMode.UserRead | UnixFileMode.UserWrite
                | UnixFileMode.UserExecute);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Deliverables:Enabled"] = enabled.ToString(),
            ["Deliverables:BrowserPath"] = browser,
            ["Deliverables:RenderTimeoutSeconds"] = "1",
        }).Build();
        var deliverables = new DeliverablesSettings();
        config.GetSection(DeliverablesSettings.SectionName).Bind(deliverables);
        var parent = await SeedSessionAsync(workspace.Path);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent,
            t => { t.Role = AgentTaskRole.Docs; t.RepoPath = workspace.Path; });
        using var factory = NewDeliveryFactory(deliverables);
        var terminal = AttachTerminal(factory, parent);
        await SeedParentHistoryAsync(parent);
        var report = $"Wrote `{relative}`.";
        await SeedTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(factory).OnTurnEndAsync(session, CancellationToken.None);
        await Queue(factory).FlushSessionAsync(parent, CancellationToken.None);
        var (note, _) = await AssertParentReceivedNoteAsync(parent, task, report);
        terminal.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(note.Body);
        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        if (enabled)
        {
            settled.DeliverableFileCount.ShouldBe(1);
            settled.DeliverablePdfPath.ShouldBeNull();
            settled.DeliverableRenderError.ShouldBeNull();
            note.Body.ShouldContain("deliverable=1 md");
            var attached = DeliverableBundleService.ListAttachableFiles(settled).ShouldHaveSingleItem();
            note.Body.ShouldContain($"[[attach: {attached}]]");
            (await File.ReadAllBytesAsync(attached)).ShouldBe(bytes);
        }
        else
        {
            settled.DeliverableBundleDir.ShouldBeNull();
            settled.DeliverableFileCount.ShouldBe(0);
            note.Body.ShouldNotContain("deliverable=");
            note.Body.ShouldNotContain("[[attach:");
            Directory.Exists(Path.Combine(workspace.Path, ".antiphon", "deliverables"))
                .ShouldBeFalse();
        }
        File.Exists(browserLog).ShouldBeFalse();
        (await verify.AgentTasks.CountAsync(t => t.RootTaskId == task.Id
            && t.OutboundDeliveryId != null)).ShouldBe(0);
    }

    [Test]
    [Arguments("X", 4)]
    [Arguments("Y", 4)]
    [Arguments("Z", 4)]
    [Arguments("X", 6)]
    public async Task actual_completion_routes_source_bytes_directly_or_through_conversion(
        string selected, int count)
    {
        using var workspace = new TempWorkspace();
        var relative = Enumerable.Range(0, count).Select(i =>
            $"docs/features/{(i == 0 ? "one" : i == 1 ? "two" : "other")}/{(i < 2 ? "shared" : $"source-{i}")}.md")
            .ToArray();
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in relative)
        {
            var bytes = System.Text.Encoding.Unicode.GetPreamble()
                .Concat(System.Text.Encoding.Unicode.GetBytes($"# {path}\r\nZażółć ✨  \r\n"))
                .ToArray();
            expected.Add(path, bytes);
            var disk = Path.Combine(workspace.Path, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
            await File.WriteAllBytesAsync(disk, bytes);
        }
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var inboundId = Guid.NewGuid();
        var converterId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var conversationId = $"c0418-{selected}-{Guid.NewGuid():N}";
        var now = DateTime.UtcNow;
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "convert.md"), "Convert these sources.");
        await using (var seed = CreateContext())
        {
            seed.Projects.Add(new Project { Id = projectId, Name = "completion-" + projectId.ToString("N"),
                CreatedAt = now, UpdatedAt = now });
            seed.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "completion",
                CreatedAt = now, UpdatedAt = now });
            seed.Agents.AddRange(
                new Agent { Id = inboundId, BoardId = boardId, Name = "inbound",
                    Slug = "inbound-" + inboundId.ToString("N"), WorkingDirectory = workspace.Path },
                new Agent { Id = converterId, BoardId = boardId, Name = "converter",
                    Slug = "converter-" + converterId.ToString("N"), WorkingDirectory = workspace.Path });
            seed.ChatChannels.Add(new ChatChannel { Id = channelId, Provider = "slack",
                ExternalId = conversationId, ReplyHandle = conversationId + "|thread-1",
                AgentId = inboundId, Enabled = true,
                OutboundAgentProfile = selected == "X" ? "pdf" : null,
                CreatedAt = now, UpdatedAt = now });
            await seed.SaveChangesAsync();
        }

        var parent = await SeedSessionAsync(workspace.Path);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent, t =>
        {
            t.Role = AgentTaskRole.Docs;
            t.ProjectId = projectId;
            t.RepoPath = workspace.Path;
        });
        var report = "Wrote " + string.Join(", ", relative.Select(p => $"`{p}`")) + ".";
        using var factory = NewDeliveryFactory();
        var terminal = AttachTerminal(factory, parent);
        await SeedParentHistoryAsync(parent);
        await SeedTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(factory).OnTurnEndAsync(session, CancellationToken.None);
        await Queue(factory).FlushSessionAsync(parent, CancellationToken.None);
        var (note, _) = await AssertParentReceivedNoteAsync(parent, task, report);
        terminal.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(note.Body);
        note.Body.ShouldContain($"deliverable={count} md" + (count == 6 ? ", sources zip" : ""));

        await using var db = CreateContext();
        var settled = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        settled.DeliverablePdfPath.ShouldBeNull();
        settled.DeliverableRenderError.ShouldBeNull();
        var manifest = System.Text.Json.JsonSerializer.Deserialize<SourceManifest>(
            await File.ReadAllTextAsync(Path.Combine(settled.DeliverableBundleDir!,
                DeliverableBundleService.SourceManifestName)),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        manifest.Complete.ShouldBeTrue();
        manifest.Sources.Count.ShouldBe(count);
        var attachments = DeliverableBundleService.ListAttachableFiles(settled).Select(path =>
            new OutboundAttachment
            {
                Kind = AttachmentKind.File,
                Name = Path.GetFileName(path),
                Mime = count == 6 ? "application/zip" : "text/markdown",
                Content = File.ReadAllBytes(path),
            }).ToArray();
        attachments.Length.ShouldBe(count == 6 ? 1 : count);
        var reply = new ChannelReply
        {
            Channel = "slack", ConversationId = conversationId,
            ReplyHandle = conversationId + "|thread-1", Text = "The four source documents are ready.",
            Attachments = attachments,
        };
        reply.Text.ShouldNotContain("[[attach:");
        var correlationId = Guid.NewGuid();
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = correlationId, AgentSessionId = parent, Body = note.Body, Sequence = 10,
            Origin = QueuedMessageOrigin.Channel, Status = QueuedMessageStatus.Sent,
            ConversationKey = "slack:" + conversationId, SourceTaskId = task.Id, CreatedAt = now,
        });
        await db.SaveChangesAsync();
        var settings = Options.Create(new ChannelOutboundSettings
        {
            Profiles = new Dictionary<string, ChannelOutboundProfile>
            {
                ["pdf"] = new() { ProjectId = projectId, AgentId = converterId,
                    PromptFile = "convert.md", Trigger = ChannelOutboundTrigger.MarkdownSources },
            },
        });
        var producer = new FakeAntiphonMessagingClient();
        var files = new ChannelOutboundFileStore(Path.Combine(workspace.Path, ".antiphon", "outbound"));
        var outbound = new ChannelOutboundService(new ChannelOutboundStore(db), new ChatChannelStore(db), new EfUnitOfWork(db), files, producer, settings, TimeProvider.System);
        var source = new ChannelOutboundSource(parent, 2, 3, 4, "machine", [correlationId], task.Id);
        var result = await outbound.SendAsync(reply, ChannelOutboundOrigin.AgentReply,
            source, CancellationToken.None);
        var correlation = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == correlationId);
        if (selected != "X")
        {
            result.ShouldBe(ChannelOutboundSendOutcome.Published);
            producer.SentReplies.ShouldHaveSingleItem();
            correlation.ChannelReplySettledAt.ShouldNotBeNull();
            (await db.ChannelOutboundDeliveries.CountAsync(d => d.ChannelId == channelId)).ShouldBe(0);
            AssertPublishedSources(producer.SentReplies.Single(), manifest, expected, false);
            return;
        }

        result.ShouldBe(ChannelOutboundSendOutcome.Deferred);
        producer.SentReplies.ShouldBeEmpty();
        correlation.ChannelReplySettledAt.ShouldBeNull();
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id))
            .DeliverableDeliveredAt.ShouldBeNull();
        var intent = await db.ChannelOutboundDeliveries.SingleAsync(d => d.ChannelId == channelId);
        intent.State.ShouldBe(ChannelOutboundDeliveryState.Pending);
        intent.PublishedAt.ShouldBeNull();
        var requestPath = Path.Combine(Path.GetDirectoryName(intent.InputPath)!, "request.json");
        using (var request = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(requestPath)))
        {
            var sourceFiles = request.RootElement.GetProperty("sourceFiles").EnumerateArray().ToArray();
            sourceFiles.Length.ShouldBe(count);
            foreach (var file in sourceFiles)
            {
                var path = file.GetProperty("originalRelativePath").GetString()!;
                var bytes = await File.ReadAllBytesAsync(Path.Combine(
                    Path.GetDirectoryName(intent.InputPath)!, "input", file.GetProperty("localName").GetString()!));
                bytes.ShouldBe(expected[path]);
                file.GetProperty("sha256").GetString().ShouldBe(
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant());
            }
        }
        var tasks = new AgentTaskService(new AgentTaskStore(db),
            new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            Options.Create(new DelegationSettings { AllowedRoots = [workspace.Path] }),
            new MockEventBus(), new RecordingSessionStopper(), TimeProvider.System,
            NullLogger<AgentTaskService>.Instance);
        var runner = new OutboundConversionTaskRunner(new OutboundConversionTaskStore(db), new EfUnitOfWork(db), tasks);
        intent.LeaseOwner = Guid.NewGuid();
        intent.LeaseUntil = DateTime.UtcNow.AddMinutes(5);
        intent.Version++;
        await db.SaveChangesAsync();
        var conversionTaskId = await runner.CreateAsync(intent, CancellationToken.None);
        intent.LeaseOwner = null;
        intent.LeaseUntil = null;
        intent.Version++;
        await db.SaveChangesAsync();
        var conversionTask = await db.AgentTasks.SingleAsync(t => t.Id == conversionTaskId);
        conversionTask.OutboundDeliveryId.ShouldBe(intent.Id);
        var pdf = "%PDF-1.4 four source fixture\n"u8.ToArray();
        var output = Path.Combine(Path.GetDirectoryName(intent.InputPath)!, "output");
        await File.WriteAllBytesAsync(Path.Combine(output, "combined.pdf"), pdf);
        await File.WriteAllTextAsync(Path.Combine(output, "manifest.json"),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1, deliveryId = intent.Id, disposition = "converted",
                files = new[] { new { path = "combined.pdf", name = "combined.pdf",
                    mime = "application/pdf", length = pdf.Length,
                    sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pdf))
                        .ToLowerInvariant() } },
            }));
        conversionTask.Status = AgentTaskStatus.Succeeded;
        conversionTask.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        var pump = ChannelOutboundPumpTestFactory.Create(db, runner, files, producer,
            Options.Create(new AntiphonMessagingOptions()), TimeProvider.System,
            NullLogger<ChannelOutboundDeliveryPump>.Instance, settings);
        (await pump.TickAsync(CancellationToken.None)).ShouldBeGreaterThan(0);
        var published = producer.SentReplies.ShouldHaveSingleItem();
        AssertPublishedSources(published, manifest, expected, true);
        published.Attachments.Single(a => a.Name == "combined.pdf").Content.ShouldBe(pdf);
        (await db.ChannelOutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == intent.Id))
            .State.ShouldBe(ChannelOutboundDeliveryState.Published);
        (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == correlationId))
            .ChannelReplySettledAt.ShouldNotBeNull();
    }

    private static void AssertPublishedSources(ChannelReply published,
        SourceManifest manifest, IReadOnlyDictionary<string, byte[]> expected,
        bool converted)
    {
        published.Text.ShouldBe("The four source documents are ready.");
        published.Attachments.Count.ShouldBe(manifest.Sources.Any(s => s.ZipEntry is not null)
            ? (converted ? 2 : 1) : manifest.Sources.Count + (converted ? 1 : 0));
        foreach (var member in manifest.Sources)
        {
            byte[] bytes;
            if (member.ZipEntry is null)
                bytes = published.Attachments.Single(a => a.Name == member.StoredFile).Content!;
            else
            {
                var zip = published.Attachments.Single(a => a.Name == member.StoredFile).Content!;
                using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip));
                using var stream = archive.GetEntry(member.ZipEntry)!.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                bytes = copy.ToArray();
            }
            bytes.ShouldBe(expected[member.OriginalRelativePath]);
            member.Sha256.ShouldBe(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
                .ToLowerInvariant());
        }
        if (!converted)
            published.Attachments.Any(a => a.Name?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) == true)
                .ShouldBeFalse();
    }

    [Test]
    [Arguments("X", 4)]
    [Arguments("Y", 4)]
    [Arguments("Z", 4)]
    [Arguments("X", 6)]
    public async Task actual_task_done_turn_dispatches_implied_sources_by_channel_policy(
        string selected, int count)
    {
        var isolated = ReplyDatabase!;
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var converterId = Guid.NewGuid();
        var fileRoot = Directory.CreateTempSubdirectory("c0418-completion-route-").FullName;
        var files = new ChannelOutboundFileStore(fileRoot);
        var settings = Options.Create(new ChannelOutboundSettings
        {
            Profiles = new Dictionary<string, ChannelOutboundProfile>
            {
                ["pdf"] = new() { ProjectId = projectId, AgentId = converterId,
                    PromptFile = "convert.md", Trigger = ChannelOutboundTrigger.MarkdownSources },
            },
        });
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            ConnectionString = isolated.ConnectionString,
            PreserveDatabaseOnDispose = true,
            Bridge = new ChannelBridgeSettings { Enabled = true, DebounceWindowMs = 0 },
            Delegation = new DelegationSettings { PtySingleChunkBytes = 43_200 },
            ConfigureServices = services =>
            {
                services.AddSingleton<IOptions<ChannelOutboundSettings>>(settings);
                services.AddSingleton<IChannelOutboundFileStore>(files);
                services.AddScoped<IChannelOutboundStore, ChannelOutboundStore>();
                services.AddScoped<IChatChannelStore, ChatChannelStore>();
                services.AddScoped<IUnitOfWork, EfUnitOfWork>();
                services.AddScoped<ChannelOutboundService>();
            },
        });
        try
        {
            var now = DateTime.UtcNow;
            var relative = Enumerable.Range(0, count).Select(i =>
                $"docs/features/{(i == 0 ? "one" : i == 1 ? "two" : "other")}/{(i < 2 ? "shared" : $"source-{i}")}.md")
                .ToArray();
            var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var path in relative)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes($"# {path}\r\nsource {selected}  \r\n");
                expected.Add(path, bytes);
                var disk = Path.Combine(h.TempRoot, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
                await File.WriteAllBytesAsync(disk, bytes);
            }
            await File.WriteAllTextAsync(Path.Combine(h.TempRoot, "convert.md"), "Convert these sources.");
            await using (var seed = CreateContext(isolated.ConnectionString))
            {
                seed.Projects.Add(new Project { Id = projectId, Name = "route-" + projectId.ToString("N"),
                    CreatedAt = now, UpdatedAt = now });
                seed.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "routing",
                    CreatedAt = now, UpdatedAt = now });
                seed.Agents.Add(new Agent { Id = converterId, BoardId = boardId, Name = "converter",
                    Slug = "converter-" + converterId.ToString("N"), WorkingDirectory = h.TempRoot });
                await seed.SaveChangesAsync();
                await seed.Agents.Where(a => a.Id == h.AgentId)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.BoardId, boardId));
            }
            var conversation = await h.BindChannelAsync();
            await using (var binding = CreateContext(isolated.ConnectionString))
            {
                await binding.ChatChannels.Where(c => c.ExternalId == conversation)
                    .ExecuteUpdateAsync(u => u.SetProperty(c => c.OutboundAgentProfile,
                        selected == "X" ? "pdf" : null));
            }
            var inboundPrompt = "[Telegram source request] Please send the documents.";
            await h.SeedChannelCorrelationAsync(inboundPrompt, "telegram:" + conversation);
            await h.InsertTurnAsync(inboundPrompt, "I am preparing the documents.");
            await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);
            h.Messaging.SentReplies.Count.ShouldBe(1);

            var (task, childSession) = await SeedDispatchedTaskAsync(h.TempRoot, h.SessionId,
                t => { t.Role = AgentTaskRole.Docs; t.ProjectId = projectId; t.RepoPath = h.TempRoot; },
                isolated.ConnectionString);
            var report = "Wrote " + string.Join(", ", relative.Select(p => $"`{p}`")) + ".";
            await SeedTurnAsync(childSession, DelegationReportFormatter.TaskMarker(task.Id), report,
                connectionString: isolated.ConnectionString);
            using var factory = new TestScopeFactory(connectionString: isolated.ConnectionString);
            await CreateService(factory).OnTurnEndAsync(childSession, CancellationToken.None);
            await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
            await using var db = CreateContext(isolated.ConnectionString);
            var note = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m =>
                m.AgentSessionId == h.SessionId && m.Origin == QueuedMessageOrigin.Delegation);
            note.Status.ShouldBe(QueuedMessageStatus.Sent);
            note.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
            note.SourceTaskId.ShouldBe(task.Id);
            note.Body.ShouldContain($"deliverable={count} md" + (count == 6 ? ", sources zip" : ""));
            var settled = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
            settled.DeliverablePdfPath.ShouldBeNull();
            settled.DeliverableRenderError.ShouldBeNull();
            var manifest = System.Text.Json.JsonSerializer.Deserialize<SourceManifest>(
                await File.ReadAllTextAsync(Path.Combine(settled.DeliverableBundleDir!,
                    DeliverableBundleService.SourceManifestName)),
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
            manifest.Complete.ShouldBeTrue();
            manifest.Sources.Count.ShouldBe(count);
            foreach (var path in DeliverableBundleService.ListAttachableFiles(settled))
                note.Body.ShouldContain($"[[attach: {path}]]");

            // The parent writes prose only. The dispatcher must recover the source bundle from
            // the task-done injection, preserve its conversation, and apply that channel's policy.
            await h.InsertTurnAsync(note.Body, "The four source documents are ready.");
            await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);
            var injected = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == note.Id);
            if (selected != "X")
            {
                h.Messaging.SentReplies.Count.ShouldBe(2);
                var published = h.Messaging.SentReplies[1];
                published.ConversationId.ShouldBe(conversation);
                published.ReplyHandle.ShouldBe(conversation);
                AssertPublishedSources(published, manifest, expected, false);
                injected.ChannelReplySettledAt.ShouldNotBeNull();
                (await db.ChannelOutboundDeliveries.CountAsync()).ShouldBe(0);
                return;
            }

            h.Messaging.SentReplies.Count.ShouldBe(1);
            injected.ChannelReplySettledAt.ShouldBeNull();
            (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id))
                .DeliverableDeliveredAt.ShouldBeNull();
            var intent = await db.ChannelOutboundDeliveries.SingleAsync();
            intent.State.ShouldBe(ChannelOutboundDeliveryState.Pending);
            var frozen = await files.ReadReplyAsync(intent.InputPath, intent.InputSha256,
                CancellationToken.None);
            frozen.ConversationId.ShouldBe(conversation);
            frozen.ReplyHandle.ShouldBe(conversation);
            AssertPublishedSources(frozen, manifest, expected, false);
            using (var request = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(
                       Path.Combine(Path.GetDirectoryName(intent.InputPath)!, "request.json"))))
            {
                var staged = request.RootElement.GetProperty("sourceFiles").EnumerateArray().ToArray();
                staged.Length.ShouldBe(count);
                foreach (var member in staged)
                {
                    var path = member.GetProperty("originalRelativePath").GetString()!;
                    var bytes = await File.ReadAllBytesAsync(Path.Combine(
                        Path.GetDirectoryName(intent.InputPath)!, "input",
                        member.GetProperty("localName").GetString()!));
                    bytes.ShouldBe(expected[path]);
                }
            }
            var tasks = new AgentTaskService(new AgentTaskStore(db),
                new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
                Options.Create(new DelegationSettings { AllowedRoots = [h.TempRoot] }),
                new MockEventBus(), new RecordingSessionStopper(), TimeProvider.System,
                NullLogger<AgentTaskService>.Instance);
            var runner = new OutboundConversionTaskRunner(new OutboundConversionTaskStore(db), new EfUnitOfWork(db), tasks);
            intent.LeaseOwner = Guid.NewGuid();
            intent.LeaseUntil = DateTime.UtcNow.AddMinutes(5);
            intent.Version++;
            await db.SaveChangesAsync();
            var conversionId = await runner.CreateAsync(intent, CancellationToken.None);
            intent.LeaseOwner = null;
            intent.LeaseUntil = null;
            intent.Version++;
            await db.SaveChangesAsync();
            var conversion = await db.AgentTasks.SingleAsync(t => t.Id == conversionId);
            conversion.OutboundDeliveryId.ShouldBe(intent.Id);
            var pdf = "%PDF-1.4 routed source fixture\n"u8.ToArray();
            var output = Path.Combine(Path.GetDirectoryName(intent.InputPath)!, "output");
            await File.WriteAllBytesAsync(Path.Combine(output, "combined.pdf"), pdf);
            await File.WriteAllTextAsync(Path.Combine(output, "manifest.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    version = 1, deliveryId = intent.Id, disposition = "converted",
                    files = new[] { new { path = "combined.pdf", name = "combined.pdf",
                        mime = "application/pdf", length = pdf.Length,
                        sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pdf))
                            .ToLowerInvariant() } },
                }));
            conversion.Status = AgentTaskStatus.Succeeded;
            conversion.CompletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            var pump = ChannelOutboundPumpTestFactory.Create(db, runner, files, h.Messaging,
                Options.Create(new AntiphonMessagingOptions()), TimeProvider.System,
                NullLogger<ChannelOutboundDeliveryPump>.Instance, settings);
            (await pump.TickAsync(CancellationToken.None)).ShouldBeGreaterThan(0);
            h.Messaging.SentReplies.Count.ShouldBe(2);
            AssertPublishedSources(h.Messaging.SentReplies[1], manifest, expected, true);
            h.Messaging.SentReplies[1].Attachments.Single(a => a.Name == "combined.pdf")
                .Content.ShouldBe(pdf);
            (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == note.Id))
                .ChannelReplySettledAt.ShouldNotBeNull();
            (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id))
                .DeliverableDeliveredAt.ShouldNotBeNull();
        }
        finally
        {
            await h.DisposeAsync();
            if (Directory.Exists(h.TempRoot)) Directory.Delete(h.TempRoot, recursive: true);
            if (Directory.Exists(fileRoot)) Directory.Delete(fileRoot, recursive: true);
        }
    }

    [Test]
    public async Task a_report_with_no_resolving_markdown_path_leaves_no_deliverable_pointer()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            "Tried `docs/superpowers/plans/not-written.md`, but there is no deliverable.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.DeliverablePath.ShouldBeNull();
        settled.DeliverableRef.ShouldBeNull();
    }

    [Test]
    public async Task marking_a_task_read_is_idempotent_and_preserves_the_first_stamp()
    {
        using var workspace = new TempWorkspace();
        var (task, _) = await SeedDispatchedTaskAsync(workspace.Path);
        var factory = new TestScopeFactory();
        var service = factory.ServiceProvider.GetRequiredService<AgentTaskService>();

        Guid TokenOf(AppDbContext db) => db.AgentTasks.AsNoTracking().Single(t => t.Id == task.Id).ConcurrencyToken;
        await using var verify = CreateContext();
        var revision = TokenOf(verify);

        var first = await service.MarkReadAsync(task.Id, CancellationToken.None);
        TokenOf(verify).ShouldBe(revision, "CARD-1144: the first read leaves the settlement revision alone");
        var second = await service.MarkReadAsync(task.Id, CancellationToken.None);

        first.ReadAt.ShouldNotBeNull();
        second.ReadAt.ShouldBe(first.ReadAt);
        TokenOf(verify).ShouldBe(revision, "CARD-1144: a repeated read leaves the settlement revision alone");
    }

    [Test]
    public async Task an_oversized_report_is_backstopped_to_a_file_by_the_server()
    {
        // The delegate was told to spill and didn't. The server writes the file itself, so the
        // excerpt the caller receives has somewhere real to point — and the full text survives.
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        var huge = new string('y', 25_000);

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), huge);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.ResultFilePath.ShouldNotBeNull();
        File.Exists(settled.ResultFilePath).ShouldBeTrue();
        (await File.ReadAllTextAsync(settled.ResultFilePath!)).Length.ShouldBe(25_000);
        settled.Result!.Length.ShouldBe(25_000, "the task row always keeps the untouched original");
    }

    [Test]
    public async Task a_spill_file_the_delegate_wrote_itself_is_used_as_is()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        var spillPath = Path.Combine(
            workspace.Path, ".antiphon", $"task-{DelegationReportFormatter.Short(task.Id)}.md");
        Directory.CreateDirectory(Path.GetDirectoryName(spillPath)!);
        await File.WriteAllTextAsync(spillPath, "THE DELEGATE'S OWN FULL DETAIL");

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), new string('z', 25_000));
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.ResultFilePath.ShouldBe(spillPath);
        (await File.ReadAllTextAsync(spillPath))
            .ShouldBe("THE DELEGATE'S OWN FULL DETAIL", "the delegate's own file must not be overwritten");
    }

    [Test]
    public async Task the_completion_note_is_delivered_into_the_parents_session()
    {
        // The whole point: the caller learns the outcome without reading a transcript.
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId);

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Rewrote the section. 34 lines changed.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var queued = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == parentSessionId)
            .ToListAsync();

        queued.Count.ShouldBe(1);
        queued[0].Origin.ShouldBe(QueuedMessageOrigin.Delegation);
        queued[0].ConversationKey.ShouldBe($"task:{task.RootTaskId:N}", "same-root results coalesce");
        queued[0].Body.ShouldContain("Rewrote the section. 34 lines changed.");
        queued[0].Body.ShouldContain(DelegationReportFormatter.Short(task.Id));
        queued[0].Body.Contains('\r').ShouldBeFalse("a CR mid-body would submit the fragment before it");
    }

    /// <summary>
    /// The 2026-08-10 live miss, at its exact size, through the SHIPPED settings.
    ///
    /// Task 0b0f558c stored a complete 5 368-character report and an EMPTY ResultFilePath, and its
    /// caller received a head+tail splice joined mid-word. Nothing had excerpted it — with
    /// ReplyInlineMaxChars at 20 000, FitReport returned the report untouched and
    /// ResolveSpillFileAsync returned null before doing anything, so a 5.4 KB body went straight to
    /// a pty that drops whole 1024-byte chunks out of the middle of anything much over 4 300
    /// characters. The ceiling now sits under that cliff, so this size spills and the caller gets a
    /// small, clearly-marked excerpt that names where the rest lives.
    /// </summary>
    [Test]
    public async Task a_five_kilobyte_report_spills_and_the_caller_gets_a_marked_excerpt()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId);
        var shipped = new DelegationSettings();

        // The live-miss report: a recognisable opening and a recognisable conclusion.
        var report = "Both commits confirmed on origin/master. "
            + string.Join(" ", Enumerable.Range(0, 700).Select(i => $"detail{i:D4}"))
            + " Final state: git status clean, HEAD == origin/master == a667cbcc.";
        report.Length.ShouldBeGreaterThan(shipped.PtyInlineSafeChars, "this must be a body the pty could mangle");

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(settings: shipped).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);

        settled.Result.ShouldBe(report, "the task row always keeps the untouched original");
        settled.ResultFilePath.ShouldNotBeNull("a report this size must have somewhere real to point");
        File.Exists(settled.ResultFilePath).ShouldBeTrue();
        (await File.ReadAllTextAsync(settled.ResultFilePath!)).ShouldBe(report);

        // Scoped to this task's parent session — the fixture's database is shared.
        var note = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == parentSessionId)
            .SingleAsync();

        note.Body.Length.ShouldBeLessThanOrEqualTo(
            shipped.PtyInlineSafeChars,
            "what we actually type must be small enough for the terminal to carry intact");
        note.Body.ShouldContain("EXCERPT", customMessage: "the caller must be told this is not the whole report");
        note.Body.ShouldContain(settled.ResultFilePath!, customMessage: "and where the whole report is");
        note.Body.ShouldContain("Both commits confirmed", customMessage: "the opening survives");
        note.Body.ShouldContain("a667cbcc", customMessage: "and so does the conclusion");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2137_Legacy_spill_requires_a_complete_caller_receipt(bool truncate)
    {
        using var workspace = new TempWorkspace();
        var parent = await SeedSessionAsync(workspace.Path);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent);
        using var factory = NewDeliveryFactory();
        var terminal = AttachTerminal(factory, parent);
        if (truncate)
        {
            terminal.OnSubmitted = async submitted =>
            {
                await SeedEntryAsync(parent, TranscriptKinds.UserPrompt, submitted[..250], DateTime.UtcNow);
                await SeedEntryAsync(parent, TranscriptKinds.TurnEnd, null, DateTime.UtcNow);
            };
        }
        await SeedParentHistoryAsync(parent);
        var report = LegacySpillReport();
        await SeedTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(factory, settings: new DelegationSettings()).OnTurnEndAsync(session, CancellationToken.None);
        await Queue(factory).FlushSessionAsync(parent, CancellationToken.None);

        await using var verify = CreateContext();
        var spill = await AssertLegacySpillAsync(verify, task, report);
        var note = await verify.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceTaskId == task.Id);
        note.AgentSessionId.ShouldBe(parent);
        note.ContentDigest.ShouldBe(DelegationNoteDigest.Compute(report));
        note.Body.ShouldContain("EXCERPT");
        note.Body.ShouldContain(spill);
        note.Body.ShouldContain("First line of the legacy report.");
        note.Body.ShouldContain("Last line of the legacy report.");
        terminal.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(note.Body);
        var floor = note.LastDeliveryBaselineSequence.ShouldNotBeNull();
        var receipt = (await verify.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == parent && t.Kind == TranscriptKinds.UserPrompt && t.Sequence > floor)
            .ToListAsync()).ShouldHaveSingleItem();

        if (truncate)
        {
            receipt.Text.ShouldBe(note.Body[..250]);
            note.DeliveryVerdict.ShouldBe(DeliveryVerdict.Truncated, "a matching head alone must not confirm the spilled reply");
            note.Status.ShouldBe(QueuedMessageStatus.Pending);
            note.SentAt.ShouldBeNull();
        }
        else
        {
            receipt.Text.ShouldBe(note.Body);
            note.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
            note.Status.ShouldBe(QueuedMessageStatus.Sent);
            note.SentAt.ShouldNotBeNull();
        }
    }

    [Test]
    public async Task C2137_Legacy_spill_survives_a_caller_enqueue_failure()
    {
        using var workspace = new TempWorkspace();
        var parent = await SeedSessionAsync(workspace.Path);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent);
        var fault = new CallerNoteInsertFault(task.Id);
        using var factory = NewDeliveryFactory(saveInterceptor: fault);
        var terminal = AttachTerminal(factory, parent);
        await SeedParentHistoryAsync(parent);
        var report = LegacySpillReport();
        await SeedTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(factory, settings: new DelegationSettings()).OnTurnEndAsync(session, CancellationToken.None);
        await Queue(factory).FlushSessionAsync(parent, CancellationToken.None);

        fault.Throws.ShouldBe(1);
        await using var verify = CreateContext();
        await AssertLegacySpillAsync(verify, task, report);
        (await verify.SessionQueuedMessages.AnyAsync(m => m.SourceTaskId == task.Id)).ShouldBeFalse();
        (await verify.TranscriptEntries.CountAsync(t => t.AgentSessionId == parent && t.Kind == TranscriptKinds.UserPrompt))
            .ShouldBe(1, "only the seeded caller prompt exists");
        terminal.SubmittedBodies.ShouldBeEmpty();
    }

    private static string LegacySpillReport() =>
        "First line of the legacy report. " + new string('x', 5_000) + " Last line of the legacy report.";

    private static async Task<string> AssertLegacySpillAsync(AppDbContext db, AgentTask task, string report)
    {
        var settled = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(report);
        var path = Path.Combine(task.WorkingDirectory, ".antiphon", $"task-{DelegationReportFormatter.Short(task.Id)}.md");
        settled.ResultFilePath.ShouldBe(path);
        (await File.ReadAllTextAsync(path)).ShouldBe(report);
        return path;
    }

    private sealed class CallerNoteInsertFault(Guid taskId) : SaveChangesInterceptor
    {
        public int Throws { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (data.Context!.ChangeTracker.Entries<SessionQueuedMessage>().Any(e =>
                e.State == EntityState.Added && e.Entity.SourceTaskId == taskId && e.Entity.Origin == QueuedMessageOrigin.Delegation))
            {
                Throws++;
                throw new IOException("caller note insert refused");
            }
            return ValueTask.FromResult(result);
        }
    }

    [Test]
    public async Task a_task_with_no_parent_session_settles_without_delivering_anywhere()
    {
        // The manual entry point: the result lands on the board only.
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId: null);

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Succeeded);
        // Scoped to THIS task — the fixture's database is shared, so a global count would pick up
        // rows other tests legitimately left behind.
        var shortId = DelegationReportFormatter.Short(task.Id);
        (await verify.SessionQueuedMessages.CountAsync(m => m.Body.Contains(shortId))).ShouldBe(0);
    }

    [Test]
    public async Task token_spend_is_rolled_up_onto_the_task()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.", inputTokens: 50_000, outputTokens: 4_000);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.TokensIn.ShouldBe(50_000);
        settled.TokensOut.ShouldBe(4_000);
        settled.CostUsd.ShouldBeGreaterThan(0m, "the per-root ceiling can only work if spend is recorded");
        settled.CostPricingVersion.ShouldBe(
            DelegationCost.PricingVersion, "a freshly priced row must not read as a legacy estimate");
    }

    [Test]
    public async Task a_stage_task_settlement_writes_a_delegate_row_with_copied_cost()
    {
        using var workspace = new TempWorkspace();
        var followUpOf = Guid.NewGuid();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.Role = AgentTaskRole.Review;
            t.Stage = OrchestrationStage.Review;
            t.FollowUpOfTaskId = followUpOf;
            t.DispatchedAt = DateTime.UtcNow.AddMinutes(-8);
        });

        var finding = DelegationReportFormatter.FindingToken(task.Id, "found") + " hole in Foo.cs";
        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            $"No blocking defects.\n{finding}",
            inputTokens: 50_000, outputTokens: 4_000);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        var row = await verify.StageOutcomes.SingleAsync(o => o.StageTaskId == task.Id);
        row.Stage.ShouldBe(OrchestrationStage.Review);
        row.Outcome.ShouldBe(StageOutcomeKind.Found);
        row.Source.ShouldBe(StageOutcomeSource.Delegate);
        row.SubjectTaskId.ShouldBe(followUpOf);
        row.CostUsd.ShouldBe(settled.CostUsd);
        row.TokensIn.ShouldBe(50_000);
        row.TokensOut.ShouldBe(4_000);
        row.Detail.ShouldContain("hole in Foo.cs");
        row.DurationSeconds.ShouldBeGreaterThanOrEqualTo(480);
        settled.CostUsd.ShouldBeGreaterThan(0m);
    }

    [Test]
    public async Task a_stage_task_without_a_finding_line_is_unreported()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.Role = AgentTaskRole.Test;
            t.Stage = OrchestrationStage.Verify;
        });

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "142 passed.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var row = await verify.StageOutcomes.SingleAsync(o => o.StageTaskId == task.Id);
        row.Outcome.ShouldBe(StageOutcomeKind.Unreported);
        row.Source.ShouldBe(StageOutcomeSource.Delegate);
        row.Stage.ShouldBe(OrchestrationStage.Verify);
    }

    [Test]
    public async Task a_task_without_stage_writes_no_outcome_row()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Rewrote the section.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.StageOutcomes.CountAsync(o => o.StageTaskId == task.Id)).ShouldBe(0);
    }

    [Test]
    public async Task the_three_input_counters_are_kept_apart_and_priced_apart()
    {
        // CARD-0023: collapsing them and applying the input rate to the total prices a cache READ
        // — about a tenth of base input — as fresh input. Claude Code re-reads its whole cached
        // prefix every turn, so that term dominates and the run reads ~10x its real cost.
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.",
            inputTokens: 1_000, outputTokens: 2_000,
            cacheReadTokens: 5_000_000, cacheCreationTokens: 100_000);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.TokensIn.ShouldBe(1_000, "TokensIn is UNCACHED input — the cache counters have their own columns");
        settled.CacheReadTokens.ShouldBe(5_000_000);
        settled.CacheCreationTokens.ShouldBe(100_000);
        settled.TokensOut.ShouldBe(2_000);

        // Whatever the rates are, the same tokens billed as fresh input must cost far more.
        var spend = new TokenSpend(
            settled.TokensIn, settled.CacheReadTokens, settled.CacheCreationTokens, settled.TokensOut);
        var collapsed = new TokenSpend(spend.TotalInputTokens, 0, 0, spend.OutputTokens);
        var pricing = new DelegationPricingSettings();
        var asFreshInput = DelegationCost.Estimate(pricing, settled.ModelLevel, collapsed, DateTime.UtcNow);

        settled.CostUsd.ShouldBeLessThan(asFreshInput / 5m, "cache reads must not be priced as fresh input");
        settled.CostUsd.ShouldBe(
            DelegationCost.Estimate(pricing, settled.ModelLevel, spend, settled.CompletedAt!.Value));
    }

    [Test]
    public async Task a_grok_turn_whose_last_segment_is_empty_defers_then_warns()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        var settings = new DelegationSettings { ReplyInlineMaxChars = 20_000, FinalMessageGraceSeconds = 120 };
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var service = CreateService(settings: settings, timeProvider: clock);
        var promptId = Guid.NewGuid().ToString("D");
        var marker = DelegationReportFormatter.TaskMarker(task.Id);

        await using (var db = CreateContext())
        {
            var seq = 0L;
            db.TranscriptEntries.Add(NewEntry(sessionId, ++seq, TranscriptKinds.UserPrompt, marker + "\n\nDo the thing."));
            var narration = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText, "I'll start by reading the spec.");
            narration.ApiCallId = $"{promptId}:0";
            db.TranscriptEntries.Add(narration);
            var end = NewEntry(sessionId, ++seq, TranscriptKinds.TurnEnd, null);
            end.StopReason = TranscriptKinds.StopReasons.EndTurn;
            end.ApiCallId = $"{promptId}:1";
            db.TranscriptEntries.Add(end);
            await db.SaveChangesAsync();
        }

        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await using (var mid = CreateContext())
        {
            (await mid.AgentTasks.SingleAsync(t => t.Id == task.Id))
                .Status.ShouldBe(AgentTaskStatus.Dispatched, "last segment is empty — CARD-0046 defers");
        }

        clock.Advance(TimeSpan.FromSeconds(121));
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(
            AgentTaskStatus.Dispatched,
            "CARD-0248: an empty last Grok segment past the grace is nudged, not settled on narration");
        stored.ReportNudgedAt.ShouldNotBeNull();
        stored.Result.ShouldBeNull();
        stored.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Legacy);
    }

    [Test]
    public async Task Grok_native_usage_prices_only_billed_input()
    {
        using var workspace = new TempWorkspace();
        var dispatchedAt = new DateTime(2026, 11, 22, 6, 0, 0, DateTimeKind.Utc);
        var settledAt = dispatchedAt.AddMinutes(40);
        var clock = new FakeTimeProvider(settledAt);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.Id = Guid.Parse("d4e9f133-fed9-4c3c-913f-e7a7c439bf8c");
            t.RootTaskId = t.Id;
            t.AgentKind = AgentKind.Grok;
            t.CreatedAt = dispatchedAt;
            t.DispatchedAt = dispatchedAt;
        });

        await using (var db = CreateContext())
        {
            var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
            session.AgentKind = AgentKind.Grok;
            var occupancy = NewEntry(sessionId, 225, TranscriptKinds.CompactBoundary, null);
            occupancy.Timestamp = dispatchedAt.AddMinutes(20);
            occupancy.InputTokens = 42_631;
            var report = NewEntry(sessionId, 422, TranscriptKinds.AssistantText,
                "Done.\n" + DelegationReportFormatter.ReportToken(task.Id, "done"));
            report.ApiCallId = "final";

            // The three in-window usage totals come from the recorded Grok task. The repeated
            // call and the two out-of-window rows exercise deduplication and both clock bounds.
            db.TranscriptEntries.AddRange(
                Usage(1, TranscriptKinds.ToolResult, "at-dispatch", dispatchedAt, 900, 0, 90),
                NewEntry(sessionId, 2, TranscriptKinds.UserPrompt, DelegationReportFormatter.TaskMarker(task.Id)),
                Usage(8, TranscriptKinds.TurnEnd, "first", dispatchedAt.AddMinutes(1), 72_971, 36_608, 835),
                Usage(9, TranscriptKinds.ToolResult, "first", dispatchedAt.AddMinutes(1), 72_971, 36_608, 835),
                occupancy,
                Usage(415, TranscriptKinds.TurnEnd, "second", dispatchedAt.AddMinutes(32), 18_038_756, 17_208_960, 109_672),
                report,
                Usage(423, TranscriptKinds.TurnEnd, "final", settledAt, 512_712, 503_424, 982),
                Usage(432, TranscriptKinds.ToolResult, "after-settlement", settledAt.AddSeconds(1), 800, 0, 80));
            await db.SaveChangesAsync();
        }

        var billable = new TokenSpend(875_447, 17_748_992, 0, 111_489);
        DelegationCost.Estimate(new DelegationPricingSettings(), task.ModelLevel, billable, settledAt, AgentKind.Grok)
            .ShouldBe(11.294324m);

        await CreateService(timeProvider: clock).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.CompletedAt.ShouldBe(settledAt);
        settled.CostUsd.ShouldBe(11.294324m, "cached reads and context occupancy must not be billed as fresh input");
        settled.TokensIn.ShouldBe(billable.InputTokens);
        settled.CacheReadTokens.ShouldBe(billable.CacheReadTokens);
        settled.CacheCreationTokens.ShouldBe(billable.CacheCreationTokens);
        settled.TokensOut.ShouldBe(billable.OutputTokens);

        TranscriptEntry Usage(long sequence, string kind, string callId, DateTime timestamp,
            int input, int cached, int output)
        {
            var entry = NewEntry(sessionId, sequence, kind, null);
            entry.ApiCallId = callId;
            entry.Timestamp = timestamp;
            entry.InputTokens = input;
            entry.CacheReadTokens = cached;
            entry.CacheCreationTokens = 0;
            entry.OutputTokens = output;
            if (kind == TranscriptKinds.TurnEnd)
                entry.StopReason = TranscriptKinds.StopReasons.EndTurn;
            return entry;
        }
    }

    [Test]
    public async Task grok_per_segment_ids_on_text_rows_do_not_double_count_turn_usage()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.AgentKind = AgentKind.Grok);
        var promptId = Guid.NewGuid().ToString("D");
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        var now = DateTime.UtcNow;

        await using (var db = CreateContext())
        {
            var seq = 0L;
            db.TranscriptEntries.Add(NewEntry(sessionId, ++seq, TranscriptKinds.UserPrompt, marker));
            var seg0 = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText, "narration");
            seg0.ApiCallId = $"{promptId}:0";
            seg0.Timestamp = now;
            db.TranscriptEntries.Add(seg0);
            var seg1 = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText,
                "Done.\n" + DelegationReportFormatter.ReportToken(task.Id, "done"));
            seg1.ApiCallId = $"{promptId}:1";
            seg1.Timestamp = now;
            db.TranscriptEntries.Add(seg1);
            var end = NewEntry(sessionId, ++seq, TranscriptKinds.TurnEnd, null);
            end.StopReason = TranscriptKinds.StopReasons.EndTurn;
            end.ApiCallId = $"{promptId}:1";
            end.Timestamp = now;
            end.InputTokens = 760_400;
            end.OutputTokens = 12_300;
            end.CacheReadTokens = 742_000;
            end.CacheCreationTokens = 61_500;
            db.TranscriptEntries.Add(end);
            await db.SaveChangesAsync();
        }

        await using (var db = CreateContext())
        {
            var spend = await DelegationUsageRollup.ForSessionAsync(
                new TranscriptUsageReader(db), sessionId, task.AgentKind,
                task.DispatchedAt, DateTime.UtcNow.AddMinutes(1), CancellationToken.None);
            spend.InputTokens.ShouldBe(18_400, "segment ids on text rows have no usage — the TurnEnd is priced once");
            spend.OutputTokens.ShouldBe(12_300);
            spend.CacheReadTokens.ShouldBe(742_000);
            spend.CacheCreationTokens.ShouldBe(61_500);
        }

        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);
        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.CostUsd.ShouldBe(0.604600m);
        settled.TokensIn.ShouldBe(18_400);
    }

    [Test]
    public async Task a_grok_delegates_spend_is_priced_at_grok_rates_not_at_the_claude_rung_it_shares()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.AgentKind = AgentKind.Grok;
            t.ModelLevel = AgentModelLevel.Frontier;
        });

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.",
            inputTokens: 760_400, outputTokens: 12_300,
            cacheReadTokens: 742_000, cacheCreationTokens: 61_500);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.CostPricingVersion.ShouldBe(3, "corrected Grok estimates have their own pricing version");

        var spend = new TokenSpend(
            settled.TokensIn, settled.CacheReadTokens, settled.CacheCreationTokens, settled.TokensOut);
        var pricing = new DelegationPricingSettings();

        // xAI published list (docs.x.ai/docs/models, 2026-08-18), grok-4.6 sub-200k:
        // 18,400 x $2 + 742,000 x $0.50 + 61,500 x $2 + 12,300 x $6, per million.
        settled.CostUsd.ShouldBe(0.604600m);
        settled.CostUsd.ShouldBe(
            DelegationCost.Estimate(pricing, settled.ModelLevel, spend, settled.CompletedAt!.Value, AgentKind.Grok));

        var asClaude = DelegationCost.Estimate(pricing, settled.ModelLevel, spend, settled.CompletedAt!.Value);
        asClaude.ShouldBe(2.309750m);
        settled.CostUsd.ShouldBeLessThan(
            asClaude / 3m, "pricing Grok on the fable rung is the overstatement this slice removes");
    }

    /// <summary>
    /// The other half of the contract: a Claude task settles at exactly the figure it did before
    /// the kind overlay existed. <see cref="AgentKind.ClaudeCode"/> is the column's default, so
    /// this is also what every stored row written before S2 prices at.
    /// </summary>
    [Test]
    public async Task a_claude_delegates_spend_is_unmoved_by_the_kind_overlay()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.",
            inputTokens: 18_400, outputTokens: 12_300,
            cacheReadTokens: 742_000, cacheCreationTokens: 61_500);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.AgentKind.ShouldBe(AgentKind.ClaudeCode, "the seeded default — nothing opted this task in");

        var spend = new TokenSpend(
            settled.TokensIn, settled.CacheReadTokens, settled.CacheCreationTokens, settled.TokensOut);
        // The kind-free overload IS the pre-CARD-0084 call. Same task, same number.
        settled.CostUsd.ShouldBe(DelegationCost.Estimate(
            new DelegationPricingSettings(), settled.ModelLevel, spend, settled.CompletedAt!.Value));
    }

    [Test]
    public async Task usage_repeated_across_one_api_calls_entries_is_counted_once()
    {
        // Every JSONL line of one API call repeats that call's usage verbatim. Summing per entry
        // multiplied the measured session by ~1.8x on top of the mispricing — and ~3x across the
        // whole dev database.
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.",
            inputTokens: 700, outputTokens: 400,
            cacheReadTokens: 90_000, cacheCreationTokens: 3_000,
            entriesPerApiCall: 4);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.TokensIn.ShouldBe(700, "four entries, one API call — the usage is the call's, not each line's");
        settled.CacheReadTokens.ShouldBe(90_000);
        settled.CacheCreationTokens.ShouldBe(3_000);
        settled.TokensOut.ShouldBe(400);
    }

    [Test]
    public async Task spend_from_before_the_task_was_dispatched_is_not_charged_to_it()
    {
        // A warm pool delegate's session outlives its first task, and a session can adopt another's
        // transcript entirely (CARD-0006) — so a whole-session sum bills one task for another's
        // tokens, twice over against the per-root ceiling.
        using var workspace = new TempWorkspace();
        // Dispatched ten minutes ago, so both turns sit unambiguously on their side of the bound
        // (settle's upper bound is "now").
        var dispatched = DateTime.UtcNow.AddMinutes(-10);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.DispatchedAt = dispatched);

        await SeedTurnAsync(
            sessionId, "an earlier task in this same session", "That one is finished.",
            inputTokens: 900_000, outputTokens: 40_000, cacheReadTokens: 8_000_000,
            timestamp: dispatched.AddMinutes(-5));
        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.",
            inputTokens: 300, outputTokens: 120, cacheReadTokens: 45_000,
            timestamp: dispatched.AddMinutes(1));
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.TokensIn.ShouldBe(300, "only this task's own window counts");
        settled.CacheReadTokens.ShouldBe(45_000);
        settled.TokensOut.ShouldBe(120);
    }

    // ---- the walk-back is bounded at dispatch, and compaction's records are not prompts ---------

    /// <summary>
    /// The 2026-08-14 live miss, replayed at its measured record order (session c8d07c43, task
    /// bcc982b7; fbcd6af2 / 861eaefb is the same shape 14 minutes later).
    ///
    /// A brief routed to a still-warm delegate is preceded by a focused <c>/compact</c>, so for the
    /// minutes that compaction takes the newest TurnEnd on the session is still the PREVIOUS task's.
    /// Every AssistantText re-runs extraction (AgentSessionRuntime :219 → :350), so that stale turn
    /// — a real, complete report, for a different task — was read as an unattributable report for
    /// THIS one. The incident it raised is what <c>FailNeverStartedAsync</c> acts on, and it killed
    /// the task at the 10-minute mark while the delegate was still working; it later left finished
    /// work uncommitted. The brief was never mangled: it is sitting intact at seq 137.
    /// </summary>
    [Test]
    public async Task a_turn_that_ended_before_this_task_was_dispatched_is_not_a_report_for_it()
    {
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var dispatched = DateTime.UtcNow.AddMinutes(-10);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => { t.AgentId = agentId; t.DispatchedAt = dispatched; });

        await SeedWarmReuseAfterCompactionAsync(sessionId, dispatched, task.Id);

        // The delegate is working: its narration, not a turn end. This is the call that fired.
        await SeedEntryAsync(
            sessionId, TranscriptKinds.AssistantText, "Now implementing slice 2.",
            dispatched.AddMinutes(4));
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Dispatched, "the delegate is still working");
        stored.Result.ShouldBeNull("the previous task's report is not this task's");

        (await verify.AgentIncidents.AnyAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateReportUncorrelated))
            .ShouldBeFalse(
                "a turn that ended before this task was dispatched is not an unattributable report "
                + "— and that incident is what the 10-minute watchdog kills the task on");
    }

    /// <summary>
    /// The other half: once the delegate really does end a turn, the walk-back has to reach past
    /// everything the compaction wrote and find the brief. Four USER records sit between them that
    /// nobody typed as a prompt — the raw echo of the typed command line, the
    /// <c>&lt;command-name&gt;</c> wrapper, the <c>&lt;local-command-stdout&gt;</c> result and the
    /// synthetic continuation prompt (CARD-0041).
    /// </summary>
    [Test]
    public async Task a_report_after_the_reuse_compaction_settles_against_the_brief()
    {
        using var workspace = new TempWorkspace();
        var dispatched = DateTime.UtcNow.AddMinutes(-10);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.DispatchedAt = dispatched);
        const string report = "Shipped and pushed — 3 commits. 187 passed, 0 failed.";

        await SeedWarmReuseAfterCompactionAsync(sessionId, dispatched, task.Id);
        await SeedResponseAsync(
            sessionId, report, dispatched.AddMinutes(5), DelegationReportFormatter.TaskMarker(task.Id));
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(report);
    }

    /// <summary>
    /// The same records, but written by a delegate that compacted itself MID-task — after its
    /// brief, to make room to finish. Nothing bounds that one out, so the walk-back must skip the
    /// records rather than stop at them, or the report lands on the raw <c>/compact</c> line and
    /// the task dies unattributable with the brief three records further back.
    /// </summary>
    [Test]
    public async Task a_compaction_the_delegate_runs_mid_task_still_settles_against_the_brief()
    {
        using var workspace = new TempWorkspace();
        var dispatched = DateTime.UtcNow.AddMinutes(-20);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.DispatchedAt = dispatched);
        const string report = "Verdict: keep as is. The guard is sound.";

        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            DelegationReportFormatter.TaskMarker(task.Id) + "\n\nReview the move guard.",
            dispatched.AddMinutes(1));
        await SeedEntryAsync(
            sessionId, TranscriptKinds.AssistantText, "Reading the spec.", dispatched.AddMinutes(2));
        await SeedCompactionRecordsAsync(
            sessionId, dispatched.AddMinutes(5), "/compact Keep only the review context.");
        await SeedResponseAsync(
            sessionId, report, dispatched.AddMinutes(8), DelegationReportFormatter.TaskMarker(task.Id));

        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(report, "the report is the turn-ending response, not the /compact line");
    }

    /// <summary>
    /// The gate the bound must not weaken: a human typing in the delegate's terminal AFTER dispatch
    /// is still an unattributable report, and still has to be loud (CARD-0003).
    /// </summary>
    [Test]
    public async Task an_unmarked_turn_after_dispatch_is_still_an_uncorrelated_report()
    {
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var dispatched = DateTime.UtcNow.AddMinutes(-10);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => { t.AgentId = agentId; t.DispatchedAt = dispatched; });

        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt, "the brief, with its head eaten",
            dispatched.AddMinutes(1));
        await SeedResponseAsync(sessionId, "Done — here is the report.", dispatched.AddMinutes(2));
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        (await verify.AgentIncidents.AnyAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateReportUncorrelated))
            .ShouldBeTrue();
    }

    // ---- CARD-0135: a queued brief is a turn prompt, for settlement too ----------------------

    [Test]
    public async Task a_turn_opened_by_a_queued_brief_settles_the_task()
    {
        using var workspace = new TempWorkspace();
        var dispatched = DateTime.UtcNow.AddMinutes(-10);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.DispatchedAt = dispatched);
        const string report = "Added Fizz(int) in Numbers.cs (+11 lines). 142 passed, 0 failed.";

        await SeedEntryAsync(
            sessionId, TranscriptKinds.QueuedUserPrompt,
            DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            dispatched.AddMinutes(1));
        await SeedResponseAsync(
            sessionId, report, dispatched.AddMinutes(2), DelegationReportFormatter.TaskMarker(task.Id));
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(report);
    }

    [Test]
    public async Task a_queued_prompt_after_the_brief_caps_the_report_window()
    {
        // CARD-0068 discipline across both kinds: the nextPrompt cap is computed over the same
        // span the walk-back reads. Without QueuedUserPrompt in that span the later assistant
        // text (same batch, after the queued row) would be attributed to the brief.
        using var workspace = new TempWorkspace();
        var dispatched = DateTime.UtcNow.AddMinutes(-10);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.DispatchedAt = dispatched);
        const string report = "The report that belongs to this brief.";
        const string later = "Later-turn text that must not be attributed to the brief.";

        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            dispatched.AddMinutes(1));
        await SeedEntryAsync(
            sessionId, TranscriptKinds.AssistantText,
            ApplyClosingVerdict(DelegationReportFormatter.TaskMarker(task.Id), report, true),
            dispatched.AddMinutes(2));
        await SeedEntryAsync(sessionId, TranscriptKinds.TurnEnd, null, dispatched.AddMinutes(2));
        await SeedEntryAsync(
            sessionId, TranscriptKinds.QueuedUserPrompt,
            "a completion note that queued while the brief's turn was ending",
            dispatched.AddMinutes(3));
        await SeedEntryAsync(sessionId, TranscriptKinds.AssistantText, later, dispatched.AddMinutes(3));

        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(report);
        settled.Result.ShouldNotContain(later);
    }

    [Test]
    public async Task a_queued_prompt_without_the_marker_is_an_uncorrelated_report_not_a_settle_on_the_brief()
    {
        // Verdict §4 / D8's second direction: today the walk-back skips the queued row and
        // settles the task on a turn that answered something else (a completion note, a human
        // message). Widening lands on the queued row, the marker gate fails, and the turn is
        // an honest UncorrelatedReport.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var dispatched = DateTime.UtcNow.AddMinutes(-10);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => { t.AgentId = agentId; t.DispatchedAt = dispatched; });

        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            dispatched.AddMinutes(1));
        await SeedEntryAsync(
            sessionId, TranscriptKinds.QueuedUserPrompt,
            "a completion note from a child, no task marker",
            dispatched.AddMinutes(2));
        await SeedResponseAsync(sessionId, "Someone else's answer.", dispatched.AddMinutes(3));
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .Status.ShouldBe(AgentTaskStatus.Dispatched, "must not settle on a turn that answered the note");
        (await verify.AgentIncidents.AnyAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateReportUncorrelated))
            .ShouldBeTrue();
    }

    [Test]
    public async Task a_task_notification_is_still_a_notification_not_a_queued_turn_prompt()
    {
        // Guards CARD-0046 slice 4: a <task-notification> is a typed USER record, never a
        // queued_command attachment, and span.Notifications must keep seeing it after the
        // QueuedUserPrompt widening.
        using var workspace = new TempWorkspace();
        var dispatched = DateTime.UtcNow.AddMinutes(-10);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.DispatchedAt = dispatched);
        var at = dispatched.AddMinutes(1);

        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.", at);
        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            $"{TranscriptKinds.TaskNotificationPrefix}\n<summary>done</summary>\n</task-notification>",
            at);
        await SeedEntryAsync(
            sessionId, TranscriptKinds.QueuedUserPrompt, "a queued completion note", at);

        await using var db = CreateContext();
        var span = await TranscriptPromptSpan.LoadAsync(new TranscriptPromptSpanStore(db), new EfUnitOfWork(db), sessionId, dispatched, CancellationToken.None);
        span.Notifications.ShouldHaveSingleItem().Text.ShouldContain("<task-notification>");
        span.TurnPrompts.Count.ShouldBe(2);
        span.TurnPrompts.ShouldNotContain(p => p.Text != null && p.Text.Contains("<task-notification>"));
        span.TurnPrompts.ShouldContain(p => p.Kind == TranscriptKinds.QueuedUserPrompt);
        span.TurnPrompts.ShouldContain(p => p.Kind == TranscriptKinds.UserPrompt);
    }

    // ---- a turn that launched background subagents is not finished (CARD-0046 slice 4) ----------

    /// <summary>
    /// The 26421cf2 case (session ac09cffd, seqs 1-35). A Review delegate fanned out four
    /// background <c>Agent</c> calls, each answered instantly with "Async agent launched
    /// successfully", wrote "Four review agents are running in parallel — …" and ended its turn FOR
    /// REAL (seq 18 text, seq 19 TurnEnd, one ApiCallId — this one is not the split shape, so
    /// slice 1 does not help it). Settlement harvested the announcement at 07:44:10, priced the
    /// task and released the delegate; the actual 6 195-character verdict was written at 07:48:06
    /// into a task that no longer existed.
    /// </summary>
    [Test]
    public async Task a_turn_that_launched_background_agents_does_not_settle_on_its_announcement()
    {
        using var workspace = new TempWorkspace();
        var dispatched = DateTime.UtcNow.AddMinutes(-5);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.DispatchedAt = dispatched);

        var launched = await SeedSubagentFanOutAsync(sessionId, dispatched, task.Id);
        launched.Count.ShouldBe(4);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(
            AgentTaskStatus.Dispatched, "the work was handed to subagents, not done");
        stored.Result.ShouldBeNull();
    }

    /// <summary>
    /// The hazard slice 4 creates and must close in the same commit: each notification arrives as a
    /// USER record and ends a turn of its own, so with notifications left in the walk-back the
    /// marker gate fails on every one of them, an incident is raised, and the delivery watchdog
    /// kills the task at ten minutes — the exact death this whole change exists to stop.
    /// </summary>
    [Test]
    public async Task a_task_notification_turn_is_not_an_uncorrelated_report()
    {
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var dispatched = DateTime.UtcNow.AddMinutes(-5);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => { t.AgentId = agentId; t.DispatchedAt = dispatched; });

        var launched = await SeedSubagentFanOutAsync(sessionId, dispatched, task.Id);
        await SeedSubagentNotificationAsync(
            sessionId, launched[2], "The allocator review came back clean.", dispatched.AddMinutes(2), task.Id);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .Status.ShouldBe(AgentTaskStatus.Dispatched, "three of four are still running");
        (await verify.AgentIncidents.AnyAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateReportUncorrelated))
            .ShouldBeFalse("the brief still owns this span — a notification is not a prompt");
    }

    /// <summary>
    /// All four report, the delegate folds them into a verdict, and THAT settles the task — once.
    /// Pairing is by the <c>toolu_…</c> id each notification names, so three of four is
    /// unambiguously "one still running" rather than a count that could be satisfied by anything.
    /// </summary>
    [Test]
    public async Task the_last_subagent_notification_settles_the_task_with_the_verdict()
    {
        using var workspace = new TempWorkspace();
        var dispatched = DateTime.UtcNow.AddMinutes(-6);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.DispatchedAt = dispatched);
        const string verdict = "Verdict: keep as is — no real problem found.";
        var service = CreateService();

        var launched = await SeedSubagentFanOutAsync(sessionId, dispatched, task.Id);
        for (var i = 0; i < 3; i++)
        {
            await SeedSubagentNotificationAsync(
                sessionId, launched[i], $"Reviewer {i} came back clean.",
                dispatched.AddMinutes(2 + i), task.Id);
            await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        }

        await using (var mid = CreateContext())
        {
            (await mid.AgentTasks.SingleAsync(t => t.Id == task.Id))
                .Status.ShouldBe(AgentTaskStatus.Dispatched, "the fourth has not reported");
        }

        await SeedSubagentNotificationAsync(sessionId, launched[3], verdict, dispatched.AddMinutes(5), task.Id);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe(verdict);
        (await verify.AgentTaskEvents.CountAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Completed))
            .ShouldBe(1, "exactly one settlement");
    }

    /// <summary>
    /// A SYNCHRONOUS Agent call returns the subagent's answer as its ToolResult, with no launch
    /// marker on it — the work is already in the turn, so nothing is being waited for.
    /// </summary>
    [Test]
    public async Task a_synchronous_agent_call_settles_normally()
    {
        using var workspace = new TempWorkspace();
        var dispatched = DateTime.UtcNow.AddMinutes(-5);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.DispatchedAt = dispatched);

        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            DelegationReportFormatter.TaskMarker(task.Id) + "\n\nReview the commit.",
            dispatched.AddMinutes(1));
        var toolUseId = $"toolu_{Guid.NewGuid():N}";
        await SeedToolCallAsync(sessionId, TranscriptKinds.AgentToolName, toolUseId, dispatched.AddMinutes(2));
        await SeedEntryAsync(
            sessionId, TranscriptKinds.ToolResult,
            "The subagent's whole answer, returned inline: nothing to fix.", dispatched.AddMinutes(2),
            toolUseId: toolUseId);
        await SeedResponseAsync(
            sessionId, "Verdict: keep as is.", dispatched.AddMinutes(3),
            DelegationReportFormatter.TaskMarker(task.Id));

        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.Result.ShouldBe("Verdict: keep as is.");
    }

    /// <summary>
    /// A background subagent can die without ever notifying, and nothing would come back for the
    /// task. Past the grace it settles on what there is — and says so on all three surfaces, because
    /// "Four review agents are running in parallel" reads exactly like a finished report.
    /// </summary>
    [Test]
    public async Task a_subagent_that_never_reports_settles_after_the_subagent_grace()
    {
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var dispatched = DateTime.UtcNow.AddMinutes(-5);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, parentSessionId: await SeedSessionAsync(workspace.Path),
            configure: t => { t.AgentId = agentId; t.DispatchedAt = dispatched; });
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);

        await SeedSubagentFanOutAsync(sessionId, dispatched, task.Id);
        clock.Advance(TimeSpan.FromMinutes(31));
        await CreateService(timeProvider: clock).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(
            AgentTaskStatus.Succeeded, "the delegate did what it could — stranding it helps nobody");
        settled.Result.ShouldContain("Four review agents are running in parallel");

        var warning = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning
                && e.Detail.Contains("background subagent"));
        warning.Detail.ShouldContain("4 background subagent(s)");

        var incident = await verify.AgentIncidents.SingleAsync(
            i => i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.DelegateSubagentsNeverReported);
        incident.Severity.ShouldBe(AlertSeverity.Warning);

        var note = await verify.SessionQueuedMessages
            .SingleAsync(m => m.AgentSessionId == task.ParentSessionId);
        note.Body.ShouldContain(
            "may be its ANNOUNCEMENT", customMessage: "the CALLER is the one who has to know");
    }

    [Test]
    public async Task a_session_running_no_task_is_ignored()
    {
        using var workspace = new TempWorkspace();
        var sessionId = await SeedSessionAsync(workspace.Path);

        await SeedTurnAsync(sessionId, "just a chat", "sure thing");

        // Must be a clean no-op — every ordinary agent session hits this path on every turn-end.
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);
    }

    // ---- delegate release: pool or retire ----------------------------------------------------

    [Test]
    public async Task a_settled_shared_delegate_goes_warm_instead_of_dying()
    {
        // The whole point of the pool: the next task in this directory takes over a live Claude
        // instead of paying a cold start - so settle must NOT kill it.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, "task-warm");
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path,
            configure: t => { t.Ephemeral = true; t.AgentId = agentId; t.AgentName = "task-warm"; });
        await BindAgentSessionAsync(agentId, sessionId);

        var factory = new TestScopeFactory();
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        factory.Stopper.Killed.ShouldBeEmpty("a warm delegate's session is the asset being kept");
        await using var verify = CreateContext();
        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.Status.ShouldBe(AgentStatus.Idle);
        agent.PoolIdleSince.ShouldNotBeNull();
        agent.PoolReservedForRootTaskId.ShouldBe(
            task.RootTaskId, "reserved for its own run first, so follow-ups keep their context");
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).AgentName
            .ShouldBe("task-warm", "the snapshot keeps naming who ran the work");
    }

    [Test]
    public async Task a_settled_worktree_delegate_still_retires()
    {
        // Its directory dies with the merge - there is nothing for a warm session to sit in.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, "task-wt");
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.Ephemeral = true;
            t.AgentId = agentId;
            t.Workspace = WorkspaceMode.Worktree;
            // No WorktreePath on purpose: merge-back reports Failed (nothing recorded), the task
            // still settles, and release must retire rather than pool.
        });
        await BindAgentSessionAsync(agentId, sessionId);

        var factory = new TestScopeFactory();
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        factory.Stopper.Killed.ShouldBe([sessionId]);
        await using var verify = CreateContext();
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeFalse();
    }

    [Test]
    public async Task a_users_standing_agent_is_never_pooled_or_deleted()
    {
        // Pinning a task to your own agent must not hand that agent to the pool's lifecycle.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, "my-agent", poolDelegate: false);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => { t.Ephemeral = false; t.AgentId = agentId; });
        await BindAgentSessionAsync(agentId, sessionId);

        var factory = new TestScopeFactory();
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        factory.Stopper.Killed.ShouldBeEmpty();
        await using var verify = CreateContext();
        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.PoolIdleSince.ShouldBeNull("a standing agent has no pool state");
    }

    [Test]
    public async Task a_blocked_delegate_keeps_its_session_and_agent()
    {
        // Blocked means the conversation continues - killing the session here would orphan the
        // -Reply path and force a cold retry of work that only needed an answer.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, "task-blocked");
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => { t.Ephemeral = true; t.AgentId = agentId; });
        await BindAgentSessionAsync(agentId, sessionId);

        var factory = new TestScopeFactory();
        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Should negatives throw?");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        factory.Stopper.Killed.ShouldBeEmpty();
        await using var verify = CreateContext();
        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.PoolIdleSince.ShouldBeNull("a Blocked delegate is still MID-conversation, not warm");
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Blocked);
    }

    // ---- CARD-0691 S1: a reported failed verdict releases; a live session keeps its row ---------

    [Test]
    public async Task a_failed_verdict_pools_a_shared_delegate_warm()
    {
        // D-2: the judgement is about the agent, not the verdict. A Shared delegate that reported
        // failure is as reusable as one that reported success; skipping release leaked it Running.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"c691-{Guid.NewGuid():N}");
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => { t.Ephemeral = true; t.AgentId = agentId; });
        await BindAgentSessionAsync(agentId, sessionId);

        var factory = new TestScopeFactory();
        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            "Could not apply S1: the helper is missing.\n" + DelegationReportFormatter.ReportToken(task.Id, "failed"),
            closingVerdict: false);
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Failed);
        factory.Stopper.Killed.ShouldBeEmpty("a failed Shared delegate is pooled, not killed (CARD-0085)");
        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.Status.ShouldBe(AgentStatus.Idle, "a reported failed verdict must release the delegate");
        agent.PoolIdleSince.ShouldNotBeNull();
        agent.PoolReservedForRootTaskId.ShouldBe(task.RootTaskId);
    }

    [Test]
    public async Task a_failed_verdict_stops_a_worktree_delegate()
    {
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"c691-{Guid.NewGuid():N}");
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.Ephemeral = true;
            t.AgentId = agentId;
            t.Workspace = WorkspaceMode.Worktree;
        });
        await BindAgentSessionAsync(agentId, sessionId);

        var factory = new TestScopeFactory();
        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            "Could not apply S1: the helper is missing.\n" + DelegationReportFormatter.ReportToken(task.Id, "failed"),
            closingVerdict: false);
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Failed);
        factory.Stopper.Killed.ShouldBe([sessionId], "a failed Worktree delegate is retired like a succeeded one");
        (await verify.AgentSessions.SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Stopped);
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeFalse("the row goes once the session is terminal");
    }

    [Test]
    public async Task a_kill_that_leaves_the_session_live_keeps_the_row_idle()
    {
        // D-3: the row is the process's only owner. Deleting it on a kill that did not take is the
        // CARD-0221 zombie by construction; keep it Idle for the janitor and say so.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"c691-{Guid.NewGuid():N}");
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.Ephemeral = true;
            t.AgentId = agentId;
            t.Workspace = WorkspaceMode.Worktree;
        });
        await BindAgentSessionAsync(agentId, sessionId);

        var factory = new TestScopeFactory();
        factory.Stopper.StopsSessionsIn = null;
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        factory.Stopper.Killed.ShouldBe([sessionId]);
        await using var verify = CreateContext();
        (await verify.AgentSessions.SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Running);
        var agent = await verify.Agents.SingleOrDefaultAsync(a => a.Id == agentId);
        agent.ShouldNotBeNull("a pool row is never removed while its session is still live");
        agent.Status.ShouldBe(AgentStatus.Idle);
        agent.PoolIdleSince.ShouldNotBeNull();
        agent.PoolReservedForRootTaskId.ShouldBeNull("a worktree delegate is not a warm reuse candidate");
        var incidents = await verify.AgentIncidents
            .Where(i => i.AgentId == agentId && i.Kind == AgentIncidentKind.DelegateReleaseUnresolved)
            .ToListAsync();
        incidents.ShouldHaveSingleItem().SessionId.ShouldBe(sessionId);
        incidents[0].Severity.ShouldBe(AlertSeverity.Error);
    }

    [Test]
    public async Task C691_settlement_through_the_real_session_service_keeps_a_false_kill_owner()
    {
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { ConnectionString = ReplyConnection, AlwaysOn = false });
        await using (var db = CreateContext())
            await db.Agents.Where(a => a.Id == h.AgentId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.IsPoolDelegate, true).SetProperty(a => a.BoardId, (Guid?)null));
        var (task, sessionId) = await SeedDispatchedTaskAsync(h.TempRoot, configure: t =>
        {
            t.AgentId = h.AgentId;
            t.Workspace = WorkspaceMode.Worktree;
        });
        await BindAgentSessionAsync(h.AgentId, sessionId);
        var adapter = new FakeAgentProtocolAdapter { KillResult = false };
        h.Runtime.Register(sessionId, adapter);
        await using var sessionScope = h.Provider.CreateAsyncScope();
        using var factory = new TestScopeFactory(configureServices: services =>
        {
            services.AddSingleton(h.Runtime);
            services.AddSingleton<IDelegateSessionStopper>(sessionScope.ServiceProvider.GetRequiredService<AgentSessionService>());
        });
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.");

        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var agent = await verify.Agents.SingleOrDefaultAsync(a => a.Id == h.AgentId);
        agent.ShouldNotBeNull("a failed kill is not evidence the process ended");
        agent.Status.ShouldBe(AgentStatus.Idle);
        agent.PoolIdleSince.ShouldNotBeNull();
        (await verify.AgentSessions.SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Stopping);
        adapter.KillGenerationCalls.ShouldHaveSingleItem();
        adapter.KillCount.ShouldBe(0);
        adapter.Disposed.ShouldBeFalse();
        await h.Runtime.DisposeSessionAsync(sessionId);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C691_settlement_preserves_an_AlwaysOn_or_standing_pool_delegate(bool alwaysOn)
    {
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { ConnectionString = ReplyConnection, AlwaysOn = alwaysOn });
        await using (var db = CreateContext())
        {
            var row = await db.Agents.SingleAsync(a => a.Id == h.AgentId);
            row.IsPoolDelegate = true;
            row.Status = AgentStatus.Running;
            if (alwaysOn) row.BoardId = null;
            await db.SaveChangesAsync();
        }
        var (task, sessionId) = await SeedDispatchedTaskAsync(h.TempRoot, configure: t =>
        {
            t.AgentId = h.AgentId;
            t.Workspace = WorkspaceMode.Worktree;
        });
        await BindAgentSessionAsync(h.AgentId, sessionId);
        using var factory = new TestScopeFactory();
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.");

        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        factory.Stopper.Killed.ShouldBeEmpty();
        await using var verify = CreateContext();
        var agent = await verify.Agents.SingleAsync(a => a.Id == h.AgentId);
        agent.Status.ShouldBe(AgentStatus.Running);
        agent.PoolIdleSince.ShouldBeNull();
    }

    /// <summary>The pool checks the agent's session pointer - bind it like dispatch would have.</summary>
    private static async Task BindAgentSessionAsync(Guid agentId, Guid sessionId)
    {
        await using var db = CreateContext();
        var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
        agent.PersistentSessionId = sessionId.ToString("D");
        await db.SaveChangesAsync();
    }

    // ---- worktree merge-back on settle -----------------------------------------------------

    [Test]
    public async Task a_succeeded_worktree_task_lands_its_branch_and_says_so_in_the_note()
    {
        using var repo = new ScratchGitRepo("antiphon-reply-merge");
        await repo.CommitFileAsync("README.md", "base\n");
        await repo.GitAsync("branch", "feat/parent");
        var factory = new TestScopeFactory(repo.WorktreeRoot);

        var parentSessionId = await SeedSessionAsync(repo.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(repo.Path, parentSessionId, t =>
        {
            t.Workspace = WorkspaceMode.Worktree;
            t.RepoPath = repo.Path;
            t.MergeTargetRef = "feat/parent";
        });
        await CreateWorktreeForAsync(factory, task);
        await File.WriteAllTextAsync(Path.Combine(TaskWorktreePath(task)!, "feature.md"), "the work\n");

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Wrote feature.md.");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        (await repo.GitReadAsync("show", "feat/parent:feature.md")).ShouldBe("the work\n");
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Merged)).ShouldBeTrue();

        var note = await verify.SessionQueuedMessages
            .SingleAsync(m => m.AgentSessionId == parentSessionId);
        note.Body.ShouldContain("merged → feat/parent", customMessage: "the caller must learn the branch landed");
        note.Body.ShouldContain("git=");
        note.NoteHeader.ShouldContain("report=marked");
    }

    [Test]
    public async Task a_worktree_code_task_with_no_progress_fails_completed_without_progress()
    {
        using var repo = new ScratchGitRepo("antiphon-reply-no-progress");
        await repo.CommitFileAsync("README.md", "base\n");
        var factory = new TestScopeFactory(repo.WorktreeRoot);
        var parentSessionId = await SeedSessionAsync(repo.Path);
        var agentId = await SeedAgentAsync(repo.Path, $"wt-noprog-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(repo.Path, parentSessionId, t =>
        {
            t.Workspace = WorkspaceMode.Worktree;
            t.RepoPath = repo.Path;
            t.Role = AgentTaskRole.Code;
            t.AgentId = agentId;
            t.Ephemeral = true;
            t.MergeTargetRef = "master";
        });
        await CreateWorktreeForAsync(factory, task);
        await BindAgentSessionAsync(agentId, sessionId);
        var worktreePath = TaskWorktreePath(task)!;

        const string report = "I read the code. Nothing to implement yet.";
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Failed);
        settled.FailureCode.ShouldBe(AgentTaskFailureCode.CompletedWithoutProgress);
        settled.Result.ShouldBe(report, "the delegate's report is preserved for diagnosis");
        settled.FailureReason.ShouldContain("no attributable post-dispatch progress");
        settled.FailureReason.ShouldContain(worktreePath);
        settled.FailureReason.ShouldNotContain("0 commits");
        settled.WorktreePath.ShouldBe(worktreePath);
        Directory.Exists(worktreePath).ShouldBeTrue("the unmerged worktree is kept for inspection");

        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Failed
                && e.Detail.Contains("no attributable post-dispatch progress")))
            .ShouldBeTrue();
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Merged))
            .ShouldBeFalse("zero-progress completion must not merge");
        (await verify.AgentTasks.CountAsync(t => t.ParentTaskId == task.Id))
            .ShouldBe(0, "no replacement delegate");

        var incident = await verify.AgentIncidents.SingleAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateCompletedWithoutProgress);
        incident.Severity.ShouldBe(AlertSeverity.Error);
        incident.Message.ShouldContain("no attributable post-dispatch progress");

        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parentSessionId);
        note.Body.ShouldContain("no attributable post-dispatch progress");
        note.Body.ShouldContain("[task " + DelegationReportFormatter.Short(task.Id) + " failed]");

        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.Status.ShouldBe(AgentStatus.Idle, "ownership-safe release; worktree kept for inspection");
        factory.Stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task a_worktree_code_task_with_a_post_dispatch_commit_succeeds()
    {
        using var repo = new ScratchGitRepo("antiphon-reply-code-commit");
        await repo.CommitFileAsync("README.md", "base\n");
        var factory = new TestScopeFactory(repo.WorktreeRoot);
        var parentSessionId = await SeedSessionAsync(repo.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(repo.Path, parentSessionId, t =>
        {
            t.Workspace = WorkspaceMode.Worktree;
            t.RepoPath = repo.Path;
            t.Role = AgentTaskRole.Code;
            t.MergeTargetRef = null;
        });
        await CreateWorktreeForAsync(factory, task);
        var worktree = TaskWorktreePath(task)!;
        // Git records whole seconds. Give the child a commit date strictly after dispatch.
        var date = task.DispatchedAt!.Value.AddSeconds(2).ToString("O");
        await File.WriteAllTextAsync(Path.Combine(worktree, "feature.md"), "the work\n");
        (await ScratchGitRepo.GitInAsync(worktree, "add", "feature.md")).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(worktree, new Dictionary<string, string>
        {
            ["GIT_AUTHOR_DATE"] = date, ["GIT_COMMITTER_DATE"] = date,
        }, "commit", "-m", "progress")).Ok.ShouldBeTrue();

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Wrote feature.md.");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.FailureCode.ShouldBeNull();
    }

    [Test]
    public async Task a_worktree_code_task_with_a_changed_file_succeeds()
    {
        using var repo = new ScratchGitRepo("antiphon-reply-code-dirty");
        await repo.CommitFileAsync("README.md", "base\n");
        var factory = new TestScopeFactory(repo.WorktreeRoot);
        var parentSessionId = await SeedSessionAsync(repo.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(repo.Path, parentSessionId, t =>
        {
            t.Workspace = WorkspaceMode.Worktree;
            t.RepoPath = repo.Path;
            t.Role = AgentTaskRole.Code;
            t.MergeTargetRef = null;
        });
        await CreateWorktreeForAsync(factory, task);
        await File.WriteAllTextAsync(Path.Combine(TaskWorktreePath(task)!, "scratch.md"), "uncommitted work\n");

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Left scratch.md uncommitted.");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.FailureCode.ShouldBeNull();
    }

    [Test]
    public async Task unavailable_git_on_a_code_worktree_fails_open()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t =>
        {
            t.Workspace = WorkspaceMode.Worktree;
            t.Role = AgentTaskRole.Code;
            t.WorktreePath = Path.Combine(workspace.Path, "missing-worktree");
        });

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded, "a failed git probe must not become a task failure");
        settled.FailureCode.ShouldBeNull();
        settled.CompletionProgressEvidenceJson.ShouldNotBeNull();
        var evidence = Antiphon.Server.Application.Dtos.TaskProgressJson.TryReadEvidence(settled.CompletionProgressEvidenceJson);
        evidence.ShouldNotBeNull();
        evidence!.Assessment.ShouldBe(Antiphon.Server.Application.Dtos.CompletionProgressAssessment.Indeterminate);
        (await verify.AgentTaskEvents.AnyAsync(e =>
            e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning
                && e.Detail.Contains("progress=unavailable; reason=primary_checkout_missing")))
            .ShouldBeTrue();
    }

    /// <summary>
    /// CARD-2140 S3b-3, Review 90496e19 N-1. A non-Code direct slot task works in a runner-owned clone, so the server has no
    /// checkout of it to probe or merge back: settling it sends no progress warning to its caller and records no failed
    /// merge-back, whether the slot path is absent on this host (server2-hosted server) or present (desktop-hosted).
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2140_Direct_slot_non_code_task_settles_without_checkout_warning_or_merge_back(bool slotPathExists)
    {
        using var workspace = new TempWorkspace();
        var slot = Path.Combine(workspace.Path, "ws-01");
        if (slotPathExists) Directory.CreateDirectory(slot);
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t =>
        {
            t.Workspace = WorkspaceMode.Worktree;
            t.Role = AgentTaskRole.Plan;
            t.RunnerId = null;
            t.WorktreePath = slot;
            t.RemoteWorktreePath = slot;
            t.RemoteWorkspaceSlotId = "ws-01";
            t.RemoteWorkspaceSlotGeneration = 1;
            t.WorktreeBranch = "feat/card-task-c2140n1";
        });

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        var events = await verify.AgentTaskEvents.Where(e => e.AgentTaskId == task.Id).ToListAsync();
        events.ShouldNotContain(e => e.Detail != null && e.Detail.Contains("progress=unavailable"), "no checkout to probe");
        events.ShouldNotContain(e => e.Detail != null && e.Detail.Contains("Merge-back failed"), "no checkout to merge back");
        // Review 3de30407 A-1: the work is not forgotten; the caller is told the branch is left for review.
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parentSessionId);
        (note.NoteHeader + "\n" + note.Body).ShouldContain("branch feat/card-task-c2140n1 left for review");
    }

    [Test]
    public async Task a_legacy_task_without_a_baseline_gets_no_remote_credit()
    {
        using var repo = new ScratchGitRepo("antiphon-reply-legacy-remote");
        await repo.CommitFileAsync("README.md", "base\n");
        var remote = Path.Combine(repo.WorktreeRoot, "remote.git");
        Directory.CreateDirectory(remote);
        (await ScratchGitRepo.GitInAsync(remote, "init", "--bare")).Ok.ShouldBeTrue();
        await repo.GitAsync("remote", "add", "origin", remote);
        await repo.GitAsync("push", "-u", "origin", "master");
        var factory = new TestScopeFactory(repo.WorktreeRoot);
        var parentSessionId = await SeedSessionAsync(repo.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(repo.Path, parentSessionId, t =>
        {
            t.Workspace = WorkspaceMode.Worktree;
            t.RepoPath = repo.Path;
            t.Role = AgentTaskRole.Code;
            t.MergeTargetRef = null;
        });
        await CreateWorktreeForAsync(factory, task);
        task.ProgressBaselineJson.ShouldBeNull();
        (await ScratchGitRepo.GitInAsync(task.WorktreePath!, "push", "-u", "origin", task.WorktreeBranch!)).Ok.ShouldBeTrue();
        var clone = Path.Combine(repo.WorktreeRoot, "clone");
        (await ScratchGitRepo.GitInAsync(repo.WorktreeRoot, "clone", remote, clone)).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(clone, "checkout", "-B", task.WorktreeBranch!, "origin/" + task.WorktreeBranch))
            .Ok.ShouldBeTrue();
        await File.WriteAllTextAsync(Path.Combine(clone, "elsewhere.md"), "elsewhere\n");
        (await ScratchGitRepo.GitInAsync(clone, "add", "elsewhere.md")).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(clone, "commit", "-m", "elsewhere")).Ok.ShouldBeTrue();
        var c = (await ScratchGitRepo.GitInAsync(clone, "rev-parse", "HEAD")).StdOut.Trim();
        (await ScratchGitRepo.GitInAsync(clone, "push", "origin", task.WorktreeBranch!)).Ok.ShouldBeTrue();

        var report = $"Fixed it.\n[antiphon-progress:{task.Id:D} commit={c}]\n";
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Failed);
        settled.FailureCode.ShouldBe(AgentTaskFailureCode.CompletedWithoutProgress);
        settled.FailureReason.ShouldContain("no attributable post-dispatch progress");
        settled.FailureReason.ShouldNotContain("0 commits");
    }

    [Test]
    public async Task a_shared_code_task_is_not_failed_for_zero_worktree_progress()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t =>
        {
            t.Workspace = WorkspaceMode.Shared;
            t.Role = AgentTaskRole.Code;
        });

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done in the shared checkout.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .Status.ShouldBe(AgentTaskStatus.Succeeded);
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .FailureCode.ShouldBeNull();
    }

    [Test]
    [Arguments(false, false, AgentTaskStatus.Succeeded)]
    [Arguments(false, true, AgentTaskStatus.Succeeded)]
    [Arguments(true, true, AgentTaskStatus.Succeeded)]
    [Arguments(true, false, AgentTaskStatus.Failed)]
    public async Task C2851_permitted_code_settlement_checks_the_landed_claim(
        bool claimsLanding, bool landed, AgentTaskStatus expected)
    {
        const string master = "refs/heads/master";
        var baseline = new string('a', 40);
        var ownTip = claimsLanding ? new string('b', 40) : baseline;
        var claimed = new string('c', 40);
        var masterTip = landed ? new string('d', 40) : baseline;
        using var workspace = new TempWorkspace();
        var git = new FakeTaskProgressGit();
        git.AddCommit(baseline);
        if (claimsLanding)
            git.AddCommit(ownTip, baseline);
        if (claimsLanding || landed)
            git.AddCommit(claimed, baseline);
        if (landed)
            git.AddCommit(masterTip, claimed);
        git.RemoteRefs[master] = masterTip;
        var parent = await SeedSessionAsync(workspace.Path);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent, t =>
        {
            t.Role = AgentTaskRole.Code;
            t.MayPushMaster = true;
            t.Workspace = WorkspaceMode.Worktree;
            t.RepoPath = t.WorktreePath = workspace.Path;
            t.WorktreeBaseSha = baseline;
            t.WorktreeBranch = $"feat/card-task-{t.Id:N}"[..23];
            t.RunnerId = "fixture";
            t.RemoteWorktreePath = "/mirror/fixture";
            t.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(new(1, t.CreatedAt, t.CreatedAt,
                new(workspace.Path, git.CommonDirectory, t.Id, workspace.Path,
                    "refs/heads/" + t.WorktreeBranch, baseline, new(ProgressRemoteState.Present, baseline)), null));
        });
        var fullRef = "refs/heads/" + task.WorktreeBranch;
        git.SymbolicHeads[workspace.Path] = fullRef;
        git.LocalRefs["HEAD"] = ownTip;
        git.RemoteRefs[fullRef] = ownTip;
        var prepared = new RemoteSettlementSyncResult(
            claimsLanding ? RemoteSettlementSyncState.Synchronized : RemoteSettlementSyncState.NoPushedProgress,
            FullRef: fullRef, BaselineSha: baseline, RemoteSha: ownTip, DesktopAfterSha: ownTip);
        var workspaceGit = new RecordingGitWorkspaceService
        {
            OverrideRun = args => args.ElementAtOrDefault(1) switch
            {
                "rev-list" => (0, claimsLanding ? "1\n" : "0\n", ""),
                "diff" => (0, "", ""),
                _ => null,
            },
        };
        using var factory = new TestScopeFactory(gitSpy: workspaceGit, configureServices: services =>
        {
            services.AddSingleton<ITaskProgressGit>(git);
            services.AddSingleton<IRemoteSettlementSync>(new PreparedSettlementSync(prepared));
        });
        var report = landed ? $"Published on master at {claimed}." : "Finished the investigation.";
        if (claimsLanding)
            report += $"\n[antiphon-progress:{task.Id:D} commit={claimed}]";
        await SeedTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id), report);
        await CreateService(factory).OnTurnEndAsync(session, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(expected, settled.FailureReason);
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parent);
        if (!claimsLanding)
        {
            note.Body.ShouldContain("produced no commits");
        }
        else if (landed)
        {
            note.Body.ShouldContain("git=landed");
            note.Body.ShouldNotContain("produced no commits");
        }
        else
        {
            settled.FailureCode.ShouldBe(AgentTaskFailureCode.CompletedWithoutProgress);
            note.Body.ShouldNotContain("git=landed");
        }
    }

    private sealed class PreparedSettlementSync(RemoteSettlementSyncResult prepared) : IRemoteSettlementSync
    {
        public Task<RemoteSettlementSyncResult> SyncAsync(
            AgentTask task, CancellationToken ct, IReadOnlyCollection<string>? reportedTips = null) =>
            Task.FromResult(prepared);
    }

    [Test]
    public async Task a_plan_task_with_no_commits_does_not_warn()
    {
        using var repo = new ScratchGitRepo("antiphon-reply-plan-no-commits");
        await repo.CommitFileAsync("README.md", "base\n");
        var factory = new TestScopeFactory(repo.WorktreeRoot);
        var parentSessionId = await SeedSessionAsync(repo.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(repo.Path, parentSessionId, t =>
        {
            t.Workspace = WorkspaceMode.Worktree;
            t.RepoPath = repo.Path;
            t.Role = AgentTaskRole.Plan;
            t.MergeTargetRef = null;
        });
        await CreateWorktreeForAsync(factory, task);

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "The plan is to wait.");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning
                && e.Detail.Contains("produced no commits")))
            .ShouldBeFalse();
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parentSessionId);
        note.Body.ShouldContain("git=no changes");
        note.Body.ShouldNotContain("Verify before merging");
    }

    [Test]
    public async Task a_shared_task_reports_git_unattributable()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId);

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done in the shared checkout.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parentSessionId);
        note.Body.ShouldContain("git=unattributable");
        note.NoteHeader.ShouldContain("git=unattributable");
    }

    [Test]
    public async Task a_shared_report_naming_an_uncommitted_path_warns_the_caller()
    {
        using var repo = new ScratchGitRepo("antiphon-reply-shared-uncommitted");
        var claimedPath = Path.Combine(repo.Path, "docs", "superpowers", "uncommitted-plan.md");
        Directory.CreateDirectory(Path.GetDirectoryName(claimedPath)!);
        await File.WriteAllTextAsync(claimedPath, "uncommitted plan\n");
        var factory = new TestScopeFactory(
            repo.WorktreeRoot, delegation: new DelegationSettings { CommitOnSettle = false });
        var parentSessionId = await SeedSessionAsync(repo.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(repo.Path, parentSessionId, t =>
        {
            t.RepoPath = repo.Path;
            t.Workspace = WorkspaceMode.Shared;
        });

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), $"Wrote {claimedPath}.");
        await CreateService(factory, new DelegationSettings { CommitOnSettle = false })
            .OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var warning = await verify.AgentTaskEvents.SingleAsync(e =>
            e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning
                && e.Detail.Contains("still uncommitted"));
        warning.Detail.ShouldContain("docs/superpowers/uncommitted-plan.md");
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parentSessionId);
        note.NoteHeader.ShouldContain("git=uncommitted:1 (commit-on-settle off)");
        note.Body.ShouldContain("the work has not landed");
    }

    [Test]
    public async Task a_shared_report_naming_an_uncommitted_path_is_committed_when_the_policy_is_on()
    {
        using var repo = new ScratchGitRepo("antiphon-reply-shared-committed");
        var claimedPath = Path.Combine(repo.Path, "docs", "superpowers", "uncommitted-plan.md");
        Directory.CreateDirectory(Path.GetDirectoryName(claimedPath)!);
        await File.WriteAllTextAsync(claimedPath, "uncommitted plan\n");
        var factory = new TestScopeFactory(repo.WorktreeRoot);
        var parentSessionId = await SeedSessionAsync(repo.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(repo.Path, parentSessionId, t =>
        {
            t.RepoPath = repo.Path;
            t.Workspace = WorkspaceMode.Shared;
            t.DispatchedAt = DateTime.UtcNow.AddMinutes(-1);
        });

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), $"Wrote {claimedPath}.");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parentSessionId);
        note.NoteHeader.ShouldContain("git=committed:");
        (await verify.AgentTaskEvents.AnyAsync(e =>
            e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning && e.Detail.Contains("still uncommitted")))
            .ShouldBeFalse();
    }

    [Test]
    public async Task a_shared_report_whose_claimed_paths_are_clean_reports_git_landed()
    {
        using var repo = new ScratchGitRepo("antiphon-reply-shared-landed");
        await repo.CommitFileAsync(".gitignore", ".antiphon/\n");
        Directory.CreateDirectory(Path.Combine(repo.Path, "docs", "superpowers"));
        await repo.CommitFileAsync("docs/superpowers/committed-plan.md", "committed plan\n");
        var factory = new TestScopeFactory(repo.WorktreeRoot);
        var parentSessionId = await SeedSessionAsync(repo.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(repo.Path, parentSessionId, t =>
        {
            t.RepoPath = repo.Path;
            t.Workspace = WorkspaceMode.Shared;
        });

        await SeedTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Wrote `docs/superpowers/committed-plan.md`.");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTaskEvents.AnyAsync(e =>
            e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning
                && e.Detail.Contains("still uncommitted"))).ShouldBeFalse();
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parentSessionId);
        note.NoteHeader.ShouldContain("git=landed");
        note.Body.ShouldNotContain("the work has not landed");
    }

    [Test]
    public async Task a_merge_conflict_blocks_the_task_and_spawns_a_merge_delegate()
    {
        // "Done" work that cannot land is not done. The task blocks, and the conflict goes to a
        // Merge-role delegate working in the conflicted worktree — never an automatic resolution.
        using var repo = new ScratchGitRepo("antiphon-reply-conflict");
        await repo.CommitFileAsync(".gitignore", ".antiphon/\n");
        await repo.CommitFileAsync("shared.md", "original\n");
        await repo.GitAsync("branch", "feat/parent");
        var factory = new TestScopeFactory(repo.WorktreeRoot);

        var parentSessionId = await SeedSessionAsync(repo.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(repo.Path, parentSessionId, t =>
        {
            t.Workspace = WorkspaceMode.Worktree;
            t.RepoPath = repo.Path;
            t.MergeTargetRef = "feat/parent";
        });
        await CreateWorktreeForAsync(factory, task);
        await File.WriteAllTextAsync(Path.Combine(TaskWorktreePath(task)!, "shared.md"), "delegate version\n");
        await repo.GitAsync("checkout", "feat/parent");
        await repo.CommitFileAsync("shared.md", "target version\n");

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Rewrote shared.md.");
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var blocked = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        blocked.Status.ShouldBe(AgentTaskStatus.Blocked);
        blocked.FailureReason.ShouldContain("conflict");

        var merge = await verify.AgentTasks.SingleAsync(t => t.ParentTaskId == task.Id);
        merge.Role.ShouldBe(AgentTaskRole.Merge);
        merge.ModelLevel.ShouldBe(AgentModelLevel.High, "conflict resolution is High-tier work by policy");
        merge.WorkingDirectory.ShouldBe(TaskWorktreePath(task), "it resolves IN the conflicted worktree");
        merge.ParentSessionId.ShouldBe(parentSessionId, "its report goes to the same caller");
        merge.Goal.ShouldContain("shared.md");
    }

    [Test]
    public async Task a_finished_merge_delegate_unblocks_its_conflicted_parent()
    {
        // The loop-closer: without it, a conflicted task stays Blocked forever after its conflict
        // was actually resolved.
        using var workspace = new TempWorkspace();
        var conflictedId = Guid.NewGuid();
        await using (var db = CreateContext())
        {
            db.AgentTasks.Add(new AgentTask
            {
                Id = conflictedId,
                RootTaskId = conflictedId,
                Title = "The conflicted task",
                Goal = "original work",
                Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = workspace.Path,
                WorktreePath = workspace.Path,
                WorktreeBranch = "feat/card-task-x",
                MergeTargetRef = "master",
                Status = AgentTaskStatus.Blocked,
                FailureReason = "Rebase onto master conflicted in 1 file(s).",
                LandRequestedAt = DateTime.UtcNow.AddMinutes(-5),
                LandStartedAt = DateTime.UtcNow.AddMinutes(-4),
                LandAttempt = 1,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var (merge, mergeSessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.RootTaskId = conflictedId;
            t.ParentTaskId = conflictedId;
            t.Role = AgentTaskRole.Merge;
            t.ModelLevel = AgentModelLevel.High;
        });

        await SeedTurnAsync(
            mergeSessionId, DelegationReportFormatter.TaskMarker(merge.Id),
            "Resolved shared.md keeping the task's version; master fast-forwarded.");
        await CreateService().OnTurnEndAsync(mergeSessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == merge.Id)).Status.ShouldBe(AgentTaskStatus.Succeeded);
        var parent = await verify.AgentTasks.SingleAsync(t => t.Id == conflictedId);
        parent.Status.ShouldBe(AgentTaskStatus.Succeeded, "the conflict it was blocked on no longer exists");
        parent.FailureReason.ShouldBeNull();
        parent.LandRequestedAt.ShouldBeNull("the Merge delegate finished the land");
        parent.LandStartedAt.ShouldBeNull();
        parent.LandAttempt.ShouldBe(1);
    }

    [Test]
    public async Task C753_MergeHelperCannotMakeConflictedRecoveryOwnerLandable()
    {
        using var workspace = new TempWorkspace();
        var ownerId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        await using (var db = CreateContext())
        {
            db.AgentTasks.Add(new AgentTask
            {
                Id = ownerId, RootTaskId = ownerId, Title = "Reviewed recovery owner",
                Goal = "recover", Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = workspace.Path, WorktreePath = workspace.Path,
                WorktreeBranch = "feat/card-task-x", MergeTargetRef = "master",
                Status = AgentTaskStatus.Blocked, FailureReason = "Landing rebase conflicted.",
                CurrentLandRequestId = requestId, LandRequestedAt = DateTime.UtcNow.AddMinutes(-5),
                LandStartedAt = DateTime.UtcNow.AddMinutes(-4), LandAttempt = 1,
                CreatedAt = DateTime.UtcNow,
            });
            db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
            {
                Id = requestId, TaskId = ownerId, RequestedAt = DateTime.UtcNow.AddMinutes(-5),
                LastEvaluatedAt = DateTime.UtcNow, LastProgressAt = DateTime.UtcNow,
                State = LandRequestState.NeedsResolution, IsPending = true,
                RecoveryMode = LandRecoveryMode.OwnerReviewedSource,
                RecoveryOwnerStatus = AgentTaskStatus.Failed,
            });
            await db.SaveChangesAsync();
        }
        var (merge, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
        {
            t.RootTaskId = ownerId;
            t.ParentTaskId = ownerId;
            t.Role = AgentTaskRole.Merge;
            t.ModelLevel = AgentModelLevel.High;
        });

        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(merge.Id),
            "Resolved the rebase conflict.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var check = CreateContext();
        (await check.AgentTasks.SingleAsync(t => t.Id == ownerId)).Status.ShouldBe(AgentTaskStatus.Blocked);
        (await check.AgentTaskLandRequests.SingleAsync(r => r.Id == requestId)).State
            .ShouldBe(LandRequestState.NeedsResolution);
    }

    private static async Task CreateWorktreeForAsync(TestScopeFactory factory, AgentTask seeded)
    {
        // The dispatcher's move, replayed: create the worktree and persist its coordinates.
        var worktrees = factory.ServiceProvider.GetRequiredService<DelegationWorktreeService>();
        await worktrees.CreateForTaskAsync(seeded, CancellationToken.None);
        await using var db = CreateContext();
        var row = await db.AgentTasks.SingleAsync(t => t.Id == seeded.Id);
        row.WorktreePath = seeded.WorktreePath;
        row.WorktreeBranch = seeded.WorktreeBranch;
        row.WorktreeBaseSha = seeded.WorktreeBaseSha;
        await db.SaveChangesAsync();
    }

    private static string? TaskWorktreePath(AgentTask task) => task.WorktreePath;

    // ---- a turn killed by an API error must never settle as done (CARD-0071 S3) ------------

    /// <summary>
    /// The 2026-08-17 live miss, replayed under S5a-3: tasks ee0a18a5 and 27e20988 were killed by
    /// the account session limit, and both settled <c>Succeeded</c> with the error text stored as
    /// their Result. The error text is still not a report. This fixture uses a generic rate-limit
    /// Wall to exercise retry; quota refusals have separate blocked-task coverage.
    /// </summary>
    [Test]
    public async Task a_retryable_api_error_defers_the_task_and_never_stores_the_error_text()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, parentSessionId, configure: t => t.AgentId = agentId);

        await SeedApiErrorStubTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.");
        await using var wall = await WallRecoveryFixture.CreateAsync(task, sessionId);
        var logger = new SettlementLogger();
        await wall.OnTurnEndAsync(CreateService(logger: logger));
        await wall.AssertDeferredAsync();

        await using var verify = CreateContext();
        var deferred = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        deferred.Status.ShouldBe(AgentTaskStatus.Working, "a retryable death keeps the task; the resume owns it");
        deferred.Result.ShouldBeNull("the error text is not a report and must never be stored as one");
        deferred.FailureReason.ShouldBeNull();
        deferred.CompletedAt.ShouldBeNull();

        var ev = (await verify.AgentTaskEvents
            .Where(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.ApiErrorDeferred)
            .ToListAsync()).ShouldHaveSingleItem();
        ev.Detail.ShouldContain("Wall");
        ev.Detail.ShouldContain("resume scheduled");

        (await verify.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == parentSessionId))
            .ShouldBe(0, "do not tell the parent the task failed while a resume is scheduled");

        // The delegate still owns the session for the resumed turn.
        (await verify.Agents.SingleAsync(a => a.Id == agentId)).Status.ShouldBe(AgentStatus.Running);
        logger.SettlementFailures.ShouldBeEmpty();
    }

    [Test]
    public async Task real_narration_beside_the_stub_still_does_not_settle_on_it()
    {
        // A turn that did real visible work and THEN died on the API: the narration is not the
        // verdict (CARD-0046 already established that) and the death outranks it — settling
        // Succeeded on mid-turn text would hide that the turn never finished.
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedApiErrorStubTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            narration: "I'll start by reading the spec.");
        await using var wall = await WallRecoveryFixture.CreateAsync(task, sessionId);
        var logger = new SettlementLogger();
        await wall.OnTurnEndAsync(CreateService(logger: logger));
        await wall.AssertDeferredAsync();

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Working);
        stored.Result.ShouldBeNull("neither the error text nor the narration is this turn's report");
        logger.SettlementFailures.ShouldBeEmpty();
    }

    [Test]
    public async Task a_second_on_turn_end_on_the_same_stub_adds_nothing()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedApiErrorStubTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id));
        await using var wall = await WallRecoveryFixture.CreateAsync(task, sessionId);
        var logger = new SettlementLogger();
        var svc = CreateService(logger: logger);
        await wall.OnTurnEndAsync(svc);
        var first = await wall.AssertDeferredAsync();
        await wall.OnTurnEndAsync(svc);
        var second = await wall.AssertDeferredAsync();
        second.Recovery.Id.ShouldBe(first.Recovery.Id);
        second.Recovery.NextAttemptAt.ShouldBe(first.Recovery.NextAttemptAt);
        second.Event.Id.ShouldBe(first.Event.Id);

        await using var verify = CreateContext();
        (await verify.AgentTaskEvents.CountAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.ApiErrorDeferred))
            .ShouldBe(1, "the recovery row is the idempotency marker; a second pass must not re-enter");
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .Status.ShouldBe(AgentTaskStatus.Working);
        logger.SettlementFailures.ShouldBeEmpty();
    }

    [Test]
    public async Task the_api_error_incident_is_warning_when_the_agent_is_not_channel_bound()
    {
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.AgentId = agentId);

        await SeedApiErrorStubTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id));
        await using var wall = await WallRecoveryFixture.CreateAsync(task, sessionId);
        var logger = new SettlementLogger();
        await wall.OnTurnEndAsync(CreateService(logger: logger));
        await wall.AssertDeferredAsync();

        await using var verify = CreateContext();
        var incident = await verify.AgentIncidents.SingleAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.ApiErrorTurnDied);
        incident.Severity.ShouldBe(
            AlertSeverity.Warning, "a Wall death with nobody waiting on a channel is loud, not critical");
        incident.Message.ShouldContain(DelegationReportFormatter.Short(task.Id));
        incident.Message.ShouldContain("NOT stored", customMessage: "the incident says what did not happen");
        logger.SettlementFailures.ShouldBeEmpty();
    }

    [Test]
    public async Task the_api_error_incident_is_critical_when_the_agent_is_channel_bound()
    {
        // The CARD-0055/0067 severity rule: a channel binding means a real person is on the other
        // end of this agent, and its death just went silent at them.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.AgentId = agentId);
        await using (var db = CreateContext())
        {
            db.ChatChannels.Add(new ChatChannel
            {
                Id = Guid.NewGuid(),
                Provider = "telegram",
                ExternalId = $"chat-{Guid.NewGuid():N}",
                Kind = ChatChannelKind.Direct,
                AgentId = agentId,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await SeedApiErrorStubTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id));
        await using var wall = await WallRecoveryFixture.CreateAsync(task, sessionId);
        var logger = new SettlementLogger();
        await wall.OnTurnEndAsync(CreateService(logger: logger));
        await wall.AssertDeferredAsync();

        await using var verify = CreateContext();
        var incident = await verify.AgentIncidents.SingleAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.ApiErrorTurnDied);
        incident.Severity.ShouldBe(AlertSeverity.Critical);
        logger.SettlementFailures.ShouldBeEmpty();
    }

    [Test]
    public async Task a_needs_human_error_is_critical_even_without_a_channel()
    {
        // authentication_failed: nothing automatic will ever fix it and no retry will ever be
        // scheduled — a human is the only recovery, so the incident must reach one.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.AgentId = agentId);

        await SeedApiErrorStubTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id),
            errorText: "API Error: 401 authentication_error — OAuth token has expired.",
            apiErrorClass: "authentication_failed", apiErrorStatus: null);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var incident = await verify.AgentIncidents.SingleAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.ApiErrorTurnDied);
        incident.Severity.ShouldBe(AlertSeverity.Critical);
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .FailureReason!.ShouldContain("NeedsHuman");
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .Status.ShouldBe(AgentTaskStatus.Failed, "NeedsHuman never schedules a resume");
    }

    [Test]
    public async Task a_parked_recovery_fails_the_task_naming_exhaustion()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await using (var db = CreateContext())
        {
            var now = DateTime.UtcNow;
            for (var i = 0; i < 2; i++)
            {
                db.ApiErrorRecoveries.Add(new ApiErrorRecovery
                {
                    Id = Guid.NewGuid(),
                    AgentSessionId = sessionId,
                    StubSequence = i + 1,
                    Classification = ApiErrorClassification.Wall,
                    ApiErrorClass = "rate_limit",
                    ApiErrorStatus = 429,
                    DetectedAt = now.AddMinutes(-60 * (2 - i)),
                    AttemptCount = 1,
                    ResolvedAt = now,
                    ResolvedReason = ApiErrorRecoveryReasons.Replaced,
                });
            }
            await db.SaveChangesAsync();
            (await db.ApiErrorRecoveries.CountAsync(r => r.AgentSessionId == sessionId
                && r.ResolvedReason == ApiErrorRecoveryReasons.Replaced)).ShouldBe(2);
        }

        await SeedApiErrorStubTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id));
        await using var wall = await WallRecoveryFixture.CreateAsync(task, sessionId);
        var logger = new SettlementLogger();
        // Production registers CapacityRecoveryService unconditionally. Disabled recovery still
        // parks at WallDeathCap and must Fail; it must not stamp a wait that would retain Working.
        var factory = new TestScopeFactory(supervision: new SupervisionSettings
        {
            CapacityRecovery = new CapacityRecoverySettings { Enabled = false },
        });
        await wall.OnTurnEndAsync(CreateService(factory, logger: logger));
        var recovery = await wall.AssertRecoveryAsync();
        recovery.ResolvedReason.ShouldBe(ApiErrorRecoveryReasons.WallParked);
        recovery.ResolvedAt.ShouldNotBeNull();
        recovery.NextAttemptAt.ShouldBeNull();
        recovery.CapacityWaitId.ShouldBeNull(
            "disabled CapacityRecovery must not register a wait that the reply path would retain");

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason!.ShouldContain("WallParked");
        failed.Result.ShouldBeNull();
        failed.CompletedAt.ShouldNotBeNull();
        failed.CapacityWaitId.ShouldBeNull();
        failed.CapacityWaitRetained.ShouldBeFalse();
        (await verify.CapacityRecoveryWaits.CountAsync(w => w.SessionId == sessionId)).ShouldBe(0);
        (await verify.ApiErrorRecoveries.CountAsync(r => r.AgentSessionId == sessionId)).ShouldBe(3);
        (await verify.ApiErrorRecoveries.CountAsync(r => r.AgentSessionId == sessionId
            && r.ResolvedReason == ApiErrorRecoveryReasons.Replaced)).ShouldBe(2);
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id
            && e.Type == AgentTaskEventType.Failed)).ShouldBe(1);
        (await verify.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == task.Id
            && e.Type == AgentTaskEventType.ApiErrorDeferred)).ShouldBeFalse();
        (await verify.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == task.Id
            && e.Type == AgentTaskEventType.CapacityRecovery)).ShouldBeFalse();
        logger.SettlementFailures.ShouldBeEmpty();
    }

    [Test]
    public async Task an_exhausted_capacity_wait_fails_the_wall_paused_task()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);

        await SeedApiErrorStubTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            errorText: "API Error: 429 Too many requests. Retry shortly.");
        await using var wall = await WallRecoveryFixture.CreateAsync(task, sessionId);
        var logger = new SettlementLogger();
        var factory = new TestScopeFactory();
        var service = CreateService(factory, logger: logger);
        await wall.OnTurnEndAsync(service);

        await using (var db = CreateContext())
        {
            var recovery = (await db.ApiErrorRecoveries.AsNoTracking()
                .Where(r => r.AgentSessionId == sessionId && r.StubSequence == wall.StubSequence)
                .ToListAsync()).ShouldHaveSingleItem();
            recovery.ResolvedReason.ShouldBe(ApiErrorRecoveryReasons.WallModelPaused);
            recovery.CapacityWaitId.ShouldNotBeNull();
            var retained = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
            retained.Status.ShouldBe(AgentTaskStatus.Working);
            retained.CapacityWaitRetained.ShouldBeTrue();
            retained.CapacityWaitId.ShouldBe(recovery.CapacityWaitId);

            var wait = await db.CapacityRecoveryWaits.SingleAsync(w => w.Id == recovery.CapacityWaitId);
            wait.State.ShouldNotBe(CapacityRecoveryWaitState.Exhausted);
            wait.State = CapacityRecoveryWaitState.Exhausted;
            wait.Outcome = nameof(CapacityRecoveryWaitState.Exhausted);
            await db.SaveChangesAsync();
        }

        await wall.OnTurnEndAsync(service);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason!.ShouldContain("WallModelPaused");
        failed.Result.ShouldBeNull();
        failed.CompletedAt.ShouldNotBeNull();
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id
            && e.Type == AgentTaskEventType.Failed)).ShouldBe(1);
        logger.SettlementFailures.ShouldBeEmpty();
    }

    [Test]
    public async Task a_dirty_shared_checkout_is_named_in_the_api_error_incident()
    {
        // Spec §D6: auto-salvage of a dead task's uncommitted work is rejected (on a shared
        // checkout the dirt cannot be safely attributed), so the incident carries the exposure for
        // the human who decides instead.
        using var repo = new ScratchGitRepo("antiphon-reply-apierror");
        await repo.CommitFileAsync("README.md", "base\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "uncommitted-work.cs"), "the dead task's edits\n");

        var agentId = await SeedAgentAsync(repo.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            repo.Path, configure: t => t.AgentId = agentId);

        await SeedApiErrorStubTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id));
        await using var wall = await WallRecoveryFixture.CreateAsync(task, sessionId);
        var logger = new SettlementLogger();
        await wall.OnTurnEndAsync(CreateService(logger: logger));
        await wall.AssertDeferredAsync();

        await using var verify = CreateContext();
        var incident = await verify.AgentIncidents.SingleAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.ApiErrorTurnDied);
        incident.Message.ShouldContain(
            "uncommitted-work.cs", customMessage: "git status --short of the shared checkout rides the incident");
        logger.SettlementFailures.ShouldBeEmpty();
    }

    [Test]
    public async Task an_unmarked_stub_turn_is_not_an_uncorrelated_report()
    {
        // The stub's error string must not count as assistant text ANYWHERE: without the marker the
        // turn is not ours, and "API Error: 429…" must not read as a finished-looking report either
        // — that incident is what the delivery watchdog kills tasks on.
        using var workspace = new TempWorkspace();
        var agentId = await SeedAgentAsync(workspace.Path, $"delegate-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, configure: t => t.AgentId = agentId);

        await SeedApiErrorStubTurnAsync(sessionId, "a prompt with no marker on it");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id))
            .Status.ShouldBe(AgentTaskStatus.Dispatched, "an unmarked turn settles nothing, dead or not");
        (await verify.AgentIncidents.AnyAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.ApiErrorTurnDied))
            .ShouldBeFalse("the guard is scoped to the MARKED turn");
        (await verify.AgentIncidents.AnyAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateReportUncorrelated))
            .ShouldBeFalse("an error string is not a report somebody failed to attribute");
    }

    [Test]
    public async Task a_codex_401_fails_as_authentication_required_with_no_resume()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var agentId = await SeedAgentAsync(workspace.Path, $"auth-401-{Guid.NewGuid():N}"[..20]);
        var (task, sessionId) = await SeedDispatchedTaskAsync(
            workspace.Path, parentSessionId, t =>
            {
                t.AgentId = agentId;
                t.Ephemeral = true;
                t.AgentKind = AgentKind.Codex;
            });
        await BindAgentSessionAsync(agentId, sessionId);

        await SeedCodexApiErrorTurnAsync(
            sessionId, DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.",
            "401 Unauthorized: LiteLLM Virtual Key expected",
            "invalid_request_error", 401);
        var factory = new TestScopeFactory();
        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureCode.ShouldBe(AgentTaskFailureCode.AuthenticationRequired);
        failed.Result.ShouldBeNull("the error text is not a report");
        failed.FailureReason.ShouldContain("NeedsHuman");
        failed.FailureReason.ShouldContain("HTTP 401");
        failed.FailureReason.ShouldContain("LiteLLM Virtual Key expected");
        failed.CompletedAt.ShouldNotBeNull();

        (await verify.ApiErrorRecoveries.CountAsync(
            r => r.AgentSessionId == sessionId && r.ResolvedAt == null))
            .ShouldBe(0, "NeedsHuman never schedules a resume");
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.ApiErrorDeferred))
            .ShouldBeFalse();
        (await verify.AgentTasks.CountAsync(t => t.ParentTaskId == task.Id))
            .ShouldBe(0, "no replacement task");
        (await verify.AgentTasks.CountAsync(t => t.AgentSessionId == sessionId))
            .ShouldBe(1, "no replacement session claimed this task's session");

        var incident = await verify.AgentIncidents.SingleAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.ApiErrorTurnDied);
        incident.Severity.ShouldBe(AlertSeverity.Critical);
        incident.Message.ShouldContain("LiteLLM Virtual Key expected");

        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parentSessionId);
        note.Body.ShouldContain("LiteLLM Virtual Key expected");
        note.Body.ShouldContain("HTTP 401");

        (await verify.Agents.SingleAsync(a => a.Id == agentId)).Status.ShouldBe(AgentStatus.Idle);
        factory.Stopper.Killed.ShouldBeEmpty("a shared delegate is pooled, not killed");
    }

    /// <summary>
    /// Codex stamps the diagnostic on the TurnEnd (no synthetic AssistantText stub). CARD-0286
    /// preserves that text so the API-error handler can name HTTP 401 in the failure.
    /// </summary>
    private static async Task SeedCodexApiErrorTurnAsync(
        Guid sessionId, string prompt, string diagnostic, string apiErrorClass, int apiErrorStatus)
    {
        await using var db = CreateContext();
        var seq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence) ?? 0;

        db.TranscriptEntries.Add(NewEntry(sessionId, ++seq, TranscriptKinds.UserPrompt, prompt));

        var stubEnd = NewEntry(sessionId, ++seq, TranscriptKinds.TurnEnd, diagnostic);
        stubEnd.StopReason = "end_turn";
        stubEnd.IsApiError = true;
        stubEnd.ApiErrorClass = apiErrorClass;
        stubEnd.ApiErrorStatus = apiErrorStatus;
        db.TranscriptEntries.Add(stubEnd);
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task an_unexpected_settlement_exception_is_logged_and_releases_the_settle_lock()
    {
        using var workspace = new TempWorkspace();
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path);
        await SeedApiErrorStubTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id));
        await using var wall = await WallRecoveryFixture.CreateAsync(task, sessionId);
        var logger = new SettlementLogger();
        var service = CreateService(logger: logger);
        var sentinel = new InvalidOperationException("CARD-0403 settlement sentinel");
        service.DelayAfterOpenTaskLoadedAsync = (observedSessionId, _) =>
        {
            observedSessionId.ShouldBe(sessionId);
            service.IsSettleInFlight(sessionId).ShouldBeTrue();
            return Task.FromException(sentinel);
        };
        try
        {
            await wall.OnTurnEndAsync(service);
            var entry = logger.SettlementFailures.ShouldHaveSingleItem();
            entry.Level.ShouldBe(LogLevel.Warning);
            entry.Message.ShouldBe($"Failed to settle a delegated task for session {sessionId}");
            ReferenceEquals(entry.Exception, sentinel).ShouldBeTrue();
            service.IsSettleInFlight(sessionId).ShouldBeFalse();
            await using (var verify = CreateContext())
            {
                var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
                stored.Status.ShouldBe(AgentTaskStatus.Dispatched);
                stored.Result.ShouldBeNull();
                stored.FailureReason.ShouldBeNull();
                stored.CompletedAt.ShouldBeNull();
                (await verify.ApiErrorRecoveries.AnyAsync(r => r.AgentSessionId == sessionId
                    && r.StubSequence == wall.StubSequence)).ShouldBeFalse();
                (await verify.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == task.Id
                    && (e.Type == AgentTaskEventType.ApiErrorDeferred || e.Type == AgentTaskEventType.Failed)))
                    .ShouldBeFalse();
            }

            service.DelayAfterOpenTaskLoadedAsync = null;
            await wall.OnTurnEndAsync(service);
            await wall.AssertDeferredAsync();
            service.IsSettleInFlight(sessionId).ShouldBeFalse();
            logger.SettlementFailures.ShouldHaveSingleItem();
        }
        finally
        {
            service.DelayAfterOpenTaskLoadedAsync = null;
        }
    }

    private sealed class SettlementLogger : ILogger<AgentTaskReplyService>
    {
        private readonly object _gate = new();
        private readonly List<LogEntry> _entries = [];

        public LogEntry[] Warnings
        {
            get { lock (_gate) return _entries.Where(e => e.Level == LogLevel.Warning).ToArray(); }
        }

        public LogEntry[] SettlementFailures
        {
            get
            {
                lock (_gate)
                    return _entries.Where(e => e.Message.StartsWith(
                        "Failed to settle a delegated task for session ", StringComparison.Ordinal)).ToArray();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
                _entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
        }

        public sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);
    }

    // Within the case database an upsert can overwrite even a Manual
    // row's provenance. Snapshot before the call, capture the persisted upsert ID immediately
    // afterwards (the production caller discards its return value), and restore/delete by ID.
    // await using guarantees cleanup in finally, including assertion and handler failures.
    private sealed class WallRecoveryFixture(
        Guid taskId, Guid sessionId, long stubSequence, AgentKind kind, string alias,
        ModelAvailabilityHold? priorHold, Guid[] priorIds) : IAsyncDisposable
    {
        private Guid? _holdId;
        public long StubSequence { get; } = stubSequence;

        public static async Task<WallRecoveryFixture> CreateAsync(AgentTask task, Guid sessionId)
        {
            await using var db = CreateContext();
            var sequence = await db.TranscriptEntries
                .Where(t => t.AgentSessionId == sessionId
                    && t.Kind == TranscriptKinds.TurnEnd && t.IsApiError == true)
                .MaxAsync(t => t.Sequence);
            (await db.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
            (await db.ApiErrorRecoveries.AnyAsync(r => r.AgentSessionId == sessionId
                && r.StubSequence == sequence)).ShouldBeFalse();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
            // These fixtures have no explicit model override; recovery falls back to the task tier.
            session.EffectiveModelId.ShouldBeNull();
            var alias = ModelLevelAliases.For(session.AgentKind, task.ModelLevel);
            ModelAlias.Normalize(session.AgentKind, alias).ShouldBe(alias);
            var holds = await db.ModelAvailabilityHolds.AsNoTracking()
                .Where(h => h.Kind == session.AgentKind && h.ModelAlias == alias).ToListAsync();
            return new WallRecoveryFixture(task.Id, sessionId, sequence, session.AgentKind, alias,
                holds.SingleOrDefault(h => h.ClearedAt == null), holds.Select(h => h.Id).ToArray());
        }

        public async Task OnTurnEndAsync(AgentTaskReplyService service)
        {
            try
            {
                await service.OnTurnEndAsync(sessionId, CancellationToken.None);
            }
            finally
            {
                await using var db = CreateContext();
                _holdId = await db.ModelAvailabilityHolds
                    .Where(h => h.Kind == kind && h.ModelAlias == alias && h.ClearedAt == null)
                    .Select(h => (Guid?)h.Id).SingleOrDefaultAsync();
            }
        }

        public async Task<ApiErrorRecovery> AssertRecoveryAsync()
        {
            await using var db = CreateContext();
            var recovery = (await db.ApiErrorRecoveries.AsNoTracking()
                .Where(r => r.AgentSessionId == sessionId && r.StubSequence == StubSequence)
                .ToListAsync()).ShouldHaveSingleItem();
            recovery.Classification.ShouldBe(ApiErrorClassification.Wall);
            recovery.ApiErrorClass.ShouldBe("rate_limit");
            recovery.ApiErrorStatus.ShouldBe(429);
            _holdId.ShouldNotBeNull("the real wall handler writes a model hold before scheduling or parking");
            return recovery;
        }

        public async Task<(ApiErrorRecovery Recovery, AgentTaskEvent Event)> AssertDeferredAsync()
        {
            var recovery = await AssertRecoveryAsync();
            recovery.ResolvedAt.ShouldBeNull();
            recovery.ResolvedReason.ShouldBeNull();
            recovery.NextAttemptAt.ShouldNotBeNull();
            await using var db = CreateContext();
            (await db.ApiErrorRecoveries.CountAsync(r => r.AgentSessionId == sessionId)).ShouldBe(1);
            var stored = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
            stored.Status.ShouldBe(AgentTaskStatus.Working);
            stored.Result.ShouldBeNull();
            stored.FailureReason.ShouldBeNull();
            stored.CompletedAt.ShouldBeNull();
            var ev = (await db.AgentTaskEvents.AsNoTracking()
                .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.ApiErrorDeferred)
                .ToListAsync()).ShouldHaveSingleItem();
            ev.Detail.ShouldContain("Wall");
            ev.Detail.ShouldContain("resume scheduled");
            ev.Detail.ShouldContain($"seq {StubSequence}");
            return (recovery, ev);
        }

        public async ValueTask DisposeAsync()
        {
            await using (var cleanup = CreateContext())
            {
                if (priorHold is not null)
                {
                    // Update every mapped property from the detached pre-call snapshot, including
                    // Manual source, expiry, raw text, hit time and both provenance IDs.
                    cleanup.ModelAvailabilityHolds.Update(priorHold);
                    await cleanup.SaveChangesAsync();
                }
                else if (_holdId is { } id)
                {
                    await cleanup.ModelAvailabilityHolds.Where(h => h.Id == id).ExecuteDeleteAsync();
                }
            }

            await using var verify = CreateContext();
            var remaining = await verify.ModelAvailabilityHolds.AsNoTracking()
                .Where(h => h.Kind == kind && h.ModelAlias == alias).ToListAsync();
            remaining.Select(h => h.Id).Order().ShouldBe(priorIds.Order());
            if (priorHold is not null)
            {
                var restored = remaining.Single(h => h.Id == priorHold.Id);
                var expected = verify.Entry(priorHold).CurrentValues;
                var actual = verify.Entry(restored).CurrentValues;
                foreach (var property in expected.Properties)
                    actual[property].ShouldBe(expected[property], $"restored hold property {property.Name}");
            }
            // Fresh read after cleanup: zero rows in the ordinary fixtures, or exactly the
            // untouched baseline if a pre-existing hold belonged to someone else.
            Console.WriteLine($"CARD-0403 hold cleanup {kind}/{alias}: {remaining.Count} rows; "
                + $"baseline {priorIds.Length}; residual fixture rows 0");
        }
    }

    /// <summary>
    /// The measured API-error stub shape (sessions 19b6bdbb / 3c8cef08, 2026-08-17; CARD-0072
    /// sweep): ONE synthetic assistant record, normalized to an AssistantText carrying the error
    /// string plus a <c>stop_sequence</c> TurnEnd, with S1's three fields stamped on both rows.
    /// The default is a generic rate limit for the older Wall retry tests.
    /// </summary>
    private static async Task SeedApiErrorStubTurnAsync(
        Guid sessionId, string prompt,
        string errorText = "API Error: 429 Too many requests. Resets at 6:10pm (Europe/London).",
        string apiErrorClass = "rate_limit", int? apiErrorStatus = 429,
        string? narration = null)
    {
        await using var db = CreateContext();
        var seq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence) ?? 0;

        db.TranscriptEntries.Add(NewEntry(sessionId, ++seq, TranscriptKinds.UserPrompt, prompt));
        if (narration is not null)
        {
            var chatter = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText, narration);
            chatter.ApiCallId = $"msg_{Guid.NewGuid():N}";
            db.TranscriptEntries.Add(chatter);
        }

        var stubText = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText, errorText);
        stubText.IsApiError = true;
        stubText.ApiErrorClass = apiErrorClass;
        stubText.ApiErrorStatus = apiErrorStatus;
        db.TranscriptEntries.Add(stubText);

        var stubEnd = NewEntry(sessionId, ++seq, TranscriptKinds.TurnEnd, null);
        stubEnd.StopReason = "stop_sequence";
        stubEnd.IsApiError = true;
        stubEnd.ApiErrorClass = apiErrorClass;
        stubEnd.ApiErrorStatus = apiErrorStatus;
        db.TranscriptEntries.Add(stubEnd);
        await db.SaveChangesAsync();
    }

    // ---- CARD-0146 S2: next-stage handoff at settlement ------------------------------------

    [Test]
    public async Task a_settled_investigate_report_stamps_next_stage_plan_and_header_next_plan()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t =>
            t.Role = AgentTaskRole.Investigate);

        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            """
            Root cause confirmed.

            --- next stage ---
            next: plan
            handoff: root cause confirmed - fix belongs in the probe
            """);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.NextStage.ShouldBe(PipelineHandoffKind.Plan);
        settled.NextHandoff.ShouldBe("root cause confirmed - fix belongs in the probe");

        var note = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId && m.Origin == QueuedMessageOrigin.Delegation);
        note.Body.ShouldContain("next=plan");
    }

    [Test]
    public async Task a_stage_role_without_the_block_gets_next_unmarked()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId, t =>
            t.Role = AgentTaskRole.Plan);

        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            "Wrote the plan in chat.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.NextStage.ShouldBeNull();
        settled.NextHandoff.ShouldBeNull();

        var note = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId && m.Origin == QueuedMessageOrigin.Delegation);
        note.Body.ShouldContain("next=unmarked");
    }

    [Test]
    public async Task a_docs_task_without_the_block_gets_no_next_bit()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId);

        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            "Rewrote the section.");
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Role.ShouldBe(AgentTaskRole.Docs);
        settled.NextStage.ShouldBeNull();

        var note = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId && m.Origin == QueuedMessageOrigin.Delegation);
        note.Body.ShouldNotContain("next=");
    }

    [Test]
    public async Task artifact_wins_over_the_regex_first_match_when_it_resolves()
    {
        using var workspace = new TempWorkspace();
        var cited = Path.Combine(workspace.Path, "docs", "superpowers", "plans", "cited.md");
        var real = Path.Combine(workspace.Path, "docs", "investigations", "real.md");
        Directory.CreateDirectory(Path.GetDirectoryName(cited)!);
        Directory.CreateDirectory(Path.GetDirectoryName(real)!);
        await File.WriteAllTextAsync(cited, "# cited\n");
        await File.WriteAllTextAsync(real, "# real\n");
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
            t.Role = AgentTaskRole.Investigate);

        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            """
            See also `docs/superpowers/plans/cited.md` for background.

            --- next stage ---
            next: plan
            handoff: root cause confirmed
            artifact: docs/investigations/real.md
            """);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.DeliverablePath.ShouldBe("docs/investigations/real.md");
        settled.NextStage.ShouldBe(PipelineHandoffKind.Plan);
    }

    [Test]
    public async Task a_missing_artifact_file_falls_back_to_the_regex_path()
    {
        using var workspace = new TempWorkspace();
        var cited = Path.Combine(workspace.Path, "docs", "superpowers", "plans", "cited.md");
        Directory.CreateDirectory(Path.GetDirectoryName(cited)!);
        await File.WriteAllTextAsync(cited, "# cited\n");
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, configure: t =>
            t.Role = AgentTaskRole.Investigate);

        await SeedTurnAsync(
            sessionId,
            DelegationReportFormatter.TaskMarker(task.Id),
            """
            See also `docs/superpowers/plans/cited.md` for background.

            --- next stage ---
            next: plan
            handoff: root cause confirmed
            artifact: docs/investigations/missing.md
            """);
        await CreateService().OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.DeliverablePath.ShouldBe("docs/superpowers/plans/cited.md");
        settled.NextStage.ShouldBe(PipelineHandoffKind.Plan);
    }

    // ---- helpers ---------------------------------------------------------------------------

    // Most cases pin the ceiling explicitly so they stay readable as the shipped default moves;
    // pass `settings` to exercise what actually ships.
    /// <summary>
    /// A scope factory whose queue can actually deliver: verification on with the short budgets the
    /// queue's own harness uses, and the modern ConPTY single-write ceiling (ADR-0002) so a
    /// completion note of this size is typed WHOLE. Under the inbox-conhost default of 1 024 bytes
    /// the queue spills the note to a file and types a pointer — a real shape with its own tests
    /// (SessionMessageQueueSpillTests), but one that would hide the thing V-5 has to show: the
    /// report text itself arriving in the parent's transcript.
    /// </summary>
    internal static TestScopeFactory NewDeliveryFactory(
        DeliverablesSettings? deliverables = null, LandDeliveryBoundary? boundary = null,
        SaveChangesInterceptor? saveInterceptor = null) => new(
        supervision: new SupervisionSettings
        {
            DeliveryVerification = new DeliveryVerificationSettings
            {
                Enabled = true,
                EvidenceTimeoutSeconds = 1,
                PollIntervalMs = 50,
                PostSubmitAdvanceTimeoutSeconds = 1,
                TranscriptConfirmTimeoutSeconds = 3,
                ReEnterIntervalSeconds = 1,
            },
        },
        delegation: new DelegationSettings { PtySingleChunkBytes = 43_200 },
        boundary: boundary,
        saveInterceptor: saveInterceptor,
        configureServices: deliverables is null ? null : services =>
            services.AddSingleton<IOptions<DeliverablesSettings>>(Options.Create(deliverables)));

    /// <summary>
    /// Gives <paramref name="sessionId"/> a live terminal whose submitted bodies become UserPrompt
    /// transcript records, exactly as the JSONL tailer persists a real submit. That record is what
    /// CARD-0055's confirm gate reads, so a delivery driven through this fake is judged the way
    /// production judges one.
    /// </summary>
    internal static FakeAgentProtocolAdapter AttachTerminal(TestScopeFactory factory, Guid sessionId)
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            OnSubmitted = async submitted =>
            {
                await SeedEntryAsync(sessionId, TranscriptKinds.UserPrompt, submitted, DateTime.UtcNow);
                await SeedEntryAsync(sessionId, TranscriptKinds.TurnEnd, null, DateTime.UtcNow);
            },
        };
        adapter.EnableClaudeDialogObservation(ReplyConnection, sessionId);
        factory.ServiceProvider.GetRequiredService<AgentSessionRuntime>().Register(sessionId, adapter);
        return adapter;
    }

    /// <summary>
    /// A parent that has already taken a turn — the only shape a delegating session is ever in, and
    /// the shape that makes it OBSERVABLE to the queue. With no transcript at all the delivery
    /// baseline falls back to CARD-0164's wall-clock arm; the sequence floor V-5's anti-duplicate
    /// claim rests on only exists once the session has written something.
    /// </summary>
    internal static async Task SeedParentHistoryAsync(Guid parentSessionId)
    {
        await SeedEntryAsync(parentSessionId, TranscriptKinds.UserPrompt, "dispatch a delegate for the slice", DateTime.UtcNow);
        await SeedEntryAsync(parentSessionId, TranscriptKinds.AssistantText, "Dispatched.", DateTime.UtcNow);
        await SeedEntryAsync(parentSessionId, TranscriptKinds.TurnEnd, null, DateTime.UtcNow);
    }

    internal static SessionMessageQueueService Queue(TestScopeFactory factory) =>
        factory.ServiceProvider.GetRequiredService<SessionMessageQueueService>();

    /// <summary>
    /// The V-5 delivery verdict. Durable correlation is asserted on both halves: the row still
    /// names its task, its root conversation and the digest of the report it carries, and the
    /// transcript record is the same body, past that attempt's own baseline — so the prompt in the
    /// parent's transcript is provably THIS task's note and not a same-shaped neighbour.
    /// </summary>
    private static async Task<(SessionQueuedMessage Note, TranscriptEntry Prompt)> AssertParentReceivedNoteAsync(
        Guid parentSessionId, AgentTask task, string report)
    {
        await using var verify = CreateContext();
        var note = await verify.SessionQueuedMessages.AsNoTracking().SingleAsync(
            m => m.AgentSessionId == parentSessionId && m.Origin == QueuedMessageOrigin.Delegation);
        note.Status.ShouldBe(QueuedMessageStatus.Sent);
        note.SentAt.ShouldNotBeNull();
        note.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        note.SourceTaskId.ShouldBe(task.Id);
        note.ConversationKey.ShouldBe($"task:{task.RootTaskId:N}");
        note.ContentDigest.ShouldBe(DelegationNoteDigest.Compute(report));
        note.LastDeliveryBaselineSequence.ShouldNotBeNull();

        var prompts = await verify.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == parentSessionId && t.Kind == TranscriptKinds.UserPrompt)
            .OrderBy(t => t.Sequence)
            .ToListAsync();
        // Counted over the parent's WHOLE transcript, not just the tail: a redelivery that typed a
        // second copy of the report would show up here, which is the failure a human would see.
        var carrying = prompts.FindAll(t => t.Text is not null && t.Text.Contains(report, StringComparison.Ordinal));
        carrying.Count.ShouldBe(1, "the report must reach the parent exactly once");
        var prompt = carrying[0];
        prompt.Text.ShouldBe(note.Body, "the parent's prompt is the queued note, byte for byte");
        prompt.Sequence.ShouldBeGreaterThan(note.LastDeliveryBaselineSequence!.Value);
        return (note, prompt);
    }

    internal static AgentTaskReplyService CreateService(
        TestScopeFactory? factory = null,
        DelegationSettings? settings = null,
        TimeProvider? timeProvider = null,
        ILogger<AgentTaskReplyService>? logger = null)
    {
        settings ??= new DelegationSettings { ReplyInlineMaxChars = 20_000 };
        return new AgentTaskReplyService(
            factory ?? new TestScopeFactory(),
            Options.Create(settings),
            new MockEventBus(),
            timeProvider ?? TimeProvider.System,
            logger ?? NullLogger<AgentTaskReplyService>.Instance);
    }

    internal static async Task<(AgentTask Task, Guid SessionId)> SeedDispatchedTaskAsync(
        string workingDirectory, Guid? parentSessionId = null, Action<AgentTask>? configure = null,
        string? connectionString = null)
    {
        var sessionId = await SeedSessionAsync(workingDirectory, connectionString);
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            ParentSessionId = parentSessionId,
            ReplyTo = parentSessionId is null ? AgentTaskReplyTo.None : AgentTaskReplyTo.Session,
            Title = "Seeded delegate",
            Goal = "Do the thing.",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Docs,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = workingDirectory,
            AgentSessionId = sessionId,
            Status = AgentTaskStatus.Dispatched,
            CreatedAt = DateTime.UtcNow,
            DispatchedAt = DateTime.UtcNow,
        };
        configure?.Invoke(task);

        await using var db = CreateContext(connectionString);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return (task, sessionId);
    }

    /// <summary>
    /// A second task on a session and agent that already exist — the warm-pool reuse shape, and the
    /// only way to make one session produce the same incident twice.
    /// </summary>
    private static async Task<AgentTask> SeedFollowUpTaskAsync(
        string workingDirectory, Guid sessionId, Guid agentId)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            ReplyTo = AgentTaskReplyTo.None,
            Title = "Follow-up on a warm delegate",
            Goal = "Do the other thing.",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Docs,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = workingDirectory,
            AgentSessionId = sessionId,
            AgentId = agentId,
            Status = AgentTaskStatus.Dispatched,
            CreatedAt = DateTime.UtcNow,
            DispatchedAt = DateTime.UtcNow,
        };

        await using var db = CreateContext();
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static async Task<Guid> SeedAgentAsync(string workingDirectory, string name, bool poolDelegate = true)
    {
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            Name = name,
            Slug = name,
            WorkingDirectory = workingDirectory,
            Details = "Pool delegate.",
            Status = AgentStatus.Running,
            ModelLevel = AgentModelLevel.Medium,
            IsPoolDelegate = poolDelegate,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        await using var db = CreateContext();
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    internal static async Task<Guid> SeedSessionAsync(string cwd, string? connectionString = null)
    {
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = CreateContext(connectionString);
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            CardId = null,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = cwd,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        await db.SaveChangesAsync();
        return sessionId;
    }

    /// <summary>
    /// A prompt, optional assistant text, then a TurnEnd — the shape a real turn leaves.
    /// <paramref name="entriesPerApiCall"/> models the real JSONL shape: a single API
    /// call emits several entries (text, tool call, tool result...) that all carry the same
    /// ApiCallId and REPEAT its usage numbers verbatim — so anything summing per entry overcounts.
    ///
    /// <paramref name="turnEndApiCallId"/> defaults to NULL, which is the legacy shape and the
    /// reason CARD-0046's deferral leaves all these tests on their existing path: with no response
    /// identity on the boundary there is nothing to wait for. Pass one to exercise the identity gate
    /// (see <see cref="SeedSplitTurnAsync"/> for the split shape it was written for).
    /// </summary>
    private static async Task SeedTurnAsync(
        Guid sessionId, string prompt, string? assistantText, int? inputTokens = null, int? outputTokens = null,
        int? cacheReadTokens = null, int? cacheCreationTokens = null, int entriesPerApiCall = 1,
        DateTime? timestamp = null, string? turnEndApiCallId = null, string? stopReason = null,
        bool closingVerdict = true, string? connectionString = null)
    {
        assistantText = TurnSeeding.ApplyClosingVerdict(prompt, assistantText, closingVerdict);
        await using var db = CreateContext(connectionString);
        var seq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence) ?? 0;

        db.TranscriptEntries.Add(NewEntry(sessionId, ++seq, TranscriptKinds.UserPrompt, prompt));
        if (assistantText is not null)
        {
            var apiCallId = $"msg_{Guid.NewGuid():N}";
            for (var i = 0; i < entriesPerApiCall; i++)
            {
                var entry = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText, assistantText);
                entry.ApiCallId = apiCallId;
                entry.Timestamp = timestamp;
                entry.InputTokens = inputTokens;
                entry.OutputTokens = outputTokens;
                entry.CacheReadTokens = cacheReadTokens;
                entry.CacheCreationTokens = cacheCreationTokens;
                db.TranscriptEntries.Add(entry);
            }
        }
        var end = NewEntry(sessionId, ++seq, TranscriptKinds.TurnEnd, null);
        end.StopReason = stopReason ?? TranscriptKinds.StopReasons.EndTurn;
        end.ApiCallId = turnEndApiCallId;
        db.TranscriptEntries.Add(end);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// CARD-0159: existing settlement tests predate the closing-line contract. Appending the
    /// matching <c>[antiphon-report:id done]</c> (stripped again at settle) keeps them on the
    /// marked path. Question reports and tests that pass <paramref name="closingVerdict"/> false
    /// are left untouched so they exercise the heuristic / nudge arms.
    /// </summary>
    private static string? ApplyClosingVerdict(string prompt, string? assistantText, bool closingVerdict)
    {
        if (!closingVerdict || string.IsNullOrEmpty(assistantText))
            return assistantText;
        if (AgentTaskReplyService.LooksLikeAQuestion(assistantText))
            return assistantText;
        if (assistantText.Contains("[antiphon-report:", StringComparison.Ordinal))
            return assistantText;
        var shortId = DelegationReportFormatter.TryReadTaskMarkerId(prompt);
        if (shortId is null)
            return assistantText;
        return assistantText.TrimEnd() + "\n" + DelegationReportFormatter.ReportToken(shortId, "done");
    }

    /// <summary>
    /// The Codex TUI sequence: a null-id commentary AgentMessage, its final_answer stamped with
    /// payload.turn_id, then task_complete carrying the same turn id 65 ms later.
    /// </summary>
    private static async Task<string> SeedCodexTurnAsync(
        Guid sessionId, string prompt, string narration, string? finalMessage)
    {
        var turnId = $"turn_{Guid.NewGuid():N}";
        var at = DateTime.UtcNow;
        await using var db = CreateContext();
        var seq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence) ?? 0;

        db.TranscriptEntries.Add(NewEntry(sessionId, ++seq, TranscriptKinds.UserPrompt, prompt));

        var commentary = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText, narration);
        commentary.Timestamp = at;
        db.TranscriptEntries.Add(commentary);

        if (finalMessage is not null)
        {
            var final = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText,
                ApplyClosingVerdict(prompt, finalMessage, closingVerdict: true));
            final.ApiCallId = turnId;
            final.Timestamp = at.AddMilliseconds(65);
            db.TranscriptEntries.Add(final);
        }

        var end = NewEntry(sessionId, ++seq, TranscriptKinds.TurnEnd, null);
        end.StopReason = "end_turn";
        end.ApiCallId = turnId;
        end.Timestamp = at.AddMilliseconds(130);
        db.TranscriptEntries.Add(end);
        await db.SaveChangesAsync();
        return turnId;
    }

    /// <summary>
    /// The measured split shape (CARD-0046 §1.2, session 7f9d06a5): mid-turn narration under its own
    /// API call, then the turn-ending response written as TWO JSONL records sharing ONE
    /// <c>message.id</c> — a signature-only thinking record, which normalizes to a BARE TurnEnd, and
    /// 0.01-1.2 s later the text record plus its own (deduped) TurnEnd sibling.
    ///
    /// <paramref name="finalMessage"/> null stops after the bare TurnEnd — the instant settlement
    /// used to fire in. Returns the turn-ending response's ApiCallId so a test can land its text
    /// afterwards, exactly as the tailer does.
    /// </summary>
    private static async Task<string> SeedSplitTurnAsync(
        Guid sessionId, string prompt, string narration, string? finalMessage)
    {
        var finalCallId = $"msg_{Guid.NewGuid():N}";
        await using (var db = CreateContext())
        {
            var seq = await db.TranscriptEntries
                .Where(t => t.AgentSessionId == sessionId)
                .MaxAsync(t => (long?)t.Sequence) ?? 0;

            db.TranscriptEntries.Add(NewEntry(sessionId, ++seq, TranscriptKinds.UserPrompt, prompt));

            // An EARLIER API call: the "I'll start by…" narration between tool calls. Non-empty, so
            // the "no text yet — leave it running" guard never fired.
            var chatter = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText, narration);
            chatter.ApiCallId = $"msg_{Guid.NewGuid():N}";
            db.TranscriptEntries.Add(chatter);

            // The thinking record of the turn-ending response: a TurnEnd carrying that response's id
            // and NOTHING else.
            var bareEnd = NewEntry(sessionId, ++seq, TranscriptKinds.TurnEnd, null);
            bareEnd.StopReason = "end_turn";
            bareEnd.ApiCallId = finalCallId;
            db.TranscriptEntries.Add(bareEnd);
            await db.SaveChangesAsync();
        }

        if (finalMessage is not null)
            await AppendFinalMessageAsync(sessionId, finalCallId, ApplyClosingVerdict(prompt, finalMessage, true)!);
        return finalCallId;
    }

    /// <summary>The text record of an already-ended response, and its duplicate TurnEnd sibling.</summary>
    private static async Task AppendFinalMessageAsync(
        Guid sessionId, string apiCallId, string finalMessage, string? promptForVerdict = null)
    {
        if (promptForVerdict is not null)
            finalMessage = ApplyClosingVerdict(promptForVerdict, finalMessage, true) ?? finalMessage;
        await using var db = CreateContext();
        var seq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence) ?? 0;

        var text = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText, finalMessage);
        text.ApiCallId = apiCallId;
        db.TranscriptEntries.Add(text);

        var end = NewEntry(sessionId, ++seq, TranscriptKinds.TurnEnd, null);
        end.StopReason = "end_turn";
        end.ApiCallId = apiCallId;
        db.TranscriptEntries.Add(end);
        await db.SaveChangesAsync();
    }

    /// <summary>One entry appended at the session's next sequence, with a real record timestamp.</summary>
    internal static async Task SeedEntryAsync(
        Guid sessionId, string kind, string? text, DateTime timestamp, string? apiCallId = null,
        string? toolUseId = null, string? toolName = null)
    {
        await using var db = CreateContext();
        var seq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence) ?? 0;

        var entry = NewEntry(sessionId, seq + 1, kind, text);
        entry.Timestamp = timestamp;
        entry.ApiCallId = apiCallId;
        entry.ToolUseId = toolUseId;
        entry.ToolName = toolName;
        if (kind == TranscriptKinds.TurnEnd)
            entry.StopReason = "end_turn";
        db.TranscriptEntries.Add(entry);
        await db.SaveChangesAsync();
    }

    private static Task SeedToolCallAsync(Guid sessionId, string toolName, string toolUseId, DateTime at) =>
        SeedEntryAsync(
            sessionId, TranscriptKinds.ToolCall, null, at,
            apiCallId: $"msg_{Guid.NewGuid():N}", toolUseId: toolUseId, toolName: toolName);

    /// <summary>
    /// The measured background fan-out (session ac09cffd seqs 1-19): the brief, a line of narration,
    /// four <c>Agent</c> ToolCalls each answered instantly by the async-launch marker, then the
    /// announcement and a REAL turn end whose text has already landed under the same ApiCallId —
    /// so nothing in slice 1 defers it. Returns the four <c>toolu_…</c> ids, in launch order.
    /// </summary>
    private static async Task<List<string>> SeedSubagentFanOutAsync(
        Guid sessionId, DateTime dispatchedAt, Guid taskId)
    {
        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            DelegationReportFormatter.TaskMarker(taskId) + "\n\nJudge whether commit ce48f50 is correct.",
            dispatchedAt.AddMinutes(1));
        await SeedEntryAsync(
            sessionId, TranscriptKinds.AssistantText,
            "The commit is large but well-scoped. I'll fan out four parallel review agents.",
            dispatchedAt.AddMinutes(1));

        var launched = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var toolUseId = $"toolu_{Guid.NewGuid():N}";
            launched.Add(toolUseId);
            await SeedToolCallAsync(
                sessionId, TranscriptKinds.AgentToolName, toolUseId, dispatchedAt.AddMinutes(1));
            await SeedEntryAsync(
                sessionId, TranscriptKinds.ToolResult,
                TranscriptKinds.AsyncAgentLaunchMarker
                + " successfully. (This tool result is internal metadata — never quote or paste any "
                + "part of it, including the agentId below, into a user-facing reply.)",
                dispatchedAt.AddMinutes(1), toolUseId: toolUseId);
        }

        await SeedResponseAsync(
            sessionId,
            "Four review agents are running in parallel — proposal fidelity, the state model, the "
            + "allocator, and menu safety. I'll synthesize when they report.",
            dispatchedAt.AddMinutes(1),
            DelegationReportFormatter.TaskMarker(taskId));
        return launched;
    }

    /// <summary>
    /// One background subagent reporting: the <c>&lt;task-notification&gt;</c> USER record naming the
    /// launch it answers, then the turn the delegate takes in response — a BARE TurnEnd first (the
    /// notification turns really are the split shape, ac09cffd seqs 21-23) and then its text.
    /// </summary>
    private static async Task SeedSubagentNotificationAsync(
        Guid sessionId, string toolUseId, string delegateReply, DateTime at, Guid? taskId = null)
    {
        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            $"{TranscriptKinds.TaskNotificationPrefix}\n<task-id>a548067d72b9d6de9</task-id>\n"
            + $"<tool-use-id>{toolUseId}</tool-use-id>\n<status>completed</status>\n"
            + "<result>The subagent's own report.</result>\n</task-notification>",
            at);

        var apiCallId = $"msg_{Guid.NewGuid():N}";
        var text = taskId is Guid id
            ? ApplyClosingVerdict(DelegationReportFormatter.TaskMarker(id), delegateReply, true) ?? delegateReply
            : delegateReply;
        await SeedEntryAsync(sessionId, TranscriptKinds.TurnEnd, null, at, apiCallId);
        await SeedEntryAsync(sessionId, TranscriptKinds.AssistantText, text, at, apiCallId);
        await SeedEntryAsync(sessionId, TranscriptKinds.TurnEnd, null, at, apiCallId);
    }

    /// <summary>An assistant response: its text and the TurnEnd sibling that shares its message id.</summary>
    private static async Task SeedResponseAsync(
        Guid sessionId, string text, DateTime timestamp, string? promptForVerdict = null)
    {
        var apiCallId = $"msg_{Guid.NewGuid():N}";
        var body = promptForVerdict is null ? text : ApplyClosingVerdict(promptForVerdict, text, true) ?? text;
        await SeedEntryAsync(sessionId, TranscriptKinds.AssistantText, body, timestamp, apiCallId);
        await SeedEntryAsync(sessionId, TranscriptKinds.TurnEnd, null, timestamp, apiCallId);
    }

    /// <summary>
    /// What a manual <c>/compact</c> actually leaves behind, in the ARRIVAL order measured on
    /// session c8d07c43 (seqs 132-136): the raw echo of the typed line first, then the boundary,
    /// then the synthetic continuation prompt, then the two wrapper records — whose own timestamps
    /// run backwards against their sequences, which is why nothing here may lean on ordering by
    /// time. Five records, four of them USER, none of them a prompt anybody typed (CARD-0041).
    /// </summary>
    private static async Task SeedCompactionRecordsAsync(Guid sessionId, DateTime at, string typed)
    {
        var args = typed["/compact".Length..].TrimStart();
        await SeedEntryAsync(sessionId, TranscriptKinds.UserPrompt, typed, at);
        await SeedEntryAsync(
            sessionId, TranscriptKinds.CompactBoundary,
            $"Context compacted {TranscriptKinds.ManualCompactMarker}", at.AddMinutes(2));
        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            TranscriptKinds.CompactionContinuationPromptPrefix
            + " that ran out of context. The summary below covers…", at.AddMinutes(2));
        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            "<command-name>/compact</command-name>\n            <command-message>compact</command-message>\n"
            + $"            <command-args>{args}</command-args>", at);
        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            "<local-command-stdout>Compacted (ctrl+o to see full summary)</local-command-stdout>",
            at.AddMinutes(2));
    }

    /// <summary>
    /// The warm-reuse shape end to end: a PREVIOUS task's finished turn (before this task existed),
    /// then the focused <c>/compact</c> the reuse path sends, then this task's brief — which is
    /// exactly where session c8d07c43 was when its task was failed as unattributable.
    /// </summary>
    private static async Task SeedWarmReuseAfterCompactionAsync(
        Guid sessionId, DateTime dispatchedAt, Guid taskId)
    {
        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            DelegationReportFormatter.TaskMarker(Guid.NewGuid()) + "\n\nThe task before this one.",
            dispatchedAt.AddMinutes(-38));
        await SeedResponseAsync(
            sessionId, "Plan delivered: docs/superpowers/specs/2026-08-14-card-0046.md",
            dispatchedAt.AddMinutes(-30));

        await SeedCompactionRecordsAsync(
            sessionId, dispatchedAt.AddMinutes(1),
            "/compact This session is being handed NEW, unrelated work. Keep only context useful for: X");

        await SeedEntryAsync(
            sessionId, TranscriptKinds.UserPrompt,
            DelegationReportFormatter.TaskMarker(taskId) + "\n\nImplement slices 2 and 3.",
            dispatchedAt.AddMinutes(3));
    }

    /// <summary>
    /// CARD-0336: OnTurnEnd enqueues the closing-line nudge (the row is the ask) but the reply
    /// harness's root-scoped AppDbContext does not flush ReportNudgeMessageId. Bind the id from
    /// the queued Delegation row so CARD-0248's deliver-then-later-boundary path is real.
    /// </summary>
    private static async Task BindEnqueuedNudgeIdAsync(Guid sessionId, Guid taskId)
    {
        await using var db = CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        if (task.ReportNudgeMessageId is not null)
            return;
        var msg = await db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId && m.Origin == QueuedMessageOrigin.Delegation)
            .OrderByDescending(m => m.CreatedAt)
            .FirstOrDefaultAsync();
        msg.ShouldNotBeNull(
            "first OnTurnEnd must enqueue the closing-line nudge so CARD-0248 has a message id");
        task.ReportNudgeMessageId = msg.Id;
        task.ReportNudgedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    private static async Task MarkNudgeDeliveredAsync(Guid taskId, DateTime sentAt)
    {
        await using var db = CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.ReportNudgeMessageId.ShouldNotBeNull();
        var msg = await db.SessionQueuedMessages.SingleAsync(m => m.Id == task.ReportNudgeMessageId);
        msg.SentAt = sentAt;
        msg.Status = QueuedMessageStatus.Sent;
        // CARD-0329: the postdate gate reads enqueue CreatedAt. A backdated SentAt
        // must not leave CreatedAt after that stamp.
        if (msg.CreatedAt > sentAt)
            msg.CreatedAt = sentAt;
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// CARD-0248: nudge, mark the nudge delivered in the past, then add a later text-less
    /// TurnEnd so settle-anyway can fire as FinalMessageMissing.
    /// </summary>
    private static async Task SettleTextlessAfterNudgeAsync(
        AgentTaskReplyService service, Guid sessionId, Guid taskId)
    {
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await BindEnqueuedNudgeIdAsync(sessionId, taskId);
        var sentAt = DateTime.UtcNow.AddMinutes(-10);
        await MarkNudgeDeliveredAsync(taskId, sentAt);
        await using (var db = CreateContext())
        {
            var seq = await db.TranscriptEntries
                .Where(t => t.AgentSessionId == sessionId)
                .MaxAsync(t => t.Sequence);
            var end = NewEntry(sessionId, seq + 1, TranscriptKinds.TurnEnd, null);
            end.StopReason = TranscriptKinds.StopReasons.EndTurn;
            end.ApiCallId = $"msg_{Guid.NewGuid():N}";
            end.CreatedAt = sentAt.AddMinutes(1);
            db.TranscriptEntries.Add(end);
            await db.SaveChangesAsync();
        }

        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
    }

    private static TranscriptEntry NewEntry(Guid sessionId, long sequence, string kind, string? text) => new()
    {
        Id = Guid.NewGuid(),
        AgentSessionId = sessionId,
        Sequence = sequence,
        Kind = kind,
        Text = text,
        CreatedAt = DateTime.UtcNow,
    };

    internal static AppDbContext CreateContext(string? connectionString = null) =>
        new(TestDbFixture.CreateDbContextOptions(connectionString ?? ReplyConnection));

    /// <summary>
    /// The reply service is a singleton that opens a DI scope per operation. This supplies the two
    /// services it resolves — a real DbContext and a real queue. By default the queue's runtime is
    /// never driven, so those tests assert the persisted rows; the V-5 delivery tests register a
    /// terminal on it (see <see cref="AttachTerminal"/>) and carry the note all the way to the
    /// recipient's transcript.
    /// </summary>
    internal sealed class TestScopeFactory : IServiceScopeFactory, IServiceScope, IServiceProvider
    {
        private readonly ServiceProvider _provider;
        private readonly bool _freshScopes;

        /// <summary>Records what the settle path asked to stop — the ephemeral-cleanup assertion.</summary>
        /// <remarks>Its kills close the session row like the real stopper does (CARD-0691 D-3).</remarks>
        public RecordingSessionStopper Stopper { get; }

        public TestScopeFactory(
            string? worktreeRoot = null,
            SupervisionSettings? supervision = null,
            DelegationSettings? delegation = null,
            bool routingPins = false,
            RecordingGitWorkspaceService? gitSpy = null,
            Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor? saveInterceptor = null,
            LandDeliveryBoundary? boundary = null,
            Action<IServiceCollection>? configureServices = null,
            string? connectionString = null,
            bool freshScopes = false,
            bool registerReplies = false)
        {
            _freshScopes = freshScopes;
            connectionString ??= ReplyConnection;
            Stopper = new RecordingSessionStopper { StopsSessionsIn = connectionString };
            var services = new ServiceCollection();
            services.AddLogging();
            if (boundary is not null) services.AddSingleton<LandDeliveryBoundary>(boundary);
            services.AddDbContext<AppDbContext>(o =>
            {
                o.UseNpgsql(connectionString);
                if (saveInterceptor is not null)
                    o.AddInterceptors(saveInterceptor);
            });
            services.AddSingleton<Antiphon.Server.Application.Interfaces.IEventBus, MockEventBus>();
            services.AddSingleton(Options.Create(supervision ?? new SupervisionSettings()));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            services.AddSingleton(Options.Create(delegation ?? new DelegationSettings()));
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton(Options.Create(new AgentSessionSettings()));
            services.AddSingleton<AgentSessionRuntime>();
            services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
            services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
            services.AddSingleton<SessionMessageQueueService>();
            services.AddApiErrorRecoveryPersistence();
            services.AddSingleton<ApiErrorRecoveryService>();
            // Production (Program.cs) registers CapacityRecoveryService unconditionally.
            services.AddSingleton<CapacityRecoveryService>();
            services.AddScoped<Antiphon.Server.Application.Interfaces.ICapacityRecoveryStore, Antiphon.Server.Infrastructure.Data.CapacityRecoveryStore>();
            services.AddScoped<Antiphon.Server.Application.Interfaces.IModelAvailabilityStore, Antiphon.Server.Infrastructure.Data.ModelAvailabilityStore>(); services.AddScoped<ModelAvailability>();
            // The settle path's collaborators: merge-back, the Merge-task spawner, ephemeral cleanup.
            services.AddSingleton<Antiphon.Server.Application.Interfaces.IDelegateSessionStopper>(Stopper);
            services.AddSingleton<DelegationWorkspaceResolver>();
            services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<AgentTaskService>();
            if (registerReplies) services.AddSingleton<AgentTaskReplyService>();
            if (routingPins)
            {
                services.AddScoped<IRoutingPinStore, RoutingPinStore>();
                services.AddScoped<RoutingPinService>();
            }
            services.AddScoped<AgentReviewCheckpointService>();
            services.TryAddScoped<IAgentReviewCheckpointStore, AgentReviewCheckpointStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<AgentFilesService>();
            services.TryAddScoped<IAgentFilesStore, AgentFilesStore>();
            services.AddScoped<IWorkspaceProgressProbe>(sp => sp.GetRequiredService<AgentFilesService>());
            services.AddDelegationWorktreeGraph(new GitSettings
            {
                WorktreeBasePath = worktreeRoot ?? CurrentCase?._worktrees.Path ?? Path.Combine(Path.GetTempPath(), "antiphon-reply-wt"),
                WorktreeStaleAfterDays = 7,
                WorktreeJanitorIntervalHours = 24,
            }, workspaceGit: gitSpy);
            services.AddSingleton(Options.Create(new DeliverablesSettings
            {
            }));
            services.AddSingleton<DeliverableBundleService>();
            configureServices?.Invoke(services);
            _provider = services.BuildServiceProvider();
        }

        /// <summary>
        /// One shared scope by default, so every pass sees one change tracker. <c>freshScopes</c> gives each pass its
        /// own scope and context, as the singleton service has in production (CARD-2712 later-pass checks).
        /// </summary>
        public IServiceScope CreateScope() => _freshScopes ? _provider.CreateScope() : this;
        public IServiceProvider ServiceProvider => _provider;
        public object? GetService(Type serviceType) => _provider.GetService(serviceType);
        public void Dispose() { }

        private sealed class TempWorkspaceMarker;
    }

    internal sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-reply-test").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }
}
