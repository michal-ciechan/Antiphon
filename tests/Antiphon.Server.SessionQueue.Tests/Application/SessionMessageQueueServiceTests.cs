using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel("MessageQueue")]
public class SessionMessageQueueServiceTests
{
    [Test]
    public async Task Send_now_delivers_immediately_and_does_not_queue()
    {
        var h = await CreateHarnessAsync();
        try
        {
            var dto = await h.Queue.EnqueueAsync(h.SessionId, "ship it", MessageSendMode.Now, CancellationToken.None);

            dto.Messages.ShouldBeEmpty();
            h.Adapter.SentInput.ShouldContain("ship it");
            h.Adapter.SentInput.ShouldEndWith("\r");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // Regression lock for the queue-submit bug: Claude's TUI treats text and a trailing CR arriving in
    // ONE write as a bracketed paste — the CR becomes a literal newline and the message never submits.
    // DeliverAsync must therefore send the body and the submitting CR as TWO separate writes. The
    // companion FakeClaudeContractTests prove (against a real PTY) that two writes submit and one does
    // not; this test pins that the queue actually produces the two-write shape.
    [Test]
    public async Task Delivery_sends_body_then_a_separate_CR_not_one_combined_write()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await h.Queue.EnqueueAsync(h.SessionId, "queued hello", MessageSendMode.Now, CancellationToken.None);

            h.Adapter.Inputs.Count.ShouldBe(2, "body and CR must be two separate writes, not one combined write");
            h.Adapter.Inputs[0].ShouldBe("queued hello", "a single-line body needs no paste wrap");
            h.Adapter.Inputs[1].ShouldBe("\r");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // Regression lock for the 2026-07-29 fragmentation bug ("Add these to my calendar"): a multi-line
    // body written raw is chunked by ConPTY and fragments at line breaks — the agent's prompt was only
    // the final fragment. Multi-line bodies must be wrapped in bracketed paste (\e[200~..\e[201~) so
    // the TUI treats the whole body as ONE literal paste regardless of how the transport chunks it.
    // The companion FakeClaudeContractTests prove the fragment/intact behaviours against a real PTY;
    // this pins that the queue produces the wrapped shape.
    [Test]
    public async Task Multiline_delivery_is_wrapped_in_bracketed_paste()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await h.Queue.EnqueueAsync(
                h.SessionId, "line one\nline two\nline three", MessageSendMode.Now, CancellationToken.None);

            h.Adapter.Inputs.Count.ShouldBe(2);
            h.Adapter.Inputs[0].ShouldBe("\x1b[200~line one\nline two\nline three\x1b[201~");
            h.Adapter.Inputs[1].ShouldBe("\r", "the submitting CR stays a separate unbracketed write");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task When_idle_message_is_held_while_the_agent_is_working()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);

            var dto = await h.Queue.EnqueueAsync(h.SessionId, "next task", MessageSendMode.WhenIdle, CancellationToken.None);

            dto.Messages.Count.ShouldBe(1);
            dto.Messages[0].Body.ShouldBe("next task");
            dto.Working.ShouldBeTrue();
            h.Adapter.SentInput.ShouldBeEmpty();
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task Turn_end_flushes_the_oldest_queued_message()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            await h.Queue.EnqueueAsync(h.SessionId, "first", MessageSendMode.WhenIdle, CancellationToken.None);
            await h.Queue.EnqueueAsync(h.SessionId, "second", MessageSendMode.WhenIdle, CancellationToken.None);

            await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

            h.Adapter.SentInput.ShouldContain("first");
            h.Adapter.SentInput.ShouldNotContain("second");
            var remaining = await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None);
            remaining.Messages.Count.ShouldBe(1);
            remaining.Messages[0].Body.ShouldBe("second");
            h.EventBus.PublishedEvents.ShouldContain(e => e.EventName == "SessionQueueChanged");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task When_idle_and_agent_is_idle_the_message_is_delivered_right_away()
    {
        var h = await CreateHarnessAsync();
        try
        {
            // No working transcript entries → the agent is idle, so a "wait until idle" message goes now.
            var dto = await h.Queue.EnqueueAsync(h.SessionId, "go", MessageSendMode.WhenIdle, CancellationToken.None);

            dto.Messages.ShouldBeEmpty();
            h.Adapter.SentInput.ShouldContain("go");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task Turn_end_with_empty_queue_broadcasts_finished()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);

            var finished = h.EventBus.PublishedEvents.Where(e => e.EventName == "SessionFinished").ToList();
            // Exactly one global broadcast — a second group-scoped publish would reach connections
            // in the session group twice and duplicate the toast.
            var single = finished.ShouldHaveSingleItem();
            single.Group.ShouldBeNull();
            h.Adapter.SentInput.ShouldBeEmpty();
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task Send_now_promotes_a_specific_queued_message()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            await h.Queue.EnqueueAsync(h.SessionId, "first", MessageSendMode.WhenIdle, CancellationToken.None);
            var dto = await h.Queue.EnqueueAsync(h.SessionId, "second", MessageSendMode.WhenIdle, CancellationToken.None);
            var second = dto.Messages.Single(m => m.Body == "second");

            await h.Queue.SendNowAsync(h.SessionId, second.Id, CancellationToken.None);

            h.Adapter.SentInput.ShouldContain("second");
            var remaining = await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None);
            remaining.Messages.Select(m => m.Body).ShouldBe(["first"]);
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task SendNow_preserves_a_complete_local_spill_for_a_queued_ui_message()
    {
        await using var h = await CreateHarnessAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var cwd = (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == h.SessionId)).Cwd!;
        var body = "Complete queued UI message: " + new string('x', 2_000);
        try
        {
            await MarkWorkingAsync(h);
            var queued = await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);
            var id = queued.Messages.ShouldHaveSingleItem().Id;

            await h.Queue.SendNowAsync(h.SessionId, id, CancellationToken.None);

            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == id);
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
            row.DeliveryAttempts.ShouldBe(1);
            row.Body.ShouldContain(TypedBodySpill.PointerHeadline);
            h.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(row.Body);
            (await File.ReadAllTextAsync(TypedBodySpill.InboxAbsolutePath(cwd, id.ToString("D"))))
                .ShouldBe(body);
            var prompt = await db.TranscriptEntries.AsNoTracking().SingleAsync(t =>
                t.AgentSessionId == h.SessionId && t.Kind == TranscriptKinds.UserPrompt);
            PromptSubmissionMatch.IsCompleteIn(row.Body, prompt.Text!).ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(cwd)) Directory.Delete(cwd, recursive: true);
        }
    }

    [Test]
    public async Task Cancel_removes_a_pending_message_without_delivering_it()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            var dto = await h.Queue.EnqueueAsync(h.SessionId, "drop me", MessageSendMode.WhenIdle, CancellationToken.None);

            var after = await h.Queue.CancelAsync(h.SessionId, dto.Messages[0].Id, CancellationToken.None);

            after.Messages.ShouldBeEmpty();
            h.Adapter.SentInput.ShouldBeEmpty();
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task Cancel_keeps_a_non_pending_message_unchanged()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            var dto = await h.Queue.EnqueueAsync(h.SessionId, "already sent", MessageSendMode.WhenIdle, CancellationToken.None);
            var id = dto.Messages[0].Id;
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
            {
                var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
                row.Status = QueuedMessageStatus.Sent;
                row.SentAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }

            await h.Queue.CancelAsync(h.SessionId, id, CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            (await verify.SessionQueuedMessages.SingleAsync(m => m.Id == id)).Status.ShouldBe(QueuedMessageStatus.Sent);
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task Cancel_pending_if_untyped_refuses_an_attempted_message()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            var dto = await h.Queue.EnqueueAsync(h.SessionId, "attempted", MessageSendMode.WhenIdle, CancellationToken.None);
            var id = dto.Messages[0].Id;
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
            {
                var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
                row.DeliveryAttempts = 1;
                await db.SaveChangesAsync();
            }

            (await h.Queue.CancelPendingIfUntypedAsync(h.SessionId, id, CancellationToken.None)).ShouldBeFalse();

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            (await verify.SessionQueuedMessages.SingleAsync(m => m.Id == id)).Status.ShouldBe(QueuedMessageStatus.Pending);
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // Live miss 2026-07-29: Mike rejected a tool call mid-turn; Claude wrote the
    // "[Request interrupted by user for tool use]" USER marker and no TurnEnd, the session read
    // as permanently "working", and the photo + multiline test messages stranded for 25 minutes.
    // The interrupt marker is a turn END: the session must read idle and the flush must deliver.
    [Test]
    public async Task An_interrupt_marker_ends_the_turn_and_unblocks_when_idle_delivery()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            await h.Queue.EnqueueAsync(h.SessionId, "stranded hello", MessageSendMode.WhenIdle, CancellationToken.None);
            h.Adapter.SentInput.ShouldBeEmpty("the session is mid-turn — nothing may deliver yet");
            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Working
                .ShouldBeTrue("activity with no turn end reads as working");

            // The interrupt lands (Esc / rejected tool call): a USER marker entry, no TurnEnd.
            await InsertEntryAsync(h, TranscriptKinds.UserPrompt, "[Request interrupted by user for tool use]");

            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Working
                .ShouldBeFalse("the interrupt marker IS the aborted turn's end");

            // AgentSessionRuntime triggers the same flush on the marker as on a TurnEnd.
            await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
            h.Adapter.SentInput.ShouldContain("stranded hello");
            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Messages.ShouldBeEmpty();
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task A_real_user_message_mentioning_interruption_is_not_a_turn_end()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            // A genuine prompt whose text merely CONTAINS the phrase must still count as activity.
            await InsertEntryAsync(h, TranscriptKinds.UserPrompt, "why was my [Request interrupted] earlier?");

            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Working
                .ShouldBeTrue("only prompts STARTING with the marker end a turn");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // Live miss 2026-07-31: /model was run in the AZ Care session; Claude wrote the
    // <command-name>/<local-command-stdout> USER records (no TurnEnd — local commands make no API
    // call), the session read as permanently "working", and a queued Telegram message stranded.
    // Local command records are housekeeping: they neither start nor end work. Real-Claude record
    // shape pinned by ClaudeLocalCommandCanaryTests; fakeclaude mirrors it.
    [Test]
    public async Task Local_slash_command_records_do_not_read_as_working_and_do_not_block_delivery()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            await InsertEntryAsync(h, TranscriptKinds.TurnEnd, null);

            // The user runs /model (or /clear): invocation + stdout records, NO TurnEnd after.
            await InsertEntryAsync(
                h, TranscriptKinds.UserPrompt,
                "<command-name>/model</command-name>\n<command-message>model</command-message>\n<command-args>opus</command-args>");
            await InsertEntryAsync(
                h, TranscriptKinds.UserPrompt,
                "<local-command-stdout>Set model to Opus 5 and saved as your default for new sessions</local-command-stdout>");

            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Working
                .ShouldBeFalse("local command records are housekeeping, not agent work");

            // A WhenIdle enqueue against the (correctly) idle session delivers immediately.
            await h.Queue.EnqueueAsync(h.SessionId, "after slash command", MessageSendMode.WhenIdle, CancellationToken.None);
            h.Adapter.SentInput.ShouldContain("after slash command");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task Local_slash_command_records_do_not_end_a_running_turn()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            // Mid-turn the user fires /status — the records land, but the turn is still running.
            await InsertEntryAsync(h, TranscriptKinds.UserPrompt, "<command-name>/status</command-name>");

            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Working
                .ShouldBeTrue("a slash command mid-turn neither ends nor extends the turn");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // The 2026-08-08 stranding: entries lost during a server restart were backfilled by a later
    // catch-up sync, and the sequence rebase landed them ABOVE the already-persisted TurnEnd.
    // Their record timestamps prove they predate the end — the session must read idle, or the
    // agent badges "Working" forever and every WhenIdle delivery strands.
    [Test]
    public async Task Backfilled_stale_activity_above_a_turn_end_does_not_read_as_working()
    {
        var h = await CreateHarnessAsync();
        try
        {
            var t0 = DateTime.UtcNow.AddMinutes(-10);
            await InsertEntryAsync(h, TranscriptKinds.AssistantText, "turn output", timestamp: t0);
            await InsertEntryAsync(h, TranscriptKinds.TurnEnd, null, timestamp: t0.AddMinutes(1));
            // The backfill: records from BEFORE the end arrive later, so they hold higher sequences.
            await InsertEntryAsync(h, TranscriptKinds.ToolCall, "backfilled tool call", timestamp: t0.AddSeconds(10));
            await InsertEntryAsync(h, TranscriptKinds.ToolResult, "backfilled tool result", timestamp: t0.AddSeconds(11));

            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Working
                .ShouldBeFalse("backfilled records that predate the turn end are history, not live activity");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // CARD-0264: a clean turn's AssistantText and TurnEnd share a timestamp. A single stale
    // record backfilled above that end must not stay working merely because the activity group's
    // maximum timestamp comes from the earlier AssistantText rather than the backfilled row.
    [Test]
    public async Task A_stale_backfill_above_a_clean_same_timestamp_turn_end_reads_idle()
    {
        var h = await CreateHarnessAsync();
        try
        {
            var endAt = DateTime.UtcNow.AddMinutes(-10);
            await InsertEntryAsync(h, TranscriptKinds.AssistantText, "clean turn output", timestamp: endAt);
            await InsertEntryAsync(h, TranscriptKinds.TurnEnd, null, timestamp: endAt);
            await InsertEntryAsync(h, TranscriptKinds.ToolResult, "stale backfill", timestamp: endAt.AddMinutes(-5));

            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Working
                .ShouldBeFalse("the only activity above the end is proven stale by its own timestamp");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task A_real_post_end_activity_keeps_a_mixed_backfill_shape_working()
    {
        var h = await CreateHarnessAsync();
        try
        {
            var endAt = DateTime.UtcNow.AddMinutes(-10);
            await InsertEntryAsync(h, TranscriptKinds.AssistantText, "clean turn output", timestamp: endAt);
            await InsertEntryAsync(h, TranscriptKinds.TurnEnd, null, timestamp: endAt);
            await InsertEntryAsync(h, TranscriptKinds.UserPrompt, "new work", timestamp: endAt.AddMinutes(1));
            await InsertEntryAsync(h, TranscriptKinds.ToolResult, "stale backfill", timestamp: endAt.AddMinutes(-5));

            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Working
                .ShouldBeTrue("a qualifying post-end activity remains evidence of a working session");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // Guard for the timestamp override's direction: genuinely NEW activity after the last end
    // (later timestamp AND later sequence) must still read as working.
    [Test]
    public async Task Activity_newer_than_the_last_turn_end_still_reads_as_working()
    {
        var h = await CreateHarnessAsync();
        try
        {
            var t0 = DateTime.UtcNow.AddMinutes(-10);
            await InsertEntryAsync(h, TranscriptKinds.AssistantText, "turn output", timestamp: t0);
            await InsertEntryAsync(h, TranscriptKinds.TurnEnd, null, timestamp: t0.AddMinutes(1));
            await InsertEntryAsync(h, TranscriptKinds.UserPrompt, "next piece of work", timestamp: t0.AddMinutes(2));

            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Working
                .ShouldBeTrue("a prompt after the last turn end is a new turn");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    // A relaunch of a session whose process died mid-turn writes a SessionRestartBoundary (there
    // is no TurnEnd and never will be) — it must end the phantom turn exactly like an interrupt
    // marker does, or the relaunched agent reads "Working" forever (live miss 2026-08-08).
    [Test]
    public async Task Session_restart_boundary_ends_an_interrupted_turn()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Working
                .ShouldBeTrue("sanity: the seeded transcript reads mid-turn");

            await InsertEntryAsync(
                h, TranscriptKinds.SessionRestartBoundary,
                "Session relaunched; the previous turn had been interrupted mid-flight.",
                timestamp: DateTime.UtcNow);

            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Working
                .ShouldBeFalse("the relaunch proved the interrupted turn's process is gone");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    /// <summary>
    /// CARD-0035 slice 4. Parking is not a status: a parked message is <c>Pending</c> exactly like
    /// one that is about to go out, and every AUTOMATIC path silently excludes it. Until the DTO
    /// carried this flag, CARD-0055 had shipped parking with no way to see it — the queue UI showed
    /// a message that would never move again as an ordinary queued one, and the only surface that
    /// could tell the difference was a log line.
    /// </summary>
    [Test]
    public async Task A_message_that_spent_its_delivery_attempts_serialises_as_parked()
    {
        var h = await CreateHarnessAsync();
        try
        {
            // Three is the default MaxDeliveryAttempts; the DTO must decide against the SETTING, not
            // against a number of its own, or the queue and the attention view could disagree about
            // what parked means.
            await SeedPendingMessageAsync(h.SessionId, "parked body", 1, 3, QueuedMessageOrigin.Channel);
            await SeedPendingMessageAsync(h.SessionId, "fresh body", 2, 0, QueuedMessageOrigin.Ui);

            var dto = await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None);

            var parked = dto.Messages.Single(m => m.Body == "parked body");
            parked.Parked.ShouldBeTrue();
            parked.DeliveryAttempts.ShouldBe(3);
            parked.Origin.ShouldBe("Channel", "the origin is what makes a parked reply read as urgent");
            parked.Status.ShouldBe("Pending", "parking is NOT a status — that is the whole problem");

            var fresh = dto.Messages.Single(m => m.Body == "fresh body");
            fresh.Parked.ShouldBeFalse();
            fresh.DeliveryAttempts.ShouldBe(0);
            fresh.Origin.ShouldBe("Ui");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task Channel_and_scheduled_rows_stay_pending_behind_a_terminal_capacity_recovery()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await SeedTerminalCapacityRecoveryAsync(h.SessionId);

            await h.Queue.EnqueueAsync(
                h.SessionId, "channel body", MessageSendMode.WhenIdle, CancellationToken.None,
                origin: QueuedMessageOrigin.Channel, conversationKey: "telegram:-1001");
            await h.Queue.EnqueueAsync(
                h.SessionId, "scheduled body", MessageSendMode.WhenIdle, CancellationToken.None,
                origin: QueuedMessageOrigin.Scheduled);

            h.Adapter.SentInput.ShouldBeEmpty("Channel/Scheduled must not be typed into a dead session");

            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var rows = await db.SessionQueuedMessages
                .Where(m => m.AgentSessionId == h.SessionId)
                .OrderBy(m => m.Sequence)
                .ToListAsync();
            rows.Count.ShouldBe(2);
            rows.ShouldAllBe(m => m.Status == QueuedMessageStatus.Pending);
            rows.ShouldAllBe(m => m.NoteHeader == "Held");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task Supervision_rows_still_deliver_behind_a_terminal_capacity_recovery()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await SeedTerminalCapacityRecoveryAsync(h.SessionId);

            await h.Queue.EnqueueAsync(
                h.SessionId, "please resume", MessageSendMode.WhenIdle, CancellationToken.None,
                origin: QueuedMessageOrigin.Supervision);

            h.Adapter.SentInput.ShouldContain("please resume");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task a_held_row_is_skipped_until_the_hold_lapses()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            await h.Queue.EnqueueAsync(
                h.SessionId, "held body", MessageSendMode.WhenIdle, CancellationToken.None,
                holdUntil: DateTime.UtcNow.AddHours(1),
                deliverIfIdle: false);

            await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
            h.Adapter.SentInput.ShouldBeEmpty("a HoldUntil in the future is not in the flush head run");

            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
            {
                var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
                row.HoldUntil = DateTime.UtcNow.AddMinutes(-1);
                await db.SaveChangesAsync();
            }

            await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
            h.Adapter.SentInput.ShouldContain("held body");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    [Test]
    public async Task SendNow_delivers_a_held_row()
    {
        var h = await CreateHarnessAsync();
        try
        {
            await MarkWorkingAsync(h);
            var dto = await h.Queue.EnqueueAsync(
                h.SessionId, "send me now", MessageSendMode.WhenIdle, CancellationToken.None,
                holdUntil: DateTime.UtcNow.AddHours(1),
                deliverIfIdle: false);
            var id = dto.Messages.ShouldHaveSingleItem().Id;

            await h.Queue.SendNowAsync(h.SessionId, id, CancellationToken.None);

            h.Adapter.SentInput.ShouldContain("send me now");
        }
        finally
        {
            await h.DisposeAsync();
        }
    }

    private static async Task SeedTerminalCapacityRecoveryAsync(Guid sessionId)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var now = DateTime.UtcNow;
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Sequence = 1,
            Kind = TranscriptKinds.UserPrompt,
            Text = "hello",
            CreatedAt = now,
        });
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Sequence = 2,
            Kind = TranscriptKinds.TurnEnd,
            StopReason = TranscriptKinds.StopReasons.Error,
            Text = "usage balance exhausted",
            IsApiError = true,
            ApiErrorClass = "payment_required",
            ApiErrorStatus = 402,
            CreatedAt = now,
        });
        db.ApiErrorRecoveries.Add(new ApiErrorRecovery
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            StubSequence = 2,
            Classification = ApiErrorClassification.Wall,
            ApiErrorClass = "payment_required",
            ApiErrorStatus = 402,
            DetectedAt = now,
            ResolvedAt = now,
            ResolvedReason = ApiErrorRecoveryReasons.WallModelPaused,
        });
        await db.SaveChangesAsync();
    }

    private static async Task SeedPendingMessageAsync(
        Guid sessionId, string body, long sequence, int attempts, QueuedMessageOrigin origin)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Body = body,
            Status = QueuedMessageStatus.Pending,
            Sequence = sequence,
            Origin = origin,
            DeliveryAttempts = attempts,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static Task InsertEntryAsync(Harness h, string kind, string? text, DateTime? timestamp = null) =>
        InsertEntryForAsync(h.SessionId, kind, text, timestamp);

    private static async Task InsertEntryForAsync(
        Guid sessionId, string kind, string? text, DateTime? timestamp = null)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var baseSeq = (await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence)) ?? 0;
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Sequence = baseSeq + 1,
            Kind = kind,
            Text = text,
            Timestamp = timestamp,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    // CARD-2932: a message from a job names the task and attempt the page shows; the server queues or types it only while
    // this session is that task's current live session.
    [Test]
    [Arguments(MessageSendMode.WhenIdle)]
    [Arguments(MessageSendMode.Now)]
    public async Task CARD2932_a_job_message_goes_to_the_session_that_is_the_tasks_current_live_one(MessageSendMode mode)
    {
        var h = await CreateHarnessAsync();
        var task = await SeedJobTaskAsync(h.SessionId, attempt: 2, AgentTaskStatus.Working, h.SessionId);
        try
        {
            if (mode == MessageSendMode.WhenIdle)
                await MarkWorkingAsync(h);

            var dto = await h.Queue.EnqueueAsync(h.SessionId, "for the job", mode, CancellationToken.None,
                jobTarget: new JobMessageTarget(task, 2));

            if (mode == MessageSendMode.WhenIdle)
                dto.Messages.ShouldHaveSingleItem().Body.ShouldBe("for the job");
            else
                h.Adapter.SentInput.ShouldContain("for the job");
        }
        finally
        {
            await DeleteJobAsync(task, null);
            await h.DisposeAsync();
        }
    }

    // The three ways review round 3 found a page still aiming at the old session: a stale read or an older request
    // (older attempt), a retry that explicitly emptied the session (routing wall) or started a new one (replaced start),
    // and a worker that stopped (settled task, ended session).
    [Test]
    [Arguments("older-attempt", MessageSendMode.WhenIdle)]
    [Arguments("older-attempt", MessageSendMode.Now)]
    [Arguments("emptied-session", MessageSendMode.WhenIdle)]
    [Arguments("emptied-session", MessageSendMode.Now)]
    [Arguments("replaced-session", MessageSendMode.WhenIdle)]
    [Arguments("replaced-session", MessageSendMode.Now)]
    [Arguments("settled-task", MessageSendMode.WhenIdle)]
    [Arguments("settled-task", MessageSendMode.Now)]
    [Arguments("stopped-session", MessageSendMode.WhenIdle)]
    public async Task CARD2932_a_job_message_for_a_session_that_is_no_longer_the_tasks_live_one_is_refused_and_nothing_is_sent(
        string change, MessageSendMode mode)
    {
        var h = await CreateHarnessAsync();
        Guid? replacement = change == "replaced-session" ? await SeedSessionAsync() : null;
        var task = await SeedJobTaskAsync(
            change switch { "emptied-session" => null, "replaced-session" => replacement, _ => h.SessionId },
            attempt: 2, change == "settled-task" ? AgentTaskStatus.Succeeded : AgentTaskStatus.Working, h.SessionId);
        try
        {
            if (mode == MessageSendMode.WhenIdle)
                await MarkWorkingAsync(h);
            if (change == "stopped-session")
            {
                await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
                await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.Status, SessionStatus.Stopped).SetProperty(s => s.EndedAt, DateTime.UtcNow));
            }

            var refused = await Should.ThrowAsync<ConflictException>(() => h.Queue.EnqueueAsync(h.SessionId, "for the old worker",
                mode, CancellationToken.None, jobTarget: new JobMessageTarget(task, change == "older-attempt" ? 1 : 2)));

            refused.Code.ShouldBe("job_worker_changed");
            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Messages.ShouldBeEmpty();
            h.Adapter.SentInput.ShouldBeEmpty();
        }
        finally
        {
            await DeleteJobAsync(task, replacement);
            await h.DisposeAsync();
        }
    }

    // The check and the insert are one transaction with the task row locked: a retry committing while the message waits
    // for the row is seen, and nothing is queued. Without the lock the insert reads the old row and queues at once.
    [Test]
    public async Task CARD2932_a_retry_that_commits_while_the_message_waits_for_the_task_row_is_seen_and_nothing_is_queued()
    {
        var h = await CreateHarnessAsync();
        var task = await SeedJobTaskAsync(h.SessionId, attempt: 1, AgentTaskStatus.Working, h.SessionId);
        try
        {
            await MarkWorkingAsync(h);
            await using var retry = new Npgsql.NpgsqlConnection(TestDbFixture.ConnectionString);
            await retry.OpenAsync();
            await using var tx = await retry.BeginTransactionAsync();
            await using (var hold = new Npgsql.NpgsqlCommand("""SELECT 1 FROM "AgentTasks" WHERE "Id" = @id FOR UPDATE""", retry, tx))
            {
                hold.Parameters.AddWithValue("id", task);
                await hold.ExecuteNonQueryAsync();
            }

            var send = h.Queue.EnqueueAsync(h.SessionId, "sent during the retry", MessageSendMode.WhenIdle, CancellationToken.None,
                jobTarget: new JobMessageTarget(task, 1));
            await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(1)));
            send.IsCompleted.ShouldBeFalse("the insert waits for the task row the retry holds");
            await using (var clear = new Npgsql.NpgsqlCommand(
                """UPDATE "AgentTasks" SET "AgentSessionId" = NULL, "Attempt" = 2 WHERE "Id" = @id""", retry, tx))
            {
                clear.Parameters.AddWithValue("id", task);
                await clear.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();

            (await Should.ThrowAsync<ConflictException>(() => send)).Code.ShouldBe("job_worker_changed");
            (await h.Queue.GetQueueAsync(h.SessionId, CancellationToken.None)).Messages.ShouldBeEmpty();
        }
        finally
        {
            await DeleteJobAsync(task, null);
            await h.DisposeAsync();
        }
    }

    private static async Task<Guid> SeedJobTaskAsync(Guid? session, int attempt, AgentTaskStatus status, Guid parent)
    {
        var id = Guid.NewGuid();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Plan, Title = "job", Goal = "g",
            WorkingDirectory = Path.GetTempPath(), Status = status, ReplyTo = AgentTaskReplyTo.Session, AgentSessionId = session,
            ParentSessionId = parent, Attempt = attempt, CreatedAt = DateTime.UtcNow,
            CompletedAt = status == AgentTaskStatus.Succeeded ? DateTime.UtcNow : null,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<Guid> SeedSessionAsync()
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        db.AgentSessions.Add(new AgentSession
        {
            Id = id, DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
            Cwd = Path.GetTempPath(), Cols = 120, Rows = 30, CreatedAt = now, StartedAt = now, LastSeenAt = now,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task DeleteJobAsync(Guid task, Guid? session)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        await db.AgentTasks.Where(t => t.Id == task).ExecuteDeleteAsync();
        if (session is { } extra)
            await db.AgentSessions.Where(s => s.Id == extra).ExecuteDeleteAsync();
    }

    // Insert an assistant-text transcript entry with no following turn-end so the session reads as "working".
    private static async Task MarkWorkingAsync(Harness h)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(),
            AgentSessionId = h.SessionId,
            Sequence = 1,
            Kind = TranscriptKinds.AssistantText,
            Text = "working on it",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Harness> CreateHarnessAsync()
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }));
        var eventBus = new MockEventBus();
        services.AddSingleton(eventBus);
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<TimeProvider>(QueueTestClock.SkippingDelays());
        services.AddSingleton<IOptions<AgentSessionSettings>>(Options.Create(new AgentSessionSettings()));
        services.AddSingleton<IOptions<SupervisionSettings>>(Options.Create(new SupervisionSettings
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
        }));
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddLogging();
        var provider = services.BuildServiceProvider();

        var sessionId = Guid.NewGuid();
        var cwd = Path.Combine(Path.GetTempPath(), $"antiphon-queue-tests-{sessionId:N}");
        await using (var setup = provider.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTime.UtcNow;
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
        }

        var runtime = provider.GetRequiredService<AgentSessionRuntime>();
        var adapter = new FakeAgentProtocolAdapter();
        await adapter.EnableClaudeDialogObservationAsync(TestDbFixture.ConnectionString, sessionId);
        // CARD-0055: a submitted prompt becomes a UserPrompt transcript record, which is what a
        // delivery is now confirmed against. The trailing TurnEnd keeps the fake's post-delivery
        // state idle, exactly as it was before this modelling was added.
        adapter.OnSubmitted = async submitted =>
        {
            await InsertEntryForAsync(sessionId, TranscriptKinds.UserPrompt, submitted);
            await InsertEntryForAsync(sessionId, TranscriptKinds.TurnEnd, null);
        };
        runtime.Register(sessionId, adapter);

        return new Harness(
            provider,
            sessionId,
            adapter,
            eventBus,
            provider.GetRequiredService<SessionMessageQueueService>());
    }

    private sealed record Harness(
        ServiceProvider Provider,
        Guid SessionId,
        FakeAgentProtocolAdapter Adapter,
        MockEventBus EventBus,
        SessionMessageQueueService Queue) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
            {
                await db.AgentSessions.Where(s => s.Id == SessionId).ExecuteDeleteAsync();
            }
            var clock = (SkippingTimeProvider)Provider.GetRequiredService<TimeProvider>();
            await Provider.DisposeAsync();
            clock.ThrowIfMisused();
        }
    }
}