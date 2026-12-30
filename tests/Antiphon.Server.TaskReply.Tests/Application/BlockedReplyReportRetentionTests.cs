using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1472. A Reply to a task that is Blocked only by a runner sync refusal reopens it as a
/// new model turn. The retained substantive report must survive that turn: a token-only
/// completion never replaces <c>Result</c>, the handoff or the deliverable, the reopened wire
/// restates the complete-report contract, and a complete replacement report still settles once.
/// The fixture is the measured shape: a runner Code task whose complete marked report was
/// settled through the real reply service while the desktop repository lease was busy.
/// </summary>
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class BlockedReplyReportRetentionTests
{
    private const string RetainedBody =
        "Implemented CARD-1472 in the runner mirror and pushed; checkpoint rows green; details in the plan.";

    [Test]
    [Timeout(240_000)]
    public async Task Bare_done_after_blocked_reply_preserves_retained_report()
    {
        await using var world = await BlockedBySyncAsync();
        var retained = world.Task;

        await ReplyAsync(world, "Accepted. The report is final. Stop now and do not take another turn.");
        world.Task.Status.ShouldBe(AgentTaskStatus.Working, "a Reply reopens the sync-blocked task");
        world.Task.RepliedAtSequence.ShouldNotBeNull();
        var wire = await ReplyWireAsync(world);

        // The lease is free now, so a complete report would settle. The child sends only the token.
        await world.SettleAsync(
            DelegationReportFormatter.ReportToken(world.TaskId, "done"), prompt: wire.Body, closingVerdict: false);

        var after = world.Task;
        after.Status.ShouldNotBe(AgentTaskStatus.Succeeded, Why(after) + " a bare token is not a new successful report");
        after.Result.ShouldBe(retained.Result, "the retained report body stands");
        after.NextStage.ShouldBe(retained.NextStage, "the retained handoff kind stands");
        after.NextHandoff.ShouldBe(retained.NextHandoff, "the retained handoff sentence stands");
        after.DeliverablePath.ShouldBe(retained.DeliverablePath, "the retained artifact pointer stands");
        after.DeliverableRef.ShouldBe(retained.DeliverableRef);
        after.ResultFilePath.ShouldBe(retained.ResultFilePath);
        after.Status.ShouldBe(AgentTaskStatus.Working, Why(after) + " the task keeps awaiting the complete report");
        after.ReportNudgedAt.ShouldNotBeNull("the one bounded ask for the complete report is recorded");

        var events = await world.EventsAsync();
        events.Count(e => e.Type == AgentTaskEventType.Completed).ShouldBe(0, "no Succeeded publication");
        events.ShouldContain(
            e => e.Type == AgentTaskEventType.Warning && e.Detail.Contains("retained report", StringComparison.Ordinal),
            "the later turn is recorded as adding nothing");
    }

    [Test]
    [Timeout(240_000)]
    public async Task Closing_lines_only_after_blocked_reply_preserve_retained_report()
    {
        await using var world = await BlockedBySyncAsync();
        var retained = world.Task;
        await ReplyAsync(world, "Accepted. Stop.");
        var wire = await ReplyWireAsync(world);
        var pushedSha = await world.Git.RunAsync(world.Git.Runner, "rev-parse", "HEAD");
        var closingLines = DelegationReportFormatter.FindingToken(world.TaskId, "clean")
            + $"\n[antiphon-progress:{world.TaskId:D} commit={pushedSha}]\n"
            + DelegationReportFormatter.ReportToken(world.TaskId, "done");

        await world.SettleAsync(closingLines, prompt: wire.Body, closingVerdict: false);

        var after = world.Task;
        after.Status.ShouldBe(AgentTaskStatus.Working, Why(after) + " closing markers add no report body");
        after.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
        AssertRetained(after, retained);
        var ask = after.ReportNudgeMessageId.ShouldNotBeNull("one complete-report ask is recorded");
        await using (var db = world.CreateContext())
        {
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == ask);
            row.Status.ShouldBe(QueuedMessageStatus.Pending);
            row.Body.ShouldContain("only the closing report line", Case.Sensitive);
        }
        var events = await world.EventsAsync();
        events.Count(IsRetainedReportAsk).ShouldBe(1, "exactly one token-only ask");
        events.Count(e => e.Type == AgentTaskEventType.Completed).ShouldBe(0, "no Succeeded publication");
    }

    [Test]
    [Timeout(240_000)]
    public async Task Closing_lines_only_rejects_own_marker_between_prose_lines()
    {
        await using var world = await BlockedBySyncAsync();
        var replacement = "Replacement report: implemented and pushed.\n"
            + DelegationReportFormatter.FindingToken(world.TaskId, "clean")
            + "\nThe new report still contains substantive work after the marker.";

        await AssertReplacementSettlesOnceAsync(world, replacement);
    }

    [Test]
    [Timeout(240_000)]
    public async Task Closing_lines_only_rejects_first_line_marker_followed_by_prose()
    {
        await using var world = await BlockedBySyncAsync();
        var pushedSha = await world.Git.RunAsync(world.Git.Runner, "rev-parse", "HEAD");
        var replacement = $"[antiphon-progress:{world.TaskId:D} commit={pushedSha}]\n"
            + "Replacement report: implemented and pushed; the first marker must not hide this work.";

        await AssertReplacementSettlesOnceAsync(world, replacement);
    }

    [Test]
    [Timeout(240_000)]
    public async Task Closing_lines_only_rejects_foreign_marker_without_prose()
    {
        await using var world = await BlockedBySyncAsync();
        var replacement = DelegationReportFormatter.FindingToken(Guid.NewGuid(), "clean");

        await AssertReplacementSettlesOnceAsync(world, replacement);
    }

    private static async Task AssertReplacementSettlesOnceAsync(RunnerSettlementWorld world, string replacement)
    {
        var retained = world.Task;
        await ReplyAsync(world, "Accepted. Resend the complete report.");
        var wire = await ReplyWireAsync(world);
        var eventsBefore = await world.EventsAsync();

        // Preserve the exact body shape: adding a handoff would give the foreign-marker case prose.
        await world.SettleAsync(replacement + "\n" + DelegationReportFormatter.ReportToken(world.TaskId, "done"),
            prompt: wire.Body, closingVerdict: false);

        var settled = world.Task;
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(settled) + " this body is not closing-only");
        settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
        settled.Result.ShouldBe(replacement, "the entire new body replaces the retained report");
        settled.Result.ShouldNotBe(retained.Result);
        settled.NextStage.ShouldBeNull("the replacement has no handoff; the retained sync handoff is gone");
        settled.NextHandoff.ShouldBeNull();
        settled.ReportNudgeMessageId.ShouldBeNull("normal settlement needs no complete-report ask");
        var events = await world.EventsAsync();
        events.Count(IsRetainedReportAsk).ShouldBe(eventsBefore.Count(IsRetainedReportAsk));
        // Merge-back bookkeeping can emit a separate Completed event; count the report settlement itself.
        events.Count(IsReportSettlement).ShouldBe(
            eventsBefore.Count(IsReportSettlement) + 1, "exactly one report settlement is published");

        var token = settled.ConcurrencyToken;
        await world.Services.GetRequiredService<AgentTaskReplyService>()
            .OnTurnEndAsync(world.SessionId, CancellationToken.None);
        await world.ReloadAsync();
        world.Task.ConcurrencyToken.ShouldBe(token, "observing the same boundary again changes nothing");
        (await world.EventsAsync()).Count.ShouldBe(events.Count, "no duplicate completion or ask");
    }

    [Test]
    [Timeout(240_000)]
    public async Task Bare_blocked_after_blocked_reply_blocks_with_retained_report()
    {
        await using var world = await BlockedBySyncAsync();
        var retained = world.Task;
        await ReplyAsync(world, "Accepted. Stop.");
        var wire = await ReplyWireAsync(world);

        await world.SettleAsync(
            DelegationReportFormatter.ReportToken(world.TaskId, "blocked"), prompt: wire.Body, closingVerdict: false);

        var after = world.Task;
        after.Status.ShouldBe(AgentTaskStatus.Blocked, Why(after));
        after.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
        AssertRetained(after, retained);
        (await world.EventsAsync()).Count(e => e.Type == AgentTaskEventType.Blocked).ShouldBe(2,
            "the sync block and the bare blocked verdict");
    }

    [Test]
    [Timeout(240_000)]
    public async Task Bare_failed_after_blocked_reply_fails_with_retained_report()
    {
        await using var world = await BlockedBySyncAsync();
        var retained = world.Task;
        await ReplyAsync(world, "Accepted. Stop.");
        var wire = await ReplyWireAsync(world);

        await world.SettleAsync(
            DelegationReportFormatter.ReportToken(world.TaskId, "failed"), prompt: wire.Body, closingVerdict: false);

        var after = world.Task;
        after.Status.ShouldBe(AgentTaskStatus.Failed, Why(after));
        after.FailureReason.ShouldBe("Delegate reported failed.");
        after.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
        AssertRetained(after, retained);
    }

    [Test]
    [Timeout(240_000)]
    public async Task Blocked_reply_wire_requires_a_complete_report_and_closing_token()
    {
        await using var world = await BlockedBySyncAsync();
        world.Task.Stage.ShouldBeNull("fixture: the existing reply contract is stage-less");
        const string message = "Accepted. Stopping here.";

        await ReplyAsync(world, message);

        var wire = await ReplyWireAsync(world);
        wire.Status.ShouldBe(QueuedMessageStatus.Pending);
        var body = wire.Body;
        body.ShouldStartWith(DelegationReportFormatter.TaskMarker(world.TaskId), Case.Sensitive);
        body.ShouldContain(message, Case.Sensitive, "the caller's text still rides the wire");
        var done = DelegationReportFormatter.ReportToken(world.TaskId, "done");
        var blocked = DelegationReportFormatter.ReportToken(world.TaskId, "blocked");
        body.ShouldContain(done, Case.Sensitive, "the exact task-specific done line is restated");
        body.ShouldContain(blocked, Case.Sensitive, "the exact task-specific blocked line is restated");
        body.ShouldContain("complete", Case.Insensitive, "the wire asks for the complete report, not a token");
        body.ShouldContain("report", Case.Insensitive);
        body.ShouldNotContain("[antiphon-finding:", Case.Sensitive);
        body.IndexOf(done, StringComparison.Ordinal).ShouldBeGreaterThan(
            body.IndexOf(message, StringComparison.Ordinal), "the contract follows the caller's text");

        var replied = (await world.EventsAsync()).Single(e => e.Type == AgentTaskEventType.Replied);
        replied.InputBody.ShouldBe(body, "the Replied event stores the typed wire");
    }

    [Test]
    [Timeout(240_000)]
    public async Task Blocked_reply_wire_to_a_stage_task_restates_the_finding_marker()
    {
        await using var world = await BlockedBySyncAsync();
        await using (var db = world.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            task.Stage = OrchestrationStage.Review;
            await db.SaveChangesAsync();
        }
        const string message = "Accepted. Resend the complete report.";

        await ReplyAsync(world, message);

        var wire = await ReplyWireAsync(world);
        wire.Status.ShouldBe(QueuedMessageStatus.Pending);
        var body = wire.Body;
        body.ShouldStartWith(DelegationReportFormatter.TaskMarker(world.TaskId), Case.Sensitive);
        body.ShouldContain(message, Case.Sensitive);
        foreach (var verdict in new[] { "found", "clean" })
        {
            var finding = DelegationReportFormatter.FindingToken(world.TaskId, verdict);
            body.ShouldContain(finding, Case.Sensitive, "a staged Reply restates both finding verdicts");
            var findingIndex = body.IndexOf(finding, StringComparison.Ordinal);
            findingIndex.ShouldBeGreaterThan(body.IndexOf(message, StringComparison.Ordinal),
                "the caller's text stays before the finding contract");
            foreach (var outcome in new[] { "done", "blocked", "failed" })
            {
                var report = DelegationReportFormatter.ReportToken(world.TaskId, outcome);
                body.ShouldContain(report, Case.Sensitive);
                findingIndex.ShouldBeLessThan(body.IndexOf(report, StringComparison.Ordinal),
                    "the finding contract precedes the closing report tokens");
            }
        }
        body.ShouldContain(DelegationReportFormatter.FindingContract(world.TaskId, OrchestrationStage.Review),
            Case.Sensitive, "Reply uses the dispatch finding instructions verbatim");
        var shortTaskId = world.TaskId.ToString("N")[..8];
        var foundMarker = $"[antiphon-finding:{shortTaskId} found]";
        var cleanMarker = $"[antiphon-finding:{shortTaskId} clean]";
        body.ShouldContain(foundMarker, Case.Sensitive, "the queued wire preserves the literal found marker");
        body.ShouldContain(cleanMarker, Case.Sensitive, "the queued wire preserves the literal clean marker");
        body.IndexOf(foundMarker, StringComparison.Ordinal).ShouldBeLessThan(
            body.IndexOf(cleanMarker, StringComparison.Ordinal),
            "the queued finding contract documents found before clean independently of the formatter");
        var replied = (await world.EventsAsync()).Single(e => e.Type == AgentTaskEventType.Replied);
        replied.InputBody.ShouldBe(body, "the Replied event stores the complete queued wire");
    }

    [Test]
    [Timeout(240_000)]
    public async Task Complete_replacement_report_settles_once()
    {
        await using var world = await BlockedBySyncAsync();
        await ReplyAsync(world, "Accepted. Resend the complete report.");
        var wire = await ReplyWireAsync(world);
        const string replacement = "Replacement report: implemented and pushed; nothing changed since the first report.";

        await world.SettleAsync(RunnerSettlementWorld.Report(replacement), prompt: wire.Body);

        var settled = world.Task;
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(settled));
        settled.Result.ShouldNotBeNull().ShouldStartWith(replacement, Case.Sensitive);
        settled.NextStage.ShouldBe(PipelineHandoffKind.Review);
        var token = settled.ConcurrencyToken;
        var events = await world.EventsAsync();
        events.Count(e => e.Type == AgentTaskEventType.Completed).ShouldBeGreaterThanOrEqualTo(1);

        // The same boundary observed again settles nothing more.
        await world.Services.GetRequiredService<AgentTaskReplyService>()
            .OnTurnEndAsync(world.SessionId, CancellationToken.None);
        await world.ReloadAsync();
        world.Task.ConcurrencyToken.ShouldBe(token, "a second observation changes nothing");
        (await world.EventsAsync()).Count.ShouldBe(events.Count, "a second observation adds no event");
    }

    [Test]
    [Timeout(240_000)]
    public async Task Wrong_task_token_cannot_settle_the_reopened_task()
    {
        await using var world = await BlockedBySyncAsync();
        var retained = world.Task;
        await ReplyAsync(world, "Accepted. Stop.");
        var wire = await ReplyWireAsync(world);
        var foreign = DelegationReportFormatter.ReportToken(Guid.NewGuid(), "done");

        await world.SettleAsync("Acknowledged.\n" + foreign, prompt: wire.Body, closingVerdict: false);

        var after = world.Task;
        after.Status.ShouldBe(AgentTaskStatus.Working, Why(after) + " another task's token is not this task's verdict");
        after.Result.ShouldBe(retained.Result);
        after.NextStage.ShouldBe(retained.NextStage);
        after.NextHandoff.ShouldBe(retained.NextHandoff);
        after.ReportNudgedAt.ShouldNotBeNull("the unmarked answer gets the one closing-line ask");
        (await world.EventsAsync()).Count(e => e.Type == AgentTaskEventType.Completed).ShouldBe(0);
    }

    [Test]
    [Timeout(240_000)]
    public async Task Genuine_marked_blocked_reply_remains_blocked()
    {
        await using var world = await BlockedBySyncAsync();
        await ReplyAsync(world, "Accepted. Continue.");
        var wire = await ReplyWireAsync(world);
        const string question = "Which base should the follow-up branch use: master or the rc line?";

        await world.SettleAsync(
            question + "\n" + DelegationReportFormatter.ReportToken(world.TaskId, "blocked"),
            prompt: wire.Body, closingVerdict: false);

        var after = world.Task;
        after.Status.ShouldBe(AgentTaskStatus.Blocked, Why(after));
        after.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
        after.Result.ShouldBe(question, "a complete blocked report replaces the retained body");
        (await world.EventsAsync()).Count(e => e.Type == AgentTaskEventType.Blocked).ShouldBe(2,
            "the sync block and the genuine blocked verdict");
    }

    /// <summary>
    /// CARD-1486 S1 (G-4). CARD-1474 retired the never-typed ask when the report settled, so its
    /// row is Canceled with no <c>SentAt</c> while the task still names it. A Reply re-arms the
    /// one ask: a bare <c>done</c> on the reopened turn is asked again instead of waiting forever.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task Reply_after_a_retired_nudge_rearms_the_one_ask()
    {
        await using var world = await BlockedBySyncAsync();
        var retiredAsk = await SeedRetiredNudgeAsync(world);
        var retained = world.Task;
        var warningsBefore = (await world.EventsAsync()).Count(IsRetainedReportAsk);

        await ReplyAsync(world, "Accepted. The report is final. Stop now and do not take another turn.");
        var wire = await ReplyWireAsync(world);
        await world.SettleAsync(
            DelegationReportFormatter.ReportToken(world.TaskId, "done"), prompt: wire.Body, closingVerdict: false);

        var after = world.Task;
        after.Status.ShouldBe(AgentTaskStatus.Working, Why(after) + " the reopened turn is asked, not settled");
        var newAsk = after.ReportNudgeMessageId.ShouldNotBeNull("the reopened turn records its own ask");
        newAsk.ShouldNotBe(retiredAsk, "the retired, never-typed ask cannot be the reopened turn's ask");
        (await world.EventsAsync()).Count(IsRetainedReportAsk).ShouldBe(warningsBefore + 1,
            "one new token-only ask is recorded");
        await using (var db = world.CreateContext())
        {
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == newAsk);
            row.Status.ShouldBe(QueuedMessageStatus.Pending, "the new ask is queued for the live session");
            row.Body.ShouldContain("only the closing report line", Case.Sensitive);
        }
        AssertRetained(after, retained);
    }

    [Test]
    [Timeout(240_000)]
    public async Task Second_bare_done_after_a_typed_ask_blocks_with_retained_report()
    {
        await using var world = await BlockedBySyncAsync();
        var retained = world.Task;
        await ReplyAsync(world, "Accepted. Stop.");
        var wire = await ReplyWireAsync(world);
        var done = DelegationReportFormatter.ReportToken(world.TaskId, "done");

        await world.SettleAsync(done, prompt: wire.Body, closingVerdict: false);
        world.Task.Status.ShouldBe(AgentTaskStatus.Working, "fixture: the first bare done is asked once");
        var ask = world.Task.ReportNudgeMessageId.ShouldNotBeNull("fixture: the ask is recorded");
        string askBody;
        await using (var db = world.CreateContext())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == ask);
            row.Status = QueuedMessageStatus.Sent;
            row.SentAt = DateTime.UtcNow.AddSeconds(-1);
            askBody = row.Body;
            await db.SaveChangesAsync();
        }
        var asksBefore = (await world.EventsAsync()).Count(IsRetainedReportAsk);

        await world.SettleAsync(done, prompt: askBody, closingVerdict: false);

        var after = world.Task;
        after.Status.ShouldBe(AgentTaskStatus.Blocked, Why(after) + " a second bare done after a typed ask Blocks");
        after.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
        after.ReportNudgeMessageId.ShouldBe(ask, "no second ask is recorded");
        AssertRetained(after, retained);
        var events = await world.EventsAsync();
        events.Count(IsRetainedReportAsk).ShouldBe(asksBefore, "no second ask goes out");
        events.Count(e => e.Type == AgentTaskEventType.Completed).ShouldBe(0, "no Succeeded publication");
    }

    /// <summary>
    /// CARD-1486 S1 guards (Review dfd45dcb). A recorded ask that can still be typed (Pending) or
    /// was typed (Sent) keeps the one-ask bound across a Reply: the task keeps naming it, and a bare
    /// <c>done</c> on the reopened turn sends no second ask.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task Reply_with_a_pending_ask_keeps_the_recorded_ask()
    {
        await using var world = await BlockedBySyncAsync();
        var pendingAsk = await SeedRecordedNudgeAsync(world, QueuedMessageStatus.Pending, sentAt: null);
        var asksBefore = (await world.EventsAsync()).Count(IsRetainedReportAsk);

        await ReplyAsync(world, "Accepted. Stop.");
        world.Task.ReportNudgeMessageId.ShouldBe(pendingAsk, "a Pending ask can still be typed, so the Reply keeps it");
        world.Task.ReportNudgedAt.ShouldNotBeNull();
        var wire = await ReplyWireAsync(world);
        await world.SettleAsync(
            DelegationReportFormatter.ReportToken(world.TaskId, "done"), prompt: wire.Body, closingVerdict: false);

        var after = world.Task;
        after.ReportNudgeMessageId.ShouldBe(pendingAsk, Why(after) + " no second ask is recorded");
        (await world.EventsAsync()).Count(IsRetainedReportAsk).ShouldBe(asksBefore, "no second ask goes out");
    }

    [Test]
    [Timeout(240_000)]
    public async Task Reply_with_a_sent_ask_keeps_the_recorded_ask()
    {
        await using var world = await BlockedBySyncAsync();
        var sentAsk = await SeedRecordedNudgeAsync(
            world, QueuedMessageStatus.Sent, sentAt: DateTime.UtcNow.AddMinutes(-1));
        var asksBefore = (await world.EventsAsync()).Count(IsRetainedReportAsk);

        await ReplyAsync(world, "Accepted. Stop.");
        world.Task.ReportNudgeMessageId.ShouldBe(sentAsk, "a typed ask is the task's one ask, so the Reply keeps it");
        world.Task.ReportNudgedAt.ShouldNotBeNull();
        var wire = await ReplyWireAsync(world);
        await world.SettleAsync(
            DelegationReportFormatter.ReportToken(world.TaskId, "done"), prompt: wire.Body, closingVerdict: false);

        var after = world.Task;
        after.ReportNudgeMessageId.ShouldBe(sentAsk, Why(after) + " no second ask is recorded");
        (await world.EventsAsync()).Count(IsRetainedReportAsk).ShouldBe(asksBefore, "no second ask goes out");
    }

    /// <summary>
    /// CARD-1486 S2 (D-3). The reopened turn answers with an unmarked acknowledgement, is asked
    /// once, and answers the typed ask unmarked again. The retained marked report stands: the task
    /// Blocks with every retained field, and the settlement record names the unmarked turn.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task Unmarked_ack_after_the_ask_blocks_with_retained_report()
    {
        await using var world = await BlockedBySyncAsync();
        var retained = world.Task;
        retained.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked, "fixture: the retained report was marked");
        await ReplyAsync(world, "Accepted. The report is final. Stop now and do not take another turn.");
        var wire = await ReplyWireAsync(world);

        await world.SettleAsync("Acknowledged. Stopping.", prompt: wire.Body, closingVerdict: false);
        world.Task.Status.ShouldBe(AgentTaskStatus.Working, "fixture: the unmarked acknowledgement is asked once");
        var ask = world.Task.ReportNudgeMessageId.ShouldNotBeNull("fixture: the ask is recorded");
        string askBody;
        await using (var db = world.CreateContext())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == ask);
            row.Status = QueuedMessageStatus.Sent;
            row.SentAt = DateTime.UtcNow.AddSeconds(-1);
            askBody = row.Body;
            await db.SaveChangesAsync();
        }

        await world.SettleAsync("Acknowledged, nothing changed.", prompt: askBody, closingVerdict: false);

        var after = world.Task;
        after.Status.ShouldBe(AgentTaskStatus.Blocked, Why(after) + " an unmarked acknowledgement is not a new report");
        after.ReportEvidence.ShouldBe(retained.ReportEvidence, "the retained evidence class stands");
        AssertRetained(after, retained);
        after.ReportNudgeMessageId.ShouldBe(ask, "no second ask is recorded");
        long boundary;
        await using (var db = world.CreateContext())
        {
            boundary = await db.TranscriptEntries.AsNoTracking()
                .Where(e => e.AgentSessionId == world.SessionId)
                .MaxAsync(e => e.Sequence);
        }
        var events = await world.EventsAsync();
        events.Count(e => e.Type == AgentTaskEventType.Completed).ShouldBe(0, "no Succeeded publication");
        var blocked = events.Where(e => e.Type == AgentTaskEventType.Blocked).OrderBy(e => e.At).Last();
        blocked.Detail.ShouldContain($"#{boundary}", Case.Sensitive, "the record names the unmarked turn");
        blocked.Detail.ShouldContain("unmarked", Case.Sensitive);
        blocked.Detail.ShouldContain("retained report", Case.Sensitive, "the record says the retained report stands");
    }

    /// <summary>
    /// CARD-1503. The reopened turn ends unmarked with a question. The question arm still Blocks
    /// and records the question, but it cannot replace the retained marked report: every retained
    /// field stands and the caller reads the retained-report line beside the question.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task Unmarked_question_after_reply_blocks_with_retained_report()
    {
        await using var world = await BlockedBySyncAsync();
        var retained = world.Task;
        retained.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked, "fixture: the retained report was marked");
        await ReplyAsync(world, "Accepted. The report is final. Stop now and do not take another turn.");
        var wire = await ReplyWireAsync(world);
        const string question = "Nothing changed. Should I also port the fix to the rc branch?";

        await world.SettleAsync(question, prompt: wire.Body, closingVerdict: false);

        var after = world.Task;
        after.Status.ShouldBe(AgentTaskStatus.Blocked, Why(after) + " the question still Blocks");
        after.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked, "the retained evidence class stands");
        after.Result.ShouldBe(retained.Result, "the retained report body stands, byte-equal");
        AssertRetained(after, retained);
        after.ReportNudgeMessageId.ShouldBeNull("a question is not asked for a closing line");
        var events = await world.EventsAsync();
        events.Count(e => e.Type == AgentTaskEventType.Completed).ShouldBe(0, "no Succeeded publication");
        var blocked = events.Where(e => e.Type == AgentTaskEventType.Blocked).OrderBy(e => e.At).Last();
        blocked.Detail.ShouldBe(BlockedQuestion.AskedPrefix + question, "the Block records the question");
        var warning = events.Single(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains("ended unmarked with a question", StringComparison.Ordinal));
        warning.Detail.ShouldContain("the retained report (marked", Case.Sensitive, "the record says the retained report stands");
        warning.Detail.ShouldContain(question, Case.Sensitive, "the record names the question");
    }

    /// <summary>
    /// CARD-1503 (review D-1). The question Blocks with the retained report, which the caller
    /// already holds; the caller must still hear the question, in exactly ONE note. Replaying the
    /// same settlement adds none (CARD-0320 stands), and a later genuine marked report still notifies.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task Question_after_reply_notifies_the_caller_once()
    {
        await using var world = await BlockedBySyncAsync();
        await ReplyAsync(world, "Accepted. The report is final. Stop now and do not take another turn.");
        var wire = await ReplyWireAsync(world);
        const string question = "Nothing changed. Should I also port the fix to the rc branch?";
        List<Guid> before;
        await using (var db = world.CreateContext())
            before = await CallerNoteIdsAsync(db, world);
        var notesBefore = before.Count;

        await world.SettleAsync(question, prompt: wire.Body, closingVerdict: false);

        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world.Task));
        SessionQueuedMessage note;
        await using (var db = world.CreateContext())
        {
            (await CallerNotesAsync(db, world)).ShouldBe(notesBefore + 1, "the caller is told the delegate asked a question");
            note = await NewCallerNoteAsync(db, world, before);
        }
        note.Body.ShouldContain($"asks: {question}", Case.Sensitive, "the note names the question");

        // Replay: the same boundary observed again, and the same note offered to the queue again.
        await world.Services.GetRequiredService<AgentTaskReplyService>()
            .OnTurnEndAsync(world.SessionId, CancellationToken.None);
        await world.Services.GetRequiredService<SessionMessageQueueService>().EnqueueAsync(
            world.CallerSessionId, note.Body, MessageSendMode.WhenIdle, CancellationToken.None,
            QueuedMessageOrigin.Delegation, note.ConversationKey, world.TaskId, note.ContentDigest, note.NoteHeader,
            deliverIfIdle: false);
        await using (var db = world.CreateContext())
            (await CallerNotesAsync(db, world)).ShouldBe(notesBefore + 1, "a replay of the same settlement adds no note");

        // A later genuine marked report is a new completion and still reaches the caller.
        await ReplyAsync(world, "No rc port. Send the complete report.");
        var second = await ReplyWireAsync(world);
        const string replacement = "Replacement report: no rc port; the master change is complete and pushed.";
        await world.SettleAsync(replacement + "\n" + DelegationReportFormatter.ReportToken(world.TaskId, "done"),
            prompt: second.Body, closingVerdict: false);
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world.Task));
        await using (var db = world.CreateContext())
        {
            (await CallerNotesAsync(db, world)).ShouldBe(notesBefore + 2, "the genuine completion notifies");
            (await NewCallerNoteAsync(db, world, [.. before, note.Id])).Body.ShouldContain(replacement, Case.Sensitive);
        }
    }

    /// <summary>
    /// Review 16611b04 blocker 3. The question note's identity is the retained report plus its own
    /// Blocked settlement event. The recipient's complete submitted prompt of that note is the
    /// receipt for that settlement, through retention, and a later settlement with byte-identical
    /// text owes its own receipt until its own note or an authenticated read reaches the caller.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task Question_note_receipt_binds_to_its_producer_settlement()
    {
        await using var world = await BlockedBySyncAsync();
        await ReplyAsync(world, "Accepted. The report is final. Stop now and do not take another turn.");
        var wire = await ReplyWireAsync(world);
        const string question = "Nothing changed. Should I also port the fix to the rc branch?";
        List<Guid> before;
        await using (var db = world.CreateContext())
            before = await CallerNoteIdsAsync(db, world);
        await world.SettleAsync(question, prompt: wire.Body, closingVerdict: false);
        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world.Task));
        var firstSettlement = world.Task.CompletedAt.ShouldNotBeNull();
        SessionQueuedMessage first;
        await using (var db = world.CreateContext())
            first = await NewCallerNoteAsync(db, world, before);
        first.ContentDigest.ShouldNotBe(DelegationNoteDigest.Compute(world.Task.Result),
            "fixture: the producer binds the question note to its settlement");
        (await OwedAsync(world)).ShouldBeTrue("fixture: the caller has not received the question");

        var firstReceipt = await ReceiveAndPruneAsync(world, first);
        firstReceipt.CreatedAt.ShouldBe(firstSettlement);
        firstReceipt.ParentSessionId.ShouldBe(world.CallerSessionId);
        (await OwedAsync(world)).ShouldBeFalse("the receipt outlives its pruned queue row");

        // The same question again after another Reply: identical text, a new settlement.
        await ReplyAsync(world, "Wait for the operator's rc decision, then send the complete report.");
        var again = await ReplyWireAsync(world);
        await using (var db = world.CreateContext())
            before = await CallerNoteIdsAsync(db, world);
        await world.SettleAsync(question, prompt: again.Body, closingVerdict: false);
        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world.Task));
        world.Task.CompletedAt.ShouldNotBe(firstSettlement, "fixture: a later settlement");
        SessionQueuedMessage second;
        await using (var db = world.CreateContext())
            second = await NewCallerNoteAsync(db, world, before);
        second.ContentDigest.ShouldNotBe(first.ContentDigest, "fixture: the later note has its own settlement identity");
        (await OwedAsync(world)).ShouldBeTrue("the earlier receipt cannot close the later settlement");
        await using (var db = world.CreateContext())
            await CompletionNoteStamp.RecordReceiptsAsync(db, [first], CancellationToken.None);
        (await OwedAsync(world)).ShouldBeTrue("the earlier note's prompt cannot acknowledge the later settlement");

        var secondReceipt = await ReceiveAndPruneAsync(world, second);
        secondReceipt.SourceEventId.ShouldNotBe(firstReceipt.SourceEventId);
        secondReceipt.CreatedAt.ShouldBe(world.Task.CompletedAt.ShouldNotBeNull());
        (await OwedAsync(world)).ShouldBeFalse("the later note's own prompt closes the later settlement");

        // The recipient's authenticated read of the same settlement keeps that receipt.
        await using (var scope = world.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>()
                .GetAsync(world.TaskId, CancellationToken.None, world.CallerSessionId);
        await world.ReloadAsync();
        world.Task.ReceivedReportCompletedAt.ShouldBe(world.Task.CompletedAt);
        world.Task.ReceivedReportSessionId.ShouldBe(world.CallerSessionId);
        (await OwedAsync(world)).ShouldBeFalse();
    }

    private static async Task<bool> OwedAsync(RunnerSettlementWorld world)
    {
        await using var db = world.CreateContext();
        return await CallerWakeStore.OwedReports(db, DateTime.UtcNow.AddDays(30), world.CallerSessionId)
            .AnyAsync(t => t.Id == world.TaskId);
    }

    /// <summary>The caller's transcript records the complete note, then queue retention prunes its row.</summary>
    private static async Task<AgentTaskLandNotification> ReceiveAndPruneAsync(RunnerSettlementWorld world, SessionQueuedMessage note)
    {
        var connection = world.Schema.ConnectionString;
        await TaskCompletionRestartTests.ScanAsync(connection, world.CallerSessionId);
        await TaskCompletionRestartTests.ScanAsync(connection);
        await using var db = world.CreateContext();
        var receipt = await db.AgentTaskLandNotifications.SingleAsync(n => n.Id == note.SourceLandNotificationId);
        receipt.State.ShouldBe(LandNotificationState.Confirmed);
        var prompt = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == world.CallerSessionId
            && t.Sequence == receipt.ConfirmingPromptSequence && t.Kind == TranscriptKinds.UserPrompt);
        var delivery = TaskCompletionNotification.TryReadDelivery(receipt.CompletionDeliveryJson).ShouldNotBeNull();
        delivery.MemberQueueIds.ShouldContain(note.Id);
        delivery.LogicalNote.ShouldBe(note.Body);
        prompt.Text.ShouldBe(delivery.WireText);
        var submitted = delivery.SpillPath is { } path ? await File.ReadAllTextAsync(path) : delivery.WireText;
        submitted.ShouldContain(note.Body, Case.Sensitive);
        await db.SessionQueuedMessages.Where(m => m.Id == note.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(m => m.ChannelReplyDiscoveryClosedAt, note.CreatedAt));
        var clock = new FakeTimeProvider(new DateTimeOffset(note.CreatedAt.AddDays(3), TimeSpan.Zero));
        var audit = Options.Create(new AuditSettings());
        var retention = new DataRetentionService(new DataRetentionStore(db, new EfUnitOfWork(db)), new EfUnitOfWork(db),
            Options.Create(new RetentionSettings { QueuedMessageRetentionDays = 1 }),
            audit, clock, NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), audit));
        await retention.PruneQueuedMessagesAsync(CancellationToken.None);
        (await db.SessionQueuedMessages.CountAsync(m => m.Id == note.Id)).ShouldBe(0, "retention pruned the delivered note");
        return receipt;
    }

    /// <summary>
    /// CARD-1503 (review D-2, A-1, A-3). The attention row, the Blocked drawer and the note's
    /// <c>asks:</c> line show the question of the latest Block, capped at 240 characters and flattened,
    /// never the retained report; the reason says a question followed the Reply.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task Question_after_reply_is_the_question_on_every_surface()
    {
        await using var world = await BlockedBySyncAsync();
        await ReplyAsync(world, "Accepted. The report is final. Stop now and do not take another turn.");
        var wire = await ReplyWireAsync(world);
        var paragraph = "I compared both release lines and the fix applies cleanly to each of them.\n"
            + "Should I also port the fix to rc/2026-11-01, " + string.Join(", ", Enumerable.Range(1, 30).Select(i => $"step {i}"))
            + ", or stop at master?";
        var turn = "Nothing changed in the master work since the report.\n\n" + paragraph;
        var flattened = paragraph.Replace("\n", " ", StringComparison.Ordinal);
        flattened.Length.ShouldBeGreaterThan(240, "fixture: the question is longer than the cap");
        var asks = flattened[..240];
        List<Guid> before;
        await using (var db = world.CreateContext())
            before = await CallerNoteIdsAsync(db, world);

        await world.SettleAsync(turn, prompt: wire.Body, closingVerdict: false);

        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world.Task));
        world.Task.Result.ShouldNotBeNull().ShouldStartWith(RetainedBody, Case.Sensitive, "fixture: the retained report stands");

        await using (var db = world.CreateContext())
        {
            var attention = await new AttentionService(new AttentionStore(db), new AttentionServiceFixture.FakeRunnerClient(),
                Options.Create(new SupervisionSettings()), Options.Create(new DelegationSettings()),
                TimeProvider.System, NullLogger<AttentionService>.Instance)
                .GetAsync(CancellationToken.None, includeProgressProbe: false);
            var row = attention.Items.Single(i => i.TaskId == world.TaskId && i.Kind == AttentionKind.BlockedQuestion);
            row.Evidence.ShouldBe(asks, "the attention row is the question");

            var note = await NewCallerNoteAsync(db, world, before);
            note.Body.ShouldContain($"asks: {asks}\n", Case.Sensitive, "the note's asks line is the question");
            note.Body.ShouldContain($"reason: {QuestionAfterReplyReason} — ", Case.Sensitive);
            note.Body.ShouldNotContain("ended with the blocked token", Case.Sensitive);
            note.Body.ShouldNotContain(paragraph, Case.Sensitive, "the caller warning carries the capped question");
        }

        await using (var scope = world.Services.CreateAsyncScope())
        {
            var detail = await scope.ServiceProvider.GetRequiredService<AgentTaskService>()
                .GetAsync(world.TaskId, CancellationToken.None);
            var blocked = detail.Blocked.ShouldNotBeNull();
            blocked.Question.ShouldBe(asks, "the drawer's current question");
            blocked.Context.ShouldNotBeNull().ShouldNotContain(RetainedBody, Case.Sensitive);
            blocked.Reason.ShouldBe(QuestionAfterReplyReason);
        }

        var warning = (await world.EventsAsync()).Single(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains("ended unmarked with a question", StringComparison.Ordinal));
        warning.Detail.ShouldContain($"with a question ({paragraph.Length:N0} characters)", Case.Sensitive,
            "the count is the question's, not the turn's");
        warning.Detail.ShouldEndWith(BlockedQuestion.AskedPrefix + asks, Case.Sensitive);
    }

    /// <summary>
    /// CARD-1503 neighbour. With no Reply, a first unmarked question has no retained report to keep:
    /// the question arm settles it exactly as before.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task First_unmarked_question_without_retained_report_is_unchanged()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync();
        const string question = "The plan names two checkouts. Which one should I use?";

        await world.SettleAsync(question, closingVerdict: false);

        var after = world.Task;
        after.Status.ShouldBe(AgentTaskStatus.Blocked, Why(after));
        after.ReportEvidence.ShouldBe(AgentTaskReportEvidence.QuestionHeuristic);
        after.Result.ShouldBe(question);
        var blocked = (await world.EventsAsync()).Where(e => e.Type == AgentTaskEventType.Blocked).OrderBy(e => e.At).Last();
        blocked.Detail.ShouldBe(BlockedQuestion.AskedPrefix + question);
    }

    /// <summary>
    /// CARD-1486 S3 (D-4). The reopened turn sends only the closing token, the one ask is recorded
    /// and never typed, and the session stays idle past <c>UnmarkedWaitingMinutes</c>. The waiting
    /// deadline Blocks it: the original marked report in the transcript predates the Reply and the
    /// bare token adds nothing, so neither stops the sweep, and the Block keeps the retained report.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task Untyped_token_only_ask_blocks_after_waiting_minutes_with_retained_report()
    {
        await using var world = await BlockedBySyncAsync();
        await AssertWaitingDeadlineKeepsRetainedReportAsync(
            world, DelegationReportFormatter.ReportToken(world.TaskId, "done"));
    }

    /// <summary>CARD-1486 S3 (D-4): the same deadline for an unmarked acknowledgement after the Reply.</summary>
    [Test]
    [Timeout(240_000)]
    public async Task Untyped_unmarked_ask_after_reply_blocks_with_retained_report()
    {
        await using var world = await BlockedBySyncAsync();
        await AssertWaitingDeadlineKeepsRetainedReportAsync(world, "Acknowledged. Stopping.");
    }

    private static async Task AssertWaitingDeadlineKeepsRetainedReportAsync(
        RunnerSettlementWorld world, string reopenedTurn)
    {
        var retained = world.Task;
        retained.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked, "fixture: the retained report was marked");
        await ReplyAsync(world, "Accepted. The report is final. Stop now and do not take another turn.");
        var wire = await ReplyWireAsync(world);

        await world.SettleAsync(reopenedTurn, prompt: wire.Body, closingVerdict: false);
        world.Task.Status.ShouldBe(AgentTaskStatus.Working, "fixture: the reopened turn is asked once");
        var ask = world.Task.ReportNudgeMessageId.ShouldNotBeNull("fixture: the ask is recorded");
        List<Guid> notesBefore;
        await using (var db = world.CreateContext())
        {
            (await db.SessionQueuedMessages.SingleAsync(m => m.Id == ask))
                .SentAt.ShouldBeNull("fixture: the ask is never typed");
            var row = await db.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            row.ReportNudgedAt = DateTime.UtcNow.AddMinutes(-6);
            await db.SaveChangesAsync();
            notesBefore = await CallerNoteIdsAsync(db, world);
        }

        await world.Services.GetRequiredService<AgentTaskReplyService>()
            .BlockUnmarkedWaitingAsync(world.SessionId, CancellationToken.None);
        await world.ReloadAsync();

        var after = world.Task;
        after.Status.ShouldBe(AgentTaskStatus.Blocked, Why(after) + " the waiting deadline reaches the reopened task");
        after.ReportEvidence.ShouldBe(retained.ReportEvidence, "the retained evidence class stands");
        AssertRetained(after, retained);
        after.AgentSessionId.ShouldBe(world.SessionId, "the Block keeps the session");
        await using (var db = world.CreateContext())
        {
            (await db.SessionQueuedMessages.SingleAsync(m => m.Id == ask))
                .Status.ShouldBe(QueuedMessageStatus.Canceled, "the never-typed ask is canceled at the Block");
            // The waiting deadline is a new settlement (a new CompletedAt and Blocked event), and a
            // later settlement owes its caller its own note even when the report is the one the
            // caller already holds: exactly one more note, carrying the retained report, never the
            // waiting turn (round-4 D-1, operator option (a)).
            (await CallerNotesAsync(db, world)).ShouldBe(
                notesBefore.Count + 1, "one note for the waiting-deadline settlement, and no more");
            var note = await NewCallerNoteAsync(db, world, notesBefore);
            note.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
            note.Body.ShouldContain(RetainedBody, Case.Sensitive, "the caller note carries the retained report");
            note.ContentDigest.ShouldBe(DelegationNoteDigest.Compute(retained.Result!),
                "the note is the retained report's digest");
            note.ContentDigest.ShouldNotBe(DelegationNoteDigest.Compute(reopenedTurn),
                "never the waiting turn's digest");
            if (!retained.Result!.Contains(reopenedTurn, StringComparison.Ordinal))
                note.Body.ShouldNotContain(reopenedTurn, Case.Sensitive, "the caller note is never the waiting turn");
            var settledAt = (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == world.TaskId)).CompletedAt;
            note.CreatedAt.ShouldBeGreaterThanOrEqualTo(settledAt.ShouldNotBeNull(),
                "the new note belongs to the waiting-deadline settlement");
        }
        (await world.EventsAsync()).Count(e => e.Type == AgentTaskEventType.Completed)
            .ShouldBe(0, "no Succeeded publication");
    }

    /// <summary>
    /// Round-4 D-1 witness. One note per settlement is the limit: a second enqueue of the same
    /// settlement's note (same task, session and digest, after the same CompletedAt) is still the
    /// CARD-0320 duplicate and is dropped, so a retained-report re-Block never streams notes.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task Same_settlement_retained_report_note_is_deduped()
    {
        await using var world = await BlockedBySyncAsync();
        await AssertWaitingDeadlineKeepsRetainedReportAsync(world, "Acknowledged. Stopping.");

        SessionQueuedMessage note;
        List<Guid> notes;
        await using (var db = world.CreateContext())
        {
            var settledAt = (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == world.TaskId)).CompletedAt;
            notes = await CallerNoteIdsAsync(db, world);
            note = await db.SessionQueuedMessages.AsNoTracking()
                .Where(m => m.AgentSessionId == world.CallerSessionId && m.SourceTaskId == world.TaskId
                    && m.CreatedAt >= settledAt)
                .SingleAsync();
        }

        var queue = world.Services.GetRequiredService<SessionMessageQueueService>();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await queue.EnqueueAsync(
                world.CallerSessionId, note.Body, MessageSendMode.WhenIdle, CancellationToken.None,
                QueuedMessageOrigin.Delegation, note.ConversationKey, world.TaskId, note.ContentDigest,
                note.NoteHeader, deliverIfIdle: false);
        }

        await using (var db = world.CreateContext())
            (await CallerNoteIdsAsync(db, world)).ShouldBe(notes, ignoreOrder: true,
                "the same settlement's note is never queued twice");
    }

    private const string QuestionAfterReplyReason = "question-after-reply";

    private static Task<List<Guid>> CallerNoteIdsAsync(AppDbContext db, RunnerSettlementWorld world) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == world.CallerSessionId && m.SourceTaskId == world.TaskId)
            .Select(m => m.Id).ToListAsync();

    /// <summary>The one caller note for this task that is not in <paramref name="before"/>.</summary>
    private static Task<SessionQueuedMessage> NewCallerNoteAsync(
        AppDbContext db, RunnerSettlementWorld world, IReadOnlyCollection<Guid> before) =>
        db.SessionQueuedMessages.AsNoTracking()
            .SingleAsync(m => m.AgentSessionId == world.CallerSessionId && m.SourceTaskId == world.TaskId
                && !before.Contains(m.Id));

    private static Task<int> CallerNotesAsync(AppDbContext db, RunnerSettlementWorld world) =>
        db.SessionQueuedMessages.AsNoTracking()
            .CountAsync(m => m.AgentSessionId == world.CallerSessionId && m.SourceTaskId == world.TaskId);

    private static bool IsRetainedReportAsk(AgentTaskEvent e) =>
        e.Type == AgentTaskEventType.Warning && e.Detail.Contains("asked once for the complete report", StringComparison.Ordinal);

    private static bool IsReportSettlement(AgentTaskEvent e) =>
        e.Type == AgentTaskEventType.Completed && e.Detail.StartsWith("Delegate reported ", StringComparison.Ordinal);

    private static void AssertRetained(AgentTask after, AgentTask retained)
    {
        after.Result.ShouldBe(retained.Result, "the retained report body stands");
        after.NextStage.ShouldBe(retained.NextStage, "the retained handoff kind stands");
        after.NextHandoff.ShouldBe(retained.NextHandoff, "the retained handoff sentence stands");
        after.DeliverablePath.ShouldBe(retained.DeliverablePath, "the retained artifact pointer stands");
        after.DeliverableRef.ShouldBe(retained.DeliverableRef);
        after.ResultFilePath.ShouldBe(retained.ResultFilePath);
    }

    /// <summary>
    /// The CARD-1474 state after the sync block settled the report: the closing-line ask is
    /// recorded on the task, and its row was canceled before it was ever typed.
    /// </summary>
    private static Task<Guid> SeedRetiredNudgeAsync(RunnerSettlementWorld world) =>
        SeedRecordedNudgeAsync(world, QueuedMessageStatus.Canceled, sentAt: null);

    /// <summary>A closing-line ask recorded on the blocked task, its row in the given state.</summary>
    private static async Task<Guid> SeedRecordedNudgeAsync(
        RunnerSettlementWorld world, QueuedMessageStatus status, DateTime? sentAt)
    {
        var id = Guid.NewGuid();
        await using (var db = world.CreateContext())
        {
            var boundary = await db.TranscriptEntries.AsNoTracking()
                .Where(e => e.AgentSessionId == world.SessionId)
                .MaxAsync(e => e.Sequence);
            var at = DateTime.UtcNow.AddMinutes(-2);
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = id, AgentSessionId = world.SessionId, Origin = QueuedMessageOrigin.Delegation,
                Body = DelegationReportFormatter.TaskMarker(world.TaskId) + " Your turn ended without the closing report line.",
                Status = status, SentAt = sentAt, CreatedAt = at,
                CanceledAt = status == QueuedMessageStatus.Canceled ? at.AddMinutes(1) : null,
            });
            var row = await db.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            row.ReportNudgedAt = at;
            row.ReportNudgedSequence = boundary;
            row.ReportNudgeMessageId = id;
            await db.SaveChangesAsync();
        }
        await world.ReloadAsync();
        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, "fixture");
        return id;
    }

    /// <summary>
    /// A runner Code task whose complete marked report was settled while the desktop repository
    /// lease was busy: Blocked on <c>runner_sync_lease_busy</c> with the report retained. CARD-1802:
    /// with sync debt on that settles with a debt row, so this block is the kill switch's
    /// (Delegation:RunnerSyncDebtOnSettlement off).
    /// </summary>
    private static async Task<RunnerSettlementWorld> BlockedBySyncAsync()
    {
        var world = await RunnerSettlementWorld.CreateAsync(controlledSyncClock: true, syncDebt: false);
        try
        {
            await world.Git.RunnerPushAsync("work.txt", "runner work");
            await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
            {
                held.ShouldNotBeNull("fixture: hold the desktop common-directory lease");
                var settle = world.SettleAsync(RunnerSettlementWorld.Report(RetainedBody));
                (await Task.WhenAny(world.LeaseBusy.First, settle)).ShouldBe(world.LeaseBusy.First,
                    "fixture: the settlement must wait on the busy lease");
                world.SyncClock!.Advance(TimeSpan.FromSeconds(new DelegationSettings().RunnerSyncBudgetSeconds));
                await settle;
            }

            var blocked = world.Task;
            blocked.Status.ShouldBe(AgentTaskStatus.Blocked, "fixture: " + Why(blocked));
            world.Evidence()!.RemoteSync!.Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy, "fixture");
            blocked.Result.ShouldNotBeNull().ShouldStartWith(RetainedBody, Case.Sensitive, "fixture: the report is retained");
            blocked.NextStage.ShouldBe(PipelineHandoffKind.Decide, "fixture: the sync block owns the handoff");
            blocked.NextHandoff.ShouldNotBeNullOrWhiteSpace("fixture");
            return world;
        }
        catch
        {
            await world.DisposeAsync();
            throw;
        }
    }

    private static async Task ReplyAsync(RunnerSettlementWorld world, string message)
    {
        await world.Services.GetRequiredService<AgentTaskReplyService>()
            .AnswerAsync(world.TaskId, message, AnswerOrigin.Cli, round: null, CancellationToken.None);
        await world.ReloadAsync();
    }

    /// <summary>The wire the Reply actually queued for the delegate session.</summary>
    private static async Task<SessionQueuedMessage> ReplyWireAsync(RunnerSettlementWorld world)
    {
        await using var db = world.CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == world.SessionId && m.Origin == QueuedMessageOrigin.Delegation)
            .OrderByDescending(m => m.CreatedAt)
            .FirstAsync();
    }

    private static string Why(AgentTask task) =>
        $"status={task.Status} evidence={task.ReportEvidence} reason={task.FailureReason} next={task.NextStage} "
        + $"result-length={task.Result?.Length ?? 0} sync={task.CompletionProgressEvidenceJson}";
}
