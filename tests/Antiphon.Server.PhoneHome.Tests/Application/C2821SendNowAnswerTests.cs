using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2821. What the caller of "send now" hears when Claude's screen could not be read. Before the typing, nothing
/// was sent: the answer was a 200 whose hold nobody showed, and the message was lost. After it, it may have arrived.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class C2821SendNowAnswerTests
{
    private const string Body = "the prompt that a person sends now";

    [Test]
    public async Task C2821_A_message_held_before_the_typing_says_that_nothing_was_sent()
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false, queueClockSpeed: 5);
        using var http = h.Http;
        h.Bridge.Adapter.ObserveDialogFailure = _ => new HttpRequestException("the runner is slow");

        var problem = await PostAsync(h, http, HttpStatusCode.ServiceUnavailable);

        problem.GetProperty("code").GetString().ShouldBe("input_not_sent");
        var detail = problem.GetProperty("detail").GetString()!;
        detail.ShouldStartWith("Nothing was sent. Claude dialog snapshot unavailable.");
        detail.ShouldContain("not queued");
        h.Bridge.Adapter.Inputs.ShouldBeEmpty();
        (await h.RowsAsync()).ShouldBeEmpty();
    }

    /// <summary>The runner refuses with a code. A person reads a sentence.</summary>
    [Test]
    [Arguments(ConditionalInputOutcomes.ModalBlocked, "A dialog or a question is open in the session.")]
    [Arguments(ConditionalInputOutcomes.ObservationUnknown, "The screen of the session could not be read.")]
    public async Task C2821_The_reason_is_a_sentence(string reason, string sentence)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false, queueClockSpeed: 5);
        using var http = h.Http;
        h.Bridge.Adapter.ConditionalOutcomeOverride = reason;

        var problem = await PostAsync(h, http, HttpStatusCode.ServiceUnavailable);

        problem.GetProperty("detail").GetString()!.ShouldStartWith($"Nothing was sent. {sentence}");
    }

    [Test]
    public async Task C2821_A_message_held_after_the_typing_says_do_not_send_it_again()
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false, queueClockSpeed: 5);
        using var http = h.Http;
        h.Bridge.Adapter.BeforeConditionalAdmission = (request, _) =>
        {
            if (request.Input == "\r")
                h.Bridge.Adapter.ConditionalOutcomeOverride = ConditionalInputOutcomes.ObservationUnknown;
            return Task.CompletedTask;
        };

        var problem = await PostAsync(h, http, HttpStatusCode.Conflict);

        problem.GetProperty("code").GetString().ShouldBe("input_delivery_unknown");
        problem.GetProperty("detail").GetString()!.ShouldContain("Do not send it again");
        h.Bridge.Adapter.Inputs.ShouldBe([Body]);
        var row = (await h.RowsAsync()).ShouldHaveSingleItem("the queue finishes it");
        (row.Body, row.Status, row.DeliveryVerdict).ShouldBe((Body, QueuedMessageStatus.Sent, null));
    }

    private static async Task<JsonElement> PostAsync(PhoneHomeOutageHarness h, HttpClient http, HttpStatusCode expected)
    {
        using var answer = await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/messages", new { body = Body, mode = "Now" });
        var text = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.ShouldBe(expected, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }
}
