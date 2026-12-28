using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2797. An immediate delivery can end without anybody knowing whether the prompt was submitted. Its caller must
/// hear that, and not to send the message again, instead of the generic answer 500 "An unexpected error occurred."
/// </summary>
[Category("Integration")]
[ParallelLimiter<PhoneHomeQueueLimit>]
public class C2797SendNowAnswerTests
{
    private const string Body = "the prompt that was typed once";

    [Test]
    [Arguments("send-now", "refused-repeat")]
    [Arguments("send-now", "enter-timeout")]
    [Arguments("send-now", "enter-lost")]
    [Arguments("enqueue", "refused-repeat")]
    [Arguments("enqueue", "enter-timeout")]
    [Arguments("enqueue", "enter-lost")]
    [Arguments("refine", "enter-timeout")]
    [Arguments("refine", "enter-lost")]
    [Arguments("reply", "refused-repeat")]
    [Arguments("reply", "enter-timeout")]
    [Arguments("reply", "enter-lost")]
    [Arguments("send-now", "body-timeout")]
    [Arguments("enqueue", "body-timeout")]
    [Arguments("send-now", "enter-refused")] // A refused connection says nothing about the body before it.
    [Arguments("enqueue", "enter-refused")]
    [Arguments("refine", "enter-refused")]
    [Arguments("reply", "enter-refused")]
    public async Task C2797_An_unknown_delivery_says_do_not_send_it_again(string caller, string cause)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false, queueClockSpeed: 5);
        using var http = h.Http;
        var task = await WorkingAsync(h);
        var adapter = h.Bridge.Adapter;
        adapter.OnSubmitted = _ => Task.CompletedTask; // No transcript record.
        if (cause == "refused-repeat")
            adapter.SwallowSubmits = 1; // An Enter is repeated only while the box shows the message (CARD-2836).
        var enters = 0;
        adapter.BeforeInput = (input, _) => cause == "body-timeout" || input == "\r" && ++enters >= (cause == "refused-repeat" ? 2 : 1)
            ? Task.FromException(Failure(cause)) : Task.CompletedTask;

        using var answer = await PostAsync(h, http, caller, task);

        var text = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.ShouldBe(HttpStatusCode.Conflict, text);
        var problem = JsonDocument.Parse(text).RootElement;
        problem.GetProperty("code").GetString().ShouldBe("input_delivery_unknown");
        problem.GetProperty("detail").GetString()!.ShouldContain("Do not send it again");
        adapter.Killed.ShouldBeFalse();
        var typed = cause == "body-timeout" ? 0 : 1; // The fake keeps no input whose answer was lost.
        adapter.Inputs.Count(i => i != "\r").ShouldBe(typed);
        var rows = await h.RowsAsync();
        if (caller == "enqueue")
        {
            rows.ShouldBeEmpty();
            return;
        }
        // The queue still holds the attempt and waits for its evidence, so the same row cannot be sent twice.
        var row = rows.ShouldHaveSingleItem();
        (row.Status, row.DeliveryVerdict, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Sent, null, 1));
        using var again = await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/messages/{row.Id}/send-now", new { });
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        adapter.Inputs.Count(i => i != "\r").ShouldBe(typed);
    }

    /// <summary>
    /// The same exceptions, but the message did not leave: the runner did not answer before it, or refused the
    /// connection for it. A caller that hears "do not send it again" would lose the message.
    /// </summary>
    [Test]
    [Arguments("send-now", "list-refused")]
    [Arguments("send-now", "list-timeout")]
    [Arguments("send-now", "body-refused")]
    [Arguments("send-now", "body-limit")]
    [Arguments("send-now", "body-ineligible")]
    [Arguments("enqueue", "list-refused")]
    [Arguments("enqueue", "list-timeout")]
    [Arguments("enqueue", "body-refused")]
    [Arguments("enqueue", "body-limit")]
    [Arguments("enqueue", "body-ineligible")]
    [Arguments("refine", "list-refused")]
    [Arguments("refine", "list-timeout")]
    [Arguments("refine", "body-refused")]
    [Arguments("refine", "body-limit")]
    [Arguments("refine", "body-ineligible")]
    [Arguments("reply", "list-refused")]
    [Arguments("reply", "list-timeout")]
    [Arguments("reply", "body-refused")]
    [Arguments("reply", "body-limit")]
    [Arguments("reply", "body-ineligible")]
    public async Task C2797_A_delivery_that_never_left_says_that_nothing_was_sent(string caller, string cause)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false, queueClockSpeed: 5);
        using var http = h.Http;
        var task = await WorkingAsync(h);
        var body = cause.StartsWith("body");
        if (body)
            h.Bridge.Adapter.BeforeInput = (_, _) => Task.FromException(Failure(cause));

        using var answer = await PostAsync(h, http, caller, task, () =>
            h.Host.Local.ListFault = body ? null : Failure(cause));

        var text = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, text);
        var problem = JsonDocument.Parse(text).RootElement;
        problem.GetProperty("code").GetString().ShouldBe("input_not_sent");
        var detail = problem.GetProperty("detail").GetString()!;
        detail.ShouldStartWith("Nothing was sent.");
        detail.ShouldNotContain("Do not send it again");
        h.Bridge.Adapter.Inputs.ShouldBeEmpty();
        // What the answer says about the queue is true.
        var rows = await h.RowsAsync();
        if (caller == "enqueue")
        {
            detail.ShouldContain("not queued");
            rows.ShouldBeEmpty();
        }
        else if (caller == "send-now")
        {
            detail.ShouldContain("still in the session's queue");
            rows.ShouldHaveSingleItem();
        }
        else
            detail.ShouldContain("unless the session's queue shows it");
        if (!body)
            rows.ShouldAllBe(r => r.Status == QueuedMessageStatus.Pending && r.DeliveryAttempts == 0);
    }

    /// <summary>CARD-2815. The connection takes no message of this length, now or later.</summary>
    [Test]
    [Arguments("send-now")]
    [Arguments("enqueue")]
    [Arguments("refine")]
    [Arguments("reply")]
    public async Task C2815_A_message_that_is_too_long_says_that_a_second_try_does_not_help(string caller)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false, queueClockSpeed: 5);
        using var http = h.Http;
        var task = await WorkingAsync(h);
        h.Bridge.Adapter.BeforeInput = (_, _) => Task.FromException(new PhoneHomeTransportException(
            PhoneHomeProblemTypes.MessageTooLarge, "UTF-8 message exceeded 16777216 bytes."));

        using var answer = await PostAsync(h, http, caller, task);

        var text = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge, text);
        var problem = JsonDocument.Parse(text).RootElement;
        problem.GetProperty("code").GetString().ShouldBe("input_too_long");
        problem.GetProperty("title").GetString().ShouldBe("Content Too Large");
        var detail = problem.GetProperty("detail").GetString()!;
        detail.ShouldContain("Nothing was sent, and sending it again does not help.");
        detail.ShouldContain("If the session's queue shows it, remove it there.");
        detail.ShouldNotContain("later");
        h.Bridge.Adapter.Inputs.ShouldBeEmpty();
        if (caller == "enqueue")
            (await h.RowsAsync()).ShouldBeEmpty();
    }

    /// <summary>Control. What is known not to have been sent keeps its own answer: sending it again is right.</summary>
    [Test]
    [Arguments("send-now")]
    [Arguments("enqueue")]
    [Arguments("refine")]
    [Arguments("reply")]
    public async Task C2797_A_message_that_was_not_sent_keeps_its_answer(string caller)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false, queueClockSpeed: 5);
        using var http = h.Http;
        var task = await WorkingAsync(h);
        h.Bridge.Adapter.BeforeInput = (_, _) => Task.FromException(new PhoneHomeTransportException(
            PhoneHomeProblemTypes.ConnectionClosedBeforeSend, "closed before Input was sent"));

        using var answer = await PostAsync(h, http, caller, task);

        var text = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, text);
        text.ShouldContain("no message body was sent");
        text.ShouldNotContain("input_delivery_unknown");
        h.Bridge.Adapter.Inputs.ShouldBeEmpty();
    }

    private static Exception Failure(string cause) => cause switch
    {
        "refused-repeat" => new ServiceUnavailableException(
            "The runner has lost its connection to the terminal host. Nothing was sent.", HerdrProblemTypes.Unreachable),
        "enter-timeout" or "body-timeout" => new TimeoutException("no answer to Input"),
        "enter-refused" or "body-refused" or "list-refused" =>
            new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"),
        "list-timeout" => new TaskCanceledException("no answer to List"),
        "body-limit" => new PhoneHomeTransportException(PhoneHomeProblemTypes.RequestLimit, "In-flight request limit reached."),
        "body-ineligible" => new InvalidOperationException(
            Antiphon.Server.Application.Services.PhoneHomeTransportLoss.NotDispatchEligibleMessage),
        "enter-lost" => new PhoneHomeTransportException(
            PhoneHomeProblemTypes.ConnectionClosedInFlight, "closed while Input was in flight"),
        _ => throw new ArgumentOutOfRangeException(nameof(cause)),
    };

    private static async Task<HttpResponseMessage> PostAsync(
        PhoneHomeOutageHarness h, HttpClient http, string caller, Guid task, Action? before = null)
    {
        var row = caller == "send-now" ? await h.PendingAsync(Body) : null;
        if (caller == "reply") // An open question of the agent is answered at once.
            await h.Bridge.InsertTranscriptEntryAsync(TranscriptKinds.ToolCall,
                toolName: GrokQuestionTool.AskUserQuestionName, toolUseId: "call-question-2797");
        before?.Invoke();
        return await PostAsync(http, h.SessionId, row?.Id, caller, task);
    }

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient http, Guid sessionId, Guid? row, string caller, Guid task) => caller switch
    {
        "send-now" => await http.PostAsJsonAsync($"/api/sessions/{sessionId}/messages/{row}/send-now", new { }),
        "enqueue" => await http.PostAsJsonAsync($"/api/sessions/{sessionId}/messages", new { body = Body, mode = "Now" }),
        "refine" => await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Body, now = true }),
        "reply" => await http.PostAsJsonAsync($"/api/agent-tasks/{task}/reply", new { message = Body }),
        _ => throw new ArgumentOutOfRangeException(nameof(caller)),
    };

    private static async Task<Guid> WorkingAsync(PhoneHomeOutageHarness h)
    {
        // Codex: its input is written without the dialog guard of Claude, so a lost pipe is an exception.
        h.Bridge.Adapter.CodexComposerChrome = true;
        h.Bridge.Adapter.DialogGuardEnabled = h.Bridge.Adapter.ClaudeComposerChrome = false;
        await using var db = h.Db();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, AgentKind.Codex));
        var id = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, AgentSessionId = h.SessionId, AgentKind = AgentKind.Codex,
            Title = "working delegate", Goal = "Check the rows", Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code, ModelLevel = AgentModelLevel.High, Workspace = WorkspaceMode.Shared,
            WorkingDirectory = h.Bridge.TempRoot, Status = AgentTaskStatus.Working,
            CreatedAt = h.Bridge.Now, DispatchedAt = h.Bridge.Now,
        });
        await db.SaveChangesAsync();
        return id;
    }
}
