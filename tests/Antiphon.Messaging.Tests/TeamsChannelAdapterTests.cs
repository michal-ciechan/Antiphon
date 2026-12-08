using System.Text.Json.Nodes;
using Antiphon.Messaging.Teams;
using Antiphon.Messaging.Tests.FakeTeams;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Messaging.Tests;

/// <summary>
/// GitHub #183 phase 4: the Teams adapter against a fake Bot Framework (no real tenant). An ask goes out as an Adaptive Card with
/// one <c>Action.Submit</c> per action and a reason box, using a client-credentials token. A newer version updates the same card
/// (by the card it remembers, or by <c>EditMessageId</c>), and plain replies are markdown text. Inbound, a card press becomes a
/// contract v1.1 action with the reason, the card it was on, and the verified sender (Azure AD object id and tenant). A message has
/// the bot's mention stripped, a tenant that is not allowed is ignored, and a reply with only a conversation id goes to the
/// service URL that conversation came from.
/// </summary>
[Category("Unit")]
public sealed class TeamsChannelAdapterTests
{
    [Test]
    public async Task An_ask_is_an_adaptive_card_whose_newer_version_updates_it_in_place()
    {
        await using var teams = new FakeTeamsServer();
        await teams.StartAsync();
        await using var adapter = Adapter(teams);
        var actions = new[]
        {
            new ReplyAction { Id = "fixed", Label = "Fixed", Command = "/fixed", Style = "primary" },
            new ReplyAction { Id = "dispute", Label = "Dispute", Command = "/dispute <reason>", Style = "danger", NeedsReason = true },
        };

        var posted = await adapter.SendAsync(new ChannelReply
        {
            Channel = "teams", ConversationId = "a:fiona", Text = "**F1 (major)**: the lock", Ask = new AskReference { Id = "ask-1", Version = 1 },
            Actions = actions,
        }, CancellationToken.None);

        posted.Ok.ShouldBeTrue(posted.Error);
        posted.ChannelMessageId.ShouldBe("act-1");
        var sent = teams.SentActivities.ShouldHaveSingleItem();
        sent.ConversationId.ShouldBe("a:fiona");
        var card = sent.Body["attachments"]![0]!;
        ((string?)card["contentType"]).ShouldBe("application/vnd.microsoft.card.adaptive");
        var body = card["content"]!["body"]!.AsArray();
        ((string?)body[0]!["text"]).ShouldBe("**F1 (major)**: the lock");
        ((string?)body[1]!["type"], (string?)body[1]!["id"]).ShouldBe(("Input.Text", "reason"));
        var buttons = card["content"]!["actions"]!.AsArray();
        buttons.Select(b => ((string?)b!["title"], (string?)b["style"])).ShouldBe([("Fixed", "positive"), ("Dispute", "destructive")]);
        ((string?)buttons[0]!["data"]!["antiphonAsk"], (int?)buttons[0]!["data"]!["version"], (string?)buttons[0]!["data"]!["actionId"])
            .ShouldBe(("ask-1", 1, "fixed"));
        teams.TokenCalls.ShouldBe(1);

        // Version 2 (answered): the same card is updated, without its buttons.
        var updated = await adapter.SendAsync(new ChannelReply
        {
            Channel = "teams", ConversationId = "a:fiona", Text = "Answered by fiona: Fixed.", Ask = new AskReference { Id = "ask-1", Version = 2 },
            Actions = [],
        }, CancellationToken.None);
        (updated.Ok, updated.ChannelMessageId).ShouldBe((true, "act-1"));
        var update = teams.UpdatedActivities.ShouldHaveSingleItem();
        (update.Id, (string?)update.Body["id"]).ShouldBe(("act-1", "act-1"));
        update.Body["attachments"]![0]!["content"]!["actions"]!.AsArray().ShouldBeEmpty();
        teams.SentActivities.Count.ShouldBe(1, "an update, not a new card");

        // A gateway that restarted forgets its cards: EditMessageId (learnt by Antiphon from the delivery receipt) still updates it.
        await using var restarted = Adapter(teams);
        (await restarted.SendAsync(new ChannelReply
        {
            Channel = "teams", ConversationId = "a:fiona", Text = "Closed.", Ask = new AskReference { Id = "ask-1", Version = 3 }, Actions = [],
            EditMessageId = "act-1",
        }, CancellationToken.None)).ChannelMessageId.ShouldBe("act-1");
        teams.UpdatedActivities.Count.ShouldBe(2);

        // A plain reply is markdown text in the thread of the card.
        (await adapter.SendAsync(new ChannelReply { Channel = "teams", ConversationId = "a:fiona", Text = "Explanation: ...", ReplyToMessageId = "act-1" },
            CancellationToken.None)).Ok.ShouldBeTrue();
        var plain = teams.SentActivities[^1].Body;
        ((string?)plain["text"], (string?)plain["textFormat"], (string?)plain["replyToId"]).ShouldBe(("Explanation: ...", "markdown", "act-1"));
        plain["attachments"].ShouldBeNull();
    }

    [Test]
    public async Task A_card_press_is_an_action_with_its_reason_and_the_verified_sender()
    {
        await using var teams = new FakeTeamsServer();
        await teams.StartAsync();
        await using var adapter = Adapter(teams, allowedTenants: ["tenant-1"]);

        var press = await adapter.AcceptActivityAsync(
            teams.SubmitActivity("a:fiona", "aad-fiona", "act-1", "ask-1", 2, "dispute", reason: "by design"), CancellationToken.None);
        press.ShouldNotBeNull();
        (press.Channel, press.Conversation.Id, press.Conversation.Kind, press.Text).ShouldBe(("teams", "a:fiona", ConversationKind.Direct, null));
        (press.Action!.AskId, press.Action.Version, press.Action.ActionId, press.Action.Reason).ShouldBe(("ask-1", 2, "dispute", "by design"));
        press.ReplyTo!.ChannelMessageId.ShouldBe("act-1");
        (press.Sender!.ProviderUserId, press.Sender.Workspace, press.Sender.DisplayName).ShouldBe(("aad-fiona", "tenant-1", "Fiona"));
        press.ReplyHandle.ShouldBe($"{teams.ServiceUrl}|a:fiona");

        var typed = await adapter.AcceptActivityAsync(teams.MessageActivity("a:fiona", "aad-fiona", "<at>Antiphon</at> /link ABCD2345"), CancellationToken.None);
        typed!.Text.ShouldBe("/link ABCD2345");
        (await adapter.AcceptActivityAsync(teams.MessageActivity("a:other", "aad-x", "hi", tenantId: "tenant-2"), CancellationToken.None))
            .ShouldBeNull("a tenant that is not allowed is ignored");
        (await adapter.AcceptActivityAsync("""{"type":"conversationUpdate","conversation":{"id":"a:fiona"}}""", CancellationToken.None)).ShouldBeNull();

        // Both accepted activities are yielded by ReceiveAsync, in order.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = new List<ChannelMessage>();
        await foreach (var message in adapter.ReceiveAsync(cts.Token))
        {
            received.Add(message);
            if (received.Count == 2)
                break;
        }

        received.Select(m => m.Action?.ActionId ?? m.Text).ShouldBe(["dispute", "/link ABCD2345"]);

        // A reply addressed by conversation id alone goes to the service URL that conversation came from.
        var settings = new TeamsSettings
        {
            AppId = FakeTeamsServer.AppId, AppPassword = FakeTeamsServer.AppPassword, TokenUrl = teams.TokenUrl, ServiceUrl = "http://127.0.0.1:1/unused/",
        };
        await using var fresh = new TeamsChannelAdapter(new HttpClient(), settings, NullLogger<TeamsChannelAdapter>.Instance);
        await fresh.AcceptActivityAsync(teams.MessageActivity("a:fiona", "aad-fiona", "hello"), CancellationToken.None);
        (await fresh.SendAsync(new ChannelReply { Channel = "teams", ConversationId = "a:fiona", Text = "Linked." }, CancellationToken.None)).Ok.ShouldBeTrue();
        ((string?)teams.SentActivities[^1].Body["text"]).ShouldBe("Linked.");
    }

    private static TeamsChannelAdapter Adapter(FakeTeamsServer teams, string[]? allowedTenants = null) =>
        new(new HttpClient(), new TeamsSettings
        {
            AppId = FakeTeamsServer.AppId, AppPassword = FakeTeamsServer.AppPassword, TokenUrl = teams.TokenUrl, ServiceUrl = teams.ServiceUrl,
            AllowedTenantIds = allowedTenants ?? [],
        }, NullLogger<TeamsChannelAdapter>.Instance);
}
