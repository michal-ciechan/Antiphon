using System.Net;
using System.Net.Http.Json;
using Antiphon.Server.Application.Exceptions;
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

[Category("Integration")]
[NotInParallel("MessageQueue")]
public class C0682CorrectionTests
{
    private const string Correction = "Stop after the first row.\nKeep its receipt.";

    [Test]
    [Arguments(AgentKind.ClaudeCode, "empty")]
    [Arguments(AgentKind.Codex, "empty")]
    [Arguments(AgentKind.ClaudeCode, "draft")]
    [Arguments(AgentKind.ClaudeCode, "unreadable")]
    [Arguments(AgentKind.ClaudeCode, "paste")]
    [Arguments(AgentKind.ClaudeCode, "stale")]
    public async Task Correction_repeats_enter_only_for_our_remaining_paste(AgentKind kind, string composer)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, kind);
        var adapter = h.Bridge.Adapter;
        if (composer is "paste" or "stale") adapter.SwallowSubmits = 1;
        if (composer == "paste")
            adapter.ConditionalInputWritten = _ => adapter.RenderedScreenOverride = adapter.ComposerText.Length == 0
                ? null : ClaudeDialogFixture.ComposerScreen(draft: $"[Pasted text #4 +{adapter.ComposerText.Count(c => c == '\n')} lines]");
        if (composer == "stale")
            adapter.BeforeConditionalAdmission = (request, _) =>
            {
                if (request.Input == "\r" && adapter.Inputs.Contains("\r") && adapter.ComposerText != "private draft")
                {
                    adapter.PrimeComposer("private draft");
                    adapter.SnapshotSequence++;
                }
                return Task.CompletedTask;
            };
        adapter.OnSubmitted = body =>
        {
            if (composer == "draft") adapter.PrimeComposer("private draft");
            if (composer == "unreadable") adapter.RenderedScreenOverride = "partial redraw";
            return h.Bridge.InsertTranscriptEntryAsync(TranscriptKinds.QueueEnqueue, body);
        };
        using var send = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction, now = true });
        send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        h.QueueClock.Advance(TimeSpan.FromSeconds(8));
        var row = (await h.RowsAsync()).Single();
        adapter.Inputs.Count(i => i == "\r").ShouldBe(composer == "paste" ? 2 : 1);
        adapter.ComposerText.ShouldBe(composer is "draft" or "stale" ? "private draft" : "");
        adapter.SubmittedBodies.ShouldBe(composer == "stale" ? Array.Empty<string>() : [row.Body]);
        // Only Claude can acknowledge a queued prompt at a later tool boundary.
        row.Status.ShouldBe(kind == AgentKind.Codex ? QueuedMessageStatus.Pending : QueuedMessageStatus.Sent);
        row.DeliveryVerdict.ShouldBe(kind == AgentKind.Codex ? DeliveryVerdict.NoTranscriptRecord : (DeliveryVerdict?)null);
        adapter.Killed.ShouldBeFalse();
    }

    [Test]
    public async Task Send_now_twice_after_refused_enter_never_retypes_an_unconfirmed_correction()
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
        var adapter = h.Bridge.Adapter;
        adapter.BeforeConditionalAdmission = (request, _) =>
        {
            if (request.Input == "\r") adapter.SnapshotSequence++;
            return Task.CompletedTask;
        };
        using var send = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction, now = true });
        send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var row = (await h.RowsAsync()).Single();
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        adapter.ComposerText.ShouldBe(row.Body);
        adapter.BeforeConditionalAdmission = null;
        adapter.OnSubmitted = body => h.Bridge.InsertTranscriptEntryAsync(TranscriptKinds.QueueEnqueue, body);
        var url = $"/api/sessions/{h.SessionId}/messages/{row.Id}/send-now";
        using var first = await http.PostAsJsonAsync(url, new { });
        first.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        h.QueueClock.Advance(TimeSpan.FromSeconds(51));
        var held = (await h.RowsAsync()).Single();
        using var second = await http.PostAsJsonAsync(url, new { });
        second.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        adapter.Inputs.Where(i => i != "\r").ShouldBe([Antiphon.Agents.Pty.PtyInputEncoding.WrapIfMultiline(row.Body)]);
        adapter.SubmittedBodies.ShouldBe([row.Body]);
        held.Status.ShouldBe(QueuedMessageStatus.Sent);
        held.DeliveryVerdict.ShouldBeNull();
        held.DeliveryVerdictAt.ShouldBeNull();
        (await first.Content.ReadAsStringAsync()).ShouldContain("Do not resend");
    }

    [Test]
    [Arguments("flush")]
    [Arguments("swallowed")]
    [Arguments("interrupted")]
    [Arguments("send-now")]
    public async Task Collapsed_correction_finishes_the_original_paste_with_enter_only(string recovery)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
        var adapter = h.Bridge.Adapter;
        var refused = 0;
        adapter.ConditionalInputWritten = request =>
        {
            if (request.Input != "\r")
                adapter.RenderedScreenOverride = ClaudeDialogFixture.ComposerScreen(
                    draft: $"[Pasted text #4 +{adapter.ComposerText.Count(c => c == '\n')} lines]");
            else if (adapter.ComposerText.Length == 0)
                adapter.RenderedScreenOverride = null;
        };
        if (recovery == "swallowed") adapter.SwallowSubmits = 1;
        else adapter.BeforeConditionalAdmission = (request, _) =>
        {
            if (request.Input == "\r")
            {
                refused++;
                adapter.SnapshotSequence++;
            }
            return Task.CompletedTask;
        };
        using var send = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction, now = true });
        var row = (await h.RowsAsync()).Single();
        if (recovery == "swallowed")
            send.StatusCode.ShouldBe(HttpStatusCode.OK, await send.Content.ReadAsStringAsync());
        else
        {
            send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            refused.ShouldBe(3);
            adapter.BeforeConditionalAdmission = null;
            adapter.ComposerText.ShouldBe(row.Body);
            adapter.SubmittedBodies.ShouldBeEmpty();
            row.Status.ShouldBe(QueuedMessageStatus.Pending);
            if (recovery == "send-now")
            {
                using var retry = await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/messages/{row.Id}/send-now", new { });
                retry.StatusCode.ShouldBe(HttpStatusCode.OK, await retry.Content.ReadAsStringAsync());
            }
            else
            {
                if (recovery == "interrupted")
                {
                    // A crash after the body write leaves the original claim in Sent.
                    await using var db = h.Db();
                    await db.SessionQueuedMessages.Where(m => m.Id == row.Id).ExecuteUpdateAsync(u => u
                        .SetProperty(m => m.Status, QueuedMessageStatus.Sent)
                        .SetProperty(m => m.SentAt, row.LastDeliveryStartedAt)
                        .SetProperty(m => m.DeliveryVerdict, (DeliveryVerdict?)null));
                    h.QueueClock.Advance(TimeSpan.FromMinutes(10));
                }
                await h.Bridge.MarkIdleAsync();
                await h.Queue.FlushSessionAsync(h.SessionId, default);
            }
        }
        adapter.SubmittedBodies.ShouldBe([row.Body]);
        adapter.Inputs.Where(i => i != "\r").ShouldBe([Antiphon.Agents.Pty.PtyInputEncoding.WrapIfMultiline(row.Body)]);
        adapter.Inputs.Count(i => i == "\r").ShouldBe(recovery == "swallowed" ? 2 : 1);
        var delivered = (await h.RowsAsync()).Single();
        delivered.Id.ShouldBe(row.Id);
        delivered.DeliveryAttempts.ShouldBe(1);
        delivered.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Foreign_paste_cannot_authorize_a_correction(bool previousGeneration)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
        var row = await AttemptedAsync(h, http, task, previousGeneration ? 1 : 0, QueuedMessageStatus.Pending, previousGeneration);
        var adapter = h.Bridge.Adapter;
        adapter.PrimeComposer("another person's paste");
        adapter.RenderedScreenOverride = ClaudeDialogFixture.ComposerScreen(draft: "[Pasted text #7 +35 lines]");
        using var send = await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/messages/{row.Id}/send-now", new { });
        send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await h.Bridge.MarkIdleAsync();
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        adapter.Inputs.ShouldBeEmpty();
        adapter.ComposerText.ShouldBe("another person's paste");
        (await h.RowsAsync()).Single().Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    public async Task Late_queued_prompt_clears_status_during_the_same_turn_even_after_an_hour()
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
        h.Bridge.Adapter.OnSubmitted = body => h.Bridge.InsertTranscriptEntryAsync(TranscriptKinds.QueueEnqueue, body);
        using var send = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction, now = true });
        send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var row = (await h.RowsAsync()).Single();
        h.QueueClock.Advance(TimeSpan.FromMinutes(65));
        async Task ObserveAsync(string text)
        {
            await h.Runtime.ObserveTranscriptAsync(new(h.SessionId, await h.Bridge.CurrentTranscriptMaxSequenceAsync() + 1,
                TranscriptKinds.QueuedUserPrompt, Guid.NewGuid().ToString(), null, h.Bridge.Now, "user", text,
                null, null, null, null, null), default);
            await h.Bridge.Provider.GetRequiredService<SessionRuntimeActionCoordinator>().DrainPageAsync(h.SessionId, default);
        }
        await ObserveAsync(row.Body[..^10]);
        (await http.GetStringAsync($"/api/agent-tasks/{task}")).ShouldContain("correction waiting");
        await ObserveAsync(row.Body);
        (await http.GetStringAsync($"/api/agent-tasks/{task}")).ShouldNotContain("correction waiting");
        (await h.RowsAsync()).Single().DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        h.Bridge.Adapter.SubmittedBodies.ShouldBe([row.Body]);
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    public async Task Working_delegate_gets_the_marked_row_once(AgentKind kind)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, kind);
        var adapter = h.Bridge.Adapter;
        Guid? claimed = null;
        adapter.BeforeInput = async (input, ct) =>
        {
            if (input != "\r") claimed = (await h.RowsAsync()).Single().Id;
        };
        using var send = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction, now = true });
        send.StatusCode.ShouldBe(HttpStatusCode.OK, await send.Content.ReadAsStringAsync());
        var row = (await h.RowsAsync()).ShouldHaveSingleItem();
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.Id.ShouldBe(claimed!.Value);
        row.DeliveryAttempts.ShouldBe(1);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        row.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
        row.Body.ShouldContain(DelegationReportFormatter.TaskMarker(task));
        await using var db = h.Db();
        var input = await db.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == task && e.Type == AgentTaskEventType.Refined);
        input.InputBody.ShouldContain(Correction);
        row.ConversationKey.ShouldBe(AgentTaskInputService.ConversationKey(task, input.Id));
        var receipt = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == h.SessionId && t.Text == row.Body);
        receipt.Kind.ShouldBe(kind == AgentKind.ClaudeCode ? TranscriptKinds.QueuedUserPrompt : TranscriptKinds.UserPrompt);
        using var again = await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/messages/{row.Id}/send-now", new { });
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        adapter.SubmittedBodies.ShouldBe([row.Body]);
        adapter.Inputs.ShouldBe([Antiphon.Agents.Pty.PtyInputEncoding.WrapIfMultiline(row.Body), "\r"]);
        adapter.Killed.ShouldBeFalse();
    }

    [Test]
    [Arguments("dialog")]
    [Arguments("draft")]
    [Arguments("unreadable")]
    [Arguments("codex-draft")]
    [Arguments("grok")]
    public async Task Send_now_names_a_hold_and_preserves_the_pending_row(string hold)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, hold switch
        {
            "grok" => AgentKind.Grok,
            "codex-draft" => AgentKind.Codex,
            _ => AgentKind.ClaudeCode
        });
        using var queued = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction });
        queued.StatusCode.ShouldBe(HttpStatusCode.OK, await queued.Content.ReadAsStringAsync());
        var row = (await h.RowsAsync()).ShouldHaveSingleItem();
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        h.QueueClock.Advance(TimeSpan.FromMinutes(17));
        var adapter = h.Bridge.Adapter;
        if (hold == "dialog") adapter.RenderedScreenOverride = ClaudeDialogFixture.CapturedPermissionFrame;
        if (hold == "unreadable") adapter.RenderedScreenOverride = "partial redraw";
        if (hold.EndsWith("draft", StringComparison.Ordinal)) adapter.PrimeComposer("keep my draft");
        using var send = await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/messages/{row.Id}/send-now", new { });
        var problem = await send.Content.ReadAsStringAsync();
        send.StatusCode.ShouldBe(HttpStatusCode.Conflict, problem);
        problem.ShouldContain("17 minutes");
        problem.ShouldContain(hold == "grok" ? "Grok" : hold.Contains("draft") ? "draft" : "dialog");
        var after = (await h.RowsAsync()).ShouldHaveSingleItem();
        after.Id.ShouldBe(row.Id);
        after.Status.ShouldBe(QueuedMessageStatus.Pending);
        after.DeliveryAttempts.ShouldBe(0);
        adapter.Inputs.ShouldBeEmpty();
        adapter.Killed.ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Enqueue_is_not_submission_but_a_late_read_releases_the_next_row_once(bool relaunch)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
        var adapter = h.Bridge.Adapter;
        var read = adapter.OnSubmitted!;
        adapter.OnSubmitted = body => h.Bridge.InsertTranscriptEntryAsync(TranscriptKinds.QueueEnqueue, body);
        using var send = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction, now = true });
        send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var row = (await h.RowsAsync()).ShouldHaveSingleItem();
        row.DeliveryVerdict.ShouldBeNull();
        using var again = await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/messages/{row.Id}/send-now", new { });
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await read(row.Body);
        var next = await h.PendingAsync("the next queued row");
        if (relaunch)
        {
            var started = SessionGeneration.Normalize(h.Bridge.Now.AddSeconds(1));
            await using var db = h.Db();
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, started));
            adapter.AcceptedStartedAt = started;
        }
        adapter.OnSubmitted = body => h.Bridge.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, body, timestamp: h.Bridge.Now);
        await h.Bridge.MarkIdleAsync();
        h.QueueClock.Advance(TimeSpan.FromMinutes(10));
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        (await h.RowsAsync()).Single(m => m.Id == row.Id).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        adapter.SubmittedBodies.ShouldBe([row.Body, next.Body]);
        adapter.Killed.ShouldBeFalse();
    }

    [Test]
    [Arguments("crash")]
    [Arguments("herdr")]
    [Arguments("no-echo")]
    public async Task An_unsent_correction_is_recovered_after_the_box_clears(string failure)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
        var adapter = h.Bridge.Adapter;
        if (failure == "crash")
            await AttemptedAsync(h, http, task, 1, QueuedMessageStatus.Sent);
        else
        {
            if (failure == "herdr")
                adapter.ThrowOnSend = new ServiceUnavailableException("Herdr is unreachable.", HerdrProblemTypes.Unreachable);
            else adapter.EchoTypedInputToScreen = false;
            using var send = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction, now = true });
            send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            adapter.ThrowOnSend = null;
            adapter.EchoTypedInputToScreen = true;
        }
        var row = (await h.RowsAsync()).Single();
        if (failure == "herdr")
        {
            row.Status.ShouldBe(QueuedMessageStatus.Pending);
            row.DeliveryAttempts.ShouldBe(0);
        }
        adapter.SubmittedBodies.ShouldBeEmpty();
        adapter.OnSubmitted = body => h.Bridge.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, body, timestamp: h.Bridge.Now);
        await h.Bridge.MarkIdleAsync();
        h.QueueClock.Advance(TimeSpan.FromMinutes(10));
        adapter.PrimeComposer("private draft");
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        adapter.SubmittedBodies.ShouldBeEmpty();
        adapter.ComposerText.ShouldBe("private draft");
        adapter.PrimeComposer("");
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        adapter.SubmittedBodies.ShouldBe([row.Body]);
        (await h.RowsAsync()).Single().DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        adapter.Killed.ShouldBeFalse();
    }

    [Test]
    [Arguments("parked")]
    [Arguments("previous-generation")]
    [Arguments("late-read")]
    public async Task Send_now_reconciles_the_prior_attempt_before_promoting(string state)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
        var row = await AttemptedAsync(h, http, task, state == "parked" ? 3 : 1, QueuedMessageStatus.Pending,
            previousGeneration: state == "previous-generation");
        var adapter = h.Bridge.Adapter;
        if (state == "late-read")
            await adapter.OnSubmitted!(row.Body);
        using var send = await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/messages/{row.Id}/send-now", new { });
        send.StatusCode.ShouldBe(HttpStatusCode.OK, await send.Content.ReadAsStringAsync());
        var after = (await h.RowsAsync()).Single();
        after.Id.ShouldBe(row.Id);
        if (state == "late-read")
        {
            after.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
            adapter.Inputs.ShouldBeEmpty();
        }
        else
        {
            after.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
            adapter.SubmittedBodies.ShouldBe([row.Body]);
        }
    }

    private static async Task<SessionQueuedMessage> AttemptedAsync(PhoneHomeOutageHarness h, HttpClient http, Guid task,
        int attempts, QueuedMessageStatus status, bool previousGeneration = false)
    {
        using var queued = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction });
        queued.EnsureSuccessStatusCode();
        await using var db = h.Db();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        if (attempts == 0) return row;
        row.Status = status;
        row.DeliveryAttempts = attempts;
        row.LastDeliveryGeneration = h.Bridge.Adapter.AcceptedStartedAt!.Value.AddDays(previousGeneration ? -1 : 0);
        row.LastDeliveryStartedAt = h.Bridge.Now;
        row.LastDeliveryBaselineSequence = await h.Bridge.CurrentTranscriptMaxSequenceAsync();
        if (status == QueuedMessageStatus.Sent) row.SentAt = row.LastDeliveryStartedAt;
        await db.SaveChangesAsync();
        return row;
    }

    [Test]
    [Arguments("redraw")]
    [Arguments("continuous")]
    [Arguments("dialog")]
    [Arguments("draft")]
    [Arguments("swallowed")]
    public async Task Claude_reobserves_each_refused_write_without_replaying_the_body(string change)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
        var adapter = h.Bridge.Adapter;
        int bodies = 0, enters = 0;
        if (change == "swallowed") adapter.SwallowSubmits = 1;
        adapter.BeforeConditionalAdmission = (request, _) =>
        {
            var attempt = request.Input == "\r" ? ++enters : ++bodies;
            if (change == "continuous" || change != "swallowed" && attempt == 1)
            {
                adapter.SnapshotSequence++;
                if (change == "dialog") adapter.RenderedScreenOverride = ClaudeDialogFixture.CapturedPermissionFrame;
                if (change == "draft") adapter.PrimeComposer("private draft");
            }
            return Task.CompletedTask;
        };
        using var send = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction, now = true });
        var row = (await h.RowsAsync()).Single();
        if (change is "redraw" or "swallowed")
        {
            send.StatusCode.ShouldBe(HttpStatusCode.OK, await send.Content.ReadAsStringAsync());
            bodies.ShouldBe(change == "redraw" ? 2 : 1);
            enters.ShouldBe(2);
            adapter.SubmittedBodies.ShouldBe([row.Body]);
            adapter.Inputs.Count(i => i != "\r").ShouldBe(1);
        }
        else
        {
            send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            bodies.ShouldBe(change == "continuous" ? 3 : 1);
            adapter.Inputs.ShouldBeEmpty();
            row.DeliveryAttempts.ShouldBe(0);
            row.Status.ShouldBe(QueuedMessageStatus.Pending);
        }
    }

    private static async Task<Guid> WorkingAsync(PhoneHomeOutageHarness h, AgentKind kind)
    {
        await using var db = h.Db();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
        session.AgentKind = kind;
        if (kind == AgentKind.Codex) h.Bridge.Adapter.CodexComposerChrome = true;
        var id = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, AgentSessionId = session.Id, AgentKind = kind,
            Title = "working delegate", Goal = "Check the rows", Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code, ModelLevel = AgentModelLevel.High, Workspace = WorkspaceMode.Shared,
            WorkingDirectory = h.Bridge.TempRoot, Status = AgentTaskStatus.Working,
            CreatedAt = h.Bridge.Now, DispatchedAt = h.Bridge.Now,
        });
        await db.SaveChangesAsync();
        // Claude consumes a correction at a tool boundary, without ending the active turn.
        if (kind == AgentKind.ClaudeCode)
            h.Bridge.Adapter.OnSubmitted = async body =>
            {
                await using var transcript = h.Db();
                transcript.TranscriptEntries.Add(new TranscriptEntry
                {
                    Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Kind = TranscriptKinds.QueuedUserPrompt,
                    Sequence = await h.Bridge.CurrentTranscriptMaxSequenceAsync() + 1, Timestamp = h.Bridge.Now,
                    Uuid = Guid.NewGuid().ToString(), ParentUuid = Guid.NewGuid().ToString(),
                    Role = "user", Text = body, CreatedAt = h.Bridge.Now
                });
                await transcript.SaveChangesAsync();
            };
        await h.Bridge.MarkWorkingAsync();
        return id;
    }
}
