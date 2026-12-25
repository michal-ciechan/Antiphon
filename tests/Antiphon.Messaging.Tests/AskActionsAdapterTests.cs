using Antiphon.Messaging.Slack;
using Antiphon.Messaging.Telegram;
using Antiphon.Messaging.Tests.FakeSlack;
using Antiphon.Messaging.Tests.FakeTelegram;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Messaging.Tests;

/// <summary>
/// Contract v1.1 (GitHub #183) in the Slack and Telegram adapters, against the offline fakes: an ask's actions render as Block Kit
/// buttons / an inline keyboard (actions that take a reason are typed), the next version of the same ask edits the message in place
/// (chat.update / editMessageText) and an empty action list removes the buttons, and a button press comes back as a message with
/// <see cref="ChannelMessage.Action"/>, the verified sender and a reply reference to the ask's message.
/// </summary>
public sealed class AskActionsAdapterTests
{
    private const string AskId = "0f8fad5b-d9cb-469f-a165-70867728950e";

    private static readonly IReadOnlyList<ReplyAction> GateActions =
    [
        new() { Id = "accept", Label = "Accept", Command = "/accept", Style = "primary" },
        new() { Id = "reject", Label = "Reject", Command = "/reject <reason>", Style = "danger", NeedsReason = true },
        new() { Id = "explain", Label = "Explain", Command = "/explain" },
    ];

    private static ChannelReply AskReply(string channel, string conversation, int version, IReadOnlyList<ReplyAction> actions, string text) => new()
    {
        Channel = channel,
        ConversationId = conversation,
        Kind = ChannelReplyKind.Question,
        Text = text,
        Ask = new AskReference { Id = AskId, Version = version },
        Actions = actions,
    };

    // ---------- Slack ----------

    private static SlackChannelAdapter Slack(FakeSlackServer fake) => new(new HttpClient(), new SlackSettings
    {
        ApiBaseUrl = fake.ApiBaseUrl,
        BotToken = fake.BotToken,
        AppToken = fake.AppToken,
        ErrorBackoffSeconds = 0,
    }, NullLogger<SlackChannelAdapter>.Instance);

    [Test]
    public async Task Slack_renders_ask_buttons_and_edits_the_same_message_on_the_next_version()
    {
        await using var fake = new FakeSlackServer();
        await fake.StartAsync();
        var adapter = Slack(fake);

        var first = await adapter.SendAsync(AskReply("slack", "D0LEE", 2, GateActions, "**Gate** waiting"), CancellationToken.None);
        first.Ok.ShouldBeTrue(first.Error);
        var posted = fake.SentMessages.ShouldHaveSingleItem();
        posted.Text.ShouldBe("❓ *Gate* waiting", "the text stays as the notification fallback");
        var blocks = posted.RawBody!["blocks"]!.AsArray();
        blocks[0]!["type"]!.GetValue<string>().ShouldBe("section");
        var buttons = blocks[1]!["elements"]!.AsArray();
        buttons.Select(b => b!["action_id"]!.GetValue<string>()).ShouldBe(["ask:accept", "ask:explain"], "an action that needs a reason is typed");
        buttons[0]!["value"]!.GetValue<string>().ShouldBe($"{AskId}|2|accept");
        buttons[0]!["style"]!.GetValue<string>().ShouldBe("primary");
        buttons[1]!.AsObject().ContainsKey("style").ShouldBeFalse();
        blocks[2]!["elements"]![0]!["text"]!.GetValue<string>().ShouldContain("`/reject <reason>`");

        // The answered version: the same message is updated and its buttons are gone.
        var second = await adapter.SendAsync(AskReply("slack", "D0LEE", 3, [], "Answered by lee"), CancellationToken.None);
        second.Ok.ShouldBeTrue(second.Error);
        second.ChannelMessageId.ShouldBe(posted.Ts);
        fake.SentMessages.Count.ShouldBe(1, "edited in place, not posted again");
        var updated = fake.UpdatedMessages.ShouldHaveSingleItem();
        (updated.Channel, updated.Ts).ShouldBe(("D0LEE", posted.Ts!));
        updated.Text.ShouldBe("❓ Answered by lee");
        var after = updated.RawBody!["blocks"]!.AsArray();
        after.Count.ShouldBe(1);
        after[0]!["type"]!.GetValue<string>().ShouldBe("section");
    }

    [Test]
    public async Task Slack_edits_by_EditMessageId_and_falls_back_to_a_new_post_when_the_message_is_gone()
    {
        await using var fake = new FakeSlackServer();
        await fake.StartAsync();
        var adapter = Slack(fake);
        var posted = await adapter.SendAsync(new ChannelReply { Channel = "slack", ConversationId = "C0ENG", Text = "plain" }, CancellationToken.None);

        var edited = await Slack(fake).SendAsync(AskReply("slack", "C0ENG", 4, GateActions, "v4") with { EditMessageId = posted.ChannelMessageId },
            CancellationToken.None);
        edited.Ok.ShouldBeTrue(edited.Error);
        fake.UpdatedMessages.ShouldHaveSingleItem().Ts.ShouldBe(posted.ChannelMessageId!);

        var unknown = await Slack(fake).SendAsync(AskReply("slack", "C0ENG", 5, GateActions, "v5") with { EditMessageId = "1.000001" },
            CancellationToken.None);
        unknown.Ok.ShouldBeTrue(unknown.Error);
        fake.SentMessages.Count.ShouldBe(2, "chat.update failed (message_not_found), so it posts a new message");
    }

    [Test]
    public async Task Slack_normalizes_an_ask_button_press_into_an_action_with_the_verified_sender()
    {
        await using var fake = new FakeSlackServer();
        await fake.StartAsync();
        fake.RegisterUser("U0LEE", "lee", displayName: "Lee");
        fake.RegisterConversation("D0LEE", null, isIm: true);
        var envelope = fake.EnqueueBlockAction("D0LEE", "U0LEE", "1700000000.000200", "ask:accept", $"{AskId}|2|accept");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        ChannelMessage? msg = null;
        await foreach (var m in Slack(fake).ReceiveAsync(cts.Token))
        {
            msg = m;
            break;
        }

        msg.ShouldNotBeNull();
        fake.Acks.ShouldContain(envelope);
        msg!.Channel.ShouldBe("slack");
        msg.Text.ShouldBeNull();
        msg.Action.ShouldNotBeNull();
        (msg.Action!.AskId, msg.Action.Version, msg.Action.ActionId).ShouldBe((AskId, (int?)2, "accept"));
        msg.ChannelMessageId.ShouldStartWith("action:1700000000.000200:");
        msg.ReplyTo!.ChannelMessageId.ShouldBe("1700000000.000200");
        msg.Conversation.Id.ShouldBe("D0LEE");
        msg.Conversation.Kind.ShouldBe(ConversationKind.Direct);
        msg.ReplyHandle.ShouldBe("D0LEE");
        msg.Author.Id.ShouldBe("U0LEE");
        msg.Sender!.ProviderUserId.ShouldBe("U0LEE");
        msg.Sender.Workspace.ShouldBe("T0TESTTEAM");
        msg.Sender.DisplayName.ShouldBe("Lee");
    }

    [Test]
    public async Task Slack_message_events_carry_the_sender_and_workspace()
    {
        await using var fake = new FakeSlackServer();
        await fake.StartAsync();
        fake.RegisterUser("U0LEE", "lee", displayName: "Lee");
        fake.EnqueueMessage("C0ENG", "U0LEE", "/link ABCD1234");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var m in Slack(fake).ReceiveAsync(cts.Token))
        {
            m.Sender!.ProviderUserId.ShouldBe("U0LEE");
            m.Sender.Workspace.ShouldBe("T0TESTTEAM");
            m.Action.ShouldBeNull();
            return;
        }

        throw new InvalidOperationException("no message received");
    }

    // ---------- Telegram ----------

    private static TelegramChannelAdapter Telegram(FakeTelegramServer fake) => new(new HttpClient(), new TelegramSettings
    {
        ApiBaseUrl = fake.BaseUrl,
        BotToken = fake.BotToken,
        BotUsername = "antiphon_bot",
        LongPollTimeoutSeconds = 0,
    }, NullLogger<TelegramChannelAdapter>.Instance);

    [Test]
    public async Task Telegram_renders_an_inline_keyboard_and_edits_the_same_message_on_the_next_version()
    {
        await using var fake = new FakeTelegramServer();
        await fake.StartAsync();
        var adapter = Telegram(fake);

        var first = await adapter.SendAsync(AskReply("telegram", "555", 2, GateActions, "Gate waiting"), CancellationToken.None);
        first.Ok.ShouldBeTrue(first.Error);
        var sent = fake.SentMessages.ShouldHaveSingleItem();
        var row = sent.RawBody!["reply_markup"]!["inline_keyboard"]![0]!.AsArray();
        row.Select(b => b!["callback_data"]!.GetValue<string>())
            .ShouldBe([$"ask:{Guid.Parse(AskId):N}:2:accept", $"ask:{Guid.Parse(AskId):N}:2:explain"]);
        row.Select(b => b!["text"]!.GetValue<string>()).ShouldBe(["Accept", "Explain"]);

        var second = await adapter.SendAsync(AskReply("telegram", "555", 3, [], "Answered by lee"), CancellationToken.None);
        second.Ok.ShouldBeTrue(second.Error);
        fake.SentMessages.Count.ShouldBe(1, "edited in place, not sent again");
        var edit = fake.EditedMessages.ShouldHaveSingleItem();
        (edit.ChatId, edit.MessageId).ShouldBe(("555", sent.MessageId!));
        edit.Text.ShouldBe("❓ Answered by lee");
        edit.RawBody!["reply_markup"]!["inline_keyboard"]!.AsArray().Count.ShouldBe(0, "the buttons are removed");

        // The same version again is "not modified" on Telegram: still a success.
        var again = await adapter.SendAsync(AskReply("telegram", "555", 3, [], "Answered by lee"), CancellationToken.None);
        again.Ok.ShouldBeTrue(again.Error);
        fake.SentMessages.Count.ShouldBe(1);
    }

    [Test]
    public async Task Telegram_normalizes_an_ask_button_press_and_answers_the_callback()
    {
        await using var fake = new FakeTelegramServer();
        await fake.StartAsync();
        var callback = fake.EnqueueCallbackQuery(chatId: 555, fromId: 999, messageId: 1042, data: $"ask:{Guid.Parse(AskId):N}:2:accept", firstName: "Lee");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        ChannelMessage? msg = null;
        await foreach (var m in Telegram(fake).ReceiveAsync(cts.Token))
        {
            msg = m;
            break;
        }

        msg.ShouldNotBeNull();
        msg!.ChannelMessageId.ShouldBe($"cb:{callback}");
        (msg.Action!.AskId, msg.Action.Version, msg.Action.ActionId).ShouldBe((Guid.Parse(AskId).ToString("N"), (int?)2, "accept"));
        msg.ReplyTo!.ChannelMessageId.ShouldBe("1042");
        msg.Conversation.Id.ShouldBe("555");
        msg.ReplyHandle.ShouldBe("555");
        msg.Author.Id.ShouldBe("999");
        msg.Sender!.ProviderUserId.ShouldBe("999");
        msg.Sender.DisplayName.ShouldBe("Lee");
        fake.AnsweredCallbacks.ShouldBe([callback]);
    }
}
