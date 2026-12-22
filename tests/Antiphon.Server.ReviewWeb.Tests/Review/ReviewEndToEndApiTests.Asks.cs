using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #183 phase 1 acceptance, through the real steps and the HTTP API: a review run opens a human gate and an ask reaches
    /// the approver's Antiphon inbox with the gate's actions; <c>/explain</c> returns the run helper's answer (a scripted completion,
    /// never a real model) in the ask's thread; the same <c>/accept</c> from someone who is not asked is refused with who can act,
    /// and nothing changes; <c>/accept</c> from the approver opens the gate and the run continues to its merge gate; a second
    /// <c>/accept</c> gets "already answered by X at T". The refusals are in the thread, and the merge gate opens its own ask.
    /// </summary>
    [Test]
    public async Task A_gate_ask_reaches_the_approvers_inbox_explains_in_its_thread_and_accept_opens_the_gate_once()
    {
        const int number = 18301;
        factory.Host.Open(number, "Change the lease contract", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        string id;
        using (var start = Request(HttpMethod.Post, "/api/review-runs", "lee", new { host = "GitHub", repo = "acme/widgets", prNumber = number }))
        using (var created = await client.SendAsync(start))
        {
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        }

        var run = await WaitForGateAsync(client, id, "ApprovalGate");
        var gateId = OpenGate(run, "ApprovalGate").GetProperty("id").GetString()!;
        await SweepAsksAsync();

        // The ask is in lee's inbox (lee started the review; dana, the author, is never asked) with the gate's actions.
        var inbox = await AsAsync(client, HttpMethod.Get, "/api/asks", "lee");
        var listed = inbox.EnumerateArray().Single(a => a.GetProperty("subject").GetProperty("id").GetString() == gateId);
        var askId = listed.GetProperty("id").GetString()!;
        listed.GetProperty("kind").GetString().ShouldBe("review-gate");
        listed.GetProperty("title").GetString().ShouldBe($"acme/widgets#{number}: approval gate - Change the lease contract");
        listed.GetProperty("canAct").GetBoolean().ShouldBeTrue();
        listed.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("command").GetString())
            .ShouldBe(["/accept", "/reject <reason>", "/explain", "/defer <time>", "/help"]);
        listed.GetProperty("recipients").EnumerateArray().Select(r => $"{r.GetProperty("login").GetString()}: {r.GetProperty("reason").GetString()}")
            .ShouldBe(["lee: started the review"]);
        (await AsAsync(client, HttpMethod.Get, "/api/asks", "dana")).EnumerateArray()
            .ShouldNotContain(a => a.GetProperty("id").GetString() == askId, "the author is not asked");
        var detail = await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "lee");
        detail.GetProperty("body").GetString()!.ShouldContain("external contract");

        // /explain: the run's helper answers in the thread.
        factory.Completions.Prompted = (request, options, _) => Task.FromResult<CompletionResult?>(request.CorrelationId == $"ask-{askId}"
            ? new CompletionResult("A person is needed because the change touches an external contract (5 of 5).", new DecisionUsage(40, 20), 0m,
                "actual", new DecisionServedBy(options.ProviderId, "Http", "helper-scripted"))
            : null);
        try
        {
            var explained = await ActAsync(client, askId, "lee", "/explain");
            explained.GetProperty("applied").GetBoolean().ShouldBeFalse();
            explained.GetProperty("reply").GetString().ShouldBe("The agent answered in this thread.");
            var thread = explained.GetProperty("ask").GetProperty("thread").EnumerateArray().ToList();
            thread.Single(t => t.GetProperty("kind").GetString() == "prompt").GetProperty("pending").GetBoolean().ShouldBeFalse();
            var reply = thread.Single(t => t.GetProperty("kind").GetString() == "reply");
            reply.GetProperty("text").GetString().ShouldBe("A person is needed because the change touches an external contract (5 of 5).");
            reply.GetProperty("author").GetString().ShouldBe("review helper (helper-scripted)");
            factory.Completions.Requests.ShouldContain(r => r.CorrelationId == $"ask-{askId}" && r.Inputs.Any(i => i.Body.Contains("external contract")));
        }
        finally
        {
            factory.Completions.Prompted = null;
        }

        // Someone who is not asked: refused with who can act, and nothing changes.
        using (var refused = await SendActAsync(client, askId, "mallory", "/accept"))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            var problem = await refused.Content.ReadAsStringAsync();
            problem.ShouldContain("mallory is not asked here (who can act: lee)");
        }

        run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        run.GetProperty("status").GetString().ShouldBe("AtGate");
        OpenGate(run, "ApprovalGate").GetProperty("id").GetString().ShouldBe(gateId);
        (await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "lee")).GetProperty("state").GetString().ShouldBe("Open");

        // The approver accepts: the gate opens and the run continues to its merge gate.
        var accepted = await ActAsync(client, askId, "lee", "/accept");
        accepted.GetProperty("applied").GetBoolean().ShouldBeTrue();
        accepted.GetProperty("reply").GetString().ShouldBe("Gate approved by lee; the run continues.");
        var after = accepted.GetProperty("ask");
        (after.GetProperty("state").GetString(), after.GetProperty("answeredBy").GetString(), after.GetProperty("answerActionId").GetString())
            .ShouldBe(("Answered", "lee", "accept"));
        after.GetProperty("canAct").GetBoolean().ShouldBeFalse();
        run = await WaitForGateAsync(client, id, "MergeGate");
        run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("id").GetString() == gateId).GetProperty("decidedBy").GetString().ShouldBe("lee");

        // A second /accept: already answered by lee at T.
        using (var again = await SendActAsync(client, askId, "lee", "/accept"))
        {
            again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await again.Content.ReadAsStringAsync()).ShouldContain("Already answered by lee at ");
        }

        var final = await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "lee");
        final.GetProperty("thread").EnumerateArray().Where(t => t.GetProperty("kind").GetString() == "refusal")
            .Select(t => t.GetProperty("author").GetString()).ShouldBe(["mallory", "lee"]);
        (await AsAsync(client, HttpMethod.Get, "/api/asks?state=history", "lee")).EnumerateArray()
            .ShouldContain(a => a.GetProperty("id").GetString() == askId);

        // The merge gate opens its own ask, whose accept merges: it asks for a confirmation and is UI-only for chat.
        await SweepAsksAsync();
        var mergeGateId = OpenGate(run, "MergeGate").GetProperty("id").GetString();
        var mergeAsk = (await AsAsync(client, HttpMethod.Get, "/api/asks", "lee")).EnumerateArray()
            .Single(a => a.GetProperty("subject").GetProperty("id").GetString() == mergeGateId);
        var mergeAccept = mergeAsk.GetProperty("actions")[0];
        (mergeAccept.GetProperty("confirm").GetBoolean(), mergeAccept.GetProperty("uiOnly").GetBoolean()).ShouldBe((true, true));
    }

    /// <summary>
    /// Sweeps until a sweep changes nothing. One sweep opens asks for the 50 oldest open gates without one, and the class's tests share
    /// a database that earlier tests leave open gates in, so a single sweep could miss this test's gate (the C226 flake).
    /// </summary>
    private async Task SweepAsksAsync()
    {
        await using var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), AskService.System);
        var asks = scope.ServiceProvider.GetRequiredService<AskService>();
        for (var sweep = 0; sweep < 50 && await asks.SweepAsync(CancellationToken.None) > 0; sweep++)
        {
        }
    }

    private static async Task<JsonElement> AsAsync(HttpClient client, HttpMethod method, string path, string viewer)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(ReviewViewer.HeaderName, viewer);
        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<HttpResponseMessage> SendActAsync(HttpClient client, string askId, string viewer, string text)
    {
        using var request = Request(HttpMethod.Post, $"/api/asks/{askId}/act", viewer, new { text, channel = "inbox" });
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ActAsync(HttpClient client, string askId, string viewer, string text)
    {
        using var response = await SendActAsync(client, askId, viewer, text);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
