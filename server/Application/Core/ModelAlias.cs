using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Canonical family-alias vocabulary for <c>ModelAvailabilityHold.ModelAlias</c> (CARD-0022).
/// Pure: no clock, no database. The stub row's <c>message.model</c> is <c>&lt;synthetic&gt;</c>
/// — never pass that in as <paramref name="raw"/>.
/// </summary>
public static class ModelAlias
{
    /// <summary>CARD-0309 kind-wide hold. AutoDetected never writes this.</summary>
    public const string KindWide = "*";

    public const string Fable = "fable";
    public const string Opus = "opus";
    public const string Sonnet = "sonnet";
    public const string Haiku = "haiku";
    public const string Grok47 = "grok-4.7";
    public const string Grok46 = "grok-4.6";
    public const string Gpt6Astra = "gpt-6-astra";
    public const string Gpt62Astra = "gpt-6.2-astra";
    public const string Gpt63Astra = "gpt-6.3-astra";
    public const string Gpt62Sol = "gpt-6.2-sol";
    public const string Gpt61Sol = "gpt-6.1-sol";
    public const string Gpt6Sol = "gpt-6-sol";
    public const string Gpt56Sol = "gpt-5.6-sol";
    public const string Gpt56Terra = "gpt-5.6-terra";
    public const string Gpt56Luna = "gpt-5.6-luna";

    /// <summary>
    /// Every alias <see cref="ModelLevelAliases"/> launches for <see cref="AgentTaskService.DelegatableKinds"/>,
    /// plus the off-ladder Codex aliases <c>gpt-6-astra</c> and <c>gpt-6.3-astra</c> (CARD-2437; codex-cli
    /// 0.177.3+) a caller can select explicitly.
    /// <c>ListAvailable</c> is this set minus currently held rows.
    /// </summary>
    public static readonly IReadOnlyList<(AgentKind Kind, string Alias)> DelegatableAliases =
    [
        (AgentKind.ClaudeCode, Fable),
        (AgentKind.ClaudeCode, Opus),
        (AgentKind.ClaudeCode, Sonnet),
        (AgentKind.ClaudeCode, Haiku),
        (AgentKind.Grok, Grok47),
        (AgentKind.Codex, Gpt6Astra),
        (AgentKind.Codex, Gpt62Sol),
        (AgentKind.Codex, Gpt56Luna),
        (AgentKind.Codex, Gpt62Astra),
        (AgentKind.Codex, Gpt63Astra),
    ];

    /// <summary>
    /// Current-tier alias vocabulary (CARD-0309): a known <see cref="DelegatableAliases"/> value
    /// or <see cref="KindWide"/>, case-insensitive. Unknown text (including TUI names like
    /// <c>claude-fable-5</c>) returns null. Manual PUT/DELETE use <see cref="Normalize"/>
    /// instead so recognized explicit model ids remain operable after a tier-ladder change.
    /// </summary>
    public static string? CanonicalHoldAlias(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed == KindWide)
            return KindWide;

        var lower = trimmed.ToLowerInvariant();
        foreach (var (_, alias) in DelegatableAliases)
        {
            if (lower == alias)
                return alias;
        }

        return null;
    }

    /// <summary>
    /// Map TUI / launch text onto a canonical alias. Unknown text returns null so the caller
    /// can fall back to the session's launch alias rather than pausing a guessed model.
    /// </summary>
    public static string? Normalize(AgentKind kind, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed == KindWide)
            return KindWide;

        var folded = Fold(trimmed);
        if (folded.Length == 0)
            return null;

        // Kind-agnostic: the hold table is keyed (Kind, Alias), so "fable" on a Grok row is
        // legal but unused. Recognition is by the string, not by kind, so a Claude stub that
        // names "Fable 5" still maps while the session kind is being resolved.
        if (IsFable(folded)) return Fable;
        if (IsOpus(folded)) return Opus;
        if (IsSonnet(folded)) return Sonnet;
        if (IsHaiku(folded)) return Haiku;
        if (IsGrok47(folded)) return Grok47;
        if (IsGrok46(folded)) return Grok46;
        if (IsAstra63(folded)) return Gpt63Astra;
        if (IsAstra62(folded)) return Gpt62Astra;
        if (IsSol62(folded)) return Gpt62Sol;
        if (IsAstra(folded)) return Gpt6Astra;
        if (IsSol61(folded)) return Gpt61Sol;
        if (IsSol6(folded)) return Gpt6Sol;
        if (IsSol(folded)) return Gpt56Sol;
        if (IsTerra(folded)) return Gpt56Terra;
        if (IsLuna(folded)) return Gpt56Luna;

        // Already-canonical aliases survive a second pass.
        foreach (var (_, alias) in DelegatableAliases)
        {
            if (folded == alias)
                return alias;
        }

        _ = kind;
        return null;
    }

    /// <summary>Lowercase, collapse whitespace, turn separators into spaces.</summary>
    internal static string Fold(string raw)
    {
        Span<char> buffer = stackalloc char[raw.Length];
        var n = 0;
        var lastSpace = true;
        foreach (var ch in raw)
        {
            if (ch is '-' or '_' or '/' or '.')
            {
                if (!lastSpace)
                {
                    buffer[n++] = ' ';
                    lastSpace = true;
                }
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace)
                {
                    buffer[n++] = ' ';
                    lastSpace = true;
                }
                continue;
            }

            buffer[n++] = char.ToLowerInvariant(ch);
            lastSpace = false;
        }

        if (n > 0 && buffer[n - 1] == ' ')
            n--;
        return new string(buffer[..n]);
    }

    private static bool IsFable(string folded) =>
        folded is "fable" or "fable 5" or "claude fable" or "claude fable 5";

    // "opus 5 5" / "claude opus 5 5" are what Fold() makes of an "Opus 5.5" usage-limit hold
    // line (and of "claude-opus-5-5"); without them the CARD-0022/0309 hold path had no alias.
    // "opus 5 6" is the same for Opus 5.6, which Claude Code 2.1.354+ resolves the opus alias to.
    private static bool IsOpus(string folded) =>
        folded is "opus" or "opus 5" or "opus 5 5" or "opus 5 6"
            or "claude opus" or "claude opus 5" or "claude opus 5 5" or "claude opus 5 6";

    // "sonnet 5 5" / "claude sonnet 5 5" are the same fold for a "Sonnet 5.5" hold line and for
    // "claude-sonnet-5-5" (Claude Code 2.1.284+ resolves the sonnet alias to it); "sonnet 5 6"
    // likewise for Sonnet 5.6 (Claude Code 2.1.354+).
    private static bool IsSonnet(string folded) =>
        folded is "sonnet" or "sonnet 5" or "sonnet 5 5" or "sonnet 5 6"
            or "claude sonnet" or "claude sonnet 5" or "claude sonnet 5 5" or "claude sonnet 5 6";

    private static bool IsHaiku(string folded) =>
        folded is "haiku" or "haiku 4 5" or "haiku 45" or "claude haiku" or "claude haiku 4 5" or "claude haiku 45";

    private static bool IsGrok47(string folded) =>
        folded is "grok 4 7" or "grok 47" or "grok";

    private static bool IsGrok46(string folded) =>
        folded is "grok 4 6" or "grok 46";

    // Folded "gpt 6 3 astra" is the explicit CARD-2437 slug (catalog display name "GPT-6.3-Astra").
    private static bool IsAstra63(string folded) =>
        folded is "gpt 6 3 astra" or "gpt63 astra";

    // Folded "gpt 6 2 astra" is the Frontier launch slug.
    private static bool IsAstra62(string folded) =>
        folded is "gpt 6 2 astra" or "gpt62 astra";

    // Folded "gpt 6 2 sol" is the launched High and Medium slug. Bare "sol" stays historical.
    private static bool IsSol62(string folded) =>
        folded is "gpt 6 2 sol" or "gpt62 sol";

    // Bare "astra" keeps its historical meaning for holds and TUI text.
    private static bool IsAstra(string folded) =>
        folded is "gpt 6 astra" or "gpt6 astra" or "astra";

    // Bare "sol" keeps its gpt-6-sol meaning for existing hold text and rows. Versioned Sol
    // ids require an explicit name; older Sol and Terra ids remain recognized history.
    private static bool IsSol61(string folded) =>
        folded is "gpt 6 1 sol" or "gpt61 sol";

    private static bool IsSol6(string folded) =>
        folded is "gpt 6 sol" or "gpt6 sol" or "sol";

    private static bool IsSol(string folded) =>
        folded is "gpt 5 6 sol" or "gpt 56 sol";

    private static bool IsTerra(string folded) =>
        folded is "gpt 5 6 terra" or "gpt 56 terra" or "terra";

    private static bool IsLuna(string folded) =>
        folded is "gpt 5 6 luna" or "gpt 56 luna" or "luna";
}
