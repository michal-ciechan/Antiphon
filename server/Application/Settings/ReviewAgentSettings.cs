using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// The reviewer agents (review engine design 4.7), section <c>Review:Agents</c>. Each reviewer group is
/// one read-only delegate task: <see cref="Role"/> (Review), a fresh worktree cut at the reviewed head,
/// <see cref="Kind"/> and the level of the group's tier, on <see cref="Runner"/> when set. A subject's
/// repo maps to an Antiphon project by <see cref="Repos"/>, else by the project's
/// <c>GitRepositoryUrl</c> (GitHub) or <c>LocalRepositoryPath</c> (local git).
/// </summary>
public sealed class ReviewAgentSettings
{
    public const string SectionName = "Review:Agents";

    /// <summary>
    /// How reviewers run: <see cref="ReviewAgentTransports.Delegation"/> (the default, a delegate task on a
    /// session runner) or <see cref="ReviewAgentTransports.Cli"/> (one-shot <c>claude -p</c> on this server,
    /// for an instance with no session runner). Read once at startup by Program.cs.
    /// </summary>
    public string Transport { get; set; } = ReviewAgentTransports.Delegation;

    /// <summary>The one-shot <c>claude -p</c> transport, section <c>Review:Agents:Cli</c>.</summary>
    public ReviewAgentCliSettings Cli { get; set; } = new();

    /// <summary>GitHub #173: the direct model API transport (<c>api</c>), section <c>Review:Agents:Api</c>.</summary>
    public ReviewAgentApiSettings Api { get; set; } = new();

    /// <summary>
    /// GitHub #173: the transport (<c>delegation</c>, <c>cli</c> or <c>api</c>) per reviewer group key, over the repo row, tier and
    /// instance. A group split off by its model (<c>security@cheap</c>) or a numbered split (<c>security-2</c>) takes its base key's row.
    /// </summary>
    public Dictionary<string, string> GroupTransports { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>GitHub #173: the transport per group tier (<c>cheap</c>, <c>standard</c>, <c>deep</c>), over the instance's.</summary>
    public Dictionary<string, string> TierTransports { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #173: the transport one reviewer runs on, and where it came from (<c>run</c>, <c>group</c>, <c>repo</c>, <c>tier</c>,
    /// <c>instance</c>). Precedence, most specific first, like the CLI profile (GitHub #120): the run's own (an eval variant's
    /// <c>reviewerTransport</c>), the group's row in <see cref="GroupTransports"/>, the repo row's <see cref="ReviewAgentRepo.Transport"/>,
    /// the tier's row in <see cref="TierTransports"/>, else <see cref="Transport"/>.
    /// </summary>
    public (string Transport, string Source) TransportFor(string? runTransport, string? groupKey, string? repo, string? tier)
    {
        if (ReviewAgentTransports.Normalize(runTransport) is { } run)
            return (run, "run");
        if (GroupRow(GroupTransports, groupKey) is { } group && ReviewAgentTransports.Normalize(group) is { } byGroup)
            return (byGroup, "group");
        if (repo is not null && ReviewAgentTransports.Normalize(FindRepo(repo)?.Transport) is { } byRepo)
            return (byRepo, "repo");
        if (!string.IsNullOrWhiteSpace(tier) && TierTransports.TryGetValue(tier.Trim(), out var row)
            && ReviewAgentTransports.Normalize(row) is { } byTier)
            return (byTier, "tier");
        return (ReviewAgentTransports.Normalize(Transport) ?? ReviewAgentTransports.Delegation, "instance");
    }

    /// <summary>GitHub #173: true when any reviewer can run on the <c>api</c> transport (instance, group, repo or tier).</summary>
    public bool UsesApi => ReviewAgentTransports.IsApi(Transport)
        || GroupTransports.Values.Concat(TierTransports.Values).Concat(Repos.Select(r => r.Transport)).Any(ReviewAgentTransports.IsApi);

    /// <summary>GitHub #173: every transport route that names no known transport, and an <c>api</c> transport that cannot call, as startup errors.</summary>
    public IReadOnlyList<string> TransportProblems()
    {
        var problems = new List<string>();
        if (EstimatePricePerMillionUsd <= 0m)
            problems.Add($"{SectionName}:EstimatePricePerMillionUsd {EstimatePricePerMillionUsd} must be above 0 (GitHub #279: a stopped call is " +
                "priced at it when nothing else prices it).");
        void Check(string where, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !ReviewAgentTransports.IsKnown(value))
                problems.Add($"{where} '{value.Trim()}' is not a reviewer transport; use '{ReviewAgentTransports.Delegation}', "
                    + $"'{ReviewAgentTransports.Cli}' or '{ReviewAgentTransports.Api}'.");
        }

        foreach (var (group, value) in GroupTransports)
            Check($"{SectionName}:GroupTransports:{group}", value);
        foreach (var (tier, value) in TierTransports)
        {
            Check($"{SectionName}:TierTransports:{tier}", value);
            if (!IsKnownTier(tier))
                problems.Add($"{SectionName}:TierTransports:{tier}: '{tier}' is not a configured tier; use one of {string.Join(", ", EffectiveTiers)}.");
        }
        for (var i = 0; i < Repos.Count; i++)
            Check($"{SectionName}:Repos:{i} ({Repos[i].Repo}):Transport", Repos[i].Transport);
        if (UsesApi)
            problems.AddRange(Api.Problems($"{SectionName}:Api"));
        return problems;
    }

    /// <summary>The row for <paramref name="groupKey"/>: exact, then the key before <c>@</c>, then the key without a <c>-N</c> split suffix.</summary>
    private static string? GroupRow(Dictionary<string, string> rows, string? groupKey)
    {
        if (string.IsNullOrWhiteSpace(groupKey) || rows.Count == 0)
            return null;
        var key = groupKey.Trim();
        if (rows.TryGetValue(key, out var routed) && !string.IsNullOrWhiteSpace(routed))
            return routed.Trim();
        // GitHub #143: a group split off by its model (security@cheap) takes its base key's row.
        var at = key.IndexOf('@');
        if (at > 0)
            key = key[..at];
        if (rows.TryGetValue(key, out var exact) && !string.IsNullOrWhiteSpace(exact))
            return exact.Trim();
        var dash = key.LastIndexOf('-');
        if (dash > 0 && dash < key.Length - 1 && key[(dash + 1)..].All(char.IsAsciiDigit)
            && rows.TryGetValue(key[..dash], out var split) && !string.IsNullOrWhiteSpace(split))
            return split.Trim();
        return null;
    }

    /// <summary>The agent program every reviewer runs. Only the delegatable kinds (ClaudeCode, Codex, Grok) are accepted.</summary>
    public AgentKind Kind { get; set; } = AgentKind.ClaudeCode;

    /// <summary>
    /// The level per group tier (<c>cheap</c>, <c>standard</c>, <c>deep</c>, or another tier in <see cref="Tiers"/>). A tier with
    /// no row takes the nearest more capable tier that has one (GitHub #143), else <see cref="DefaultLevel"/>.
    /// </summary>
    public Dictionary<string, AgentModelLevel> Levels { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cheap"] = AgentModelLevel.Low,
        ["deep"] = AgentModelLevel.High,
        ["standard"] = AgentModelLevel.Medium,
    };

    /// <summary>
    /// GitHub #143: the named reviewer tiers, least capable first. Absent, <see cref="DefaultTiers"/> (<c>cheap</c>,
    /// <c>standard</c>, <c>deep</c>). A check, folder or category may name only a tier listed here; a tier a profile or the
    /// delegation levels do not map falls back to the next tier up the list that they do.
    /// </summary>
    public string[]? Tiers { get; set; }

    public static readonly IReadOnlyList<string> DefaultTiers = ["cheap", "standard", "deep"];

    /// <summary><see cref="Tiers"/> trimmed, lower-cased and de-duplicated, or <see cref="DefaultTiers"/> when none are set.</summary>
    public IReadOnlyList<string> EffectiveTiers =>
        Tiers?.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim().ToLowerInvariant()).Distinct().ToList() is { Count: > 0 } tiers
            ? tiers
            : DefaultTiers;

    public bool IsKnownTier(string? tier) => tier is not null && EffectiveTiers.Contains(tier.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #143: <paramref name="tier"/> and then each more capable tier in <see cref="EffectiveTiers"/>; only
    /// <paramref name="tier"/> itself when it is not listed, and nothing for null.
    /// </summary>
    public IReadOnlyList<string> TierLadder(string? tier)
    {
        if (string.IsNullOrWhiteSpace(tier))
            return [];
        var tiers = EffectiveTiers.ToList();
        var index = tiers.FindIndex(t => string.Equals(t, tier.Trim(), StringComparison.OrdinalIgnoreCase));
        return index < 0 ? [tier.Trim()] : tiers.Skip(index).ToList();
    }

    public AgentModelLevel DefaultLevel { get; set; } = AgentModelLevel.Medium;

    /// <summary>The task role. Review by default; any non-specialist role is accepted.</summary>
    public AgentTaskRole Role { get; set; } = AgentTaskRole.Review;

    /// <summary>
    /// The session runner id (<c>scripts/antiphon delegate create --runner</c>). Absent is automatic: the delegation default
    /// runner when it is eligible, else the desktop. <c>local</c> pins the desktop.
    /// </summary>
    public string? Runner { get; set; }

    /// <summary>The duration hint the task is created with (it schedules the first check-in, nothing else).</summary>
    public int ExpectedMinutes { get; set; } = 20;

    /// <summary>A reviewer task not finished this long after it was created is cancelled and its node fails.</summary>
    public int TimeoutMinutes { get; set; } = 90;

    /// <summary>
    /// A brief whose pack fits under this many characters carries the pack inline; a larger pack is
    /// read over HTTP from <c>GET /api/review-runs/{id}/packs/{iteration}/{group}</c>. The task goal
    /// limit is 20,000 characters.
    /// </summary>
    public int InlinePackMaxChars { get; set; } = 16_000;

    /// <summary>Repos mapped to a project explicitly, ahead of the project URL and path match.</summary>
    public List<ReviewAgentRepo> Repos { get; set; } = [];

    /// <summary>
    /// The <c>cli</c> transport's own clones: a GitHub repo with no <see cref="ReviewAgentRepo.LocalPath"/> is
    /// checked out from a bare mirror at <c>{MirrorRoot}/{owner}/{name}.git</c>, created on first use and
    /// fetched with the code host's credential. Absent, such a reviewer runs with the pack alone.
    /// </summary>
    public string? MirrorRoot { get; set; }

    /// <summary>
    /// GitHub #279: the rate, in USD per million fresh input tokens, that prices a stopped reviewer call's tokens when nothing else
    /// does: no price table priced them and no earlier priced call of the same model gives a rate. Cache writes cost 1.25 times it,
    /// cache reads a tenth, output five times (the weights of <c>ReviewModelPricing.EstimateCost</c>). The cost is flagged
    /// <c>estimate</c>, so a stopped call that spent tokens never records $0. Must be above 0.
    /// </summary>
    public decimal EstimatePricePerMillionUsd { get; set; } = 3m;

    public ReviewAgentRepo? FindRepo(string repo) =>
        Repos.FirstOrDefault(r => string.Equals(r.Repo.Trim(), repo, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// <c>{root}/{owner}/{name}.git</c>, lower-cased (GitHub names are case-insensitive); null without a root
    /// or for a repo that is not a plain <c>owner/name</c> of letters, digits, <c>-</c>, <c>_</c> and <c>.</c>.
    /// The bare mirror path under <see cref="MirrorRoot"/>, shared by every checkout that cuts a worktree from it.
    /// </summary>
    public static string? MirrorPath(string? root, string repo)
    {
        if (string.IsNullOrWhiteSpace(root))
            return null;
        var parts = repo.Trim().ToLowerInvariant().Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0 || p is "." or ".." || !p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            return null;
        return Path.Combine(root.Trim(), parts[0], parts[1] + ".git");
    }

    public AgentModelLevel LevelFor(string? tier) => ResolveLevel(tier).Value;

    /// <summary>
    /// GitHub #143: the delegation level for <paramref name="tier"/>: its <see cref="Levels"/> row, else the nearest more capable
    /// tier's row (recorded as <see cref="ReviewTierResolution{T}.Tier"/>), else <see cref="DefaultLevel"/>.
    /// </summary>
    public ReviewTierResolution<AgentModelLevel> ResolveLevel(string? tier)
    {
        foreach (var candidate in TierLadder(tier))
        {
            if (Levels.TryGetValue(candidate, out var level))
                return new(level, candidate, tier);
        }

        return new(DefaultLevel, null, tier);
    }

    /// <summary>
    /// GitHub #143: the <c>--model</c> for <paramref name="profile"/> and <paramref name="tier"/>, with the fallback up
    /// <see cref="EffectiveTiers"/> (<see cref="ReviewAgentCliSettings.ResolveModel"/>).
    /// </summary>
    public ReviewTierResolution<string> CliModelFor(ReviewCliProfile profile, string? tier) => Cli.ResolveModel(profile, tier, TierLadder(tier));

    /// <summary>
    /// GitHub #143: the delegation agent kind for a reviewer whose checks chose CLI profile <paramref name="modelProfile"/>
    /// (<c>claude-code</c> is Claude Code, <c>codex</c> Codex, <c>grok</c> Grok); <see cref="Kind"/> when none was chosen.
    /// </summary>
    public AgentKind KindFor(string? modelProfile) => ReviewCliProfiles.Find(modelProfile)?.Name switch
    {
        ReviewCliProfiles.ClaudeCodeName => AgentKind.ClaudeCode,
        ReviewCliProfiles.CodexName => AgentKind.Codex,
        ReviewCliProfiles.GrokName => AgentKind.Grok,
        _ => Kind,
    };

    /// <summary>
    /// GitHub #120: the CLI profile name for one reviewer of the <c>cli</c> transport, and where it came from. Precedence,
    /// most specific first: the run's own (<paramref name="runProfile"/>, set by an eval case or the create-run request),
    /// the reviewer group's row in <c>Cli:GroupProfiles</c> (exact key, then the key without a <c>-N</c> split suffix), the
    /// repo row's <see cref="ReviewAgentRepo.CliProfile"/>, the instance's <c>Cli:Profile</c>, else <c>claude-code</c>.
    /// The name is not checked here: <see cref="ReviewCliProfiles.RequireReadOnly"/> refuses an unknown or unsafe one.
    /// </summary>
    /// <param name="modelProfile">GitHub #143: the profile the group's checks chose (front matter, folder or category); after the run's own.</param>
    public (string Profile, ReviewCliProfileSource Source) CliProfileFor(string? runProfile, string? groupKey, string? repo,
        string? modelProfile = null)
    {
        if (!string.IsNullOrWhiteSpace(runProfile))
            return (runProfile.Trim(), ReviewCliProfileSource.Run);
        if (!string.IsNullOrWhiteSpace(modelProfile))
            return (modelProfile.Trim(), ReviewCliProfileSource.Model);
        if (GroupProfile(groupKey) is { } group)
            return (group, ReviewCliProfileSource.Group);
        if (repo is not null && FindRepo(repo)?.CliProfile is { Length: > 0 } repoProfile && !string.IsNullOrWhiteSpace(repoProfile))
            return (repoProfile.Trim(), ReviewCliProfileSource.Repo);
        if (!string.IsNullOrWhiteSpace(Cli.Profile))
            return (Cli.Profile.Trim(), ReviewCliProfileSource.Instance);
        return (ReviewCliProfiles.Default.Name, ReviewCliProfileSource.Default);
    }

    private string? GroupProfile(string? groupKey) => GroupRow(Cli.GroupProfiles, groupKey);

    /// <summary>
    /// GitHub #120: every configured CLI profile name that is unknown or cannot keep a reviewer read-only, as startup
    /// error lines. Empty when the configuration is valid.
    /// </summary>
    public IReadOnlyList<string> CliProfileProblems()
    {
        var problems = new List<string>();
        void Check(string where, string? name)
        {
            if (ReviewCliProfiles.Problem(where, name) is { } problem)
                problems.Add(problem);
        }

        Check($"{SectionName}:Cli:Profile", Cli.Profile);
        foreach (var (group, name) in Cli.GroupProfiles)
            Check($"{SectionName}:Cli:GroupProfiles:{group}", name);
        for (var i = 0; i < Repos.Count; i++)
            Check($"{SectionName}:Repos:{i} ({Repos[i].Repo})", Repos[i].CliProfile);
        foreach (var name in Cli.Profiles.Keys.Where(n => ReviewCliProfiles.Find(n) is null))
            problems.Add($"{SectionName}:Cli:Profiles:{name}: '{name}' is not a built-in CLI profile; use one of {ReviewCliProfiles.KnownNames}.");
        return problems;
    }
}

/// <summary>The values of <see cref="ReviewAgentSettings.Transport"/>.</summary>
public static class ReviewAgentTransports
{
    public const string Delegation = "delegation";
    public const string Cli = "cli";

    /// <summary>GitHub #173: a direct model API call (<c>Review:Agents:Api</c>), with an optional Antiphon-run tool loop.</summary>
    public const string Api = "api";

    /// <summary>True for <c>delegation</c>, <c>cli</c>, <c>api</c> or no value (case-insensitive). Program.cs validates it at startup.</summary>
    public static bool IsKnown(string? transport) =>
        string.IsNullOrWhiteSpace(transport)
        || transport.Trim().Equals(Delegation, StringComparison.OrdinalIgnoreCase)
        || transport.Trim().Equals(Cli, StringComparison.OrdinalIgnoreCase)
        || transport.Trim().Equals(Api, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for <c>cli</c>, false for <c>delegation</c>, <c>api</c> or no value; throws for anything else, so a typo never runs the wrong transport.</summary>
    public static bool IsCli(string? transport)
    {
        if (!IsKnown(transport))
            throw new InvalidOperationException(
                $"{ReviewAgentSettings.SectionName}:Transport is '{transport}'; it must be '{Delegation}' (the default), '{Cli}' or '{Api}'.");
        return !string.IsNullOrWhiteSpace(transport) && transport.Trim().Equals(Cli, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>GitHub #173: true for <c>api</c> (case-insensitive).</summary>
    public static bool IsApi(string? transport) =>
        !string.IsNullOrWhiteSpace(transport) && transport.Trim().Equals(Api, StringComparison.OrdinalIgnoreCase);

    /// <summary>GitHub #173: the canonical name of a known transport; null for no value or an unknown one.</summary>
    public static string? Normalize(string? transport) =>
        string.IsNullOrWhiteSpace(transport) ? null
        : transport.Trim().Equals(Cli, StringComparison.OrdinalIgnoreCase) ? Cli
        : transport.Trim().Equals(Api, StringComparison.OrdinalIgnoreCase) ? Api
        : transport.Trim().Equals(Delegation, StringComparison.OrdinalIgnoreCase) ? Delegation
        : null;
}

/// <summary>
/// GitHub #173: the <c>api</c> reviewer transport, section <c>Review:Agents:Api</c>: the reviewer group is answered by direct calls
/// to a model API (<see cref="Dialect"/> <c>anthropic-messages</c> or <c>openai-chat</c>, through the LLM proxy or the vendor),
/// with the brief and pack as one prompt whose shared prefix carries prompt-cache breakpoints. With <see cref="Tools"/> on, the
/// model may call <c>Read</c> and <c>Grep</c>, which Antiphon runs read-only in the reviewed checkout (the same worktree the
/// <c>cli</c> reviewers read), under the per-call caps (<c>Review:Reviewers:Limits</c>). Off by default: the pack alone.
/// </summary>
public sealed class ReviewAgentApiSettings
{
    /// <summary>The endpoint's name in records and logs, and the key a credential profile's <c>Providers</c> entry uses (GitHub #157).</summary>
    public string Provider { get; set; } = "review-api";

    /// <summary><c>anthropic-messages</c> (the default) or <c>openai-chat</c>.</summary>
    public string Dialect { get; set; } = ReviewCompletionDialects.AnthropicMessages;

    /// <summary>The API root (the LLM proxy); <c>anthropic-messages</c> defaults to the vendor's, <c>openai-chat</c> needs one.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The model when the group's tier has no <see cref="Models"/> row.</summary>
    public string? Model { get; set; }

    /// <summary>The model per group tier; a tier with no row takes the nearest more capable tier's row, else <see cref="Model"/>.</summary>
    public Dictionary<string, string> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The configuration key holding the API key, read when each call starts. Never the key itself.</summary>
    public string? ApiKeyConfigKey { get; set; }

    /// <summary>A key resolved by the host (tests, or a startup resolver); the last resort after the credential profile and <see cref="ApiKeyConfigKey"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ApiKey { get; set; }

    /// <summary><c>anthropic-messages</c>: <c>x-api-key</c> (default) or <c>bearer</c> for a gateway.</summary>
    public string? AuthScheme { get; set; }

    /// <summary><c>anthropic-messages</c>: the <c>anthropic-version</c> header.</summary>
    public string? ApiVersion { get; set; }

    /// <summary>The output cap per call; 0 is the dialect's default (16,000 for <c>anthropic-messages</c>).</summary>
    public int MaxOutputTokens { get; set; } = 16_000;

    /// <summary><c>output_config.effort</c> (<c>anthropic-messages</c>) or <c>reasoning_effort</c> (<c>openai-chat</c>); absent sends none.</summary>
    public string? Effort { get; set; }

    /// <summary>GitHub #171: also send the call ids in the body's <c>metadata</c> (see <c>Review:Completions:Providers</c>).</summary>
    public bool? ProxyMetadata { get; set; }

    /// <summary>The price table when the response carries no proxy cost header (USD per million tokens).</summary>
    public decimal InputPricePerMillionUsd { get; set; }

    public decimal OutputPricePerMillionUsd { get; set; }

    /// <summary>Cache read and cache write rates; absent, the input rate.</summary>
    public decimal? CacheReadPricePerMillionUsd { get; set; }

    public decimal? CacheWritePricePerMillionUsd { get; set; }

    /// <summary>
    /// The Antiphon-run tool loop (<c>Read</c>, <c>Grep</c> over the reviewed checkout) on every call, whatever <see cref="ToolLoop"/> says.
    /// Off by default. Kept from the first cut of GitHub #173: <c>true</c> is <see cref="ToolLoop"/> <c>on</c>.
    /// </summary>
    public bool Tools { get; set; }

    /// <summary>
    /// GitHub #173 follow-up: when a reviewer call runs the tool loop. <c>plan</c> (the default): single shot, unless the run's context
    /// plan (GitHub #172, <c>Review:ContextPlan</c>) says the pack is insufficient (a changed production file, or a caller or consumer of
    /// the changed code, is outside it, or the caller search was cut short); with no plan (the plan off, per-check packs) single shot as
    /// before. <c>on</c>: every call; <c>off</c>: never. An eval variant's <c>reviewerToolLoop</c> wins over it for its runs.
    /// </summary>
    public string ToolLoop { get; set; } = ReviewApiToolLoops.Plan;

    /// <summary>
    /// GitHub #173 follow-up: whether a call with <paramref name="coverage"/> (null: no context plan) runs the tool loop, under the run's
    /// own mode <paramref name="runMode"/> (an eval variant's), else <see cref="Tools"/> (on), else <see cref="ToolLoop"/>.
    /// </summary>
    public ReviewToolLoopChoice ToolLoopFor(string? runMode, ReviewPackCoverage? coverage)
    {
        var (mode, source) = ReviewApiToolLoops.Normalize(runMode) is { } run ? (run, "run")
            : Tools ? (ReviewApiToolLoops.On, "Api:Tools")
            : (ReviewApiToolLoops.Normalize(ToolLoop) ?? ReviewApiToolLoops.Plan, "Api:ToolLoop");
        var label = $"{mode}, {source}";
        return mode switch
        {
            ReviewApiToolLoops.On => new(label, true, "the tool loop runs on every call"),
            ReviewApiToolLoops.Off => new(label, false, "the tool loop is off"),
            _ when coverage is null => new(label, false, "no context plan for this run (Review:ContextPlan off or per-check packs), so the pack is taken as it is"),
            _ when coverage.Sufficient => new(label, false, $"the context plan put the changed code and its callers and consumers in the pack ({coverage.Reason})"),
            _ => new(label, true, $"the context plan says the pack is insufficient: {coverage.Reason}"),
        };
    }

    /// <summary>The most characters one tool result returns; the rest is cut with a note.</summary>
    public int MaxToolOutputChars { get; set; } = 20_000;

    /// <summary>At most this many <c>api</c> reviewers run at once.</summary>
    public int MaxParallel { get; set; } = 4;

    /// <summary>
    /// The model for <paramref name="tier"/>: the first tier of <paramref name="ladder"/> (the tier, then the more capable ones) with a
    /// <see cref="Models"/> row, else <see cref="Model"/>; empty when neither is set.
    /// </summary>
    public ReviewTierResolution<string> ModelFor(string? tier, IReadOnlyList<string> ladder)
    {
        foreach (var candidate in ladder)
        {
            if (Models.TryGetValue(candidate, out var model) && !string.IsNullOrWhiteSpace(model))
                return new(model.Trim(), candidate, tier);
        }

        return new(Model?.Trim() ?? "", null, tier);
    }

    /// <summary>Why the transport cannot call, one line per problem; empty when it can.</summary>
    public IReadOnlyList<string> Problems(string section)
    {
        var problems = new List<string>();
        var anthropic = Dialect?.Trim().Equals(ReviewCompletionDialects.AnthropicMessages, StringComparison.OrdinalIgnoreCase) == true;
        var openAi = Dialect?.Trim().Equals(ReviewCompletionDialects.OpenAiChat, StringComparison.OrdinalIgnoreCase) == true;
        if (!anthropic && !openAi)
            problems.Add($"{section}:Dialect '{Dialect}' is not '{ReviewCompletionDialects.AnthropicMessages}' or '{ReviewCompletionDialects.OpenAiChat}'.");
        if (openAi && string.IsNullOrWhiteSpace(BaseUrl))
            problems.Add($"{section}:BaseUrl is required for '{ReviewCompletionDialects.OpenAiChat}'.");
        if (string.IsNullOrWhiteSpace(Model) && !Models.Values.Any(m => !string.IsNullOrWhiteSpace(m)))
            problems.Add($"{section}: set Model (or Models per tier).");
        if (string.IsNullOrWhiteSpace(Provider))
            problems.Add($"{section}:Provider must not be blank.");
        if (MaxOutputTokens < 0 || MaxToolOutputChars < 1 || MaxParallel < 1)
            problems.Add($"{section}: MaxOutputTokens must not be negative, and MaxToolOutputChars and MaxParallel must be 1 or more.");
        if (ReviewApiToolLoops.Normalize(ToolLoop) is null)
            problems.Add($"{section}:ToolLoop '{ToolLoop}' is not '{ReviewApiToolLoops.Off}', '{ReviewApiToolLoops.Plan}' or '{ReviewApiToolLoops.On}'.");
        return problems;
    }
}

/// <summary>GitHub #173 follow-up: the <c>api</c> transport's tool-loop modes (<see cref="ReviewAgentApiSettings.ToolLoop"/>).</summary>
public static class ReviewApiToolLoops
{
    /// <summary>Never: every call is single shot.</summary>
    public const string Off = "off";

    /// <summary>The default: single shot unless the context plan says the pack is insufficient.</summary>
    public const string Plan = "plan";

    /// <summary>Every call.</summary>
    public const string On = "on";

    /// <summary>The canonical name of a known mode (case-insensitive); null for no value or an unknown one.</summary>
    public static string? Normalize(string? mode) =>
        string.IsNullOrWhiteSpace(mode) ? null
        : mode.Trim().Equals(Off, StringComparison.OrdinalIgnoreCase) ? Off
        : mode.Trim().Equals(Plan, StringComparison.OrdinalIgnoreCase) ? Plan
        : mode.Trim().Equals(On, StringComparison.OrdinalIgnoreCase) ? On
        : null;
}

/// <summary>
/// One-shot <c>claude -p</c> (review engine design 7.2), section <c>Review:Agents:Cli</c>. The reviewer
/// transport uses all of it; the <c>claude-cli</c> completion and decision dialects use <see cref="Command"/>.
/// </summary>
public sealed class ReviewAgentCliSettings
{
    /// <summary>The program to run: <c>claude</c> on the PATH, or a full path to the executable.</summary>
    public string Command { get; set; } = "claude";

    /// <summary>
    /// The <c>--model</c> per group tier; a tier with no row takes the nearest more capable tier's row (GitHub #143), else
    /// <see cref="DefaultModel"/>. GitHub #392: the defaults are full model ids (<see cref="PinnedModels"/>), not the CLI's family
    /// aliases. An alias resolves to whatever the installed Claude Code maps it to for the signed-in account, so a CLI pin bump (2.1.327
    /// to 2.1.354) moved one team's reviewers from the 5.5 to the 5.6 models, and with them cost, quality and every cache key, with no
    /// setting changed.
    /// The ids change only in a deliberate commit. An operator can still set an alias, and the effective configuration says so.
    /// </summary>
    public Dictionary<string, string> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cheap"] = PinnedModels.Cheap,
        ["deep"] = PinnedModels.Deep,
        ["standard"] = PinnedModels.Standard,
    };

    /// <summary>The model of a tier with no row and no more capable row (GitHub #392: a full id, as <see cref="Models"/>).</summary>
    public string DefaultModel { get; set; } = PinnedModels.Standard;

    /// <summary>
    /// GitHub #392: the full model ids the tiers default to: the 5.5 models every instance reviewed with before Claude Code 2.1.354.
    /// On 2026-12-26 the same 2.1.354 resolved <c>sonnet</c> and <c>opus</c> to the 5.6 models for one account and to the 5.5 models
    /// for another (each id answered a real call), so the pin alone does not say which model an alias runs. The 5.6 models are a
    /// setting (<see cref="Models"/>). Bumping one of these is a release note.
    /// </summary>
    public static class PinnedModels
    {
        public const string Cheap = "claude-haiku-5-5";
        public const string Standard = "claude-sonnet-5-5";
        public const string Deep = "claude-opus-5-5";
    }

    /// <summary>At most this many reviewers run at once; the rest wait their turn.</summary>
    public int MaxParallel { get; set; } = 2;

    /// <summary>
    /// GitHub #76: <c>actual</c> or <c>api-equivalent</c>. Unset, the server's environment decides: an Anthropic API key,
    /// auth token or base URL is metered (<c>actual</c>), else a subscription seat.
    /// </summary>
    public string? CostBasis { get; set; }

    /// <summary>Scales the CLI's list-price cost, for a gateway that bills at another rate.</summary>
    public double? PriceMultiplier { get; set; }

    public string ModelFor(string? tier) =>
        tier is not null && Models.TryGetValue(tier, out var model) && !string.IsNullOrWhiteSpace(model) ? model.Trim() : DefaultModel;

    /// <summary>
    /// GitHub #120: the instance's CLI profile for reviewers (<c>claude-code</c>, <c>codex</c>, <c>grok</c>); absent is
    /// <c>claude-code</c>. A repo row, a reviewer group and a run can each choose another (<see cref="ReviewAgentSettings.CliProfileFor"/>).
    /// </summary>
    public string? Profile { get; set; }

    /// <summary>
    /// GitHub #120: the CLI profile per reviewer group key (<c>security</c>, <c>correctness</c>). A numbered split of a
    /// group (<c>security-2</c>) takes its base key's row when it has none of its own.
    /// </summary>
    public Dictionary<string, string> GroupProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #120: per-profile overrides, keyed by profile name: the executable and the model per tier. A
    /// <c>claude-code</c> row is optional; without it <see cref="Command"/>, <see cref="Models"/> and
    /// <see cref="DefaultModel"/> apply as before.
    /// </summary>
    public Dictionary<string, ReviewCliProfileSettings> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The executable for <paramref name="profile"/>: its row's <c>Command</c>, else <see cref="Command"/> for claude-code, else the profile's default.</summary>
    public string CommandFor(ReviewCliProfile profile)
    {
        if (Profiles.TryGetValue(profile.Name, out var row) && !string.IsNullOrWhiteSpace(row.Command))
            return row.Command.Trim();
        if (profile.Name == ReviewCliProfiles.ClaudeCodeName)
            return string.IsNullOrWhiteSpace(Command) ? profile.DefaultCommand : Command.Trim();
        return profile.DefaultCommand;
    }

    /// <summary>
    /// The model for <paramref name="profile"/> and <paramref name="tier"/>: claude-code uses <see cref="ModelFor(string?)"/>
    /// unless its row names models; another profile uses its row, else empty (the CLI's own default model).
    /// </summary>
    public string ModelFor(ReviewCliProfile profile, string? tier) =>
        ResolveModel(profile, tier, string.IsNullOrWhiteSpace(tier) ? [] : [tier]).Value;

    /// <summary>
    /// GitHub #143: the model for <paramref name="profile"/> and <paramref name="tier"/>. Each tier of <paramref name="ladder"/>
    /// (the tier, then the more capable ones) is tried in the profile's row, then the row's default; for claude-code then each
    /// tier in <see cref="Models"/>, then <see cref="DefaultModel"/>; another profile with nothing configured is empty (the
    /// CLI's own default). <see cref="ReviewTierResolution{T}.Tier"/> is the tier whose row answered, null for a default.
    /// </summary>
    public ReviewTierResolution<string> ResolveModel(ReviewCliProfile profile, string? tier, IReadOnlyList<string> ladder)
    {
        Profiles.TryGetValue(profile.Name, out var row);
        if (row is not null)
        {
            foreach (var candidate in ladder)
            {
                if (row.Models.TryGetValue(candidate, out var model) && !string.IsNullOrWhiteSpace(model))
                    return new(model.Trim(), candidate, tier);
            }

            if (!string.IsNullOrWhiteSpace(row.DefaultModel))
                return new(row.DefaultModel.Trim(), null, tier);
        }

        if (profile.Name != ReviewCliProfiles.ClaudeCodeName)
            return new("", null, tier);
        foreach (var candidate in ladder)
        {
            if (Models.TryGetValue(candidate, out var model) && !string.IsNullOrWhiteSpace(model))
                return new(model.Trim(), candidate, tier);
        }

        return new(DefaultModel, null, tier);
    }
}

/// <summary>GitHub #120: one CLI profile's overrides, section <c>Review:Agents:Cli:Profiles:&lt;name&gt;</c>.</summary>
public sealed class ReviewCliProfileSettings
{
    /// <summary>The executable; absent, the profile's default (<c>claude</c>, <c>codex</c>, <c>grok</c>) on the PATH.</summary>
    public string? Command { get; set; }

    /// <summary>The model per group tier; a tier with no row takes <see cref="DefaultModel"/>.</summary>
    public Dictionary<string, string> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Absent, no model flag is sent and the CLI uses its own default (claude-code: <c>Review:Agents:Cli:DefaultModel</c>).</summary>
    public string? DefaultModel { get; set; }
}

/// <summary>
/// Where a reviewer's CLI profile came from (GitHub #120). Precedence, most specific first: the run, <see cref="Model"/>
/// (GitHub #143: the group's checks chose it in front matter or in folder or category settings), the group row, the repo row,
/// the instance, the default.
/// </summary>
public enum ReviewCliProfileSource
{
    Run,
    Group,
    Repo,
    Instance,
    Default,
    Model,
}

/// <summary>
/// GitHub #143: what a tier resolved to. <see cref="Tier"/> is the tier whose row answered (null when a default did) and
/// <see cref="Requested"/> the tier asked for; <see cref="FellBack"/> is true when a more capable tier's row stood in.
/// </summary>
public sealed record ReviewTierResolution<T>(T Value, string? Tier, string? Requested)
{
    public bool FellBack => Tier is not null && Requested is not null && !string.Equals(Tier, Requested.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary><c>cheap -> standard</c> when it fell back, else null.</summary>
    public string? FallbackNote => FellBack ? $"{Requested} -> {Tier}" : null;
}

/// <summary>One repo's project: by id or by name, with the local checkout to branch from when the project has none.</summary>
public sealed class ReviewAgentRepo
{
    /// <summary><c>owner/name</c>, as the review subject names it.</summary>
    public string Repo { get; set; } = "";

    public Guid? ProjectId { get; set; }

    /// <summary>The project name (case-insensitive), when no id is given.</summary>
    public string? Project { get; set; }

    /// <summary>The git checkout the reviewer's worktree is cut from; absent, the project's <c>LocalRepositoryPath</c>.</summary>
    public string? LocalPath { get; set; }

    /// <summary>GitHub #120: the CLI profile for this repo's reviewers on the <c>cli</c> transport; a group or run profile wins.</summary>
    public string? CliProfile { get; set; }

    /// <summary>GitHub #173: the transport for this repo's reviewers (<c>delegation</c>, <c>cli</c>, <c>api</c>); a group or run choice wins.</summary>
    public string? Transport { get; set; }
}
