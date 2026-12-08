namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #183: asks, the actionable updates out of Antiphon (<c>Asks</c> section; docs/features/015-actionable-asks/design.md).
/// <see cref="Enabled"/> turns the producers (review gates, card questions) and the sweep on; the inbox and API work either way.
/// </summary>
public sealed class AskSettings
{
    public const string Section = "Asks";

    /// <summary>Review gates and card questions open asks, and the sweep runs (expiry, escalation, prompts).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the sweep runs (it also runs at once after a prompt).</summary>
    public int SweepSeconds { get; set; } = 15;

    /// <summary>The completion chain that answers <c>/explain</c> and prompts about a review gate (the run's helper).</summary>
    public string ExplainChain { get; set; } = ReviewCompletionSettings.DefaultChain;

    /// <summary>Per kind (<c>review-gate</c>, <c>card-question</c>, <c>agent-question</c>): expiry and escalation.</summary>
    public Dictionary<string, AskKindSettings> Kinds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>GitHub #183 phase 2: asks over chat (Slack, Telegram) through the messaging bus.</summary>
    public AskChatSettings Chat { get; set; } = new();

    /// <summary>The kind's settings: configured, else the defaults (remind once, after a day; card questions after three).</summary>
    public AskKindSettings For(string kind) =>
        Kinds.TryGetValue(kind, out var configured) && configured is not null
            ? configured
            : new AskKindSettings { ExpiresAfterMinutes = string.Equals(kind, "card-question", StringComparison.OrdinalIgnoreCase) ? 3 * 1440 : 1440 };
}

/// <summary>
/// GitHub #183 phase 2 (<c>Asks:Chat</c>): which ask kinds go to linked chat accounts, which gateways Antiphon trusts for ask
/// traffic, and what is too risky to apply from chat. Nothing is sent until a person links a chat account, and nothing inbound is
/// applied unless its gateway is listed in <see cref="Gateways"/> (fail closed).
/// </summary>
public sealed class AskChatSettings
{
    /// <summary>The router delivers asks to linked chat accounts and inbound ask traffic is handled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The kinds delivered to chat (provisional decision: gates and agent questions; card questions stay in the inbox).</summary>
    public List<string> Kinds { get; set; } = ["review-gate", "agent-question"];

    /// <summary>
    /// The trusted gateways by id (<c>AntiphonGateway:GatewayId</c>), each with an optional HMAC secret: when a secret is set, an
    /// inbound ask message from that gateway must carry a matching signature. Ask traffic from any other gateway is dropped.
    /// </summary>
    public Dictionary<string, AskChatGatewaySettings> Gateways { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Actions an admin marks UI-only, as <c>&lt;kind&gt;:&lt;actionId&gt;</c> (<c>review-gate:reject</c>).</summary>
    public List<string> UiOnlyActions { get; set; } = [];

    /// <summary>A spend approval (an ask whose data carries <c>amount</c>) above this is confirmed in Antiphon, not from chat.</summary>
    public decimal MaxChatSpend { get; set; } = 50m;

    /// <summary>How long a link code lives.</summary>
    public int LinkCodeMinutes { get; set; } = 10;
}

public sealed class AskChatGatewaySettings
{
    /// <summary>The shared HMAC secret (<c>AntiphonGateway:SigningSecret</c> on the gateway); empty means unsigned. Never commit it.</summary>
    public string? Secret { get; set; }
}

/// <summary>GitHub #183: one ask kind's expiry and escalation.</summary>
public sealed class AskKindSettings
{
    /// <summary>Minutes from opening to expiry (and the reminder's extra window); 0 never expires.</summary>
    public int ExpiresAfterMinutes { get; set; } = 1440;

    /// <summary>
    /// At expiry: <c>remind</c> (remind once and wait one more window, then expire), <c>widen</c> (add <see cref="WidenTo"/>, then
    /// expire after one more window), <c>default:&lt;actionId&gt;</c> (apply that action for kinds with no subject to change, else
    /// remind) or <c>none</c> (expire).
    /// </summary>
    public string Escalation { get; set; } = "remind";

    /// <summary>The logins <c>widen</c> adds.</summary>
    public List<string> WidenTo { get; set; } = [];
}
