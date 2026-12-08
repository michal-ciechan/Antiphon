using Antiphon.Messaging.Gateway;
using Antiphon.Messaging.Slack;

namespace Antiphon.Messaging.Service;

/// <summary>
/// GitHub #183 (grill Q8): what this messaging service is missing for asks over Slack, as lines logged at startup: the gateway's
/// Kafka settings and its id and signing secret (bound from the <c>Kafka</c> section here), and the Slack app's settings when Slack
/// is configured. No secret is ever printed. docs/messaging/slack-setup.md walks through each setting.
/// </summary>
internal static class GatewaySelfCheck
{
    public static IReadOnlyList<string> Problems(AntiphonGatewayOptions gateway, SlackSettings slack, bool slackConfigured)
    {
        var problems = new List<string>(gateway.SelfCheck("Kafka"));
        if (slackConfigured)
            problems.AddRange(slack.SelfCheck());
        else if (!string.IsNullOrWhiteSpace(slack.AppToken) || !string.IsNullOrWhiteSpace(slack.SigningSecret))
            problems.Add("Slack settings are present but Slack:BotToken is empty, so the Slack adapter is not registered.");
        return problems;
    }
}
