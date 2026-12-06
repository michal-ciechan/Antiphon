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

    public ReviewAgentRepo? FindRepo(string repo) =>
        Repos.FirstOrDefault(r => string.Equals(r.Repo.Trim(), repo, StringComparison.OrdinalIgnoreCase));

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

    private string? GroupProfile(string? groupKey)
    {
        if (string.IsNullOrWhiteSpace(groupKey) || Cli.GroupProfiles.Count == 0)
            return null;
        var key = groupKey.Trim();
        if (Cli.GroupProfiles.TryGetValue(key, out var routed) && !string.IsNullOrWhiteSpace(routed))
            return routed.Trim();
        // GitHub #143: a group split off by its model (security@cheap) takes its base key's row.
        var at = key.IndexOf('@');
        if (at > 0)
            key = key[..at];
        if (Cli.GroupProfiles.TryGetValue(key, out var exact) && !string.IsNullOrWhiteSpace(exact))
            return exact.Trim();
        var dash = key.LastIndexOf('-');
        if (dash > 0 && dash < key.Length - 1 && key[(dash + 1)..].All(char.IsAsciiDigit)
            && Cli.GroupProfiles.TryGetValue(key[..dash], out var split) && !string.IsNullOrWhiteSpace(split))
            return split.Trim();
        return null;
    }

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

    /// <summary>True for <c>delegation</c>, <c>cli</c> or no value (case-insensitive). Program.cs validates it at startup.</summary>
    public static bool IsKnown(string? transport) =>
        string.IsNullOrWhiteSpace(transport)
        || transport.Trim().Equals(Delegation, StringComparison.OrdinalIgnoreCase)
        || transport.Trim().Equals(Cli, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for <c>cli</c>, false for <c>delegation</c> or no value; throws for anything else, so a typo never runs the wrong transport.</summary>
    public static bool IsCli(string? transport)
    {
        if (!IsKnown(transport))
            throw new InvalidOperationException(
                $"{ReviewAgentSettings.SectionName}:Transport is '{transport}'; it must be '{Delegation}' (the default) or '{Cli}'.");
        return !string.IsNullOrWhiteSpace(transport) && transport.Trim().Equals(Cli, StringComparison.OrdinalIgnoreCase);
    }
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
    /// <see cref="DefaultModel"/>.
    /// </summary>
    public Dictionary<string, string> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cheap"] = "haiku",
        ["deep"] = "opus",
        ["standard"] = "sonnet",
    };

    public string DefaultModel { get; set; } = "sonnet";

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

    /// <summary>Opt-in Codex reviewer prices by exact model ID. An empty table leaves calls unpriced.</summary>
    public Dictionary<string, ReviewCliModelPrice> Prices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>USD per million tokens. All three rates must be set, including any intentional zeros.</summary>
public sealed class ReviewCliModelPrice
{
    public decimal? InputPerMillionUsd { get; set; }
    public decimal? CachedInputPerMillionUsd { get; set; }
    public decimal? OutputPerMillionUsd { get; set; }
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
}
