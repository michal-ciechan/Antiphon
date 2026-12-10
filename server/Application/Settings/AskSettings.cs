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

    /// <summary>
    /// The kind's escalation, every field resolved: what is configured under <c>Asks:Kinds:&lt;kind&gt;</c>, else the grill's Q7 defaults
    /// (<see cref="AskKindSettings.DefaultFor"/>).
    /// </summary>
    public AskKindSettings For(string kind)
    {
        var defaults = AskKindSettings.DefaultFor(kind);
        if (!Kinds.TryGetValue(kind, out var configured) || configured is null)
            return defaults;
        return new AskKindSettings
        {
            RemindAfterMinutes = configured.RemindAfterMinutes ?? defaults.RemindAfterMinutes,
            WidenAfterMinutes = configured.WidenAfterMinutes ?? defaults.WidenAfterMinutes,
            ExpiresAfterMinutes = configured.ExpiresAfterMinutes ?? defaults.ExpiresAfterMinutes,
            Escalation = string.IsNullOrWhiteSpace(configured.Escalation) ? defaults.Escalation : configured.Escalation.Trim(),
            WidenTo = configured.WidenTo.Count > 0 ? configured.WidenTo : defaults.WidenTo,
        };
    }

    /// <summary>
    /// GitHub #183 grill (Q8): what is missing or inconsistent in these settings for asks over chat, as lines a startup log and the
    /// smoke test show. <paramref name="messagingEnabled"/>: the server has a real messaging producer (Kafka), not the disabled one.
    /// Empty when everything needed is there.
    /// </summary>
    public IReadOnlyList<string> SelfCheck(string? publicBaseUrl, bool messagingEnabled)
    {
        var problems = new List<string>();
        if (!Enabled)
            problems.Add("Asks:Enabled is false: no producer opens asks and the sweep does not run.");
        if (Chat.Enabled)
        {
            if (!messagingEnabled)
                problems.Add("Asks:Chat:Enabled is true but the messaging bus is off (AntiphonMessaging:Enabled is false or AntiphonMessaging:BootstrapServers is empty): nothing reaches chat.");
            if (Chat.Gateways.Count == 0)
                problems.Add("Asks:Chat:Gateways is empty: no gateway is trusted, so /link and every button press from chat is dropped. Add Asks:Chat:Gateways:<AntiphonGateway:GatewayId>:Secret.");
            foreach (var (id, gateway) in Chat.Gateways)
            {
                if (string.IsNullOrWhiteSpace(gateway?.Secret))
                    problems.Add($"Asks:Chat:Gateways:{id}:Secret is empty: messages from gateway {id} are trusted unsigned. Set it to the gateway's AntiphonGateway:SigningSecret.");
            }

            if (Chat.Kinds.Count == 0)
                problems.Add("Asks:Chat:Kinds is empty: no ask goes to chat.");
            foreach (var kind in Chat.Kinds.Where(k => !KnownKinds.Contains(k, StringComparer.OrdinalIgnoreCase)))
                problems.Add($"Asks:Chat:Kinds has an unknown kind '{kind}' (known: {string.Join(", ", KnownKinds)}).");
            if (string.IsNullOrWhiteSpace(publicBaseUrl))
                problems.Add("Review:PublicBaseUrl is empty: links in chat messages (the inbox, the review, the grill page) are relative and do not open from Slack.");
        }

        foreach (var kind in Digest.ImmediateKinds.Where(k => !KnownKinds.Contains(k, StringComparer.OrdinalIgnoreCase)))
            problems.Add($"Asks:Digest:ImmediateKinds has an unknown kind '{kind}'.");
        foreach (var kind in KnownKinds)
        {
            var k = For(kind);
            if (k.ExpiresAfterMinutes is int expires and > 0 && k.RemindAfterMinutes is int remind and > 0 && remind >= expires)
                problems.Add($"Asks:Kinds:{kind}: RemindAfterMinutes ({remind}) is not before ExpiresAfterMinutes ({expires}), so no reminder is sent.");
            if (k.ExpiresAfterMinutes is int expiry and > 0 && k.WidenAfterMinutes is int widen and > 0 && widen >= expiry)
                problems.Add($"Asks:Kinds:{kind}: WidenAfterMinutes ({widen}) is not before ExpiresAfterMinutes ({expiry}), so recipients are never widened.");
            if (!AskKindSettings.IsKnownEscalation(k.Escalation))
                problems.Add($"Asks:Kinds:{kind}:Escalation '{k.Escalation}' is not expire or default:<actionId>.");
        }

        if (Findings.MaxPerPullRequestRound < 1)
            problems.Add("Asks:Findings:MaxPerPullRequestRound is below 1; one ask per round is sent.");
        return problems;
    }

    /// <summary>The ask kinds Antiphon produces.</summary>
    public static readonly IReadOnlyList<string> KnownKinds = ["review-gate", "card-question", "agent-question", "review-finding"];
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

    /// <summary>
    /// The kinds delivered to chat. The grill's Q1: review gates, card questions (grill) and agent task inputs, plus findings to PR
    /// authors (Q5). Card questions and findings are low urgency: they respect quiet hours and digests (<see cref="AskDigestSettings"/>).
    /// </summary>
    public List<string> Kinds { get; set; } = ["review-gate", "agent-question", "review-finding", "card-question"];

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

    /// <summary>
    /// GitHub #225: reading ask traffic from <c>channels.inbound</c> on a host with no channel bridge (review-only mode, or
    /// <c>ChannelBridge:Enabled</c> false).
    /// </summary>
    public AskChatInboundSettings Inbound { get; set; } = new();
}

/// <summary>
/// GitHub #225 (<c>Asks:Chat:Inbound</c>): with no channel bridge on the host, a small consumer of <c>channels.inbound</c> passes ask
/// traffic (<c>/link</c>, button presses and commands on an ask, delivery receipts) to the asks and drops everything else. It reads with
/// its own consumer group (<c>AntiphonMessaging:ConsumerGroup</c> + <c>-asks</c>), so it never commits the bridge's offsets.
/// </summary>
public sealed class AskChatInboundSettings
{
    /// <summary>On by default; read only when <c>Asks:Enabled</c>, <c>Asks:Chat:Enabled</c> and messaging are on and the bridge does not run.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// GitHub #183 phase 3 (<c>Asks:Findings</c>): posted findings at or above <see cref="MinSeverity"/> are sent to the pull request's
/// author as <c>review-finding</c> asks. On by default for every repository (the owner's call: autonomy by default), with a per-repo
/// override and per-author preferences (<c>PUT /api/asks/preferences</c>: opt out, delivery mode, own cap, own minimum severity; the
/// grill's Q5). Only an author with a linked chat account is asked: an author with no Antiphon login or no link gets nothing beyond the
/// PR thread. At most <see cref="MaxPerPullRequestRound"/> asks per pull request and round (or the author's own cap); the last one
/// carries a digest line for the rest.
/// </summary>
public sealed class AskFindingSettings
{
    /// <summary>The per-author delivery modes (the grill's Q5).</summary>
    public const string DeliveryEach = "each";

    public const string DeliveryDigest = "digest";

    /// <summary>The highest per-round cap a person may set for themselves.</summary>
    public const int MaxPersonalCap = 50;

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The lowest severity sent (<c>Nit</c>, <c>Minor</c>, <c>Major</c>, <c>Blocker</c>). The grill's Q5: every posted finding including
    /// Minor, by default.
    /// </summary>
    public ReviewSeverity MinSeverity { get; set; } = ReviewSeverity.Minor;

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

/// <summary>
/// GitHub #183: one ask kind's reminder, widening and expiry (<c>Asks:Kinds:&lt;kind&gt;</c>), in minutes from opening; 0 turns a step
/// off and a field left out takes the kind's default (<see cref="DefaultFor"/>, the grill's Q7): gates and agent questions remind
/// after 4h, widen to the gate's code owners or team (and <see cref="WidenTo"/>) after 24h, and never expire or act on their own; card
/// questions and findings remind once (after a day), then expire (card questions after three days, findings after two).
/// </summary>
public sealed class AskKindSettings
{
    /// <summary>One reminder this long after opening; 0 none.</summary>
    public int? RemindAfterMinutes { get; set; }

    /// <summary>Recipients widen this long after opening (a gate's code owners and team, plus <see cref="WidenTo"/>); 0 never.</summary>
    public int? WidenAfterMinutes { get; set; }

    /// <summary>Minutes from opening to expiry; 0 never expires.</summary>
    public int? ExpiresAfterMinutes { get; set; }

    /// <summary>
    /// At expiry: <c>expire</c> (the default), or <c>default:&lt;actionId&gt;</c> to apply that action (agent questions only, opt in;
    /// the grill's Q7 says asks never act on their own by default). The phase 1 values <c>remind</c>, <c>widen</c> and <c>none</c> read as
    /// <c>expire</c>: reminding and widening have their own times now.
    /// </summary>
    public string? Escalation { get; set; }

    /// <summary>Extra logins added when recipients widen.</summary>
    public List<string> WidenTo { get; set; } = [];

    public const string Expire = "expire";

    /// <summary>The grill's Q7 defaults per kind.</summary>
    public static AskKindSettings DefaultFor(string kind) => kind.ToLowerInvariant() switch
    {
        "review-gate" or "agent-question" => new AskKindSettings
            { RemindAfterMinutes = 4 * 60, WidenAfterMinutes = 24 * 60, ExpiresAfterMinutes = 0, Escalation = Expire },
        "card-question" => new AskKindSettings
            { RemindAfterMinutes = 24 * 60, WidenAfterMinutes = 0, ExpiresAfterMinutes = 3 * 24 * 60, Escalation = Expire },
        _ => new AskKindSettings { RemindAfterMinutes = 24 * 60, WidenAfterMinutes = 0, ExpiresAfterMinutes = 2 * 24 * 60, Escalation = Expire },
    };

    public static bool IsKnownEscalation(string? escalation) =>
        escalation is null
        || escalation.Trim().ToLowerInvariant() is Expire or "remind" or "widen" or "none"
        || escalation.Trim().StartsWith("default:", StringComparison.OrdinalIgnoreCase) && escalation.Trim().Length > "default:".Length;
}
