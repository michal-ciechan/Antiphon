using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Delivery-time composer verification (the TUI-echo-probe replacement): a delivered body must
/// show up on the rendered screen BEFORE the submitting Enter goes out, and the Enter must produce
/// output. Failure paths: message reverts to Pending, a DeliveryVerificationFailed incident is
/// recorded, and (always-on agents only) the wedged session is killed for the supervisor to
/// restart; the stranded-queue watchdog then redelivers. The FakeAgentProtocolAdapter simulates
/// the composer: typed input echoes into the rendered screen, a lone CR clears it and emits an
/// ack (EchoTypedInputToScreen=false / SubmitAck="" simulate the two wedge modes).
/// Harness lives in <see cref="BridgeQueueHarness"/> (shared with the launch-note, compaction
/// recovery, and batching suites).
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public partial class SessionMessageQueueDeliveryVerificationTests
{
    private const double TestClockSpeed = 5;

    // Re-press every 1s virtual inside a 3s deadline. At speed 5 that last Enter is due
    // 200ms of real time before the deadline, and a host stall drops it. These tests scale
    // only the deadline so the window stays 3s real. The interval stays on the fast clock
    // and SubmitAttempts still caps the count. Grace rows keep the 3s virtual deadline.
    private static int RePressConfirmTimeoutSeconds => (int)(3 * TestClockSpeed);

    private static AppDbContext CreateContext() => BridgeQueueHarness.CreateContext();

    // Supported Claude deliveries use the shared generation-bound dialog fixture.
    private static Task<BridgeQueueHarness> CreateClaudeHarnessAsync(BridgeQueueHarness.HarnessOptions options) =>
        BridgeQueueHarness.CreateAsync(options with { ClaudeDialogObservation = true });

    // secondFlow: the test itself waits on the clock beside the queue, so the time between the two has to pass.
    private static Task<BridgeQueueHarness> CreateHarnessAsync(bool alwaysOn, bool rePressMargin = false, bool secondFlow = false) =>
        CreateClaudeHarnessAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = alwaysOn,
            TimeProvider = secondFlow ? QueueTestClock.Advancing(TestClockSpeed) : QueueTestClock.SkippingDelays(),
            ConfigureDeliveryVerification = rePressMargin
                ? v => v.TranscriptConfirmTimeoutSeconds = RePressConfirmTimeoutSeconds
                : null,
        });

    // CARD-2742: after the submitting Enter the screen shows no readable Claude box, so the
    // unobservable confirm keeps the advance-based screen rule.
    private static void HideClaudeBoxAfterEnter(BridgeQueueHarness h) =>
        h.Adapter.ConditionalInputWritten = request =>
        {
            if (request.Input == "\r")
                h.Adapter.RenderedScreenOverride = "a Claude redraw with no composer box on screen";
        };

    // "No incident" assertions go through this so a failure names the incident instead of
    // reading "True should be False" (CARD-0201 spent a build cycle learning it was kind 36).
    private static async Task<List<string>> IncidentsOfAsync(AppDbContext db, Guid agentId) =>
        (await db.AgentIncidents
            .Where(i => i.AgentId == agentId)
            .Select(i => new { i.Kind, i.Severity, i.Message })
            .ToListAsync())
        .Select(i => $"{i.Kind}:{i.Severity}:{i.Message}")
        .ToList();

    [Test]
    public async Task Verified_delivery_types_body_then_submits_and_leaves_no_incident()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);

        var dto = await h.Queue.EnqueueAsync(
            h.SessionId, "verified hello", MessageSendMode.WhenIdle, CancellationToken.None);

        dto.Messages.ShouldBeEmpty("idle session: the message delivers straight away");
        h.Adapter.Inputs.ShouldBe(["verified hello", "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe(["verified hello"]);
        await using var db = CreateContext();
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Claude_reactive_recovery_uses_guarded_escape_only_on_a_clear_screen(bool modalBeforeEscape)
    {
        await using var h = await ObservableHarnessAsync(alwaysOn: false);
        const string body = "guarded reactive recovery body";
        h.Adapter.EchoTypedInputToScreen = false;
        h.Adapter.BeforeConditionalInput = () =>
        {
            if (modalBeforeEscape && h.Adapter.Inputs.Count == 1)
                h.Adapter.RenderedScreenOverride =
                    "Which option?\n❯ 1. First\n2. Second\nEnter to select · Esc to cancel";
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        string[] expected = modalBeforeEscape ? [body] : [body, "\u001b", body];
        h.Adapter.Inputs.ShouldBe(expected);
        // Every recovery write stays behind the dialog guard.
        h.Adapter.ConditionalInputs.ShouldBe(expected);
        h.Adapter.SubmittedBodies.ShouldBeEmpty("composer evidence is absent, so Enter stays withheld");
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    public async Task Wedged_composer_withholds_enter_reverts_message_and_restarts_always_on_agent()
    {
        // A session that has TAKEN A TURN and then wedged — the shape CARD-0055 was designed for and
        // the one the kill is right about. CARD-0103's refund covers the opposite shape (a session
        // that has produced nothing yet, i.e. is still becoming input-responsive) and must not reach
        // in here; the transcript entry is what tells them apart, so this test states it outright.
        await using var h = await ObservableHarnessAsync();
        h.Adapter.EchoTypedInputToScreen = false; // typed text never renders: wedged terminal

        var dto = await h.Queue.EnqueueAsync(
            h.SessionId, "into the void", MessageSendMode.WhenIdle, CancellationToken.None);

        // CARD-0137 S5: idle Supported kinds (Claude, after S1) get one Esc-and-retype. Enter is
        // still withheld — the composer never showed the body.
        h.Adapter.Inputs.ShouldBe(["into the void", "\u001b", "into the void"]);
        h.Adapter.Inputs.ShouldNotContain("\r");

        dto.Messages.Count.ShouldBe(1);
        dto.Messages[0].Status.ShouldBe(nameof(QueuedMessageStatus.Pending));

        await using var db = CreateContext();
        var incident = await db.AgentIncidents.SingleOrDefaultAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed);
        incident.ShouldNotBeNull();
        incident.Message.ShouldContain("required composer evidence was not observed");

        h.Adapter.Killed.ShouldBeTrue("always-on agent: the wedged session is killed for the supervisor to restart");
        h.Adapter.KillGenerationCalls.ShouldNotBeEmpty();
        h.Adapter.KillCount.ShouldBe(0);
    }

    [Test]
    public async Task Swallowed_submit_reverts_message_and_restarts_always_on_agent()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true, rePressMargin: true);
        // Enter lands but produces no output AND submits nothing. Both knobs: SubmitAck alone
        // still records the prompt in the fake, and a recorded (stamped) prompt IS a confirmed
        // delivery whatever the screen did (CARD-0201) — the swallow is what this test is about.
        h.Adapter.SubmitAck = "";
        h.Adapter.SwallowSubmits = 99;

        await h.Queue.EnqueueAsync(
            h.SessionId, "swallowed submit", MessageSendMode.WhenIdle, CancellationToken.None);

        // CARD-0164: an unobservable baseline (no transcript yet) now gets the SAME
        // SubmitAttempts-bounded re-press loop an observable baseline already had, instead of
        // failing fast on the first swallowed Enter - so a genuinely-swallowed submit burns all
        // 3 attempts before reverting, same as it always has for an observable-baseline session.
        h.Adapter.Inputs.ShouldBe(["swallowed submit", "\r", "\r", "\r"]);

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.SentAt.ShouldBeNull();

        var incident = await db.AgentIncidents.SingleOrDefaultAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed);
        incident.ShouldNotBeNull();
        incident.Message.ShouldContain("no output");
        h.Adapter.Killed.ShouldBeTrue();
    }

    [Test]
    public async Task Non_always_on_agent_gets_incident_and_revert_but_no_kill()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.EchoTypedInputToScreen = false;

        await h.Queue.EnqueueAsync(
            h.SessionId, "manual agent message", MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
            .ShouldBeTrue();
        h.Adapter.Killed.ShouldBeFalse("not always-on: never kill a human's session out from under them");
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        h.Adapter.KillCount.ShouldBe(0);
    }

    [Test]
    public async Task A_deferred_re_check_of_a_row_sent_without_a_retained_generation_declines_the_recovery_kill()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        const string body = "deferred body without retained generation";
        var floor = await h.CurrentTranscriptMaxSequenceAsync();
        var id = await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: floor,
            status: QueuedMessageStatus.Sent, legacyNullGeneration: true);

        // CARD-0501 captures a NEW token before Enter-only input, so that is no longer a
        // missing-token producer. Keep CARD-0502's guard pinned at the actual failure handoff.
        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord,
            CancellationToken.None, capturedGeneration: null);

        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        h.Adapter.KillCount.ShouldBe(0);
        h.Adapter.Killed.ShouldBeFalse();
        h.Adapter.Inputs.ShouldBeEmpty();
        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.SentAt.ShouldBeNull();
        message.LastDeliveryGeneration.ShouldBeNull();
        message.DeliveryAttempts.ShouldBe(1);
        var declined = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == h.AgentId
                && i.Kind == AgentIncidentKind.DeliveryVerificationFailed
                && i.Message.Contains("Destructive recovery was declined"));
        declined.Message.ShouldContain("retained no accepted generation");
    }

    [Test]
    public async Task Send_now_throws_conflict_when_delivery_cannot_be_verified()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        h.Adapter.EchoTypedInputToScreen = false;

        await Should.ThrowAsync<ConflictException>(() =>
            h.Queue.EnqueueAsync(h.SessionId, "send now please", MessageSendMode.Now, CancellationToken.None));

        h.Adapter.Inputs.ShouldBe(["send now please", "\u001b", "send now please"],
            "S5 one-shot recovery, then Enter withheld on an unverified delivery");
    }

    [Test]
    public async Task Failed_turn_end_flush_does_not_broadcast_session_finished()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);

        await h.MarkWorkingAsync();
        await h.Queue.EnqueueAsync(h.SessionId, "held message", MessageSendMode.WhenIdle, CancellationToken.None);
        h.Adapter.EchoTypedInputToScreen = false;

        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        h.EventBus.PublishedEvents.ShouldNotContain(
            e => e.EventName == "SessionFinished",
            "a failed delivery is not 'queue empty and agent finished'");
        h.EventBus.PublishedEvents.ShouldContain(e => e.EventName == "SessionQueueChanged");
    }

    [Test]
    public async Task Stranded_watchdog_redelivers_pending_messages_on_idle_always_on_sessions()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);

        await h.SeedPendingMessageAsync("stranded message");

        var flushed = await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);

        flushed.ShouldBe(1);
        h.Adapter.Inputs.ShouldBe(["stranded message", "\r"]);
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task Stranded_watchdog_skips_non_always_on_agents_and_working_sessions()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: false);

        await h.SeedPendingMessageAsync("not mine to flush");
        (await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None))
            .ShouldBe(0, "non-always-on agents are never auto-flushed");

        // Flip to always-on but make the session busy: still not flushed.
        await using (var db = CreateContext())
        {
            await db.Agents.Where(a => a.Id == h.AgentId)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.AlwaysOn, true));
        }
        await h.MarkWorkingAsync();
        (await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None))
            .ShouldBe(0, "working sessions are never interrupted");

        h.Adapter.Inputs.ShouldBeEmpty();
    }

    // PR 6's inseparable pair: the CompactBoundary transcript kind ships WITH this exclusion — a
    // boundary row after the last TurnEnd would otherwise read as "working" forever, stranding
    // every WhenIdle message (including the compaction recovery note itself). Still idle after
    // CARD-0041, and for the SAME reason: an auto boundary is excluded from activity, not ranked
    // as an end (the manual-boundary-as-end cases are further down).
    [Test]
    public async Task Session_with_compact_boundary_after_last_turn_end_reads_idle()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);

        await h.InsertTurnAsync("earlier question", "earlier answer");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.CompactBoundary, "Context compacted (auto)");

        var dto = await h.Queue.EnqueueAsync(
            h.SessionId, "after the compaction", MessageSendMode.WhenIdle, CancellationToken.None);

        dto.Messages.ShouldBeEmpty("a compacted-but-idle session must take the idle fast-path");
        h.Adapter.SubmittedBodies.ShouldBe(["after the compaction"]);
    }

    [Test]
    public async Task Queued_user_prompt_is_inert_for_the_server_working_rule()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.QueuedUserPrompt,
            "a completion note accepted by a busy composer",
            timestamp: h.Now.AddMinutes(1));

        await using var db = CreateContext();
        (await SessionMessageQueueStore.IsWorkingAsync(db, h.SessionId, CancellationToken.None))
            .ShouldBeFalse("a queued_command confirms delivery only; it is not turn activity");
    }

    [Test]
    public async Task Queue_operation_rows_are_inert_for_the_server_working_rule()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueueEnqueue, "Hi", timestamp: h.Now.AddMinutes(1));
        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueueDequeue, "Hi", timestamp: h.Now.AddMinutes(1));
        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueueRemove, "Hi", timestamp: h.Now.AddMinutes(1));

        await using var db = CreateContext();
        (await SessionMessageQueueStore.IsWorkingAsync(db, h.SessionId, CancellationToken.None))
            .ShouldBeFalse("queue-operation housekeeping is not turn activity");
    }

    [Test]
    public async Task Queued_user_prompt_is_a_turn_prompt_for_settlement_and_the_delivery_watchdog()
    {
        // CARD-0132 S2.4 kept QueuedUserPrompt inert here (this test used to assert TurnPrompts
        // empty / HasTurnPromptSinceAsync false). CARD-0135 reverses that: the timestamp-ranking
        // trap that justified inertness does not transfer to TranscriptPromptSpan (sequence
        // orders; Timestamp only meets DispatchedAt). Working/idle stays inert — see
        // Queued_user_prompt_is_inert_for_the_server_working_rule, which must stay green unedited.
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        var dispatchedAt = h.Now.AddMinutes(-1);
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.QueuedUserPrompt,
            "a queued completion note is not a task brief",
            timestamp: h.Now);

        await using var db = CreateContext();
        var span = await TranscriptPromptSpan.LoadAsync(new TranscriptPromptSpanStore(db), new EfUnitOfWork(db), h.SessionId, dispatchedAt, CancellationToken.None);
        var queued = span.TurnPrompts.ShouldHaveSingleItem();
        queued.Kind.ShouldBe(TranscriptKinds.QueuedUserPrompt);
        (await TranscriptPromptSpan.HasTurnPromptSinceAsync(new TranscriptPromptSpanStore(db), new EfUnitOfWork(db), h.SessionId, dispatchedAt, CancellationToken.None))
            .ShouldBeTrue();
    }

    // ---- CARD-0041: a compacted session read "working" for two days --------------------------
    // The stored rows of session e77fb0a7 after its last real turn, verbatim (identifiers are the
    // stored sequences; note the timestamps are NON-monotonic against sequence — the boundary is
    // stamped LATER than the continuation record that follows it). Two shapes escaped the old
    // exclusions: the RAW typed "/compact …" prompt (Claude records the typed text as a plain user
    // record IN ADDITION to the <command-name> wrapper) and the synthetic continuation prompt.
    // The fix ranks a MANUAL boundary as the turn's end and excludes the continuation from
    // activity; both are needed, and neither may lean on the backfill timestamp override.
    private const string CompactionContinuation =
        "This session is being continued from a previous conversation that ran out of context. "
        + "The conversation is summarized below:";

    private static DateTime At(int hour, int minute, int second) =>
        new(2026, 8, 11, hour, minute, second, DateTimeKind.Utc);

    [Test]
    public async Task Card_0041_post_compaction_records_read_idle_on_sequence_alone()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);

        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, "the real work", timestamp: At(10, 40, 0));
        await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "done", timestamp: At(10, 46, 22));
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.TurnEnd, stopReason: "end_turn", timestamp: At(10, 46, 22));
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt, "/compact This session is being handed NEW, unrelated work",
            timestamp: At(10, 53, 10));
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.CompactBoundary, "Context compacted (manual)", timestamp: At(10, 54, 4));
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt, CompactionContinuation, timestamp: At(10, 53, 54));
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt, "<command-name>/compact</command-name>", timestamp: At(10, 53, 10));
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt, "<local-command-stdout>Compacted</local-command-stdout>",
            timestamp: At(10, 54, 4));

        var dto = await h.Queue.EnqueueAsync(
            h.SessionId, "the brief that stranded for two days", MessageSendMode.WhenIdle, CancellationToken.None);

        dto.Working.ShouldBeFalse("the manual boundary is the turn's end; nothing after it is activity");
        dto.Messages.ShouldBeEmpty();
        h.Adapter.SubmittedBodies.ShouldBe(["the brief that stranded for two days"]);
    }

    // Boundary-as-end ALONE would leave this stuck: with the continuation stamped after the
    // boundary, the timestamp override cannot rescue it either. The exclusion does the work — and
    // the runner, which has no override at all, depends on it for every shape.
    [Test]
    public async Task Continuation_prompt_after_a_manual_boundary_is_not_activity()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);

        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.TurnEnd, stopReason: "end_turn", timestamp: At(10, 46, 22));
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.CompactBoundary, "Context compacted (manual)", timestamp: At(10, 54, 4));
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt, CompactionContinuation, timestamp: At(10, 54, 30));

        var dto = await h.Queue.EnqueueAsync(
            h.SessionId, "after the continuation", MessageSendMode.WhenIdle, CancellationToken.None);

        dto.Working.ShouldBeFalse();
        h.Adapter.SubmittedBodies.ShouldBe(["after the continuation"]);
    }

    // The deliberate NON-exclusion: matching raw "/"-prefixed text was rejected, because a real
    // prompt may legitimately start with a slash. Without a boundary to outrank it, it is activity.
    [Test]
    public async Task Raw_slash_prefixed_prompt_with_no_boundary_still_reads_working()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);

        await h.InsertTurnAsync("earlier question", "earlier answer");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, "/compact keep the API contract notes");

        var dto = await h.Queue.EnqueueAsync(
            h.SessionId, "must wait", MessageSendMode.WhenIdle, CancellationToken.None);

        dto.Working.ShouldBeTrue("a typed prompt is activity, boundary or no boundary");
        dto.Messages.Select(m => m.Body).ShouldBe(["must wait"]);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    // The manual-only scoping (plan refinement B): auto-compaction fires when a request starts over
    // the context threshold — MID-turn, prompt already submitted. Counting it as an end would type
    // a WhenIdle message into a working composer.
    [Test]
    public async Task Auto_compaction_boundary_mid_turn_still_reads_working()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);

        await h.InsertTurnAsync("earlier question", "earlier answer");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, "now do the big thing");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.CompactBoundary, "Context compacted (auto)");

        var dto = await h.Queue.EnqueueAsync(
            h.SessionId, "must not interrupt", MessageSendMode.WhenIdle, CancellationToken.None);

        dto.Working.ShouldBeTrue("an auto boundary lands mid-turn — it proves nothing about idleness");
        dto.Messages.Select(m => m.Body).ShouldBe(["must not interrupt"]);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    // Reading idle is not enough: nothing else will ever flush this session (compaction makes no
    // API call, so no TurnEnd follows), and the stranded watchdog only serves always-on/delegation
    // messages. The boundary itself flushes — through the NARROW path.
    [Test]
    public async Task Manual_boundary_flushes_a_message_stranded_before_the_compaction()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);

        await h.InsertTurnAsync("earlier question", "earlier answer");
        // The raw typed prompt: the session reads working from here until the boundary lands.
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, "/compact hand this session new work");
        await h.SeedPendingMessageAsync("the stranded brief");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();

        await h.Runtime.ObserveTranscriptAsync(ManualBoundaryEvent(h.SessionId, 100, h.Clock.GetUtcNow()), CancellationToken.None);
        await h.Provider.GetRequiredService<SessionRuntimeActionCoordinator>().DrainPageAsync(h.SessionId, default);

        h.Adapter.SubmittedBodies.ShouldBe(["the stranded brief"]);
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
        var receipt = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        receipt.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        (await db.TranscriptEntries.Where(t => t.AgentSessionId == h.SessionId && t.Kind == TranscriptKinds.UserPrompt)
            .Select(t => t.Text).ToListAsync()).ShouldContain("the stranded brief");
    }

    // The flush is deliberately NOT the turn-end path: an empty queue there publishes
    // SessionFinished (a spurious "Agent finished" on every idle /compact) and runs the reply/task
    // dispatchers, which would settle a delegated task against the STALE pre-compaction report.
    [Test]
    public async Task Manual_boundary_with_an_empty_queue_publishes_no_finished_event()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);

        await h.InsertTurnAsync("earlier question", "earlier answer");
        h.EventBus.Clear();

        await h.Runtime.ObserveTranscriptAsync(ManualBoundaryEvent(h.SessionId, 101, h.Clock.GetUtcNow()), CancellationToken.None);
        await h.Provider.GetRequiredService<SessionRuntimeActionCoordinator>().DrainPageAsync(h.SessionId, default);

        h.EventBus.PublishedEvents.ShouldNotContain(
            e => e.EventName == "SessionFinished",
            "a compaction is not a finished turn — no toast, no settlement");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    private static SessionRunnerTranscriptEvent ManualBoundaryEvent(Guid sessionId, long sequence, DateTimeOffset timestamp) => new(
        sessionId, sequence, TranscriptKinds.CompactBoundary,
        Guid.NewGuid().ToString(), null, timestamp, null,
        "Context compacted (manual)", null, null, null, null, null);

    // ---- CARD-0055: a delivery is Sent only when its UserPrompt record exists ------------------
    //
    // The old verdict was "the output sequence advanced after Enter", which any redraw satisfies.
    // Measured on session cefed08a: ea2feb92's note was marked Sent at 15:16:20Z and did not reach
    // Claude until 17:00:09Z (104 minutes), when the NEXT delivery's Enter pushed it in; 15c9150e's
    // note was marked Sent because that same Enter produced a new UserPrompt record — carrying the
    // STALE body — while its own body died in the composer, never in the transcript at all.
    //
    // The harness's fake now models the whole round trip: a submitted body becomes a UserPrompt row
    // (BridgeQueueHarness wires FakeAgentProtocolAdapter.OnSubmitted), and the two measured composer
    // states are reproducible — SwallowSubmits (redraw, no submit, composer keeps the body) and
    // StaleSubmitBody (someone else's body goes in, ours stays behind).

    private static async Task<BridgeQueueHarness> ObservableHarnessAsync(bool alwaysOn = true, bool rePressMargin = false, bool secondFlow = false)
    {
        var h = await CreateHarnessAsync(alwaysOn, rePressMargin, secondFlow);
        // The observability gate wants a bound, ingesting transcript. One completed turn is the
        // cheapest honest way to say "this session's transcript is live" — and it leaves the
        // session idle, so a WhenIdle enqueue delivers straight away.
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }

    [Test]
    public async Task A_swallowed_first_enter_is_re_pressed_and_the_delivery_confirms()
    {
        await using var h = await ObservableHarnessAsync(rePressMargin: true);
        h.Adapter.SwallowSubmits = 1; // ea2feb92: the screen redraws, the composer keeps the body

        await h.Queue.EnqueueAsync(
            h.SessionId, "the note that was swallowed", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["the note that was swallowed", "\r", "\r"],
            "the retry is a second Enter and nothing else — the body is NEVER re-typed");
        h.Adapter.SubmittedBodies.ShouldBe(["the note that was swallowed"],
            "one body in, exactly once");

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
        h.Adapter.Killed.ShouldBeFalse();
    }

    // THE pin, and the reason this design exists: in the measured 15c9150e failure a new UserPrompt
    // record DID appear — carrying the previous delivery's body — and the old code called that Sent.
    // Record arrival is not confirmation; the record's TEXT must be ours.
    [Test]
    public async Task A_record_carrying_a_stale_body_is_rejected_and_the_enter_is_re_pressed()
    {
        await using var h = await ObservableHarnessAsync(rePressMargin: true);
        const string stale = "the previous note, still sitting in the composer";
        const string ours = "the note this delivery is actually about";
        h.Adapter.StaleSubmitBody = stale;

        await h.Queue.EnqueueAsync(h.SessionId, ours, MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.SubmittedBodies.ShouldBe([stale, ours],
            "the first Enter submitted the stale body; the re-press submitted ours");
        h.Adapter.Inputs.ShouldBe([ours, "\r", "\r"]);

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);

        var prompts = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == h.SessionId && t.Kind == TranscriptKinds.UserPrompt)
            .OrderBy(t => t.Sequence)
            .Select(t => t.Text)
            .ToListAsync();
        prompts.ShouldContain(ours,
            "under the old rule the stale record's arrival ended the delivery and OUR body was lost");
    }

    // The other half of the same rule: a stale record must not be able to certify a delivery on its
    // own. All Enters swallowed after the stale one, so ours never lands.
    [Test]
    public async Task A_stale_record_alone_never_produces_delivered()
    {
        await using var h = await ObservableHarnessAsync();
        const string stale = "a completely different body that Enter submitted";
        h.Adapter.StaleSubmitBody = stale;
        h.Adapter.SwallowSubmits = 99; // every Enter AFTER the stale one is swallowed

        await h.Queue.EnqueueAsync(
            h.SessionId, "the body that never made it in", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.SubmittedBodies.ShouldBe([stale], "ours never got in");

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending, "a record with the wrong text is not our delivery");
        message.SentAt.ShouldBeNull();

        (await db.TranscriptEntries.CountAsync(t =>
            t.AgentSessionId == h.SessionId
            && t.Kind == TranscriptKinds.UserPrompt
            && t.Text == stale))
            .ShouldBe(1, "sanity: a genuinely NEW UserPrompt record did arrive during the window");

        var incident = await db.AgentIncidents.SingleOrDefaultAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed);
        incident.ShouldNotBeNull();
        incident.Message.ShouldContain("never became a transcript record");
    }

    // Sequence advance alone can no longer say Delivered. The fake still emits SubmitAck on every
    // swallowed Enter, so the screen genuinely redraws — the exact signal that used to be enough.
    [Test]
    public async Task Screen_output_advancing_without_a_record_is_no_longer_delivered()
    {
        await using var h = await ObservableHarnessAsync(rePressMargin: true);
        h.Adapter.SwallowSubmits = 99; // every Enter redraws and submits nothing
        h.Adapter.SubmitAck.ShouldNotBeEmpty("sanity: the screen really does advance on each Enter");

        await h.Queue.EnqueueAsync(
            h.SessionId, "into a composer that keeps it", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["into a composer that keeps it", "\r", "\r", "\r"],
            "SubmitAttempts Enters total, and never a re-typed body");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        var incident = await db.AgentIncidents.SingleOrDefaultAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed);
        incident.ShouldNotBeNull();
        incident.Message.ShouldContain("never became a transcript record");
    }

    // CARD-2399. The confirm loop re-presses Enter after the first submit moved the runner
    // sequence. The fence refuses that re-Enter and writes zero bytes. OnSubmitted must not
    // insert the UserPrompt: a row from the first Enter confirms before the refusal and the
    // test never reaches the kill. The TurnEnd keeps the server transcript idle; an open
    // UserPrompt reads as working and withholds the kill for the wrong reason.
    [Test]
    public async Task Stale_observation_after_the_confirm_sequence_advanced_does_not_kill()
    {
        await using var h = await ObservableHarnessAsync(alwaysOn: true, rePressMargin: true);
        const string body = "stale confirm reenter body";
        string? remembered = null;
        h.Adapter.OnSubmitted = submitted =>
        {
            remembered = submitted;
            return Task.CompletedTask;
        };
        var carriageReturns = 0;
        h.Adapter.BeforeConditionalAdmission = async (request, _) =>
        {
            if (request.Input != "\r" || ++carriageReturns != 2)
                return;
            var at = h.Clock.GetUtcNow().UtcDateTime;
            await BridgeQueueHarness.InsertEntryAsync(
                h.SessionId, TranscriptKinds.UserPrompt, body,
                timestamp: at, connectionString: h.ConnectionString, createdAtUtc: at);
            await BridgeQueueHarness.InsertEntryAsync(
                h.SessionId, TranscriptKinds.TurnEnd, stopReason: "end_turn",
                connectionString: h.ConnectionString, createdAtUtc: at);
            h.Adapter.SnapshotSequence++;
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        remembered.ShouldBe(body);
        h.Adapter.SubmittedBodies.ShouldBe([body]);
        h.Adapter.ConditionalInputs.ShouldBe([body, "\r"]);
        h.Adapter.Inputs.ShouldBe([body, "\r"]);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();

        await using var db = CreateContext();
        (await IncidentsOfAsync(db, h.AgentId)).ShouldNotContain(
            message => message.Contains("required composer evidence was not observed", StringComparison.Ordinal));
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    // Positive control for a StaleObservation whose runtime sequence did not move past the
    // pre-Enter baseline. SubmitAck="" keeps the first Enter from emitting. Re-observing every
    // stale refusal would reach the confirm deadline and say the body never became a record.
    [Test]
    public async Task Stale_observation_without_a_sequence_advance_still_kills()
    {
        await using var h = await ObservableHarnessAsync(alwaysOn: true, rePressMargin: true);
        const string body = "stale confirm without advance";
        h.Adapter.SubmitAck = "";
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        var carriageReturns = 0;
        h.Adapter.BeforeConditionalAdmission = (request, _) =>
        {
            if (request.Input == "\r" && ++carriageReturns == 2)
                h.Adapter.SnapshotSequence++;
            return Task.CompletedTask;
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed);
        incident.Message.ShouldContain("required composer evidence was not observed");
        incident.Message.ShouldContain("Restarting the session");
        h.Adapter.Killed.ShouldBeTrue();
        h.Adapter.KillGenerationCalls.ShouldHaveSingleItem();
    }

    // Degrade, never fail, when ground truth is absent (the echo-probe lesson). A session with NO
    // transcript rows is either not bound yet — a fresh session's launch note is queued before its
    // JSONL exists (CARD-0006) — or its bind failed. Those keep the legacy screen-only verdict.
    // CARD-2742: only while Claude's box cannot be read; a readable box holding the draft is
    // re-pressed instead (C2742SwallowedEnterTests).
    [Test]
    public async Task A_session_with_no_transcript_entries_keeps_the_legacy_screen_only_verdict()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        h.Adapter.SwallowSubmits = 99; // would fail transcript confirmation outright
        HideClaudeBoxAfterEnter(h);

        await h.Queue.EnqueueAsync(
            h.SessionId, "the launch note, before any transcript exists",
            MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["the launch note, before any transcript exists", "\r"],
            "no confirm loop, so no re-press");

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent, "screen advanced: today's verdict still stands here");
        // CARD-0180 S3: the screen-only fallback is now an incident (observation only — still Sent,
        // still no kill). Deduped per session; this is the first send so it records once.
        var unverified = await db.AgentIncidents.SingleOrDefaultAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryUnverified);
        unverified.ShouldNotBeNull();
        unverified.Severity.ShouldBe(AlertSeverity.Warning);
        unverified.Message.ShouldNotContain("Send-now", Case.Sensitive,
            "CARD-0201: this was a WhenIdle queue delivery; the observation must not name Mode:Now");
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    public async Task Codex_unobservable_body_trailing_frames_are_not_submit_evidence_and_re_enter_until_no_submit_output()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true, rePressMargin: true);
        await SetKindAsync(h, AgentKind.Codex);
        h.Adapter.SwallowSubmits = 99;
        h.Adapter.SubmitAck = "";
        h.Adapter.ComposerFramesAfterEvidence = [" frame one", " frame two", " frame three"];

        var ex = await Should.ThrowAsync<ConflictException>(() => h.Queue.EnqueueAsync(
            h.SessionId, "codex body that keeps rendering after evidence", MessageSendMode.Now,
            CancellationToken.None));

        h.Adapter.Inputs.ShouldBe([
            "codex body that keeps rendering after evidence", "\r", "\r", "\r"],
            "Codex must not credit the body's trailing frames to the submitting Enter");
        ex.Message.ShouldContain("submitting Enter produced no output");
    }

    [Test]
    public async Task Codex_unobservable_no_post_enter_output_returns_no_submit_output_after_three_enters()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true, rePressMargin: true);
        await SetKindAsync(h, AgentKind.Codex);
        h.Adapter.SwallowSubmits = 99;
        h.Adapter.SubmitAck = "";

        var ex = await Should.ThrowAsync<ConflictException>(() => h.Queue.EnqueueAsync(
            h.SessionId, "codex enter produces nothing", MessageSendMode.Now, CancellationToken.None));

        h.Adapter.Inputs.ShouldBe(["codex enter produces nothing", "\r", "\r", "\r"]);
        ex.Message.ShouldContain("submitting Enter produced no output");
    }

    [Test]
    public async Task Codex_unobservable_transient_empty_frame_does_not_latch_emptied_composer()
    {
        // CARD-0299: echo the body, one empty/ghost snapshot, then the body again. Today's
        // hole latched emptied-composer on that single poll, suppressed re-Enter, and
        // certified Sent after 1 Enter. Must send 3 Enters and return NoSubmitOutput.
        await using var h = await CreateHarnessAsync(alwaysOn: true, rePressMargin: true);
        await SetKindAsync(h, AgentKind.Codex);
        h.Adapter.SwallowSubmits = 99;
        h.Adapter.SubmitAck = "";
        h.Adapter.EmptyComposerSnapshotsAfterEnter = 1;

        var ex = await Should.ThrowAsync<ConflictException>(() => h.Queue.EnqueueAsync(
            h.SessionId, "codex body that flickers empty then returns", MessageSendMode.Now,
            CancellationToken.None));

        h.Adapter.Inputs.ShouldBe([
            "codex body that flickers empty then returns", "\r", "\r", "\r"],
            "a single empty/ghost snapshot must not latch emptied-composer and suppress re-Enter");
        ex.Message.ShouldContain("submitting Enter produced no output");

        await using var db = CreateContext();
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryUnverified))
            .ShouldBeFalse("must not Sent / DeliveryUnverified on a transient empty frame");
    }

    [Test]
    public async Task Codex_unobservable_working_indicator_confirms_by_screen()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        await SetKindAsync(h, AgentKind.Codex);
        h.Adapter.SwallowSubmits = 99;
        h.Adapter.SubmitAck = "\n• Working (0s • esc to interrupt)";

        var receipt = await h.Queue.EnqueueAsync(
            h.SessionId, "codex working indicator confirms submit", MessageSendMode.Now,
            CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["codex working indicator confirms submit", "\r"]);
        receipt.LastDelivery!.ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Screen);
    }

    [Test]
    public async Task Claude_unobservable_keeps_advance_based_screen_verdict_after_settled_baseline()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        h.Adapter.SwallowSubmits = 99;
        HideClaudeBoxAfterEnter(h); // CARD-2742: the advance rule applies only to an unreadable box
        h.Adapter.SubmitAck = "\nclaude submit redraw";
        h.Adapter.ComposerFramesAfterEvidence = [" body frame one", " body frame two", " body frame three"];

        var receipt = await h.Queue.EnqueueAsync(
            h.SessionId, "claude body that finishes rendering", MessageSendMode.Now, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["claude body that finishes rendering", "\r"]);
        receipt.LastDelivery!.ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Screen);
    }

    [Test]
    public async Task Grok_unobservable_redraw_with_body_visible_is_NoSubmitOutput_not_Sent()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: false, rePressMargin: true);
        await SetKindAsync(h, AgentKind.Grok);
        h.Adapter.SwallowSubmits = 99;
        h.Adapter.SubmitAck = "\nStarting session\nMCP (0/2)";

        await h.Queue.EnqueueAsync(
            h.SessionId, "grok body that stays in the composer after a redraw",
            MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([
            "grok body that stays in the composer after a redraw", "\r", "\r", "\r"]);
        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoSubmitOutput);
        message.SentAt.ShouldBeNull();
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryUnverified))
            .ShouldBeFalse("redraw-only output must not certify Sent / DeliveryUnverified");
    }

    [Test]
    public async Task Grok_unobservable_transient_empty_frame_does_not_latch_emptied_composer()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: false, rePressMargin: true);
        await SetKindAsync(h, AgentKind.Grok);
        h.Adapter.SwallowSubmits = 99;
        h.Adapter.SubmitAck = "";
        h.Adapter.EmptyComposerSnapshotsAfterEnter = 1;

        await h.Queue.EnqueueAsync(
            h.SessionId, "grok body that flickers empty then returns",
            MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([
            "grok body that flickers empty then returns", "\r", "\r", "\r"]);
        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoSubmitOutput);
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryUnverified))
            .ShouldBeFalse();
    }

    [Test]
    public async Task Grok_unobservable_sustained_composer_departure_confirms_by_screen()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        await SetKindAsync(h, AgentKind.Grok);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        h.Adapter.SubmitAck = "";

        var receipt = await h.Queue.EnqueueAsync(
            h.SessionId, "grok body that leaves the composer without a transcript",
            MessageSendMode.Now, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["grok body that leaves the composer without a transcript", "\r"]);
        receipt.LastDelivery!.ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Screen);
        await using var db = CreateContext();
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryUnverified))
            .ShouldBeTrue();
    }

    [Test]
    public async Task Grok_matching_UserPrompt_still_wins_as_transcript_proof()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        await SetKindAsync(h, AgentKind.Grok);

        var receipt = await h.Queue.EnqueueAsync(
            h.SessionId, "grok body confirmed by a matching UserPrompt row",
            MessageSendMode.Now, CancellationToken.None);

        receipt.LastDelivery!.ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Transcript);
        await using var db = CreateContext();
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryUnverified))
            .ShouldBeFalse();
    }

    // CARD-0355: Grok's in-TUI queue leaves the composer (so CARD-0342's unobservable
    // sustained-departure path would Screen-confirm) but writes no UserPrompt until drain.
    // An observable session — the previous turn is the confirm baseline — must return the
    // row to Pending with NoTranscriptRecord, not final Sent.
    [Test]
    [Category("Card0355")]
    public async Task Grok_observable_queued_body_without_UserPrompt_reverts_to_Pending()
    {
        await using var h = await ObservableHarnessAsync(alwaysOn: false, rePressMargin: true);
        await SetKindAsync(h, AgentKind.Grok);
        const string body = "CARD0355-GK-Q marker that leaves the composer with no UserPrompt";
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([body, "\r"],
            "the body has left the composer, so no Enter follows it (CARD-2836), and it is not re-typed");
        h.Adapter.SubmittedBodies.ShouldBe([body],
            "the first Enter accepted the body (queued-shape: composer emptied)");
        h.Adapter.Killed.ShouldBeFalse();

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.SentAt.ShouldBeNull();
        message.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoTranscriptRecord);
        (await db.TranscriptEntries.CountAsync(t =>
            t.AgentSessionId == h.SessionId && t.Kind == TranscriptKinds.UserPrompt && t.Text == body))
            .ShouldBe(0, "sanity: no UserPrompt row was manufactured for the queued body");
        var incident = await db.AgentIncidents.SingleOrDefaultAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed);
        incident.ShouldNotBeNull();
        incident.Message.ShouldContain("never became a transcript record");
    }

    // CARD-0201: the mirror of the test above, and the distinction it turns on. The same
    // pre-first-turn session (zero transcript rows, so CARD-0164's unobservable-baseline loop),
    // but the submitted prompt DOES land as a TIMESTAMPED UserPrompt row — the shape a bound
    // transcript produces. That confirms through the transcript-first arm the moment the row
    // exists: no deadline, no screen-only fallback, and therefore no DeliveryUnverified
    // observation, because nothing was left unverified. Two "leaves no incident" tests in this
    // class rode the fallback for a day after CARD-0180 S3 made it an incident, because the
    // harness stamped no timestamp and the loop treats a null stamp as no evidence — this pins
    // the boundary by pull count. The unobservable deadline loop is the only path here that
    // calls CatchUpTranscriptAsync; scaled elapsed time also counts cold JIT and database work.
    [Test]
    public async Task A_pre_first_turn_delivery_whose_record_is_timestamped_confirms_by_transcript_not_the_fallback()
    {
        await using var h = await CreateClaudeHarnessAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = true,
            TimeProvider = QueueTestClock.SkippingDelays(),
            // The fallback fires only AT the deadline. Reaching it pulls the transcript
            // (PC-D: OnSubmitted that writes no row). A stored timestamped row returns first.
            ConfigureDeliveryVerification = v => v.TranscriptConfirmTimeoutSeconds = 20,
        });
        const string body = "the launch note, before any transcript exists, confirmed by its row";

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        h.Runner.TranscriptGets.ShouldBe(0,
            "a timestamped UserPrompt confirms before any catch-up pull; only the 20s fallback pulls");
        h.Adapter.Inputs.ShouldBe([body, "\r"], "confirmed on the first Enter — no re-press");
        h.Adapter.SubmittedBodies.ShouldBe([body]);

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
        (await IncidentsOfAsync(db, h.AgentId))
            .ShouldBeEmpty("nothing was left unverified, so there is nothing to observe");
        h.Adapter.Killed.ShouldBeFalse();
    }

    // A body too short to identify by text (the auto-continue "Continue.") takes the weak arm: the
    // record's existence is the confirmation. It must not spuriously re-press.
    [Test]
    public async Task A_body_too_short_to_identify_confirms_on_the_weak_arm()
    {
        await using var h = await ObservableHarnessAsync();
        PromptSubmissionMatch.RequiresTextMatch("Continue.")
            .ShouldBeFalse("sanity: this body is below MinMatchChars, so no text match is available");

        await h.Queue.EnqueueAsync(h.SessionId, "Continue.", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["Continue.", "\r"], "one Enter — the weak arm confirmed immediately");
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    // A three-message Claude channel batch has more than two newlines, so the flush types one
    // pointer. The composed batch in the inbox file is what outruns the match window; the pointer
    // itself confirms once.
    [Test]
    public async Task A_batch_body_longer_than_the_match_window_confirms_on_its_head()
    {
        await using var h = await CreateClaudeHarnessAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = true,
            TimeProvider = QueueTestClock.SkippingDelays(),
            Bridge = new Antiphon.Server.Application.Settings.ChannelBridgeSettings
            {
                Enabled = true,
                BatchingEnabled = true,
                DebounceWindowMs = 0,
            },
        });

        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        await h.MarkWorkingAsync(); // hold them pending so they coalesce into one delivery
        foreach (var n in new[] { "one", "two", "three" })
        {
            await h.Queue.EnqueueAsync(
                h.SessionId,
                $"[Telegram \"Family\" - Mike] message {n}: " + new string('x', 120),
                MessageSendMode.WhenIdle, CancellationToken.None,
                origin: QueuedMessageOrigin.Channel, conversationKey: "telegram:-100777");
        }

        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var body = h.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(1, "the pointer confirms once — no re-press");

        await using var db = CreateContext();
        var rows = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId)
            .OrderBy(m => m.Sequence).ToListAsync();
        var pointer = TypedBodySpill.ClaudeChannelReference(rows[0].Id);
        body.ShouldBe(pointer);
        rows.ShouldAllBe(m => m.Status == QueuedMessageStatus.Sent && m.Body == pointer);
        var cwd = await db.AgentSessions.Where(s => s.Id == h.SessionId).Select(s => s.Cwd).SingleAsync();
        var held = File.ReadAllText(TypedBodySpill.InboxAbsolutePath(cwd!, rows[0].Id.ToString("D")));
        held.Length.ShouldBeGreaterThan(
            PromptSubmissionMatch.MatchWindowChars,
            "sanity: the held batch is what outruns the window");
        held.ShouldContain("message one:");
        held.ShouldContain("message three:");
    }

    // ---- CARD-0055 slice 3: the failure path ---------------------------------------------------
    //
    // A failed verification is ambiguous by construction: either the body never reached Claude, or
    // it did and the matcher was blind. Everything here exists so the ambiguity is resolved by the
    // transcript rather than by re-typing and hoping.

    // THE anti-duplicate pin. A previously attempted message whose body IS in the transcript past
    // its stored baseline is marked Sent with ZERO writes to the terminal — the automatic retry is
    // safe only because it looks before it types.
    [Test]
    public async Task Late_confirm_marks_the_message_sent_with_zero_writes_to_the_terminal()
    {
        await using var h = await ObservableHarnessAsync();
        const string body = "the delegation brief that actually went in";

        var floor = await h.CurrentTranscriptMaxSequenceAsync();
        var messageId = await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: floor);
        // It really did land — the first attempt's confirmation was simply blind.
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, body);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");

        var result = await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBeEmpty("late-confirmed: nothing may be typed, not even an Enter");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        result.LateConfirmedMessageIds.ShouldHaveSingleItem().ShouldBe(messageId);
        result.LateConfirmedChannelMessageIds.ShouldBeEmpty("this is a delegation/UI row, not a channel correlation");

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Sent);
        message.SentAt.ShouldNotBeNull();
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
    }

    [Test]
    public async Task Queued_user_prompt_confirms_delivery_without_a_second_enter()
    {
        await using var h = await ObservableHarnessAsync();
        h.Adapter.OnSubmitted = async submitted =>
        {
            await h.InsertTranscriptEntryAsync(TranscriptKinds.QueuedUserPrompt, submitted);
            await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        };

        await h.Queue.EnqueueAsync(
            h.SessionId, "the completion note Claude accepted into its composer queue",
            MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(
            ["the completion note Claude accepted into its composer queue", "\r"],
            "the queued_command record is the confirmation; it must not cause an Enter re-press");
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task Queue_enqueue_does_not_confirm_delivery()
    {
        await using var h = await ObservableHarnessAsync(alwaysOn: false);
        const string body = "a body the TUI queued because a modal was standing";
        var floor = await h.CurrentTranscriptMaxSequenceAsync();
        await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: floor);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueueEnqueue, body);
        // If late-confirm treated the enqueue as proof, it would mark Sent with zero writes.
        // Block redelivery so a later successful submit cannot masquerade as that confirm.
        h.Adapter.ThrowOnSend = new InvalidOperationException("redelivery must not run for this pin");

        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBeEmpty();
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldNotBe(QueuedMessageStatus.Sent, "CARD-0132 S2.2: enqueue is still not proof of submit");
    }

    [Test]
    public async Task ModeNow_question_tool_ToolResult_confirms_without_a_second_enter()
    {
        await using var h = await ObservableHarnessAsync();
        const string body = "Proceed as planned (Recommended)";
        h.Adapter.OnSubmitted = async submitted =>
        {
            await h.InsertTranscriptEntryAsync(
                TranscriptKinds.ToolResult,
                $"{GrokQuestionTool.CompletedAnswerPrefix} \"q\"=\"{submitted}\". You can now continue.",
                toolName: GrokQuestionTool.AskUserQuestionName,
                toolUseId: "call-question-now");
        };

        var dto = await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.Now, CancellationToken.None);
        dto.LastDelivery.ShouldNotBeNull();
        dto.LastDelivery!.ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Transcript);
        h.Adapter.Inputs.ShouldBe([body, "\r"]);
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == h.SessionId))
            .ShouldBe(0, "Mode:Now stays row-less; S2 is what makes the popup answer return 200");
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
    }

    [Test]
    public async Task Question_tool_ToolResult_confirms_delivery_without_a_second_enter()
    {
        await using var h = await ObservableHarnessAsync();
        const string body = "Proceed as planned (Recommended)";
        h.Adapter.OnSubmitted = async submitted =>
        {
            await h.InsertTranscriptEntryAsync(
                TranscriptKinds.ToolResult,
                $"{GrokQuestionTool.CompletedAnswerPrefix} \"q\"=\"{submitted}\". You can now continue.",
                toolName: GrokQuestionTool.AskUserQuestionName,
                toolUseId: "call-question-1");
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([body, "\r"],
            "the completed ask_user_question ToolResult is the confirmation; no Enter re-press");
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
    }

    [Test]
    public async Task Read_file_ToolResult_does_not_confirm_delivery()
    {
        await using var h = await ObservableHarnessAsync(alwaysOn: false);
        const string body = "Proceed as planned (Recommended)";
        var floor = await h.CurrentTranscriptMaxSequenceAsync();
        await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: floor);
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.ToolResult,
            $"file contents that happen to mention {body}",
            toolName: "read_file",
            toolUseId: "call-read-1");
        h.Adapter.ThrowOnSend = new InvalidOperationException("redelivery must not run for this pin");

        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBeEmpty();
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldNotBe(QueuedMessageStatus.Sent,
                "Claude/read_file ToolResult must not confirm — CARD-0241 does not widen to every ToolResult");
    }

    [Test]
    public async Task Claude_ToolResult_without_question_wrapper_does_not_confirm()
    {
        await using var h = await ObservableHarnessAsync(alwaysOn: false);
        const string body = "Proceed as planned (Recommended)";
        var floor = await h.CurrentTranscriptMaxSequenceAsync();
        await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: floor);
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.ToolResult,
            body,
            toolName: null,
            toolUseId: "toolu_bash");
        h.Adapter.ThrowOnSend = new InvalidOperationException("redelivery must not run for this pin");

        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldNotBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task Queued_user_prompt_late_confirm_never_types_the_body_twice()
    {
        await using var h = await ObservableHarnessAsync(alwaysOn: false);
        const string body = "the completion note whose first attempt entered Claude's composer queue";
        var floor = await h.CurrentTranscriptMaxSequenceAsync();
        await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: floor);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueuedUserPrompt, body);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");

        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBeEmpty("late-confirm must see the queued_command before any retry");
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    // The same thing end to end, which is the shape that actually happens in production: a delivery
    // fails verification, the body turns out to have gone in anyway, and the NEXT flush must not
    // put it in a second time.
    [Test]
    public async Task A_failed_delivery_whose_body_landed_anyway_is_never_typed_twice()
    {
        await using var h = await ObservableHarnessAsync(alwaysOn: false);
        const string body = "the channel reply a human is waiting for";
        h.Adapter.SwallowSubmits = 99;

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        await using (var failed = CreateContext())
        {
            (await failed.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
                .Status.ShouldBe(QueuedMessageStatus.Pending, "precondition: the delivery failed");
        }

        // The truth arrives late: the body was submitted after all (a stalled tailer catches up,
        // or a later Enter pushed the held composer in).
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, body);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");

        var writesBefore = h.Adapter.Inputs.Count;
        h.Adapter.SwallowSubmits = 0; // a re-type would now succeed — the point is that none happens
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.Count.ShouldBe(writesBefore, "the redelivery looked first and found the body already in");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task Attempt_metadata_survives_the_revert_a_failed_delivery_does()
    {
        await using var h = await ObservableHarnessAsync();
        var floor = await h.CurrentTranscriptMaxSequenceAsync();
        h.Adapter.SwallowSubmits = 99;

        await h.Queue.EnqueueAsync(
            h.SessionId, "a body that will not be confirmed", MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBe(1, "the attempt happened; the revert must not pretend otherwise");
        message.LastDeliveryStartedAt.ShouldNotBeNull();
        message.LastDeliveryBaselineSequence.ShouldBe(floor, "the floor the next late-confirm will read");
    }

    // The loop has to stop somewhere. At the cap the message parks: still Pending, still visible in
    // the queue UI (where cancel and re-enqueue exist), but no automatic path types it again.
    [Test]
    public async Task A_message_at_the_attempts_cap_parks_and_the_watchdog_leaves_it_alone()
    {
        await using var h = await ObservableHarnessAsync();
        await h.SeedPendingMessageAsync(
            "a body that has failed three times", deliveryAttempts: 3, baselineSequence: 999_999);

        (await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None))
            .ShouldBe(0, "a parked message must not even wake the watchdog");
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBeEmpty("no automatic path re-types a parked message");
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Pending, "parked, not lost — a human can still see and resend it");
    }

    // Parking a CHANNEL-bound agent's message is a human waiting on a dead line, so the incident is
    // Critical (the mirror of TranscriptBindFailed's severity rule). MaxDeliveryAttempts=1 parks on
    // the first failure so the whole path runs in one delivery.
    [Test]
    public async Task Parking_a_channel_bound_agents_message_raises_a_critical_incident()
    {
        await using var h = await CreateClaudeHarnessAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = true,
            TimeProvider = QueueTestClock.SkippingDelays(),
            Supervision = new SupervisionSettings
            {
                DeliveryVerification = new DeliveryVerificationSettings
                {
                    Enabled = true,
                    EvidenceTimeoutSeconds = 1,
                    PollIntervalMs = 50,
                    PostSubmitAdvanceTimeoutSeconds = 1,
                    StrandedAgeSeconds = 0,
                    TranscriptConfirmTimeoutSeconds = 2,
                    ReEnterIntervalSeconds = 1,
                    PostFailureConfirmGraceSeconds = 3,
                    MaxDeliveryAttempts = 1,
                },
            },
        });

        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        await h.BindChannelAsync();
        h.Adapter.SwallowSubmits = 99;

        await h.Queue.EnqueueAsync(
            h.SessionId, "the reply that never reached the agent", MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed);
        incident.Severity.ShouldBe(AlertSeverity.Critical);
        incident.Message.ShouldContain("PARKED");
        incident.Message.ShouldContain("channel-bound");

        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    // The working-kill guard: a session that is NOW working is evidence the submit may have
    // succeeded with the matcher blind. Killing it would abort a live turn to settle a bookkeeping
    // doubt. Modelled exactly that way — the submit lands and the agent starts working, but no
    // UserPrompt row is ever ingested.
    [Test]
    public async Task A_working_session_is_not_killed_when_the_record_never_arrives()
    {
        await using var h = await ObservableHarnessAsync();
        h.Adapter.OnSubmitted = _ =>
            StoreAwareTranscript.WriteAsync(h.Provider, h.SessionId,
                () => h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "on it"));

        await h.Queue.EnqueueAsync(
            h.SessionId, "the body whose record never got ingested",
            MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Killed.ShouldBeFalse("never abort a live turn over a bookkeeping doubt");

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Pending, "still queued — the next turn-end flush late-confirms it");
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed);
        incident.Message.ShouldContain("mid-turn");
        incident.Severity.ShouldBe(AlertSeverity.Error);
    }

    // The post-failure grace window (live miss 2026-08-16, CARD-0047's check interpreter). The
    // confirm deadline expiring says OUR INGESTION had not caught up, which is not the same claim
    // as "the submit failed" — on session 22e0df09 the record landed 0.8s after the verdict, by
    // which time the always-on kill had already destroyed a session that had taken the message
    // correctly, and the existing late-confirm ran on the corpse. A brand-new session is where this
    // bites: its transcript file does not exist until the first submit creates it, so discovery,
    // binding and first ingestion all land inside the confirm window.
    [Test]
    public async Task A_record_that_lands_just_after_the_deadline_confirms_instead_of_killing()
    {
        await using var h = await ObservableHarnessAsync(secondFlow: true);
        // Submitted for real, but the row shows up after the confirm deadline (3s) and inside the
        // grace (3s) — modelling ingestion lag, not a failed submit.
        h.Adapter.OnSubmitted = body =>
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(4), h.Clock);
                await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, body);
            });
            return Task.CompletedTask;
        };

        await h.Queue.EnqueueAsync(
            h.SessionId, "the body whose record was merely slow", MessageSendMode.WhenIdle,
            CancellationToken.None);

        h.Adapter.Killed.ShouldBeFalse("the session took the message; killing it destroys working state");
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent, "the body IS in the transcript — it delivered");
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
            .ShouldBeFalse("nothing failed, so nothing is worth alerting a human about");
    }

    // The other side of the guard: an IDLE always-on session with no record is the wedge case the
    // kill exists for — restart it, get a fresh composer, let the watchdog redeliver.
    [Test]
    public async Task An_idle_always_on_session_with_no_record_is_still_killed()
    {
        await using var h = await ObservableHarnessAsync();
        h.Adapter.SwallowSubmits = 99; // nothing submitted, so the session stays idle

        await h.Queue.EnqueueAsync(
            h.SessionId, "into a composer that keeps everything", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Killed.ShouldBeTrue();
        await using var db = CreateContext();
        (await db.AgentIncidents.SingleAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
            .Message.ShouldContain("Restarting the session");
    }

    [Test]
    public async Task Fresh_start_migrates_pending_messages_to_the_new_session()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);

        // Start only queues a launch in this harness; no worker spawns it. Use an existing
        // executable on every host so the launch admission guard does not depend on cmd.exe.
        h.Provider.GetRequiredService<AgentRegistry>().Settings.Definitions["fake"].Exe =
            Environment.ProcessPath ?? throw new InvalidOperationException("Missing test executable path");

        await h.SeedPendingMessageAsync("survive the fresh fallback");

        // End the old session so StartAsync creates a NEW session row (fresh=true skips resume;
        // liveness is judged from the DB status).
        await using (var db = CreateContext())
        {
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Failed));
        }

        // Fresh scope: the harness scope's DbContext still tracks the agent from creation
        // (identity resolution would hide the PersistentSessionId set via ExecuteUpdate).
        using var controlScope = h.Provider.CreateScope();
        var control = controlScope.ServiceProvider.GetRequiredService<AgentControlService>();
        var started = await control.StartAsync(
            h.AgentId, new StartAgentRequest(RemoteControl: false, Fresh: true), CancellationToken.None);

        var newSessionId = Guid.Parse(started.PersistentSessionId!);
        newSessionId.ShouldNotBe(h.SessionId);

        await using var verify = CreateContext();
        var message = await verify.SessionQueuedMessages.SingleAsync(m => m.Body == "survive the fresh fallback");
        message.AgentSessionId.ShouldBe(newSessionId, "pending messages must follow the agent to its new session");
    }

    // ---- CARD-0024: identity is not completeness -----------------------------------------------
    //
    // A UserPrompt whose HEAD matches is Sent under CARD-0055. A clip that keeps the opening
    // frame (first-chunk-only, or the 2026-08-10 head+tail splice) therefore used to be marked
    // Sent. Completeness is a second check on the same row: identity without it parks immediately,
    // does not re-type, does not kill, and late-confirm must not promote the splice.

    private static string LongQueuedBody() =>
        "CARD-0024 truncation body — head frame that identity matches. " + new string('x', 800);

    private static async Task ClipSubmitToPrefixAsync(BridgeQueueHarness h, int keepChars = 250)
    {
        h.Adapter.OnSubmitted = async submitted =>
        {
            var clipped = submitted.Length <= keepChars ? submitted : submitted[..keepChars];
            await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, clipped);
            await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        };
    }

    [Test]
    public async Task A_clipped_prefix_parks_as_truncated_not_sent()
    {
        await using var h = await ObservableHarnessAsync();
        var body = LongQueuedBody();
        body.Length.ShouldBeGreaterThan(PromptSubmissionMatch.MatchWindowChars);
        PromptSubmissionMatch.IsConfirmedBy(body, body[..250]).ShouldBeTrue("sanity: this clip still identifies");
        PromptSubmissionMatch.IsCompleteIn(body, body[..250]).ShouldBeFalse("sanity: this clip is incomplete");
        await ClipSubmitToPrefixAsync(h);

        var dto = await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        dto.Messages.Count.ShouldBe(1);
        dto.Messages[0].Status.ShouldBe(nameof(QueuedMessageStatus.Pending));
        dto.Messages[0].Parked.ShouldBeTrue("truncated parks immediately — not after MaxDeliveryAttempts retries");
        h.Adapter.Inputs.ShouldBe([body, "\r"], "no re-press and no re-type: the splice is already the current turn");
        h.Adapter.Killed.ShouldBeFalse("the session took a turn; truncation is not a wedge");

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBeGreaterThanOrEqualTo(3, "parked: attempts jumped to the cap so no automatic path retries");
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.TruncatedTerminalDelivery);
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.Message.ShouldContain("PARKED");
        incident.Message.ShouldContain("splice");
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
            .ShouldBeFalse("truncation is not a wedge and must not reuse the verification-failed kind");
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.OversizedTerminalDelivery))
            .ShouldBeFalse("size-before-send is a different signal; do not conflate it with a measured splice");
    }

    [Test]
    public async Task A_complete_long_body_still_marks_sent()
    {
        await using var h = await ObservableHarnessAsync();
        var body = LongQueuedBody();

        var dto = await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        dto.Messages.ShouldBeEmpty();
        h.Adapter.SubmittedBodies.ShouldBe([body]);
        h.Adapter.Killed.ShouldBeFalse();
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
    }

    [Test]
    public async Task Truncation_parks_immediately_and_the_watchdog_does_not_retype()
    {
        await using var h = await ObservableHarnessAsync();
        var body = LongQueuedBody();
        await ClipSubmitToPrefixAsync(h);

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);
        var writes = h.Adapter.Inputs.Count;
        writes.ShouldBe(2);

        (await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None))
            .ShouldBe(0, "a truncated park must not even wake the watchdog");
        h.Adapter.Inputs.Count.ShouldBe(writes);
        h.Adapter.SubmittedBodies.Count.ShouldBe(1, "the body was typed once; parking forbids a second copy");
    }

    [Test]
    public async Task Truncating_a_channel_bound_agent_raises_a_critical_incident()
    {
        await using var h = await ObservableHarnessAsync();
        await h.BindChannelAsync();
        var body = LongQueuedBody();
        await ClipSubmitToPrefixAsync(h);

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.TruncatedTerminalDelivery);
        incident.Severity.ShouldBe(AlertSeverity.Critical);
        incident.Message.ShouldContain("channel-bound");
        h.Adapter.Killed.ShouldBeFalse();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    public async Task Late_confirm_does_not_promote_a_truncated_body_to_sent()
    {
        await using var h = await ObservableHarnessAsync();
        var body = LongQueuedBody();
        var clipped = body[..250];

        var floor = await h.CurrentTranscriptMaxSequenceAsync();
        await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: floor);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, clipped);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");

        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBeEmpty("truncated late-confirm parks; it must not type a second copy");
        await using (var db = CreateContext())
        {
            var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
            message.Status.ShouldBe(QueuedMessageStatus.Pending);
            message.DeliveryAttempts.ShouldBeGreaterThanOrEqualTo(3);
            var incidents = await db.AgentIncidents
                .Where(i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.TruncatedTerminalDelivery)
                .ToListAsync();
            incidents.ShouldHaveSingleItem();
        }

        // A subsequent flush must not raise a second incident or flip the row to Sent.
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await using var again = CreateContext();
        (await again.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Pending);
        (await again.AgentIncidents.CountAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.TruncatedTerminalDelivery))
            .ShouldBe(1, "deduped on the message id — late-confirm must not raise a second row");
    }

    [Test]
    public async Task A_truncated_queued_user_prompt_parks_instead_of_becoming_sent()
    {
        await using var h = await ObservableHarnessAsync();
        var body = LongQueuedBody();
        var floor = await h.CurrentTranscriptMaxSequenceAsync();
        await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: floor);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueuedUserPrompt, body[..250]);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");

        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBeEmpty("a clipped queued_command must not be re-typed");
        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBeGreaterThanOrEqualTo(3, "incomplete confirmation parks the row");
    }

    // ---- CARD-0103 slice 2: a pre-first-turn NoComposerEvidence does not consume an attempt ----
    //
    // The budget arithmetic was the defect. Three attempts on a ~60s watchdog cadence is ~2.5
    // minutes, and a Claude TUI that is painted but not yet draining stdin was measured deaf for
    // 48-200 seconds (2026-08-20). So the whole retry budget was spendable INSIDE one stall: the
    // brief parked at 2:30 in a session that was perfectly healthy, and the dispatcher failed the
    // task at 10:00 with "Boot prompt was never delivered."
    //
    // The refund is scoped to the triple condition and every leg is negated below, because the leak
    // that matters is into the "started working and then got stuck" case CARD-0055 already handles.

    [Test]
    public async Task A_pre_first_turn_no_evidence_refunds_the_attempt_and_withholds_the_kill()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        h.Adapter.EchoTypedInputToScreen = false; // painted, but not reading

        await h.Queue.EnqueueAsync(
            h.SessionId, "the delegate brief", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["the delegate brief", "\u001b", "the delegate brief"],
            "S5 one-shot Esc-and-retype; Enter is still withheld — that is unchanged");

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBe(0,
            "the attempt is refunded: nothing was submitted (the Enter was withheld) and the session "
            + "has produced no transcript row at all, so it is still waking rather than wedged");
        message.LastDeliveryStartedAt.ShouldNotBeNull(
            "the attempt still HAPPENED — only the charge is refunded, and the timestamp is what says so");
        message.LastDeliveryBaselineSequence.ShouldBeNull("the pre-first-turn signal itself");

        h.Adapter.Killed.ShouldBeFalse(
            "killing a session that is merely still becoming ready relaunches it straight into the "
            + "same race — CARD-0047's restart loop by another route");
    }

    [Test]
    public async Task The_refunded_failure_reports_one_warning_not_an_error_per_attempt()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        h.Adapter.EchoTypedInputToScreen = false;

        await h.Queue.EnqueueAsync(
            h.SessionId, "the delegate brief", MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        var incident = (await db.AgentIncidents
            .Where(i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed)
            .ToListAsync())
            .ShouldHaveSingleItem();
        incident.Severity.ShouldBe(AlertSeverity.Warning,
            "not an Error: the session is healthy and the message is coming back round");
        incident.Message.ShouldContain("no transcript activity");
        incident.Message.ShouldContain("refunded");
    }

    // The point of the refund: the message stays eligible for the 60s stranded sweep instead of
    // parking after three tries, so it gets ~8 chances inside the dispatcher's 10-minute watchdog.
    [Test]
    public async Task A_refunded_message_survives_more_sweeps_than_the_attempt_cap_allows()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        h.Adapter.EchoTypedInputToScreen = false;

        await h.Queue.EnqueueAsync(
            h.SessionId, "the delegate brief", MessageSendMode.WhenIdle, CancellationToken.None);
        for (var sweep = 0; sweep < 4; sweep++)
            await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);

        h.Adapter.Inputs.Count(i => i == "the delegate brief").ShouldBe(10,
            "the first delivery plus four sweeps, each with S5's retype — under the old accounting "
            + "the message would have parked after three and the last two sweeps would have skipped it");
        h.Adapter.Inputs.Count(i => i == "\u001b").ShouldBe(5, "one Esc per delivery, never two");
        h.Adapter.Inputs.ShouldNotContain("\r");

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBe(0, "every one of them was refunded");
        (await db.AgentIncidents.CountAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
            .ShouldBe(1, "one fault per message, not one incident per attempt");
        h.Adapter.Killed.ShouldBeFalse();
    }

    // THE negative case. A session that started working and then stalled has a transcript, so its
    // stamped baseline is non-null, so nothing here is refunded and CARD-0055's design is untouched.
    [Test]
    public async Task A_session_that_worked_and_then_stalled_still_charges_the_attempt_and_is_killed()
    {
        await using var h = await ObservableHarnessAsync();
        h.Adapter.EchoTypedInputToScreen = false;

        await h.Queue.EnqueueAsync(
            h.SessionId, "into a stalled composer", MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.DeliveryAttempts.ShouldBe(1,
            "this session HAS taken a turn: no-evidence here is a wedge, and the attempt is spent");
        message.LastDeliveryBaselineSequence.ShouldNotBeNull();
        h.Adapter.Killed.ShouldBeTrue("the wedged-composer kill is unchanged for the shape it was built for");

        var incident = (await db.AgentIncidents
            .Where(i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed)
            .ToListAsync())
            .ShouldHaveSingleItem();
        incident.Severity.ShouldBe(AlertSeverity.Error);
    }

    // The grace is a wall clock from ENQUEUE, and it is deliberately inside the dispatcher's
    // 10-minute watchdog: a genuinely dead session still spends its attempts and still fails loudly.
    [Test]
    public async Task A_pre_first_turn_message_past_its_grace_charges_normally_and_is_killed()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        h.Adapter.EchoTypedInputToScreen = false;
        await h.SeedPendingMessageAsync(
            "a brief that has been failing for twenty minutes",
            createdAtUtc: h.Now - TimeSpan.FromMinutes(20));

        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.DeliveryAttempts.ShouldBe(1, "past the grace the counter is honest again");
        message.LastDeliveryBaselineSequence.ShouldBeNull("still pre-first-turn — only the clock differs");
        h.Adapter.Killed.ShouldBeTrue();
        (await db.AgentIncidents.SingleAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
            .Severity.ShouldBe(AlertSeverity.Error);
    }

    // Refund only on THIS verdict. NoSubmitOutput means the Enter went out, so something may have
    // been submitted — "not charged" is not provably safe there and is not offered.
    [Test]
    public async Task A_pre_first_turn_swallowed_submit_still_charges_the_attempt()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        // Enter lands, produces no output, submits nothing: NoSubmitOutput, not NoComposerEvidence.
        // SwallowSubmits is required — a recorded prompt would confirm the delivery (CARD-0201).
        h.Adapter.SubmitAck = "";
        h.Adapter.SwallowSubmits = 99;

        await h.Queue.EnqueueAsync(
            h.SessionId, "a body whose enter went out", MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.DeliveryAttempts.ShouldBe(1, "the Enter was sent; the attempt is not refundable");
        message.LastDeliveryBaselineSequence.ShouldBeNull();
        h.Adapter.Killed.ShouldBeTrue();
    }

    // Not always-on: no kill either way, but the accounting still has to be right, because the
    // attempt counter is what the queue UI and every flush predicate read.
    [Test]
    public async Task The_refund_applies_to_non_always_on_agents_too()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.EchoTypedInputToScreen = false;

        await h.Queue.EnqueueAsync(
            h.SessionId, "a manual agent's first message", MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .DeliveryAttempts.ShouldBe(0);
        h.Adapter.Killed.ShouldBeFalse();
    }

    // ---- CARD-0137 S3 / L0: refuse Forbidden bodies before a byte is typed --------------------
    //
    // The catalog named Codex `/usage` as forbidden ("opens a picker whose highlighted option
    // redeems the account's one usage-limit reset") but the normal EnqueueAsync/DeliverAsync path
    // never read that map. Sending `{"Body":"/usage"}` to a Codex session would type it, pass
    // composer evidence, press Enter (firing the picker), then CARD-0055's confirm loop would
    // re-press Enter into that picker. These tests pin that the hole is closed at BOTH call sites.

    [Test]
    public async Task Codex_slash_usage_is_refused_at_enqueue_with_zero_bytes_typed()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        await SetKindAsync(h, AgentKind.Codex);

        var ex = await Should.ThrowAsync<ValidationException>(() =>
            h.Queue.EnqueueAsync(h.SessionId, "/usage", MessageSendMode.WhenIdle, CancellationToken.None));

        ex.Errors.ContainsKey("body").ShouldBeTrue();
        ex.Errors["body"].ShouldContain(s => s.Contains("reset", StringComparison.OrdinalIgnoreCase));
        h.Adapter.Inputs.ShouldBeEmpty("nothing may be typed — not the body, not Enter, not Esc");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        h.Adapter.Killed.ShouldBeFalse();

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == h.SessionId))
            .ShouldBe(0, "EnqueueAsync refuses before persist");
        (await db.AgentIncidents.CountAsync(i => i.SessionId == h.SessionId)).ShouldBe(0);
    }

    [Test]
    public async Task Codex_slash_usage_Now_is_refused_with_zero_bytes_typed()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        await SetKindAsync(h, AgentKind.Codex);

        var ex = await Should.ThrowAsync<ValidationException>(() =>
            h.Queue.EnqueueAsync(h.SessionId, "/usage", MessageSendMode.Now, CancellationToken.None));

        ex.Errors["body"].ShouldContain(s => s.Contains("reset", StringComparison.OrdinalIgnoreCase));
        h.Adapter.Inputs.ShouldBeEmpty();
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    public async Task Codex_slash_usage_with_arguments_is_refused_too()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        await SetKindAsync(h, AgentKind.Codex);

        await Should.ThrowAsync<ValidationException>(() =>
            h.Queue.EnqueueAsync(
                h.SessionId, "/usage --json", MessageSendMode.WhenIdle, CancellationToken.None));

        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task A_queued_Codex_slash_usage_is_refused_at_deliver_parks_and_does_not_kill()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        await SetKindAsync(h, AgentKind.Codex);
        await h.SeedPendingMessageAsync("/usage");

        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);

        h.Adapter.Inputs.ShouldBeEmpty("DeliverAsync refuses before SendInputAsync");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        h.Adapter.Killed.ShouldBeFalse("refusing a Forbidden body is never a wedge");

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBeGreaterThanOrEqualTo(3, "parked immediately — retrying a body we refuse to type is pointless");
        message.SentAt.ShouldBeNull();

        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.ForbiddenTerminalBody);
        incident.Severity.ShouldBe(AlertSeverity.Error);
        incident.Message.ShouldContain("reset", Case.Insensitive);
        incident.Message.ShouldContain("PARKED");
        incident.Message.ShouldContain("not restarted");
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
            .ShouldBeFalse("a refused body is not a wedge");
    }

    [Test]
    public async Task The_poll_path_still_throws_on_Codex_slash_usage_after_Forbidden_moved()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        var poll = new LocalCommandPoll(
            AgentKind.Codex, "/usage", [], OpensOverlay: false,
            OverlaySettleMs: 0, PanelTimeoutSeconds: 2);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => h.Queue.TryPollLocalCommandAsync(h.SessionId, poll, CancellationToken.None));
        ex.Message.ShouldContain("/usage");
        ex.Message.ShouldContain("reset", Case.Insensitive);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments("slow")]
    [Arguments("restart")]
    [Arguments("timeout")]
    [Arguments("echo-only")]
    public async Task C1529_One_compact_holds_the_brief_until_boundary_or_deadline(string shape)
    {
        const string compact = "/compact Prepare for unrelated work";
        const string brief = "[antiphon-task:12345678] deliver this brief once";
        const string ordinary = "ordinary message after the brief";
        var clock = QueueTestClock.SkippingDelays();
        await using var original = await CreateClaudeHarnessAsync(new() { TimeProvider = clock, AlwaysOn = shape == "timeout" });
        await original.MarkIdleAsync();
        var submit = original.Adapter.OnSubmitted!;
        original.Adapter.OnSubmitted = body => body != compact ? submit(body)
            : shape == "echo-only" ? original.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, body, timestamp: original.Now)
            : Task.CompletedTask;
        var id = await original.SeedPendingMessageAsync(compact, origin: QueuedMessageOrigin.Delegation);
        var next = await original.SeedPendingMessageAsync(brief, origin: QueuedMessageOrigin.Delegation);
        await original.SeedPendingMessageAsync(ordinary);
        await original.Queue.FlushIfIdleAsync(original.SessionId, CancellationToken.None);
        original.Adapter.SubmittedBodies.ShouldBe([compact]);

        // Rebuild the server over the same stored rows and the same running generation.
        await using var restarted = shape is "restart" or "timeout" ? await CreateClaudeHarnessAsync(new()
        {
            AttachSessionId = original.SessionId, AttachAgentId = original.AgentId,
            ConnectionString = original.ConnectionString, TimeProvider = clock, PreserveDatabaseOnDispose = true,
        }) : null;
        var h = restarted ?? original;
        var ct = CancellationToken.None;
        await using var db = h.CreateObserverContext();
        Task<SessionQueuedMessage> Row() => db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == id);
        var write = (await Row()).LastDeliveryStartedAt!.Value;
        clock.Advance(write.AddSeconds(111) - h.Now);
        await h.Queue.FlushIfIdleAsync(h.SessionId, ct);
        (await Row()).DeliveryAttempts.ShouldBe(1, "the first compaction is still running");
        original.Adapter.Killed.ShouldBeFalse();
        await Should.ThrowAsync<ConflictException>(() => h.Queue.SendNowAsync(h.SessionId, next, ct));
        await Should.ThrowAsync<ConflictException>(() => h.Queue.EnqueueAsync(h.SessionId, ordinary, MessageSendMode.Now, ct));
        if (shape == "timeout")
        {
            clock.Advance(write.AddSeconds(270) - h.Now);
            await h.Queue.FlushIfIdleAsync(h.SessionId, ct);
            h.Adapter.Inputs.ShouldBeEmpty();
            clock.Advance(write.AddMinutes(5) - h.Now);
        }
        else
        {
            await h.InsertTranscriptEntryAsync(TranscriptKinds.CompactBoundary, "Context compacted (manual)", timestamp: h.Now);
        }
        await h.Queue.FlushIfIdleAsync(h.SessionId, ct);
        original.Adapter.SubmittedBodies.Concat(restarted?.Adapter.SubmittedBodies ?? [])
            .ShouldBe([compact, brief], "the boundary or timeout flush releases the brief without another turn");
        await h.Queue.FlushIfIdleAsync(h.SessionId, ct);
        await h.Queue.FlushIfIdleAsync(h.SessionId, ct);
        var row = await Row();
        row.LastDeliveryStartedAt.ShouldBe(write);
        if (shape == "timeout")
        {
            row.Status.ShouldBe(QueuedMessageStatus.Pending);
            row.DeliveryAttempts.ShouldBe(3);
            row.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoTranscriptRecord);
            await Should.ThrowAsync<ConflictException>(() => h.Queue.SendNowAsync(h.SessionId, id, ct));
        }
        else
            row.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        h.Adapter.Killed.ShouldBeFalse();
        original.Adapter.SubmittedBodies.Concat(restarted?.Adapter.SubmittedBodies ?? [])
            .ShouldBe([compact, brief, ordinary]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C1529_First_boundary_cannot_confirm_a_second_compact_still_in_the_composer(bool restart)
    {
        const string compact = "/compact Keep only the new context";
        const string brief = "the brief must start a separate prompt";
        await using var h = await ObservableHarnessAsync(rePressMargin: true);
        // An older server has already retyped the command. Its second Enter was swallowed.
        await h.SeedPendingMessageAsync(compact, deliveryAttempts: 2, baselineSequence: 0,
            status: QueuedMessageStatus.Sent, lastDeliveryStartedAt: h.Now.AddSeconds(-55));
        await h.SeedPendingMessageAsync(brief);
        h.Adapter.PrimeComposer(compact);
        Task FirstBoundary() => h.InsertTranscriptEntryAsync(
            TranscriptKinds.CompactBoundary, "Context compacted (manual)", timestamp: h.Now);
        if (restart)
            await FirstBoundary();
        else
        {
            h.Adapter.SwallowSubmits = 1;
            h.Adapter.BeforeInput = async (input, _) =>
            {
                if (input != "\r") return;
                h.Adapter.BeforeInput = null;
                await FirstBoundary();
            };
        }
        var submit = h.Adapter.OnSubmitted!;
        h.Adapter.OnSubmitted = body => body == compact ? Task.CompletedTask : submit(body);
        await h.Queue.FlushIfIdleAsync(h.SessionId, CancellationToken.None);
        await h.Queue.FlushIfIdleAsync(h.SessionId, CancellationToken.None);
        h.Adapter.Inputs.ShouldBe(restart ? ["\r", brief, "\r"] : ["\r", "\r", brief, "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe([compact, brief]);
    }

    [Test]
    public async Task Claude_auto_compact_still_enqueues_and_delivers_through_the_normal_path()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        h.Adapter.OnSubmitted = _ => h.InsertTranscriptEntryAsync(
            TranscriptKinds.CompactBoundary, "Context compacted (manual)", timestamp: h.Now);

        var dto = await h.Queue.EnqueueAsync(
            h.SessionId, ContextCompactionService.CompactTriggerBody,
            MessageSendMode.WhenIdle, CancellationToken.None);

        dto.Messages.ShouldBeEmpty("idle Claude: /compact delivers straight away");
        h.Adapter.SubmittedBodies.ShouldBe([ContextCompactionService.CompactTriggerBody]);
        h.Adapter.Inputs.ShouldContain("\r");
        h.Adapter.Killed.ShouldBeFalse();
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
    }

    [Test]
    public async Task Grok_slash_usage_is_not_forbidden_and_still_types()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        await SetKindAsync(h, AgentKind.Grok);

        await h.Queue.EnqueueAsync(
            h.SessionId, "/usage", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldNotBeEmpty("Grok /usage is a declared command, not a Forbidden one");
        h.Adapter.Inputs.ShouldContain("/usage");
    }

    // ---- CARD-0137 S4 / L1: local-command arm — one Enter, no confirm loop, no kill ----------

    [Test]
    public async Task A_WritesUserPrompt_false_command_sends_exactly_one_Enter_and_skips_confirm()
    {
        await using var h = await ObservableHarnessAsync();
        await SetKindAsync(h, AgentKind.Grok);
        // Real Grok /usage writes no UserPrompt. The harness's OnSubmitted would fake one and
        // make the confirm loop look like the local-command arm (one Enter, Sent). Null it so a
        // regression onto CARD-0055 re-presses Enter and this goes red.
        h.Adapter.OnSubmitted = null;

        await h.Queue.EnqueueAsync(h.SessionId, "/usage", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(1, "one Enter; a re-press would land on a picker");
        h.Adapter.Inputs.ShouldContain("/usage");
        h.Adapter.Killed.ShouldBeFalse();

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task Claude_remote_control_skips_confirm_and_does_not_kill()
    {
        // CARD-0354: health-watch queues /remote-control. Claude writes a local_command wrapper,
        // never a UserPrompt. Without the catalog declaration, CARD-0055 times out, raises
        // DeliveryVerificationFailed, and kills the always-on agent — the restart loop.
        await using var h = await ObservableHarnessAsync();
        h.Adapter.OnSubmitted = null;

        await h.Queue.EnqueueAsync(
            h.SessionId, "/remote-control", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(1, "one Enter; a re-press is the CARD-0141 picker hazard");
        h.Adapter.Inputs.ShouldContain("/remote-control");
        h.Adapter.Killed.ShouldBeFalse();

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
    }

    [Test]
    public async Task Claude_compact_keeps_the_confirm_loop_and_represses_Enter()
    {
        await using var h = await ObservableHarnessAsync(rePressMargin: true);
        h.Adapter.SwallowSubmits = 1;
        h.Adapter.OnSubmitted = _ => h.InsertTranscriptEntryAsync(
            TranscriptKinds.CompactBoundary, "Context compacted (manual)", timestamp: h.Now);

        await h.Queue.EnqueueAsync(
            h.SessionId, ContextCompactionService.CompactTriggerBody,
            MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(2,
            "CARD-0082 auto-compact stays on today's path: a swallowed Enter is re-pressed");
        h.Adapter.SubmittedBodies.ShouldBe([ContextCompactionService.CompactTriggerBody]);
        h.Adapter.Killed.ShouldBeFalse();
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
    }

    // ---- CARD-0137 S5/S6: overlay recovery (reactive) and proactive detector -----------------

    [Test]
    public async Task NoComposerEvidence_on_a_working_session_sends_no_Esc()
    {
        await using var h = await ObservableHarnessAsync();
        await SetKindAsync(h, AgentKind.Grok);
        await h.MarkWorkingAsync();
        // CARD-2825: only an answer to an open question is still typed into a working Grok.
        await h.InsertTranscriptEntryAsync(TranscriptKinds.ToolCall,
            toolName: GrokQuestionTool.AskUserQuestionName, toolUseId: "q-1");
        // Default OverlayScreen contains Grok's DetectFragments, so S6 matches AND S5 would
        // recover — both go through TryDismissOverlayAsync's working-gate.
        h.Adapter.OverlayOpen = true;

        await Should.ThrowAsync<ConflictException>(() =>
            h.Queue.EnqueueAsync(
                h.SessionId, "into a permission dialog", MessageSendMode.Now, CancellationToken.None));

        h.Adapter.Inputs.ShouldBe(["into a permission dialog"]);
        h.Adapter.Inputs.ShouldNotContain("\u001b",
            "working (permission-dialog) sessions must never receive Esc, even when Supported");
    }

    [Test]
    public async Task NoComposerEvidence_on_idle_Supported_kind_sends_one_Esc_retypes_and_succeeds()
    {
        await using var h = await ObservableHarnessAsync();
        await SetKindAsync(h, AgentKind.Grok);
        h.Adapter.OverlayOpen = true;
        h.Adapter.OverlayScreen = "an unmeasured overlay that is not in DetectFragments";

        await h.Queue.EnqueueAsync(h.SessionId, "hello after overlay", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["hello after overlay", "\u001b", "hello after overlay", "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe(["hello after overlay"]);
        h.Adapter.Killed.ShouldBeFalse();
        h.Adapter.OverlayOpen.ShouldBeFalse();
    }

    [Test]
    public async Task NoComposerEvidence_on_idle_Unknown_kind_sends_no_Esc()
    {
        await using var h = await ObservableHarnessAsync();
        await SetKindAsync(h, AgentKind.Codex);
        h.Adapter.EchoTypedInputToScreen = false;

        await h.Queue.EnqueueAsync(
            h.SessionId, "codex is unknown", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["codex is unknown"]);
        h.Adapter.Inputs.ShouldNotContain("\u001b");
    }

    [Test]
    public async Task Overlay_recovery_is_one_shot_two_evidence_failures_produce_one_Esc()
    {
        await using var h = await ObservableHarnessAsync();
        await SetKindAsync(h, AgentKind.Grok);
        h.Adapter.OverlayOpen = true;
        h.Adapter.OverlayScreen = "an unmeasured overlay";
        h.Adapter.EchoTypedInputToScreen = false;

        await h.Queue.EnqueueAsync(
            h.SessionId, "still deaf after esc", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.Count(i => i == "\u001b").ShouldBe(1);
        h.Adapter.Inputs.ShouldBe(["still deaf after esc", "\u001b", "still deaf after esc"]);
        h.Adapter.Killed.ShouldBeTrue("idle always-on, evidence still missing after one Esc: today's kill");
    }

    [Test]
    public async Task Proactive_detector_Escs_before_typing_when_a_measured_fragment_is_visible()
    {
        await using var h = await ObservableHarnessAsync();
        await SetKindAsync(h, AgentKind.Grok);
        h.Adapter.OverlayOpen = true;

        await h.Queue.EnqueueAsync(h.SessionId, "after measured overlay", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs[0].ShouldBe("\u001b", "S6 Escs before the doomed type");
        h.Adapter.Inputs.ShouldBe(["\u001b", "after measured overlay", "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe(["after measured overlay"]);
    }

    [Test]
    public async Task Proactive_detector_does_not_Esc_an_unmeasured_modal()
    {
        await using var h = await ObservableHarnessAsync();
        await SetKindAsync(h, AgentKind.Grok);
        h.Adapter.OverlayOpen = true;
        h.Adapter.OverlayScreen = "Do you want to approve this tool?";

        await h.Queue.EnqueueAsync(
            h.SessionId, "typed into an unmeasured modal", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs[0].ShouldNotBe("\u001b",
            "S6 must not match an unmeasured modal; S5 may still Esc after evidence fails");
        h.Adapter.Inputs[0].ShouldBe("typed into an unmeasured modal");
    }

    [Test]
    public async Task Mode_Now_waits_for_the_per_session_lock()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        var sem = h.Queue.GetLock(h.SessionId);
        await sem.WaitAsync();
        Task<SessionQueueDto> send;
        try
        {
            send = h.Queue.EnqueueAsync(
                h.SessionId, "now-locked", MessageSendMode.Now, CancellationToken.None);
            var finished = await Task.WhenAny(send, Task.Delay(400));
            finished.ShouldNotBe(send, "Mode.Now must wait on GetLock — the poll's invariant");
            h.Adapter.Inputs.ShouldBeEmpty("nothing may be typed while another path holds the lock");
        }
        finally
        {
            sem.Release();
        }

        var dto = await send;
        dto.Messages.ShouldBeEmpty();
        h.Adapter.SubmittedBodies.ShouldBe(["now-locked"]);
    }

    [Test]
    public async Task LocalCommandNotAccepted_never_kills_an_always_on_idle_agent()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        await SetKindAsync(h, AgentKind.Grok);
        h.Adapter.EchoTypedInputToScreen = false;

        await h.Queue.EnqueueAsync(
            h.SessionId, "/usage", MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["/usage"], "Enter withheld when the composer did not take the command");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        h.Adapter.Killed.ShouldBeFalse("parking is fine; killing is not");

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.SentAt.ShouldBeNull();
    }

    // ---- CARD-0164 B2: unobservable-baseline transcript-first confirm --------------------------
    //
    // Fresh session (zero TranscriptEntries) used to skip the confirm loop and rely on
    // WaitForSequenceAdvanceAsync. Herdr's revision is sticky, so that path false-Negatives.
    // B2 runs the confirm loop from sequence floor 0 with a wall-clock floor; screen advance is
    // only the deadline fallback. PromptSubmissionMatch is untouched.

    [Test]
    public async Task Card0164_unobservable_matching_complete_row_with_fresh_timestamp_confirms()
    {
        // (i) Headline false-negative pin — RED without B2 (NoSubmitOutput).
        await using var h = await CreateHarnessAsync(alwaysOn: false, secondFlow: true);
        h.Adapter.SubmitAck = ""; // sequence never advances
        const string body = "CARD0164 unobservable confirm body that is long enough";
        h.Adapter.OnSubmitted = b =>
        {
            // Fire-and-forget insert mid-confirm-window (same shape as the grace-lag pin).
#pragma warning disable CS4014
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400), h.Clock);
                await h.InsertTranscriptEntryAsync(
                    TranscriptKinds.UserPrompt, b, timestamp: h.Now);
            });
#pragma warning restore CS4014
            return Task.CompletedTask;
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
    }

    [Test]
    public async Task Card0164_unobservable_no_row_and_no_advance_still_NoSubmitOutput()
    {
        // (ii) Never-weaken: sticky sequence + no row → still fails.
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.SubmitAck = "";
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;

        await h.Queue.EnqueueAsync(
            h.SessionId, "CARD0164 never-weaken body long enough", MessageSendMode.WhenIdle,
            CancellationToken.None);

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBe(1);
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
            .ShouldBeTrue();
    }

    [Test]
    public async Task Card0164_unobservable_old_timestamp_row_does_not_confirm()
    {
        // (ii) Resume-history / backfill shape — wall-clock floor rejects it.
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.SubmitAck = "";
        const string body = "CARD0164 old-timestamp body that is long enough";
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt, body,
            timestamp: h.Now - TimeSpan.FromMinutes(10));

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    public async Task Card0164_unobservable_null_timestamp_row_does_not_confirm()
    {
        // (ii) Null timestamp is never evidence.
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.SubmitAck = "";
        const string body = "CARD0164 null-timestamp body that is long enough";
        h.Adapter.OnSubmitted = async b =>
        {
            await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, b); // Timestamp null
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    public async Task Card0164_unobservable_identity_without_completeness_is_Truncated()
    {
        // (iii) CARD-0024 Truncated from zero baseline.
        await using var h = await CreateHarnessAsync(alwaysOn: false, secondFlow: true);
        h.Adapter.SubmitAck = "";
        // Body longer than MatchWindowChars so a head-only record identity-matches but is incomplete.
        var body = "CARD0164 truncation head " + new string('X', 220) + " TAIL-MARKER-MUST-BE-ABSENT";
        var clipped = body[..220]; // contains head needle, missing TAIL
        h.Adapter.OnSubmitted = _ =>
        {
#pragma warning disable CS4014
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300), h.Clock);
                await h.InsertTranscriptEntryAsync(
                    TranscriptKinds.UserPrompt, clipped, timestamp: h.Now);
            });
#pragma warning restore CS4014
            return Task.CompletedTask;
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBeGreaterThanOrEqualTo(3); // parked at MaxDeliveryAttempts
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.TruncatedTerminalDelivery))
            .ShouldBeTrue();
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    public async Task Card0164_unobservable_weak_arm_rejects_old_timestamp()
    {
        // (v) Short body: old-timestamp row must not weak-confirm.
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.SubmitAck = "";
        const string body = "ok"; // under MinMatchChars
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;

        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt, "unrelated old",
            timestamp: h.Now - TimeSpan.FromHours(1));

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Pending, "old-timestamp row must not weak-confirm");
    }

    [Test]
    public async Task Card0164_unobservable_weak_arm_confirms_on_fresh_timestamp()
    {
        // (v) Short body: any fresh-timestamped row confirms.
        await using var h = await CreateHarnessAsync(alwaysOn: false, secondFlow: true);
        h.Adapter.SubmitAck = "";
        const string body = "ok"; // under MinMatchChars
        h.Adapter.OnSubmitted = _ =>
        {
#pragma warning disable CS4014
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), h.Clock);
                await h.InsertTranscriptEntryAsync(
                    TranscriptKinds.UserPrompt, "any fresh row", timestamp: h.Now);
            });
#pragma warning restore CS4014
            return Task.CompletedTask;
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task Card0164_unobservable_screen_advance_at_deadline_is_degraded_Delivered()
    {
        // (vi) Bind-failed no-regression: no row + sequence DOES advance → Delivered at deadline.
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask; // no timestamped row
        // SubmitAck default "\n" advances sequence.

        await h.Queue.EnqueueAsync(
            h.SessionId, "CARD0164 screen-fallback body long enough", MessageSendMode.WhenIdle,
            CancellationToken.None);

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task Card0164_unobservable_agent_status_working_does_not_confirm()
    {
        // (viii) Status prohibition — working/done is never delivery evidence.
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.SubmitAck = "";
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        h.Runtime.SetTestAgentStatus(h.SessionId, "working");

        await h.Queue.EnqueueAsync(
            h.SessionId, "CARD0164 status-prohibition body long enough", MessageSendMode.WhenIdle,
            CancellationToken.None);

        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
            .Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    public async Task Card0164_null_baseline_attempt_is_late_confirmed_without_retype()
    {
        // (iv) Double-type pin — RED without B3 (late-confirm skipped null baselines → re-types).
        await using var h = await ObservableHarnessAsync(alwaysOn: false);
        const string body = "CARD0164 null-baseline late-confirm body long enough";
        var id = await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: null);
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt, body, timestamp: h.Now);

        var inputsBefore = h.Adapter.Inputs.Count;
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.Count.ShouldBe(inputsBefore, "late-confirm must not write to the terminal");
        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
        message.Status.ShouldBe(QueuedMessageStatus.Sent);
        message.SentAt.ShouldNotBeNull();
    }

    [Test]
    public async Task Card0164_null_baseline_old_timestamp_still_redelivers()
    {
        // (iv) Negative: old-timestamp match must not late-confirm — redelivery proceeds.
        await using var h = await ObservableHarnessAsync(alwaysOn: false);
        const string body = "CARD0164 null-baseline old-row body long enough";
        var id = await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: null);
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt, body,
            timestamp: h.Now - TimeSpan.FromHours(2));

        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        h.Adapter.SubmittedBodies.ShouldContain(body, "old row is not a floor — redelivery types");
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.Id == id))
            .Status.ShouldBe(QueuedMessageStatus.Sent); // confirmed by the fresh OnSubmitted path
    }

    [Test]
    public async Task Card0164_ModeNow_grace_confirms_late_record_without_409()
    {
        // (vii) Record lands during PostFailureConfirmGraceSeconds after NoSubmitOutput.
        await using var h = await CreateHarnessAsync(alwaysOn: false, secondFlow: true);
        h.Adapter.SubmitAck = "";
        const string body = "CARD0164 ModeNow grace body that is long enough";
        h.Adapter.OnSubmitted = b =>
        {
#pragma warning disable CS4014
            // Past the 3s confirm timeout, inside the 3s grace.
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(4), h.Clock);
                await h.InsertTranscriptEntryAsync(
                    TranscriptKinds.UserPrompt, b, timestamp: h.Now);
            });
#pragma warning restore CS4014
            return Task.CompletedTask;
        };

        var dto = await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.Now, CancellationToken.None);
        dto.ShouldNotBeNull();
        await using var db = CreateContext();
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
            .ShouldBeFalse("grace-confirmed Mode:Now raises no incident");
    }

    [Test]
    public async Task Card0164_ModeNow_grace_expiring_empty_still_409s()
    {
        // (vii) Grace expires empty → 409 + incident.
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.SubmitAck = "";
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;

        var ex = await Should.ThrowAsync<ConflictException>(() =>
            h.Queue.EnqueueAsync(
                h.SessionId, "CARD0164 ModeNow grace empty body long enough",
                MessageSendMode.Now, CancellationToken.None));
        ex.Message.ShouldContain("submitting Enter produced no output");
        await using var db = CreateContext();
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
            .ShouldBeTrue();
    }

    [Test]
    public async Task Card0164_ModeNow_NoComposerEvidence_gets_no_grace()
    {
        // (vii) Enter withheld — Mode:Now grace must not pull. One catch-up is the
        // overlay-recovery arm; the grace loop would pull again. Scaled elapsed time
        // also counts cold JIT and database work, so it cannot see that difference.
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.EchoTypedInputToScreen = false;

        var ex = await Should.ThrowAsync<ConflictException>(() =>
            h.Queue.EnqueueAsync(
                h.SessionId, "CARD0164 ModeNow no-composer body long enough",
                MessageSendMode.Now, CancellationToken.None));
        ex.Message.ShouldContain("required composer evidence was not observed");
        h.Runner.TranscriptGets.ShouldBe(1,
            "NoComposerEvidence performs the overlay catch-up and must not enter the Mode:Now grace pull loop");
    }

    [Test]
    public async Task Mode_Now_response_carries_a_transcript_confirmed_receipt()
    {
        await using var h = await ObservableHarnessAsync(alwaysOn: false);
        var dto = await h.Queue.EnqueueAsync(
            h.SessionId, "CARD0180 transcript-confirmed body long enough",
            MessageSendMode.Now, CancellationToken.None);

        dto.LastDelivery.ShouldNotBeNull();
        dto.LastDelivery!.Verdict.ShouldBe("Delivered");
        dto.LastDelivery.ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Transcript);
        dto.LastDelivery.Degraded.ShouldBeFalse();
        await using var db = CreateContext();
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryUnverified))
            .ShouldBeFalse();
    }

    [Test]
    public async Task Mode_Now_screen_only_fallback_returns_a_degraded_receipt_and_records_DeliveryUnverified_once_per_window()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask; // no UserPrompt row — keep the screen-only path
        const string body = "CARD0180 screen-fallback body long enough for identity";

        var first = await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.Now, CancellationToken.None);
        first.LastDelivery.ShouldNotBeNull();
        first.LastDelivery!.ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Screen);
        first.LastDelivery.Degraded.ShouldBeTrue();
        first.LastDelivery.Reason.ShouldNotBeNull();
        first.LastDelivery.Reason.ShouldContain("verification window");

        var second = await h.Queue.EnqueueAsync(
            h.SessionId, body + " again", MessageSendMode.Now, CancellationToken.None);
        second.LastDelivery.ShouldNotBeNull();
        second.LastDelivery!.ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Screen);

        await using var db = CreateContext();
        var incidents = await db.AgentIncidents
            .Where(i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryUnverified)
            .ToListAsync();
        incidents.Count.ShouldBe(1, "two sends inside 10 min → one incident row");
        incidents[0].Severity.ShouldBe(AlertSeverity.Warning);
        incidents[0].SessionId.ShouldBe(h.SessionId);
    }

    [Test]
    public async Task Mode_Now_degraded_receipt_is_Critical_when_channel_bound()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        await h.BindChannelAsync();

        await h.Queue.EnqueueAsync(
            h.SessionId, "CARD0180 channel-bound screen-fallback body long enough",
            MessageSendMode.Now, CancellationToken.None);

        await using var db = CreateContext();
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryUnverified);
        incident.Severity.ShouldBe(AlertSeverity.Critical);
    }

    [Test]
    public async Task Mode_Now_failure_still_throws_409_with_no_receipt()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: false);
        h.Adapter.EchoTypedInputToScreen = false;

        var ex = await Should.ThrowAsync<ConflictException>(() =>
            h.Queue.EnqueueAsync(h.SessionId, "send now please", MessageSendMode.Now, CancellationToken.None));
        ex.Message.ShouldContain("required composer evidence was not observed");

        await using var db = CreateContext();
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryUnverified))
            .ShouldBeFalse("NoComposerEvidence is not the screen-only fallback");
    }

    [Test]
    public async Task Herdr_unreachable_defers_with_zero_attempts_and_does_not_kill_always_on()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        h.Adapter.ThrowOnSend = new ServiceUnavailableException(
            "Herdr is unreachable.", HerdrProblemTypes.Unreachable);

        var dto = await h.Queue.EnqueueAsync(
            h.SessionId, "while herdr is down", MessageSendMode.WhenIdle, CancellationToken.None);

        dto.Messages.Count.ShouldBe(1);
        dto.Messages[0].Status.ShouldBe(nameof(QueuedMessageStatus.Pending));

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBe(0, "BackendUnreachable charges no attempt");
        message.SentAt.ShouldBeNull();
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
            .ShouldBeFalse();
        h.Adapter.Killed.ShouldBeFalse("a herdr-unreachable session must never be auto-killed");
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task Herdr_unreachable_pending_metadata_defers_without_typing()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        h.Runtime.SetTestPending(h.SessionId, HerdrPendingReasons.Unreachable);

        await h.Queue.EnqueueAsync(
            h.SessionId, "pending adoption", MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBe(0);
        h.Adapter.Inputs.ShouldBeEmpty();
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    public async Task Mode_Now_herdr_unreachable_returns_409_without_killing()
    {
        await using var h = await CreateHarnessAsync(alwaysOn: true);
        h.Adapter.ThrowOnSend = new ServiceUnavailableException(
            "Herdr is unreachable.", HerdrProblemTypes.Unreachable);

        var ex = await Should.ThrowAsync<ConflictException>(() =>
            h.Queue.EnqueueAsync(
                h.SessionId, "send now while herdr is down", MessageSendMode.Now, CancellationToken.None));
        ex.Message.ShouldContain("its terminal host is unreachable");
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    public async Task C475_OverlayRecoveryDisabledNeverEscapes()
    {
        await using var h = await CreateClaudeHarnessAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = true,
            TimeProvider = QueueTestClock.SkippingDelays(),
            ConfigureDeliveryVerification = v => v.OverlayRecoveryEnabled = false,
        });
        await h.InsertTurnAsync("prior", "answer");
        await SetKindAsync(h, AgentKind.Grok);
        h.Adapter.OverlayOpen = true;
        h.Adapter.EchoTypedInputToScreen = false;
        await h.Queue.EnqueueAsync(h.SessionId, "no overlay recovery", MessageSendMode.WhenIdle, CancellationToken.None);
        h.Adapter.Inputs.ShouldNotContain("\u001b");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    public async Task C475_OverlayRecoveryPullsBeforeWorkingDecision()
    {
        await using var h = await ObservableHarnessAsync();
        await SetKindAsync(h, AgentKind.Grok);
        h.Runner.SetTranscript(new SessionRunnerTranscriptDto(
            h.SessionId,
            [new SessionRunnerTranscriptEvent(
                h.SessionId, 2, TranscriptKinds.AssistantText, Guid.NewGuid().ToString("N"), null,
                h.Clock.GetUtcNow(), "assistant", "fresh assistant text after catch-up",
                null, null, null, null, null)],
            2));
        h.Adapter.OverlayOpen = true;
        await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ConflictException>(() =>
            h.Queue.EnqueueAsync(h.SessionId, "caught up working", MessageSendMode.Now, CancellationToken.None));
        h.Adapter.Inputs.ShouldNotContain("\u001b");
    }

    private static async Task SetKindAsync(BridgeQueueHarness h, AgentKind kind)
    {
        await using var db = CreateContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, kind));
        // Keep the non-Claude cases on their original provider-neutral screen model.
        h.Adapter.DialogGuardEnabled = kind == AgentKind.ClaudeCode;
        h.Adapter.ClaudeComposerChrome = kind == AgentKind.ClaudeCode;
    }

    [Test]
    public async Task C514_Menu_resolution_is_not_work_delivery()
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Adapter.RemoteControlMenuOpen = true;
        var episode = await h.Recovery.DetectAsync(
            h.SessionId, h.Generation,
            await h.Recovery.ObserveAsync(h.SessionId, h.Generation, CancellationToken.None),
            null, CancellationToken.None);
        await h.Queue.EnqueueAsync(
            h.SessionId, "ordinary work body c514xx", MessageSendMode.WhenIdle, CancellationToken.None);
        h.Adapter.RemoteControlMenuOpen = false;
        var sem = h.Queue.GetLock(h.SessionId);
        await sem.WaitAsync(CancellationToken.None);
        try
        {
            await h.Recovery.TryDismissIdleUnderLockAsync(h.SessionId, episode!.Id, CancellationToken.None);
        }
        finally
        {
            sem.Release();
        }

        await using var db = h.CreateDb();
        var work = (await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId).ToListAsync())
            .Single(m => m.Body.Contains("ordinary work", StringComparison.Ordinal));
        work.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.Delivered);
        (await db.TranscriptEntries.CountAsync(t =>
            t.AgentSessionId == h.SessionId && t.Kind == TranscriptKinds.UserPrompt)).ShouldBe(0);
    }

    [Test]
    public async Task C514_Now_and_SendNow_wait_behind_open_modal()
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Adapter.RemoteControlMenuOpen = true;
        await h.Recovery.DetectAsync(
            h.SessionId, h.Generation,
            await h.Recovery.ObserveAsync(h.SessionId, h.Generation, CancellationToken.None),
            null, CancellationToken.None);
        await h.Queue.EnqueueAsync(
            h.SessionId, "now body c514xxxx", MessageSendMode.Now, CancellationToken.None);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        var pending = await h.Inner.SeedPendingMessageAsync("sendnow body c514x");
        await h.Queue.SendNowAsync(h.SessionId, pending, CancellationToken.None);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        var dto = await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None);
        dto.ModalBlocked.ShouldBeTrue();
    }

    [Test]
    public async Task C514_WhenIdle_flush_waits_behind_open_modal()
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Adapter.RemoteControlMenuOpen = true;
        await h.Recovery.DetectAsync(
            h.SessionId, h.Generation,
            await h.Recovery.ObserveAsync(h.SessionId, h.Generation, CancellationToken.None),
            null, CancellationToken.None);
        await h.Queue.EnqueueAsync(
            h.SessionId, "whenidle body c514xx", MessageSendMode.WhenIdle, CancellationToken.None);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C514_Local_command_fast_path_obeys_modal_barrier()
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Adapter.RemoteControlMenuOpen = true;
        await h.Recovery.DetectAsync(
            h.SessionId, h.Generation,
            await h.Recovery.ObserveAsync(h.SessionId, h.Generation, CancellationToken.None),
            null, CancellationToken.None);
        await h.Queue.EnqueueAsync(
            h.SessionId, "/rename Antiphon", MessageSendMode.Now, CancellationToken.None);
        h.Adapter.Inputs.ShouldBeEmpty();
        h.Adapter.Prompts.ShouldBeEmpty();
    }

    [Test]
    public async Task C514_Blocked_work_spends_no_attempts_and_never_kills()
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Adapter.RemoteControlMenuOpen = true;
        await h.Recovery.DetectAsync(
            h.SessionId, h.Generation,
            await h.Recovery.ObserveAsync(h.SessionId, h.Generation, CancellationToken.None),
            null, CancellationToken.None);
        await h.Queue.EnqueueAsync(
            h.SessionId, "blocked work body c514", MessageSendMode.WhenIdle, CancellationToken.None);
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        await using var db = h.CreateDb();
        var row = (await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId).ToListAsync())
            .Single(m => m.Body.Contains("blocked work", StringComparison.Ordinal));
        row.DeliveryAttempts.ShouldBe(0);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    public async Task C514_Unrelated_prompt_or_queue_removal_cannot_release_modal()
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Adapter.RemoteControlMenuOpen = true;
        await h.Recovery.DetectAsync(
            h.SessionId, h.Generation,
            await h.Recovery.ObserveAsync(h.SessionId, h.Generation, CancellationToken.None),
            null, CancellationToken.None);
        await h.Inner.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, "unrelated other prompt body");
        await using (var db = h.CreateDb())
        {
            var extra = new SessionQueuedMessage
            {
                Id = Guid.NewGuid(),
                AgentSessionId = h.SessionId,
                Body = "to-remove",
                Status = QueuedMessageStatus.Canceled,
                Sequence = 50,
                Origin = QueuedMessageOrigin.Ui,
                CreatedAt = h.Inner.Now,
                CanceledAt = h.Inner.Now,
            };
            db.SessionQueuedMessages.Add(extra);
            await db.SaveChangesAsync();
        }

        (await h.Queue.IsModalBlockedAsync(h.SessionId, CancellationToken.None)).ShouldBeTrue();
        await h.Queue.EnqueueAsync(
            h.SessionId, "still held work c514xx", MessageSendMode.WhenIdle, CancellationToken.None);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    public async Task C514_Multiline_release_keeps_LF_paste_and_separate_Enter()
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await h.Adapter.EnableClaudeDialogObservationAsync(h.Inner.ConnectionString, h.SessionId);
        const string body = "line one of the work\nline two of the work";
        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.Now, CancellationToken.None);
        h.Adapter.Inputs.Count.ShouldBeGreaterThanOrEqualTo(2);
        h.Adapter.Inputs[^1].ShouldBe("\r");
        h.Adapter.Inputs[^2].ShouldContain("\n");
        h.Adapter.Inputs[^2].ShouldNotContain("\r");
    }
}
