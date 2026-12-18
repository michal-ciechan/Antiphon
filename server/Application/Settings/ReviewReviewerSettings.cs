using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #143: instance defaults for which model reviews a check, section <c>Review:Reviewers</c>, so a whole set of
/// imported checks can be routed without editing every file. <see cref="Paths"/> is keyed by a glob over the check's folder
/// (relative to its checks root: <c>.antiphon/review/checks</c>, the instance folder, a source's path or the seeds);
/// <see cref="Categories"/> by category name. Precedence: the check's own <c>model:</c> front matter, then the most specific
/// matching path, then the category, then the severity rule (<c>deep</c> for major or worse, else <c>standard</c>).
/// </summary>
public sealed class ReviewReviewerSettings
{
    public const string SectionName = "Review:Reviewers";

    public Dictionary<string, ReviewModelRouteSettings> Categories { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, ReviewModelRouteSettings> Paths { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// GitHub #153: the tier (in <c>Review:Agents:Tiers</c>) whose reviewer agent answers a chain-routed group when its completion
    /// chain gives no usable answer (every entry failed or answered with something that is not a <c>review-findings/1</c>
    /// document for the group's checks), for chain routes that name no <see cref="ReviewModelRouteSettings.Fallback"/> of their
    /// own. Null (the default) keeps today's behaviour: the reviewer fails.
    /// </summary>
    public string? ChainFallback { get; set; }

    public const string SessionPerGroup = "per-group";
    public const string SessionShared = "shared";
    public const string SessionFork = "fork";

    /// <summary>
    /// GitHub #270: <c>per-group</c> (the default): every reviewer group is its own one-shot CLI call, all started at once.
    /// <c>shared</c>: the groups that run on the same <c>claude-code</c> CLI profile and model run one after the other as follow-up prompts in
    /// one resumed Claude Code session, bin-packed groups first, then <c>own</c> groups, then bypass groups. The first sends the pack; each
    /// later one only its own checks, with the pack, the files already read and the earlier turns still in context and in the prompt cache.
    /// Each follow-up still answers in <c>review-findings/1</c> for its own checks and records its own cost, turns and cache use. Groups on a
    /// completion chain, the <c>api</c> transport, another CLI profile or a shadow replica keep their own call. An eval variant's
    /// <c>reviewerSession</c> overrides it per run.
    /// GitHub #342: <c>fork</c>: the same groups share one base session instead: a base call per chain loads the shared prefix and the
    /// pack once (the only call that writes it to the prompt cache), then every group runs at once as a fork of it
    /// (<c>--resume &lt;base&gt; --fork-session</c>) with only its own checks, so each reads the pack from the cache, sees no other group's
    /// turns and records only its own usage; the base call's cost goes on the fan-out step.
    /// </summary>
    public string Session { get; set; } = SessionPerGroup;

    /// <summary>
    /// GitHub #342: with <see cref="Session"/> <c>fork</c>, the oldest a base session may be when a fork starts (under the provider's
    /// five-minute cache lifetime). An older base gets one cheap turn first, which reads the pack back from the cache and keeps it warm.
    /// 0 never refreshes.
    /// </summary>
    public int ForkMaxBaseAgeSeconds { get; set; } = 240;

    /// <summary>GitHub #342: whether <paramref name="mode"/> (a parsed <see cref="Session"/>) chains groups on one claude-code session.</summary>
    public static bool SharesSession(string? mode) => ParseSession(mode) is SessionShared or SessionFork;

    /// <summary>
    /// GitHub #270: with <see cref="Session"/> <c>shared</c>, each <c>own</c> group (<c>group: own</c>, <c>Review:Policy:OwnGroupChecks</c>)
    /// gets a fresh context of its own instead of following the shared session, for checks that a long shared context may dilute.
    /// </summary>
    public bool FreshSessionForOwn { get; set; }

    /// <summary>
    /// CARD-2522 (GitHub #292): with <see cref="Session"/> <c>shared</c>, the Claude Code config directory (<c>CLAUDE_CONFIG_DIR</c>, where it
    /// keeps the session a follow-up resumes) for the shared-session reviewer calls: an absolute path the server can write. Empty (the
    /// default) keeps the CLI's own directory, unless the server sets no <c>CLAUDE_CONFIG_DIR</c>, <c>~/.claude</c> cannot be written and holds
    /// no sign-in: then a private <c>claude-config</c> folder under the reviewers' work root. Credentials from the environment still apply.
    /// </summary>
    public string? SessionConfigDirectory { get; set; }

    /// <summary>GitHub #270, #342: <c>per-group</c>, <c>shared</c> or <c>fork</c> (no value is the default, <c>per-group</c>); null for an unknown value.</summary>
    public static string? ParseSession(string? value) => string.IsNullOrWhiteSpace(value)
        ? SessionPerGroup
        : value.Trim().ToLowerInvariant() switch
        {
            SessionPerGroup => SessionPerGroup,
            SessionShared => SessionShared,
            SessionFork => SessionFork,
            _ => null,
        };

    public const string PrefixWarmupAuto = "auto";
    public const string PrefixWarmupOff = "off";

    /// <summary>
    /// With <c>auto</c> (the default), CLI and API followers give the lead a chance to warm the provider's prompt cache.
    /// They wait for its first output or its end, up to <see cref="PrefixWarmupMaxWaitSeconds"/> each.
    /// <c>off</c> bypasses the wait. Delegated reviewers (long-running sessions) are unaffected.
    /// </summary>
    public string PrefixWarmup { get; set; } = PrefixWarmupAuto;

    /// <summary>GitHub #162: the longest the other reviewers wait on the first one's output; a slow first call never stalls them longer.</summary>
    public int PrefixWarmupMaxWaitSeconds { get; set; } = 120;

    /// <summary>GitHub #162: true for <c>auto</c> (or no value); false for <c>off</c>.</summary>
    public bool WarmsPrefix => !string.Equals(PrefixWarmup?.Trim(), PrefixWarmupOff, StringComparison.OrdinalIgnoreCase);

    /// <summary>GitHub #162: true for <c>auto</c>, <c>off</c> or no value (case-insensitive).</summary>
    public static bool IsKnownPrefixWarmup(string? value) => string.IsNullOrWhiteSpace(value)
        || value.Trim().Equals(PrefixWarmupAuto, StringComparison.OrdinalIgnoreCase)
        || value.Trim().Equals(PrefixWarmupOff, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #162 follow-up: <c>auto</c> (the default) or <c>off</c>. The provider's prompt cache matches at cache breakpoints (block
    /// ends), not at any byte prefix, so a shared prefix inside one user block is never read by the next reviewer. With <c>auto</c> the
    /// shared prefix (the brief and the pack's shared section) is its own cached block: the <c>claude-code</c> CLI profile gets it as
    /// appended system text (<c>--append-system-prompt-file</c>) with only the group's part on stdin, and the <c>api</c> transport's
    /// <c>anthropic-messages</c> dialect sends it as a second system block with a <c>cache_control</c> breakpoint. <c>off</c> sends the whole
    /// brief as the user message (the CLI) or the first user block (the api transport), as before. Other CLI profiles and
    /// <c>openai-chat</c> (which caches by prefix) are unchanged either way.
    /// </summary>
    public string PrefixAsSystemPrompt { get; set; } = PrefixWarmupAuto;

    /// <summary>GitHub #162 follow-up: true for <c>auto</c> (or no value); false for <c>off</c>.</summary>
    public bool SharedPrefixAsSystem => !string.Equals(PrefixAsSystemPrompt?.Trim(), PrefixWarmupOff, StringComparison.OrdinalIgnoreCase);

    public const string CacheAffinityOff = "off";
    public const string CacheAffinityRun = "run";
    public const string CacheAffinityPack = "pack";
    public const string DefaultCacheAffinityHeader = "x-session-affinity";

    /// <summary>
    /// GitHub #162 follow-up: the routing key sent with every reviewer call so a load-balancing gateway can keep the reviewers that share
    /// a prompt prefix on one backend deployment (each deployment has its own prompt cache, so a call routed elsewhere writes the
    /// prefix again). <c>pack</c>: <c>pack-</c> and the first 16 hex characters of the SHA-256 of the shared prefix, so reviewers (and
    /// later runs) with the same prefix share a key (the default since 2026-12-08); <c>run</c>: <c>run-</c> and the run id; <c>off</c>:
    /// no header. So by default every reviewer call sends <c>x-session-affinity: pack-&lt;hash of the shared prefix&gt;</c>. The key goes
    /// in <see cref="CacheAffinityHeader"/>: a request header on the <c>api</c> transport, and through <c>ANTHROPIC_CUSTOM_HEADERS</c>
    /// (added to any value already set) for the <c>claude-code</c> CLI profile. The gateway must be set up to route on it (sticky
    /// sessions / session affinity); a gateway that ignores the header is unaffected. Set <c>off</c> to send nothing.
    /// </summary>
    public string CacheAffinity { get; set; } = CacheAffinityPack;

    /// <summary>GitHub #162 follow-up: the header that carries <see cref="CacheAffinity"/>'s key (<c>x-session-affinity</c>).</summary>
    public string CacheAffinityHeader { get; set; } = DefaultCacheAffinityHeader;

    /// <summary>GitHub #162 follow-up: <c>off</c>, <c>run</c> or <c>pack</c> (no value is the default, <c>pack</c>); null for an unknown value.</summary>
    public static string? ParseCacheAffinity(string? value) => string.IsNullOrWhiteSpace(value)
        ? CacheAffinityPack
        : value.Trim().ToLowerInvariant() switch
        {
            CacheAffinityOff => CacheAffinityOff,
            CacheAffinityRun => CacheAffinityRun,
            CacheAffinityPack => CacheAffinityPack,
            _ => null,
        };

    /// <summary>GitHub #162 follow-up: a header name is an HTTP token: ASCII letters, digits and <c>!#$%&amp;'*+-.^_`|~</c>.</summary>
    public static bool IsHeaderName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim().All(c => c < 128 && (char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c)));

    /// <summary>
    /// GitHub #164: <c>Review:Reviewers:Limits</c>, the per-call caps on one reviewer call (turns, input tokens, cost, minutes), with
    /// overrides per tier, model, completion chain and reviewer group. A call that reaches a cap is stopped cleanly: the findings it
    /// already produced are kept and its node is marked <c>capped</c>.
    /// </summary>
    public ReviewReviewerLimitSettings Limits { get; set; } = new();
}

/// <summary>
/// GitHub #164: caps on one reviewer call. A null value inherits the less specific level's; 0 turns that cap off.
/// <see cref="MaxTurns"/> is agent turns (model responses; tool calls for Codex), <see cref="MaxInputTokens"/> all input tokens
/// the call sent (fresh, cache read and cache write, summed over its turns), <see cref="MaxCostUsd"/> the call's cost (the CLI's
/// own budget flag where it has one, else the running total priced from <c>Review:Providers</c>), <see cref="MaxMinutes"/> its
/// wall time.
/// </summary>
public class ReviewCallLimitSettings
{
    public int? MaxTurns { get; set; }
    public long? MaxInputTokens { get; set; }
    public decimal? MaxCostUsd { get; set; }
    public double? MaxMinutes { get; set; }
}

/// <summary>
/// GitHub #164: the instance caps (<c>Review:Reviewers:Limits:MaxTurns</c> and so on) and their overrides, most specific first:
/// <see cref="Groups"/> (reviewer group key, such as <c>security@deep</c>, or its name before <c>@</c>), <see cref="Chains"/>
/// (completion chain name, for a chain-routed group), <see cref="Models"/> (the model the call runs on), <see cref="Tiers"/>
/// (<c>cheap</c>, <c>standard</c>, <c>deep</c>), then the instance values. The defaults are ceilings that a normal call never
/// reaches, about 3x the p95 of the calls measured (Opus reviewers took 8 to 32 turns and a few minutes): 100 turns and 30 minutes,
/// with no token or cost cap.
/// </summary>
public sealed class ReviewReviewerLimitSettings : ReviewCallLimitSettings
{
    public const int DefaultMaxTurns = 100;
    public const double DefaultMaxMinutes = 30;

    public ReviewReviewerLimitSettings()
    {
        MaxTurns = DefaultMaxTurns;
        MaxMinutes = DefaultMaxMinutes;
    }

    public Dictionary<string, ReviewCallLimitSettings> Tiers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ReviewCallLimitSettings> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ReviewCallLimitSettings> Chains { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ReviewCallLimitSettings> Groups { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The caps for one call: each value from the most specific level that sets it; 0 or less is no cap.</summary>
    public ReviewCallLimits For(string? tier, string? model, string? chain, string? group)
    {
        var levels = new List<ReviewCallLimitSettings>();
        if (!string.IsNullOrWhiteSpace(group))
        {
            var key = group.Trim();
            if (Groups.TryGetValue(key, out var exact))
                levels.Add(exact);
            else if (key.IndexOf('@') is > 0 and var at && Groups.TryGetValue(key[..at], out var named))
                levels.Add(named);
        }

        Add(Chains, chain);
        Add(Models, model);
        Add(Tiers, tier);
        levels.Add(this);
        return new ReviewCallLimits(
            Positive(levels.Select(l => l.MaxTurns).FirstOrDefault(v => v is not null)),
            Positive(levels.Select(l => l.MaxInputTokens).FirstOrDefault(v => v is not null)),
            levels.Select(l => l.MaxCostUsd).FirstOrDefault(v => v is not null) is > 0m and var cost ? cost : null,
            levels.Select(l => l.MaxMinutes).FirstOrDefault(v => v is not null) is > 0d and var minutes ? minutes : null);

        void Add(Dictionary<string, ReviewCallLimitSettings> rows, string? key)
        {
            if (!string.IsNullOrWhiteSpace(key) && rows.TryGetValue(key.Trim(), out var row))
                levels.Add(row);
        }
    }

    private static T? Positive<T>(T? value) where T : struct, IComparable<T> =>
        value is { } v && v.CompareTo(default) > 0 ? v : null;

    /// <summary>Each negative cap, named by its key.</summary>
    internal IEnumerable<string> Problems(string section)
    {
        foreach (var (where, row) in new[] { ($"{section}:Limits", (ReviewCallLimitSettings)this) }
                     .Concat(Tiers.Select(r => ($"{section}:Limits:Tiers:{r.Key}", r.Value)))
                     .Concat(Models.Select(r => ($"{section}:Limits:Models:{r.Key}", r.Value)))
                     .Concat(Chains.Select(r => ($"{section}:Limits:Chains:{r.Key}", r.Value)))
                     .Concat(Groups.Select(r => ($"{section}:Limits:Groups:{r.Key}", r.Value))))
        {
            if (row.MaxTurns < 0 || row.MaxInputTokens < 0 || row.MaxCostUsd < 0 || row.MaxMinutes < 0)
                yield return $"{where}: a cap must not be negative; 0 turns it off.";
        }
    }
}

/// <summary>GitHub #164: the caps one reviewer call runs under; null is no cap.</summary>
public sealed record ReviewCallLimits(int? MaxTurns, long? MaxInputTokens, decimal? MaxCostUsd, double? MaxMinutes)
{
    public const string Turns = "MaxTurns";
    public const string InputTokens = "MaxInputTokens";
    public const string CostUsd = "MaxCostUsd";
    public const string Minutes = "MaxMinutes";

    /// <summary>GitHub #279: not a cap. A push superseded the round, so the call was stopped and its usage so far kept.</summary>
    public const string Superseded = "Superseded";

    public static readonly ReviewCallLimits None = new(null, null, null, null);

    /// <summary><c>MaxTurns 100 reached</c>: the cap <paramref name="limit"/> and its value.</summary>
    public string Reached(string limit) => limit switch
    {
        Turns => FormattableString.Invariant($"{Turns} {MaxTurns} reached"),
        InputTokens => FormattableString.Invariant($"{InputTokens} {MaxInputTokens:N0} reached"),
        CostUsd => FormattableString.Invariant($"{CostUsd} ${MaxCostUsd:0.####} reached"),
        Minutes => FormattableString.Invariant($"{Minutes} {MaxMinutes:0.#} reached"),
        Superseded => "superseded by a push",
        _ => $"{limit} reached",
    };
}

/// <summary>One model choice: exactly one of <see cref="Tier"/>, <see cref="Chain"/> or <see cref="Profile"/>.</summary>
public sealed class ReviewModelRouteSettings
{
    /// <summary>
    /// GitHub #153: with <see cref="Chain"/> only, the tier whose reviewer agent answers when the chain gives no usable answer
    /// (over <see cref="ReviewReviewerSettings.ChainFallback"/>).
    /// </summary>
    public string? Fallback { get; set; }

    /// <summary>A tier in <c>Review:Agents:Tiers</c> (default <c>cheap</c>, <c>standard</c>, <c>deep</c>).</summary>
    public string? Tier { get; set; }

    /// <summary>A completion chain in <c>Review:Completions:Chains</c>: the reviewer answers from its pack alone, with no checkout.</summary>
    public string? Chain { get; set; }

    /// <summary>A CLI reviewer profile (<c>claude-code</c>, <c>codex</c>); on the delegation transport it picks the agent kind.</summary>
    public string? Profile { get; set; }
}

/// <summary>
/// GitHub #143: refuses to start with a <c>Review:Reviewers</c> row that names no model or more than one, a tier missing from
/// <c>Review:Agents:Tiers</c>, an unknown or unsafe CLI profile, or an empty path glob; also a <c>Review:Agents:Tiers</c>
/// list with a blank entry. Each problem names its key.
/// </summary>
public sealed class ReviewReviewerSettingsValidator(IOptions<ReviewAgentSettings> agents) : IValidateOptions<ReviewReviewerSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewReviewerSettings options) =>
        ReviewCliProfileValidation.Result(Problems(options, agents.Value));

    public static IReadOnlyList<string> Problems(ReviewReviewerSettings options, ReviewAgentSettings agents)
    {
        var problems = new List<string>();
        // GitHub #162: the prefix warm-up is auto or off, and its wait is not negative.
        if (!ReviewReviewerSettings.IsKnownPrefixWarmup(options.PrefixWarmup))
            problems.Add($"{ReviewReviewerSettings.SectionName}:PrefixWarmup '{options.PrefixWarmup!.Trim()}' is not known; use " +
                $"'{ReviewReviewerSettings.PrefixWarmupAuto}' (the default) or '{ReviewReviewerSettings.PrefixWarmupOff}'.");
        if (options.PrefixWarmupMaxWaitSeconds < 0)
            problems.Add($"{ReviewReviewerSettings.SectionName}:PrefixWarmupMaxWaitSeconds must not be negative.");
        // GitHub #162 follow-up: the shared prefix as system text is auto or off; the cache affinity key is off, run or pack, in a valid header.
        if (!ReviewReviewerSettings.IsKnownPrefixWarmup(options.PrefixAsSystemPrompt))
            problems.Add($"{ReviewReviewerSettings.SectionName}:PrefixAsSystemPrompt '{options.PrefixAsSystemPrompt!.Trim()}' is not known; use " +
                $"'{ReviewReviewerSettings.PrefixWarmupAuto}' (the default) or '{ReviewReviewerSettings.PrefixWarmupOff}'.");
        var affinity = ReviewReviewerSettings.ParseCacheAffinity(options.CacheAffinity);
        if (affinity is null)
            problems.Add($"{ReviewReviewerSettings.SectionName}:CacheAffinity '{options.CacheAffinity!.Trim()}' is not known; use " +
                $"'{ReviewReviewerSettings.CacheAffinityPack}' (the default), '{ReviewReviewerSettings.CacheAffinityOff}' or '{ReviewReviewerSettings.CacheAffinityRun}'.");
        else if (affinity != ReviewReviewerSettings.CacheAffinityOff && !ReviewReviewerSettings.IsHeaderName(options.CacheAffinityHeader))
            problems.Add($"{ReviewReviewerSettings.SectionName}:CacheAffinityHeader '{options.CacheAffinityHeader?.Trim()}' is not a valid header name " +
                $"(for example '{ReviewReviewerSettings.DefaultCacheAffinityHeader}').");
        // GitHub #270: the reviewer session mode is per-group or shared.
        if (ReviewReviewerSettings.ParseSession(options.Session) is null)
            problems.Add($"{ReviewReviewerSettings.SectionName}:Session '{options.Session!.Trim()}' is not known; use " +
                $"'{ReviewReviewerSettings.SessionPerGroup}' (the default), '{ReviewReviewerSettings.SessionShared}' or '{ReviewReviewerSettings.SessionFork}'.");
        if (options.ForkMaxBaseAgeSeconds < 0)
            problems.Add($"{ReviewReviewerSettings.SectionName}:ForkMaxBaseAgeSeconds must not be negative.");
        // CARD-2522: the shared session's Claude Code config directory is an absolute path.
        if (!string.IsNullOrWhiteSpace(options.SessionConfigDirectory) && !Path.IsPathFullyQualified(options.SessionConfigDirectory.Trim()))
            problems.Add($"{ReviewReviewerSettings.SectionName}:SessionConfigDirectory '{options.SessionConfigDirectory.Trim()}' is not an absolute path.");
        // GitHub #164: no negative per-call cap.
        if (options.Limits is { } limits)
            problems.AddRange(limits.Problems(ReviewReviewerSettings.SectionName));
        if (agents.Tiers is { } tiers && tiers.Any(string.IsNullOrWhiteSpace))
            problems.Add($"{ReviewAgentSettings.SectionName}:Tiers has a blank entry; list tier names, least capable first.");
        // GitHub #153: a chain fallback names a configured tier.
        if (options.ChainFallback is { } fallback && !agents.IsKnownTier(fallback))
            problems.Add($"{ReviewReviewerSettings.SectionName}:ChainFallback '{fallback.Trim()}' is not a configured tier; use one of " +
                $"{string.Join(", ", agents.EffectiveTiers)} ({ReviewAgentSettings.SectionName}:Tiers).");
        foreach (var (category, row) in options.Categories)
            Check($"{ReviewReviewerSettings.SectionName}:Categories:{category}", row);
        foreach (var (glob, row) in options.Paths)
        {
            var where = $"{ReviewReviewerSettings.SectionName}:Paths:{glob}";
            if (string.IsNullOrWhiteSpace(glob))
                problems.Add($"{where}: the key must be a folder glob such as 'style/**'.");
            Check(where, row);
        }

        return problems;

        void Check(string where, ReviewModelRouteSettings row)
        {
            var set = new[] { ("Tier", row.Tier), ("Chain", row.Chain), ("Profile", row.Profile) }
                .Where(p => !string.IsNullOrWhiteSpace(p.Item2)).ToList();
            if (set.Count != 1)
            {
                problems.Add(set.Count == 0
                    ? $"{where}: set exactly one of Tier, Chain or Profile."
                    : $"{where}: sets {string.Join(" and ", set.Select(p => p.Item1))}; set exactly one of Tier, Chain or Profile.");
                return;
            }

            if (row.Tier is { } tier && !string.IsNullOrWhiteSpace(tier) && !agents.IsKnownTier(tier))
                problems.Add($"{where}:Tier '{tier.Trim()}' is not a configured tier; use one of {string.Join(", ", agents.EffectiveTiers)} " +
                    $"({ReviewAgentSettings.SectionName}:Tiers).");
            if (ReviewCliProfiles.Problem($"{where}:Profile", row.Profile) is { } profile)
                problems.Add(profile);
            if (row.Fallback is { } rowFallback)
            {
                if (string.IsNullOrWhiteSpace(row.Chain))
                    problems.Add($"{where}:Fallback is set without a Chain; only a chain route can fall back to a tier.");
                else if (!agents.IsKnownTier(rowFallback))
                    problems.Add($"{where}:Fallback '{rowFallback.Trim()}' is not a configured tier; use one of " +
                        $"{string.Join(", ", agents.EffectiveTiers)} ({ReviewAgentSettings.SectionName}:Tiers).");
            }
        }
    }
}
