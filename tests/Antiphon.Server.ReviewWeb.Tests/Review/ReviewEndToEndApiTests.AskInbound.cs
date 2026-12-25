using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Messaging.Slack;
using Antiphon.Messaging.Tests.FakeSlack;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #225 acceptance: on a host with no channel bridge, <see cref="AskInboundHostedService"/> reads <c>channels.inbound</c> (a
    /// fake broker) and hands ask traffic to the asks. lee's <c>/link</c> from Slack links the account and the bot answers; the open gate's
    /// ask then reaches that account on the outbound topic; the gateway's delivery receipt sets the delivery's message id; lee's accept
    /// press opens the gate and the message is edited in place. A message that is not ask traffic is acknowledged and dropped, with no
    /// <c>ChatChannel</c> row. Every message is acknowledged (its offset committed) after the asks return.
    /// </summary>
    [Test]
    public async Task C225_Without_the_channel_bridge_the_ask_consumer_links_delivers_applies_presses_and_drops_other_traffic()
    {
        const int number = 22501;
        factory.Host.Open(number, "Change the lease contract over chat, review-only", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();
        await using var slack = new FakeSlackServer();
        await slack.StartAsync();
        slack.RegisterUser("U2LEE", "lee", displayName: "Lee");
        await using var adapter = new SlackChannelAdapter(new HttpClient(), new SlackSettings
        {
            ApiBaseUrl = slack.ApiBaseUrl, BotToken = slack.BotToken, AppToken = slack.AppToken, ErrorBackoffSeconds = 0,
        }, NullLogger<SlackChannelAdapter>.Instance);
        // Its own Slack ids: the fake Slack numbers messages alike in every test, and receipts are de-duplicated per conversation.
        (await AsAsync(client, HttpMethod.Get, "/api/asks/links", "lee")).EnumerateArray().ShouldBeEmpty("a test that links lee unlinks it");

        var id = await StartRunAsync(client, number);
        var run = await WaitForGateAsync(client, id, "ApprovalGate");
        var gateId = OpenGate(run, "ApprovalGate").GetProperty("id").GetString()!;
        await SweepAsksAsync();
        var askId = (await AsAsync(client, HttpMethod.Get, "/api/asks", "lee")).EnumerateArray()
            .Single(a => a.GetProperty("subject").GetProperty("id").GetString() == gateId).GetProperty("id").GetString()!;

        var inbound = new FakeAntiphonMessagingClient();
        var consumer = new AskInboundHostedService(inbound, factory.Services.GetRequiredService<IServiceScopeFactory>(),
            factory.Services.GetRequiredService<IOptions<AskSettings>>(), TimeProvider.System, NullLogger<AskInboundHostedService>.Instance);
        await consumer.StartAsync(CancellationToken.None);
        try
        {
            // /link from the Slack DM, through the consumer: linked, and the bot answers.
            var code = await LinkCodeAsync(client, "lee");
            var mark = factory.Messaging.SentReplies.Count;
            slack.EnqueueMessage("D2LEE", "U2LEE", $"/link {code}", channelType: "im");
            await ThroughConsumerAsync(inbound, await FromSlackAsync(adapter));
            var sent = SentSince(mark);
            sent.ShouldContain(r => r.Channel == "slack" && r.ConversationId == "D2LEE" && r.Text!.StartsWith("Linked to Antiphon as lee."));

            // The open review-gate ask then reaches that account on the outbound topic.
            var askReply = sent.Single(r => r.Ask?.Id == askId);
            (askReply.ConversationId, askReply.Kind).ShouldBe(("D2LEE", ChannelReplyKind.Question));
            await DeliverAsync(adapter, sent);
            var posted = slack.SentMessages.Single(m => m.RawBody!.ToJsonString().Contains($"{askId}|"));

            // The gateway's delivery receipt sets the delivery's message id.
            await ThroughConsumerAsync(inbound, Receipt("slack", "D2LEE", askId, askReply.Ask!.Version, posted.Ts!));
            await using (var scope = factory.Services.CreateAsyncScope())
                (await scope.ServiceProvider.GetRequiredService<IAskChatStore>().ListDeliveriesAsync(Guid.Parse(askId), CancellationToken.None))
                    .Single(d => d.ConversationId == "D2LEE").ChannelMessageId.ShouldBe(posted.Ts);

            // lee presses accept: applied as lee, the gate opens, and the message is edited in place.
            var accept = (string)posted.RawBody!["blocks"]!.AsArray().Single(b => (string?)b!["type"] == "actions")!["elements"]!.AsArray()[0]!["value"]!;
            mark = factory.Messaging.SentReplies.Count;
            slack.EnqueueBlockAction("D2LEE", "U2LEE", posted.Ts!, "ask:accept", accept);
            await ThroughConsumerAsync(inbound, await FromSlackAsync(adapter));
            sent = SentSince(mark);
            sent.Where(r => r.Ask is null).ShouldHaveSingleItem().Text.ShouldBe("Gate approved by lee; the run continues.");
            sent.Single(r => r.Ask?.Id == askId).EditMessageId.ShouldBe(posted.Ts);
            run = await WaitForGateAsync(client, id, "MergeGate");
            run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("id").GetString() == gateId).GetProperty("decidedBy").GetString().ShouldBe("lee");

            // A message that is not ask traffic: acknowledged and dropped, no reply, no ChatChannel row.
            mark = factory.Messaging.SentReplies.Count;
            slack.EnqueueMessage("D2LEE", "U2LEE", "hello, is anyone there?", channelType: "im");
            await ThroughConsumerAsync(inbound, await FromSlackAsync(adapter));
            SentSince(mark).ShouldBeEmpty();
            await using (var scope = factory.Services.CreateAsyncScope())
                (await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatChannels.AsNoTracking()
                    .CountAsync(c => c.Provider == "slack" && c.ExternalId == "D2LEE")).ShouldBe(0, "no channel catalog row without the bridge");
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
            foreach (var link in (await AsAsync(client, HttpMethod.Get, "/api/asks/links", "lee")).EnumerateArray())
            {
                using var revoke = Request(HttpMethod.Delete, $"/api/asks/links/{link.GetProperty("id").GetString()}", "lee", new { });
                using var revoked = await client.SendAsync(revoke);
            }
        }
    }

    /// <summary>
    /// GitHub #225 (optional, same area): an instance administrator links a chat account directly (<c>POST /api/asks/links</c>), for a
    /// host where nobody can message the bot. A person who is not an administrator is refused; an untrusted gateway is refused. The link
    /// is recorded like a <c>/link</c> link (an inbound receipt with outcome <c>admin-link</c>) and listed for the login.
    /// </summary>
    [Test]
    public async Task C225_An_instance_administrator_links_a_chat_account_without_link_and_others_cannot()
    {
        using var client = factory.CreateClient();
        var review = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var editors = review.WorkflowEditors.ToList();
        var body = new { provider = "slack", workspace = "T0TESTTEAM", providerUserId = "U0NOVA", conversationId = "D0NOVA", gatewayId = ChatGateway, login = "nova",
            displayName = "Nova" };
        try
        {
            review.WorkflowEditors.Clear();
            review.WorkflowEditors.Add("ops");
            using (var refused = Request(HttpMethod.Post, "/api/asks/links", "mallory", body))
            using (var response = await client.SendAsync(refused))
            {
                response.StatusCode.ShouldBe(HttpStatusCode.Forbidden, await response.Content.ReadAsStringAsync());
                (await response.Content.ReadAsStringAsync()).ShouldContain("ask_link_admin_required");
            }

            using (var rogue = Request(HttpMethod.Post, "/api/asks/links", "ops", body with { gatewayId = "gw-rogue" }))
            using (var response = await client.SendAsync(rogue))
                response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await response.Content.ReadAsStringAsync());

            using (var create = Request(HttpMethod.Post, "/api/asks/links", "ops", body))
            using (var response = await client.SendAsync(create))
            {
                response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
                var link = await response.Content.ReadFromJsonAsync<JsonElement>();
                (link.GetProperty("provider").GetString(), link.GetProperty("providerUserId").GetString(), link.GetProperty("conversationId").GetString(),
                    link.GetProperty("enabled").GetBoolean()).ShouldBe(("slack", "U0NOVA", "D0NOVA", true));
            }

            var listed = (await AsAsync(client, HttpMethod.Get, "/api/asks/links", "nova")).EnumerateArray().ShouldHaveSingleItem();
            listed.GetProperty("displayName").GetString().ShouldBe("Nova");
            await using (var scope = factory.Services.CreateAsyncScope())
                (await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<Antiphon.Server.Domain.Entities.AskInboundReceipt>().AsNoTracking()
                    .CountAsync(r => r.Outcome == "admin-link" && r.ProviderUserId == "U0NOVA")).ShouldBe(1);
        }
        finally
        {
            review.WorkflowEditors.Clear();
            review.WorkflowEditors.AddRange(editors);
            foreach (var link in (await AsAsync(client, HttpMethod.Get, "/api/asks/links", "nova")).EnumerateArray())
            {
                using var revoke = Request(HttpMethod.Delete, $"/api/asks/links/{link.GetProperty("id").GetString()}", "nova", new { });
                using var revoked = await client.SendAsync(revoke);
            }
        }
    }

    /// <summary>Injects one message into the fake broker and waits until the consumer has acknowledged it (its offset committed).</summary>
    private static async Task ThroughConsumerAsync(FakeAntiphonMessagingClient inbound, ChannelMessage message)
    {
        var before = inbound.AcknowledgedCount;
        inbound.InjectInbound(message);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (inbound.AcknowledgedCount <= before)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The ask consumer did not acknowledge the message.");
            await Task.Delay(50);
        }
    }
}
