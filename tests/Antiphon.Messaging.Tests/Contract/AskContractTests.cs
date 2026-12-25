using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Messaging.Tests.Contract;

/// <summary>
/// Contract v1.1 (GitHub #183): the additive ask fields stay off the wire when unset (a v1 payload is byte-identical), serialize
/// camelCase when set, and the gateway signature verifies only for the same message and secret.
/// </summary>
[Category("Unit")]
public sealed class AskContractTests
{
    private static readonly JsonElement EmptyRaw = JsonDocument.Parse("{}").RootElement.Clone();

    private static ChannelMessage Message(string? text = "/accept", ChannelAction? action = null) => new()
    {
        Id = "m1",
        Channel = "slack",
        ChannelMessageId = "1700000000.000100",
        Conversation = new Conversation { Id = "D0LEE", Kind = ConversationKind.Direct },
        Author = new Participant { Id = "U0LEE", DisplayName = "Lee" },
        Timestamp = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero),
        Text = text,
        ReplyHandle = "D0LEE",
        Raw = EmptyRaw,
        Action = action,
    };

    [Test]
    public void V1_payloads_round_trip_byte_identical_and_the_new_fields_are_omitted_when_null()
    {
        var v1Message = JsonSerializer.Serialize(Message(), MessagingJson.Options);
        v1Message.ShouldNotContain("\"action\"");
        v1Message.ShouldNotContain("\"sender\"");
        JsonSerializer.Serialize(JsonSerializer.Deserialize<ChannelMessage>(v1Message, MessagingJson.Options), MessagingJson.Options).ShouldBe(v1Message);

        var v1Reply = JsonSerializer.Serialize(new ChannelReply { Channel = "slack", ConversationId = "D0LEE", Text = "hi" }, MessagingJson.Options);
        v1Reply.ShouldNotContain("\"ask\"");
        v1Reply.ShouldNotContain("\"actions\"");
        v1Reply.ShouldNotContain("\"editMessageId\"");
        JsonSerializer.Serialize(JsonSerializer.Deserialize<ChannelReply>(v1Reply, MessagingJson.Options), MessagingJson.Options).ShouldBe(v1Reply);
    }

    [Test]
    public void The_ask_fields_serialize_camel_case_and_read_back()
    {
        var reply = new ChannelReply
        {
            Channel = "slack",
            ConversationId = "D0LEE",
            Text = "Gate",
            Ask = new AskReference { Id = "0f8fad5b-d9cb-469f-a165-70867728950e", Version = 3 },
            Actions = [new ReplyAction { Id = "accept", Label = "Accept", Command = "/accept", Style = "primary" }],
            EditMessageId = "1700000000.000100",
        };
        var json = JsonSerializer.Serialize(reply, MessagingJson.Options);
        json.ShouldContain("\"ask\":{\"id\":\"0f8fad5b-d9cb-469f-a165-70867728950e\",\"version\":3}");
        json.ShouldContain("\"actions\":[{\"id\":\"accept\",\"label\":\"Accept\",\"command\":\"/accept\",\"style\":\"primary\",\"needsReason\":false}]");
        json.ShouldContain("\"editMessageId\":\"1700000000.000100\"");
        var back = JsonSerializer.Deserialize<ChannelReply>(json, MessagingJson.Options)!;
        back.Ask!.Version.ShouldBe(3);
        back.Actions!.ShouldHaveSingleItem().Id.ShouldBe("accept");

        var withAction = Message(text: null, action: new ChannelAction { AskId = "a1", Version = 3, ActionId = "accept" })
            with { Sender = new VerifiedSender { ProviderUserId = "U0LEE", Workspace = "T1", GatewayId = "gw" } };
        var inbound = JsonSerializer.Serialize(withAction, MessagingJson.Options);
        inbound.ShouldContain("\"action\":{\"askId\":\"a1\",\"version\":3,\"actionId\":\"accept\",\"reason\":null}");
        inbound.ShouldContain("\"sender\":{\"providerUserId\":\"U0LEE\"");
        JsonSerializer.Deserialize<ChannelMessage>(inbound, MessagingJson.Options)!.Sender!.GatewayId.ShouldBe("gw");
    }

    [Test]
    public void Stamp_signs_and_verify_refuses_a_tampered_message_or_another_secret()
    {
        const string secret = "test-only-secret";
        var v1 = Message();
        ChannelSignature.Stamp(v1, null, secret).ShouldBeSameAs(v1, "no gateway id leaves the message as it is");
        ChannelSignature.Stamp(Message(), "", secret).Sender.ShouldBeNull();

        var stamped = ChannelSignature.Stamp(Message(action: new ChannelAction { AskId = "a1", Version = 2, ActionId = "accept" }), "gw-1", secret);
        stamped.Sender!.GatewayId.ShouldBe("gw-1");
        stamped.Sender.ProviderUserId.ShouldBe("U0LEE");
        stamped.Sender.DisplayName.ShouldBe("Lee");
        stamped.Sender.Signature.ShouldNotBeNullOrEmpty();
        ChannelSignature.Verify(stamped, secret).ShouldBeTrue();
        ChannelSignature.Verify(stamped, "another-secret").ShouldBeFalse();
        ChannelSignature.Verify(stamped with { Text = "/reject no" }, secret).ShouldBeFalse();
        ChannelSignature.Verify(stamped with { Action = stamped.Action! with { ActionId = "reject" } }, secret).ShouldBeFalse();
        ChannelSignature.Verify(stamped with { Sender = stamped.Sender with { ProviderUserId = "U0MALLORY" } }, secret).ShouldBeFalse();

        var unsigned = ChannelSignature.Stamp(Message(), "gw-1", null);
        unsigned.Sender!.Signature.ShouldBeNull();
        ChannelSignature.Verify(unsigned, secret).ShouldBeFalse();
    }
}
