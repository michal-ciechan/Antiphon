using Antiphon.Server.Domain.Enums;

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

    /// <summary>GitHub #183 phase 3: posted review findings sent to the pull request's author.</summary>
    public AskFindingSettings Findings { get; set; } = new();

    /// <summary>GitHub #183 phase 4: the <c>antiphon.asks</c> integrator topic.</summary>
    public AskTopicSettings Topic { get; set; } = new();

    /// <summary>GitHub #183 phase 4: which kinds are urgent (always immediate); the rest wait for quiet hours and digests.</summary>
    public AskDigestSettings Digest { get; set; } = new();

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
    public List<string> Kinds { get; set; } = ["review-gate", "agent-question", "review-finding"];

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

/// <summary>
/// GitHub #183 phase 3 (<c>Asks:Findings</c>): posted findings at or above <see cref="MinSeverity"/> are sent to the pull request's
/// author as <c>review-finding</c> asks. On by default for every repository (the owner's call: autonomy by default), with a per-repo
/// override and a per-author opt-out (<c>PUT /api/asks/preferences</c>). Only an author with a linked chat account is asked: an author
/// with no Antiphon login or no link gets nothing beyond the PR thread. At most <see cref="MaxPerPullRequestRound"/> asks per pull
/// request and round; the last one carries a digest line for the rest.
/// </summary>
public sealed class AskFindingSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>The lowest severity sent (<c>Nit</c>, <c>Minor</c>, <c>Major</c>, <c>Blocker</c>).</summary>
    public ReviewSeverity MinSeverity { get; set; } = ReviewSeverity.Major;

    /// <summary>Throttle: the most finding asks one pull request opens per review round.</summary>
    public int MaxPerPullRequestRound { get; set; } = 3;

    /// <summary>Only findings posted within this many hours are sent (so turning it on does not send old findings).</summary>
    public int LookbackHours { get; set; } = 24;

    /// <summary>Per repository (<c>owner/name</c>): turn it off, or change the lowest severity.</summary>
    public Dictionary<string, AskFindingRepoSettings> Repos { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool EnabledFor(string repo) => Repos.TryGetValue(repo, out var r) && r?.Enabled is { } on ? on : Enabled;

    public ReviewSeverity MinSeverityFor(string repo) => Repos.TryGetValue(repo, out var r) && r?.MinSeverity is { } min ? min : MinSeverity;

    /// <summary>The lowest severity any repository sends.</summary>
    public ReviewSeverity LowestMinSeverity() =>
        Repos.Values.Where(r => r?.MinSeverity is not null).Select(r => r.MinSeverity!.Value).Append(MinSeverity).Min();
}

/// <summary>
/// GitHub #183 phase 4 (<c>Asks:Topic</c>): the integrator topic. When on, every <c>ask.*</c> event of the review outbox is also produced
/// to <see cref="Name"/> as a CloudEvent (schema <c>antiphon.asks.v1</c>) carrying the full ask: subject, actions, recipients, state and
/// the whole thread (docs/messaging/asks-topic.md). It rides the review event publisher, so it needs <c>Review:Events:Kafka</c> on
/// (the same broker and producer); that publisher's event-type and repository filters do not apply to it. Off by default.
/// </summary>
public sealed class AskTopicSettings
{
    public bool Enabled { get; set; }

    public string Name { get; set; } = "antiphon.asks";
}

/// <summary>
/// GitHub #183 phase 4 (<c>Asks:Digest</c>): <see cref="ImmediateKinds"/> always go out at once (a gate holds a run). Every other chat
/// kind is low urgency: for a person with quiet hours or a digest interval (<c>PUT /api/asks/preferences</c>) it waits during quiet
/// hours and between digests, and is released with one digest message that lists what waited. People with neither get every ask
/// at once, as before.
/// </summary>
public sealed class AskDigestSettings
{
    public List<string> ImmediateKinds { get; set; } = ["review-gate", "agent-question"];

    public bool IsImmediate(string kind) => ImmediateKinds.Contains(kind, StringComparer.OrdinalIgnoreCase);
}

public sealed class AskFindingRepoSettings
{
    public bool? Enabled { get; set; }

    public ReviewSeverity? MinSeverity { get; set; }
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
