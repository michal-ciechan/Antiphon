using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Messaging;
using Antiphon.Messaging.Slack;
using Antiphon.Messaging.Tests.FakeSlack;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>The trusted gateway of these tests and its HMAC secret (a test value, not a real credential).</summary>
    internal const string ChatGateway = "gw-test";
    internal const string ChatSecret = "test-only-signing-secret";

    /// <summary>
    /// GitHub #183 phase 2 acceptance, through the real review steps, the asks, the real Slack adapter and a fake Slack: lee links
    /// a Slack account with a one-time code (/link), and the gate's ask reaches it as a message with the gate's buttons. A press
    /// from an unlinked account is refused with how to link; a press from a linked account that is not asked (mallory) is refused
    /// with who can act; a press through an untrusted gateway or with a bad signature is dropped; nothing changes for any of them.
    /// The explain button answers in the thread. lee's accept opens the gate, the run continues, and the Slack message is edited in
    /// place (chat.update, the buttons gone). A redelivered press is ignored, and a second press gets "already answered by X at T".
    /// </summary>
    [Test]
    public async Task A_gate_ask_reaches_the_linked_slack_account_and_accept_from_it_opens_the_gate_and_edits_the_message()
    {
        const int number = 18302;
        factory.Host.Open(number, "Change the lease contract over chat", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();
        await using var slack = new FakeSlackServer();
        await slack.StartAsync();
        slack.RegisterUser("U0LEE", "lee", displayName: "Lee");
        slack.RegisterUser("U0MAL", "mallory", displayName: "Mallory");
        slack.RegisterUser("U0EVE", "eve", displayName: "Eve");
        await using var adapter = new SlackChannelAdapter(new HttpClient(), new SlackSettings
        {
            ApiBaseUrl = slack.ApiBaseUrl, BotToken = slack.BotToken, AppToken = slack.AppToken, ErrorBackoffSeconds = 0,
        }, NullLogger<SlackChannelAdapter>.Instance);

        // The class shares one database: lee starts with no chat link, so the gate's ask has no copy but the Slack one linked below.
        (await AsAsync(client, HttpMethod.Get, "/api/asks/links", "lee")).EnumerateArray().ShouldBeEmpty("a test that links lee unlinks it");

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
        var askId = (await AsAsync(client, HttpMethod.Get, "/api/asks", "lee")).EnumerateArray()
            .Single(a => a.GetProperty("subject").GetProperty("id").GetString() == gateId).GetProperty("id").GetString()!;

        // lee links a Slack account: a one-time code from Antiphon, sent as /link from the Slack DM.
        var leeCode = await LinkCodeAsync(client, "lee");
        var mark = factory.Messaging.SentReplies.Count;
        slack.EnqueueMessage("D0LEE", "U0LEE", $"/link {leeCode}", channelType: "im");
        (await InboundAsync(await FromSlackAsync(adapter))).ShouldBeTrue();
        var sent = SentSince(mark);
        sent.ShouldContain(r => r.Channel == "slack" && r.ConversationId == "D0LEE" && r.Text!.StartsWith("Linked to Antiphon as lee."));
        var links = await AsAsync(client, HttpMethod.Get, "/api/asks/links", "lee");
        var link = links.EnumerateArray().ShouldHaveSingleItem();
        (link.GetProperty("provider").GetString(), link.GetProperty("providerUserId").GetString(), link.GetProperty("workspace").GetString(),
            link.GetProperty("enabled").GetBoolean()).ShouldBe(("slack", "U0LEE", "T0TESTTEAM", true));

        // The gate's ask reached lee's Slack with its actions: buttons for the ones that need no reason, commands for the rest.
        var askReply = sent.Single(r => r.Ask?.Id == askId);
        (askReply.ConversationId, askReply.Kind, askReply.EditMessageId).ShouldBe(("D0LEE", ChannelReplyKind.Question, null));
        askReply.Actions!.Select(a => a.Id).ShouldBe(["accept", "reject", "explain", "defer"]);
        askReply.Text!.ShouldContain($"acme/widgets#{number}: approval gate - Change the lease contract over chat");
        askReply.Text.ShouldContain("/accept · /reject <reason> · /explain · /defer <time> · /help");
        await DeliverAsync(adapter, sent);
        var posted = slack.SentMessages.Single(m => m.RawBody!.ToJsonString().Contains($"{askId}|"));
        var buttons = posted.RawBody!["blocks"]!.AsArray().Single(b => (string?)b!["type"] == "actions")!["elements"]!.AsArray();
        buttons.Select(b => (string)b!["action_id"]!).ShouldBe(["ask:accept", "ask:explain"]);
        var accept = (string)buttons[0]!["value"]!;
        var explain = (string)buttons[1]!["value"]!;
        accept.ShouldStartWith($"{askId}|");

        // An unlinked Slack account presses accept: told how to link; nothing changes.
        mark = factory.Messaging.SentReplies.Count;
        slack.EnqueueBlockAction("D0EVE", "U0EVE", posted.Ts!, "ask:accept", accept);
        (await InboundAsync(await FromSlackAsync(adapter))).ShouldBeTrue();
        var unlinked = SentSince(mark).ShouldHaveSingleItem().Text!;
        unlinked.ShouldStartWith("This Slack account is not linked to an Antiphon login, so nothing was done.");
        unlinked.ShouldContain("open Inbox > Chat accounts (https://antiphon.test/inbox)", Case.Sensitive, "the grill's Q3: Antiphon has no Profile page");

        // A linked account that is not asked (mallory): refused with who can act; nothing changes.
        var malloryCode = await LinkCodeAsync(client, "mallory");
        slack.EnqueueMessage("D0MAL", "U0MAL", $"/link {malloryCode}", channelType: "im");
        (await InboundAsync(await FromSlackAsync(adapter))).ShouldBeTrue();
        mark = factory.Messaging.SentReplies.Count;
        slack.EnqueueBlockAction("D0MAL", "U0MAL", posted.Ts!, "ask:accept", accept);
        (await InboundAsync(await FromSlackAsync(adapter))).ShouldBeTrue();
        SentSince(mark).ShouldHaveSingleItem().Text!.ShouldContain("mallory is not asked here (who can act: lee)");

        // lee's press through an untrusted gateway, or with a signature that does not match: dropped, no reply.
        mark = factory.Messaging.SentReplies.Count;
        slack.EnqueueBlockAction("D0LEE", "U0LEE", posted.Ts!, "ask:accept", accept);
        (await InboundAsync(await FromSlackAsync(adapter, gateway: "gw-rogue"))).ShouldBeTrue();
        slack.EnqueueBlockAction("D0LEE", "U0LEE", posted.Ts!, "ask:accept", accept);
        (await InboundAsync(await FromSlackAsync(adapter, secret: "not-the-secret"))).ShouldBeTrue();
        SentSince(mark).ShouldBeEmpty();
        run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        run.GetProperty("status").GetString().ShouldBe("AtGate");
        OpenGate(run, "ApprovalGate").GetProperty("id").GetString().ShouldBe(gateId);
        (await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "lee")).GetProperty("state").GetString().ShouldBe("Open");

        // The explain button: the run's helper answers, in the reply to lee.
        factory.Completions.Prompted = (request, options, _) => Task.FromResult<CompletionResult?>(request.CorrelationId == $"ask-{askId}"
            ? new CompletionResult("It changes an external contract.", new DecisionUsage(40, 20), 0m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", "helper-scripted"))
            : null);
        try
        {
            mark = factory.Messaging.SentReplies.Count;
            slack.EnqueueBlockAction("D0LEE", "U0LEE", posted.Ts!, "ask:explain", explain);
            (await InboundAsync(await FromSlackAsync(adapter))).ShouldBeTrue();
            var explained = SentSince(mark).Where(r => r.Ask is null).ShouldHaveSingleItem();
            explained.Text.ShouldBe("Explanation (review helper (helper-scripted)): It changes an external contract.");
            explained.ReplyToMessageId.ShouldBe(posted.Ts, "the answer goes in the ask message's thread");
        }
        finally
        {
            factory.Completions.Prompted = null;
        }

        // lee accepts from Slack: the gate opens, the run continues, and the Slack message is edited in place without buttons.
        mark = factory.Messaging.SentReplies.Count;
        slack.EnqueueBlockAction("D0LEE", "U0LEE", posted.Ts!, "ask:accept", accept);
        var press = await FromSlackAsync(adapter);
        (await InboundAsync(press)).ShouldBeTrue();
        sent = SentSince(mark);
        sent.Where(r => r.Ask is null).ShouldHaveSingleItem().Text.ShouldBe("Gate approved by lee; the run continues.");
        var edit = sent.Single(r => r.Ask?.Id == askId);
        (edit.EditMessageId, edit.Kind).ShouldBe((posted.Ts, ChannelReplyKind.Answer));
        edit.Actions.ShouldNotBeNull().ShouldBeEmpty();
        edit.Text!.ShouldContain("Answered by lee at ");
        await DeliverAsync(adapter, sent);
        var updated = slack.UpdatedMessages.Where(u => u.Ts == posted.Ts).ShouldHaveSingleItem();
        updated.Text!.ShouldContain("Answered by lee at ");
        updated.RawBody!["blocks"]!.AsArray().ShouldNotContain(b => (string?)b!["type"] == "actions");
        run = await WaitForGateAsync(client, id, "MergeGate");
        run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("id").GetString() == gateId).GetProperty("decidedBy").GetString().ShouldBe("lee");
        var answered = await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "lee");
        (answered.GetProperty("state").GetString(), answered.GetProperty("answeredBy").GetString()).ShouldBe(("Answered", "lee"));

        // The same press redelivered is ignored; a second press gets "already answered by X at T".
        mark = factory.Messaging.SentReplies.Count;
        (await InboundAsync(press)).ShouldBeTrue();
        SentSince(mark).ShouldBeEmpty();
        slack.EnqueueBlockAction("D0LEE", "U0LEE", posted.Ts!, "ask:accept", accept);
        (await InboundAsync(await FromSlackAsync(adapter))).ShouldBeTrue();
        SentSince(mark).ShouldHaveSingleItem().Text!.ShouldStartWith("Already answered by lee at ");

        // Every refusal is in the ask's thread, with the chat channel.
        var refusals = await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "lee");
        refusals.GetProperty("thread").EnumerateArray().Where(t => t.GetProperty("kind").GetString() == "refusal")
            .Select(t => $"{t.GetProperty("author").GetString()}@{t.GetProperty("channel").GetString()}")
            .ShouldBe(["slack:U0EVE@slack", "mallory@slack", "lee@slack"]);

        // The link is revocable: after it, lee's account is unlinked again.
        using (var revoke = Request(HttpMethod.Delete, $"/api/asks/links/{link.GetProperty("id").GetString()}", "lee", new { }))
        using (var revoked = await client.SendAsync(revoke))
            revoked.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await AsAsync(client, HttpMethod.Get, "/api/asks/links", "lee")).EnumerateArray().ShouldBeEmpty();
    }

    private static async Task<string> LinkCodeAsync(HttpClient client, string viewer)
    {
        using var request = Request(HttpMethod.Post, "/api/asks/links/code", viewer, new { });
        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var code = body.GetProperty("code").GetString()!;
        code.Length.ShouldBe(8);
        body.GetProperty("instructions").GetString()!.ShouldContain("Inbox > Chat accounts");
        return code;
    }

    /// <summary>The next message the Slack adapter receives, stamped as the gateway's ingress would (its id and signature).</summary>
    private static async Task<ChannelMessage> FromSlackAsync(SlackChannelAdapter adapter, string gateway = ChatGateway, string secret = ChatSecret)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var message in adapter.ReceiveAsync(cts.Token))
            return ChannelSignature.Stamp(message, gateway, secret);
        throw new TimeoutException("The fake Slack delivered nothing.");
    }

    private async Task<bool> InboundAsync(ChannelMessage message)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AskChatService>().HandleInboundAsync(message, CancellationToken.None);
    }

    private List<ChannelReply> SentSince(int mark) => factory.Messaging.SentReplies.Skip(mark).ToList();

    /// <summary>What the gateway's outbound does: each Slack reply through the adapter, against the fake Slack.</summary>
    private static async Task DeliverAsync(SlackChannelAdapter adapter, IEnumerable<ChannelReply> replies)
    {
        foreach (var reply in replies.Where(r => r.Channel == "slack"))
            (await adapter.SendAsync(reply, CancellationToken.None)).Ok.ShouldBeTrue();
    }
}
