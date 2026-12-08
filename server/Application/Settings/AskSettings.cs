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

    /// <summary>The kind's settings: configured, else the defaults (remind once, after a day; card questions after three).</summary>
    public AskKindSettings For(string kind) =>
        Kinds.TryGetValue(kind, out var configured) && configured is not null
            ? configured
            : new AskKindSettings { ExpiresAfterMinutes = string.Equals(kind, "card-question", StringComparison.OrdinalIgnoreCase) ? 3 * 1440 : 1440 };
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
