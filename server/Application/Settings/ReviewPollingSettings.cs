using System.Text.Json.Serialization;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// Code host polling (review engine design 8.5), section <c>Review:Polling</c>. There is no public
/// webhook at home, so polling is the integration: each pass lists the open PRs of every configured
/// repo, starts a run for a new one, refreshes a run whose head moved or whose PR is no longer open,
/// and acts on <c>/antiphon review</c> and <c>/antiphon recheck</c> PR comments. Off by default;
/// <c>POST /api/review-polling/poll</c> runs a pass on demand either way.
/// </summary>
public sealed class ReviewPollingSettings
{
    public const string SectionName = "Review:Polling";
    public const int DefaultIntervalSeconds = 120;
    public const int MinimumIntervalSeconds = 30;
    public const int MinimumChecksRefreshSeconds = 30;
    public const string DefaultCommandPrefix = "/antiphon";

    /// <summary>Runs a pass every <see cref="IntervalSeconds"/>. Off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>Seconds between passes; at least <see cref="MinimumIntervalSeconds"/>.</summary>
    public int IntervalSeconds { get; set; } = DefaultIntervalSeconds;

    /// <summary>The comment command prefix: <c>/antiphon review [steer]</c>, <c>/antiphon recheck</c>.</summary>
    public string CommandPrefix { get; set; } = DefaultCommandPrefix;

    public List<ReviewPollingRepo> Repos { get; set; } = [];

    /// <summary>GitHub #64: each pass also syncs PR threads for open runs that have nothing to refresh (one thread read per run).</summary>
    public bool SyncThreads { get; set; } = true;

    /// <summary>
    /// GitHub #300: a run at a person's gate whose kept checks are still pending or failed is read again by a pass at most this often
    /// (minutes, at least 1); one with none kept for its head is read at the next pass. Check events refresh it at once.
    /// </summary>
    public int GateChecksRefreshMinutes { get; set; } = 10;

    /// <summary>
    /// CARD-2535: seconds between the passes that read the runs waiting on checks again (at most 10 runs per pass), whether or not
    /// polling is on. At least 30; 0 or less turns the checks refresh off. Read on every tick, so a change needs no restart.
    /// </summary>
    public int ChecksRefreshSeconds { get; set; } = 120;

    /// <summary>
    /// GitHub #234: an accepted <c>/antiphon review</c> or <c>/antiphon recheck</c> is answered by the <c>eyes</c> reaction and the
    /// pending commit status only, with no conversation comment. True posts the old "Review started, round N queued." reply as well.
    /// A refused or failed command always gets its reply (and a <c>confused</c> reaction).
    /// </summary>
    public bool AcknowledgeSuccessWithComment { get; set; }

    [JsonIgnore]
    public TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(MinimumIntervalSeconds, IntervalSeconds));

    [JsonIgnore]
    public string Prefix => string.IsNullOrWhiteSpace(CommandPrefix) ? DefaultCommandPrefix : CommandPrefix.Trim();
}

/// <summary>
/// One polled repo. <see cref="Host"/> is the host kind; the host id and its credential come from
/// <c>Review:CodeHosts:Repos</c> as for any intake. The filters choose which open PRs get a run
/// automatically; a comment command from a trusted user starts one regardless.
/// </summary>
public sealed class ReviewPollingRepo
{
    public const string DefaultSkipLabel = "antiphon:skip";

    /// <summary><c>owner/name</c>.</summary>
    public string Repo { get; set; } = "";

    public ReviewHost Host { get; set; } = ReviewHost.GitHub;

    /// <summary>The base branches whose PRs are reviewed; empty means every base branch.</summary>
    public List<string> BaseBranches { get; set; } = [];

    internal bool? ConfiguredIncludeDrafts { get; private set; }
    internal string? ConfiguredPathMatch { get; private set; }

    public bool IncludeDrafts
    {
        get => ConfiguredIncludeDrafts ?? false;
        set => ConfiguredIncludeDrafts = value;
    }

    /// <summary>A PR with any of these labels gets no run. Absent: <c>antiphon:skip</c>.</summary>
    public List<string>? SkipLabels { get; set; }

    /// <summary>When set, only PRs with this label get a run.</summary>
    public string? RequireLabel { get; set; }

    /// <summary>
    /// Path globs (the syntax of a check's <c>triggers.globs</c>) matched against the PR's changed files:
    /// with any set, only PRs that touch them get a run automatically (GitHub #85). Empty: every PR.
    /// </summary>
    public List<string> IncludePaths { get; set; } = [];

    /// <summary>Changed files matching these are ignored before <see cref="IncludePaths"/> is applied.</summary>
    public List<string> ExcludePaths { get; set; } = [];

    /// <summary><c>any</c> (the default): one remaining file matches <see cref="IncludePaths"/>; <c>all</c>: every remaining file does.</summary>
    public string PathMatch
    {
        get => ConfiguredPathMatch ?? "any";
        set => ConfiguredPathMatch = value;
    }

    [JsonIgnore]
    public bool HasPathFilter => IncludePaths.Any(p => !string.IsNullOrWhiteSpace(p));

    [JsonIgnore]
    public bool MatchAllPaths => string.Equals(PathMatch?.Trim(), "all", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public IReadOnlyList<string> EffectiveSkipLabels => SkipLabels is { Count: > 0 } labels ? labels : [DefaultSkipLabel];

    /// <summary>GitHub #236: start "Send agent to fix" automatically on this repo's PRs (off unless configured).</summary>
    public ReviewAutoFixSettings AutoFix { get; set; } = new();
}

/// <summary>
/// GitHub #236: the repo rule that starts "Send agent to fix" without a person (later the named flow's <c>fix.auto</c>, phase 3).
/// A new finding at one of <see cref="Severities"/>, or a failed check named in <see cref="CheckNames"/>, on a run that is waiting
/// for the author starts one fix per round (findings) or per head commit (checks); the change records the rule as the reason.
/// </summary>
public sealed class ReviewAutoFixSettings
{
    /// <summary>Finding severities that start a fix (<c>Blocker</c>, <c>Major</c>, ...). Empty: findings never start one.</summary>
    public List<string> Severities { get; set; } = [];

    /// <summary>Check run names (exact, case-insensitive; <c>*</c> for any) whose failure starts a fix. Empty: checks never start one.</summary>
    public List<string> CheckNames { get; set; } = [];

    /// <summary>Only changes built by an Antiphon agent (a linked task or card); true by default, so a person's PR is never pushed to unasked.</summary>
    public bool AgentChangesOnly { get; set; } = true;

    [JsonIgnore]
    public bool Enabled => Severities.Any(s => !string.IsNullOrWhiteSpace(s)) || CheckNames.Any(c => !string.IsNullOrWhiteSpace(c));
}
