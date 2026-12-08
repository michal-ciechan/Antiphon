using System.Net;
using System.Text.Json.Nodes;
using Antiphon.Messaging.Gateway;
using Antiphon.Messaging.Service;
using Antiphon.Messaging.Slack;
using Antiphon.Messaging.Tests.FakeSlack;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Messaging.Tests;

/// <summary>
/// GitHub #183 grill Q8, Slack ready for an external instance: Slack's request signing (v0 HMAC-SHA256 over
/// <c>v0:&lt;timestamp&gt;:&lt;body&gt;</c>, 5-minute window) is verified for every request to the gateway's events URL; an unsigned,
/// mis-signed, stale or secret-less request is refused and nothing is read from it. A signed <c>url_verification</c> gets its
/// challenge; a signed button press (interactivity, form-encoded) comes out of <see cref="SlackChannelAdapter.ReceiveAsync"/> as an
/// ask action. The startup self-checks of the Slack settings and the gateway name every missing setting without printing a secret.
/// All offline, against the fake Slack (test-only secrets).
/// </summary>
[Category("Integration")]
public sealed class SlackHttpModeTests
{
    private const string Secret = "test-only-slack-signing-secret";

    [Test]
    public void A_request_is_accepted_only_with_a_matching_signature_inside_the_five_minute_window()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_765_000_000);
        var ts = now.ToUnixTimeSeconds().ToString();
        const string body = "token=x&team_id=T1&payload=%7B%7D";
        var signature = SlackRequestSignature.Compute(Secret, ts, body);
        signature.ShouldStartWith("v0=");
        signature.Length.ShouldBe(3 + 64);

        SlackRequestSignature.Verify(Secret, ts, signature, body, now).ShouldBeNull();
        SlackRequestSignature.Verify(Secret, ts, signature, body, now.AddSeconds(299)).ShouldBeNull();
        SlackRequestSignature.Verify(Secret, ts, signature, body + "&x=1", now).ShouldBe("the signature does not match");
        SlackRequestSignature.Verify("another-secret", ts, signature, body, now).ShouldBe("the signature does not match");
        SlackRequestSignature.Verify(Secret, ts, signature, body, now.AddMinutes(6))!.ShouldContain("more than 300 seconds");
        SlackRequestSignature.Verify(Secret, null, signature, body, now)!.ShouldContain("X-Slack-Request-Timestamp");
        SlackRequestSignature.Verify(Secret, ts, "v1=abc", body, now)!.ShouldContain("X-Slack-Signature");
        SlackRequestSignature.Verify("", ts, signature, body, now)!.ShouldContain("Slack:SigningSecret");
    }

    [Test]
    public async Task In_http_mode_a_signed_button_press_becomes_an_ask_action_and_an_unsigned_one_is_refused()
    {
        await using var fake = new FakeSlackServer();
        await fake.StartAsync();
        fake.RegisterUser("U0LEE", "lee", displayName: "Lee");
        await using var adapter = new SlackChannelAdapter(new HttpClient(), new SlackSettings
        {
            ApiBaseUrl = fake.ApiBaseUrl, BotToken = fake.BotToken, Mode = "Http", SigningSecret = Secret, BotUserId = fake.BotUserId,
        }, NullLogger<SlackChannelAdapter>.Instance);

        var challenge = """{"type":"url_verification","challenge":"c-123","token":"x"}""";
        (await adapter.AcceptHttpAsync(Now(), SlackRequestSignature.Compute(Secret, Now(), challenge), challenge, default)).ShouldBe((200, "c-123"));

        var press = new JsonObject
        {
            ["type"] = "block_actions",
            ["user"] = new JsonObject { ["id"] = "U0LEE" },
            ["team"] = new JsonObject { ["id"] = "T0TEAM" },
            ["channel"] = new JsonObject { ["id"] = "D0LEE" },
            ["container"] = new JsonObject { ["message_ts"] = "1700.1", ["channel_id"] = "D0LEE" },
            ["actions"] = new JsonArray(new JsonObject { ["action_id"] = "ask:accept", ["value"] = "ask-1|3|accept", ["action_ts"] = "1700.9" }),
        }.ToJsonString();
        var form = "payload=" + WebUtility.UrlEncode(press);

        (await adapter.AcceptHttpAsync(Now(), "v0=" + new string('0', 64), form, default)).StatusCode.ShouldBe(401);
        (await adapter.AcceptHttpAsync(null, null, form, default)).StatusCode.ShouldBe(401);
        var stale = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 600).ToString();
        (await adapter.AcceptHttpAsync(stale, SlackRequestSignature.Compute(Secret, stale, form), form, default)).StatusCode.ShouldBe(401, "a replay");

        (await adapter.AcceptHttpAsync(Now(), SlackRequestSignature.Compute(Secret, Now(), form), form, default)).ShouldBe((200, null));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        ChannelMessage? received = null;
        await foreach (var message in adapter.ReceiveAsync(cts.Token))
        {
            received = message;
            break;
        }

        received.ShouldNotBeNull("only the signed press came through");
        (received.Action!.AskId, received.Action.Version, received.Action.ActionId).ShouldBe(("ask-1", (int?)3, "accept"));
        (received.Sender!.ProviderUserId, received.Sender.Workspace, received.Conversation.Id).ShouldBe(("U0LEE", "T0TEAM", "D0LEE"));
        fake.Acks.ShouldBeEmpty("no socket in Http mode");
        fake.ConnectionsOpenCalls.ShouldBe(0);
    }

    [Test]
    public void The_startup_self_checks_name_every_missing_setting_and_never_print_a_secret()
    {
        new SlackSettings().SelfCheck().ShouldContain(p => p.StartsWith("Slack:BotToken is empty"));
        new SlackSettings { BotToken = "xoxb-1" }.SelfCheck().ShouldContain(p => p.StartsWith("Slack:AppToken is empty"));
        new SlackSettings { BotToken = "xoxb-1", Mode = "Http" }.SelfCheck().ShouldContain(p => p.StartsWith("Slack:SigningSecret is empty"));
        new SlackSettings { BotToken = "xoxb-1", Mode = "Webhook" }.SelfCheck().ShouldContain(p => p.StartsWith("Slack:Mode is 'Webhook'"));
        new SlackSettings { BotToken = "xoxb-1", AppToken = "xapp-1" }.SelfCheck().ShouldBeEmpty();
        new SlackSettings { BotToken = "xoxb-1", Mode = "Http", SigningSecret = Secret }.SelfCheck().ShouldBeEmpty();

        var gateway = new AntiphonGatewayOptions();
        gateway.SelfCheck("Kafka").ShouldContain(p => p.StartsWith("Kafka:GatewayId is empty"));
        gateway.GatewayId = "gw-acme";
        gateway.SelfCheck("Kafka").ShouldContain(p => p.StartsWith("Kafka:SigningSecret is empty") && p.Contains("Asks:Chat:Gateways:gw-acme:Secret"));
        gateway.SigningSecret = "short";
        var shortSecret = gateway.SelfCheck("Kafka");
        shortSecret.ShouldContain(p => p.Contains("shorter than 16"));
        shortSecret.ShouldAllBe(p => !p.Contains("short,") && !p.Contains("'short'"));
        gateway.SigningSecret = Secret;
        gateway.SelfCheck().ShouldBeEmpty();

        var all = GatewaySelfCheck.Problems(new AntiphonGatewayOptions { GatewayId = "gw-acme", SigningSecret = Secret },
            new SlackSettings { BotToken = "xoxb-1", Mode = "Http", SigningSecret = "" }, slackConfigured: true);
        all.ShouldHaveSingleItem().ShouldStartWith("Slack:SigningSecret is empty");
        GatewaySelfCheck.Problems(new AntiphonGatewayOptions { GatewayId = "gw-acme", SigningSecret = Secret },
            new SlackSettings { AppToken = "xapp-1" }, slackConfigured: false).ShouldHaveSingleItem().ShouldContain("Slack:BotToken is empty");
        string.Join("\n", all).ShouldNotContain(Secret);
    }

    private static string Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
}
