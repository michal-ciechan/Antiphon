using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2807. The raw terminal input and the review comment on a card write to the session without its queue. Their
/// answers to a lost delivery are those of CARD-2797, instead of the generic 500.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class C2807DirectInputAnswerTests
{
    private const string Text = "the text that was typed once";

    [Test]
    [Arguments("input", Text, "text-timeout")]
    [Arguments("input", Text, "text-lost")]
    [Arguments("input", "\u001b", "text-timeout")] // Here the Esc is what the caller sent.
    [Arguments("comment", Text, "text-timeout")]
    [Arguments("comment", Text, "enter-timeout")]
    [Arguments("comment", Text, "enter-lost")]
    [Arguments("comment", Text, "enter-refused")] // The text before it stays in the composer.
    [Arguments("comment", Text, "enter-withheld")]
    [Arguments("comment", Text, "enter-unreachable")]
    [Arguments("comment", Text, "enter-closed")] // Only the Enter did not leave.
    public async Task C2807_An_unknown_delivery_says_do_not_send_it_again(string route, string text, string cause)
    {
        await using var h = await CreateAsync();
        using var http = h.Http;
        h.Bridge.Adapter.BeforeInput = (input, _) =>
            cause.StartsWith("text") || input == "\r" ? Task.FromException(Failure(cause)) : Task.CompletedTask;

        var (status, code, detail) = await PostAsync(h, http, route, text);

        status.ShouldBe(HttpStatusCode.Conflict, detail);
        code.ShouldBe("input_delivery_unknown");
        detail.ShouldContain("Do not send it again");
        h.Bridge.Adapter.Inputs.Count.ShouldBe(cause.StartsWith("text") ? 0 : 1); // The fake keeps no input that failed.
        await NothingIsSavedAsync(h, route, detail);
    }

    [Test]
    [Arguments("input", "text-refused")]
    [Arguments("input", "text-closed")]
    [Arguments("input", "text-limit")]
    [Arguments("input", "text-ineligible")]
    [Arguments("comment", "text-refused")]
    [Arguments("comment", "text-closed")]
    [Arguments("comment", "text-limit")]
    [Arguments("comment", "text-ineligible")]
    public async Task C2807_A_delivery_that_never_left_says_that_nothing_was_sent(string route, string cause)
    {
        await using var h = await CreateAsync();
        using var http = h.Http;
        h.Bridge.Adapter.BeforeInput = (_, _) => Task.FromException(Failure(cause));

        var (status, code, detail) = await PostAsync(h, http, route, Text);

        status.ShouldBe(HttpStatusCode.ServiceUnavailable, detail);
        code.ShouldBe("input_not_sent");
        detail.ShouldStartWith("Nothing was sent.");
        detail.ShouldNotContain("Do not send it again");
        h.Bridge.Adapter.Inputs.ShouldBeEmpty();
        await NothingIsSavedAsync(h, route, detail);
    }

    [Test]
    [Arguments("input")]
    [Arguments("comment")]
    public async Task C2815_A_text_that_is_too_long_says_that_a_second_try_does_not_help(string route)
    {
        await using var h = await CreateAsync();
        using var http = h.Http;
        h.Bridge.Adapter.BeforeInput = (_, _) => Task.FromException(new PhoneHomeTransportException(
            PhoneHomeProblemTypes.MessageTooLarge, "UTF-8 message exceeded 16777216 bytes."));

        var (status, code, detail) = await PostAsync(h, http, route, Text);

        status.ShouldBe(HttpStatusCode.RequestEntityTooLarge, detail);
        code.ShouldBe("input_too_long");
        detail.ShouldContain("Nothing was sent, and sending it again does not help.");
        detail.ShouldNotContain("later");
        h.Bridge.Adapter.Inputs.ShouldBeEmpty();
        h.Runtime.HasPendingTerminalInput(h.SessionId).ShouldBeFalse();
        await NothingIsSavedAsync(h, route, detail);
    }

    /// <summary>Control. A refusal before the text keeps its own answer: sending it again is right.</summary>
    [Test]
    [Arguments("input")]
    [Arguments("comment")]
    public async Task C2807_A_refusal_before_the_text_and_a_delivery_keep_their_answers(string route)
    {
        await using var h = await CreateAsync();
        using var http = h.Http;
        h.Bridge.Adapter.BeforeInput = (_, _) => Task.FromException(Failure("text-withheld"));

        var refused = await PostAsync(h, http, route, Text);

        refused.Status.ShouldBe(HttpStatusCode.Conflict);
        refused.Code.ShouldBe("provider_dialog_" + ConditionalInputOutcomes.ModalBlocked);

        h.Bridge.Adapter.BeforeInput = null;
        (await PostAsync(h, http, route, Text)).Status.ShouldBe(route == "input" ? HttpStatusCode.NoContent : HttpStatusCode.Accepted);
        h.Bridge.Adapter.Inputs.Count(i => i.Contains(Text)).ShouldBe(1);
    }

    private static async Task NothingIsSavedAsync(PhoneHomeOutageHarness h, string route, string detail)
    {
        (await h.RowsAsync()).ShouldBeEmpty();
        if (route != "comment")
            return;
        detail.ShouldContain("The comment is not saved on the card.");
        await using var db = h.Db();
        (await db.CardComments.CountAsync(c => c.CardId == h.CardId)).ShouldBe(0);
    }

    private static Exception Failure(string cause) => cause[(cause.IndexOf('-') + 1)..] switch
    {
        "timeout" => new TimeoutException("no answer to Input"),
        "lost" => new PhoneHomeTransportException(PhoneHomeProblemTypes.ConnectionClosedInFlight, "closed while Input was in flight"),
        "refused" => new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"),
        "closed" => new PhoneHomeTransportException(PhoneHomeProblemTypes.ConnectionClosedBeforeSend, "closed before Input was sent"),
        "limit" => new PhoneHomeTransportException(PhoneHomeProblemTypes.RequestLimit, "In-flight request limit reached."),
        "ineligible" => new InvalidOperationException(Antiphon.Server.Application.Services.PhoneHomeTransportLoss.NotDispatchEligibleMessage),
        "withheld" => new Antiphon.Server.Application.Services.ProviderDialogInputRefusedException(ConditionalInputOutcomes.ModalBlocked),
        "unreachable" => new ServiceUnavailableException(
            "The runner has lost its connection to the terminal host. Nothing was sent.", HerdrProblemTypes.Unreachable),
        _ => throw new ArgumentOutOfRangeException(nameof(cause)),
    };

    private static async Task<(HttpStatusCode Status, string? Code, string Detail)> PostAsync(
        PhoneHomeOutageHarness h, HttpClient http, string route, string text)
    {
        using var answer = route == "input"
            ? await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/input", new { input = text })
            : await http.PostAsJsonAsync($"/api/cards/{h.CardId}/comments", new { message = text });
        var body = await answer.Content.ReadAsStringAsync();
        if (answer.IsSuccessStatusCode)
            return (answer.StatusCode, null, body);
        var problem = JsonDocument.Parse(body).RootElement;
        return (answer.StatusCode, problem.TryGetProperty("code", out var code) ? code.GetString() : null,
            problem.TryGetProperty("detail", out var detail) ? detail.GetString() ?? "" : body);
    }

    private static async Task<PhoneHomeOutageHarness> CreateAsync()
    {
        var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        // Codex: its input is written without the dialog guard of Claude, so the failure is the exception of the write.
        h.Bridge.Adapter.CodexComposerChrome = true;
        h.Bridge.Adapter.DialogGuardEnabled = h.Bridge.Adapter.ClaudeComposerChrome = false;
        await using var db = h.Db();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, AgentKind.Codex));
        await db.Cards.Where(c => c.Id == h.CardId)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.OwnerSessionId, h.SessionId));
        return h;
    }
}
