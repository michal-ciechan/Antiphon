using System.Net;
using System.Net.Http.Json;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel("MessageQueue")]
public class C0682CorrectionTests
{
    private const string Correction = "Stop after the first row.\nKeep its receipt.";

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
        (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == h.SessionId
            && t.Kind == TranscriptKinds.UserPrompt && t.Text == row.Body)).ShouldBeTrue();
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
    public async Task Unconfirmed_input_cannot_be_typed_again()
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        using var http = h.Http;
        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
        var adapter = h.Bridge.Adapter;
        adapter.OnSubmitted = body => h.Bridge.InsertTranscriptEntryAsync(TranscriptKinds.QueuedUserPrompt, body);
        using var send = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction, now = true });
        send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var row = (await h.RowsAsync()).ShouldHaveSingleItem();
        row.DeliveryVerdict.ShouldBeNull();
        using var again = await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/messages/{row.Id}/send-now", new { });
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await h.Bridge.MarkIdleAsync();
        h.QueueClock.Advance(TimeSpan.FromMinutes(10));
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        (await h.RowsAsync()).Single().DeliveryVerdict.ShouldBeNull();
        await h.Bridge.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, row.Body);
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        (await h.RowsAsync()).Single().DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        adapter.SubmittedBodies.ShouldBe([row.Body]);
        adapter.Killed.ShouldBeFalse();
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
        await h.Bridge.MarkWorkingAsync();
        return id;
    }
}
