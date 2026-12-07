namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #191: the learn workflow (<c>Review:Learn</c>): learn signals (#190) grouped by check, path and repo, and a strong model asked
/// for the smallest check or prompt change that would have given the human's outcome, written on the narrowest layer and opened as one
/// pull request per layer. Off by default: <see cref="IntervalMinutes"/> 0 runs it only on request (<c>POST /api/review-learn/runs</c>).
/// </summary>
public sealed class ReviewLearnSettings
{
    public const string DefaultChain = "completions-deep";

    /// <summary>How often the scheduled pass runs; 0, the default, only on request.</summary>
    public int IntervalMinutes { get; set; }

    /// <summary>The completion chain asked for each change; null: <see cref="DefaultChain"/> (the top tier).</summary>
    public string? Chain { get; set; }

    public string EffectiveChain => string.IsNullOrWhiteSpace(Chain) ? DefaultChain : Chain.Trim();

    /// <summary>Signals older than this many days are not read.</summary>
    public int LookbackDays { get; set; } = 90;

    /// <summary>
    /// Dismissals (false positive, by design, wrong direction) on the same check, path and repo needed before a change is proposed; a
    /// standing instruction needs only itself.
    /// </summary>
    public int MinDismissals { get; set; } = 2;

    /// <summary>The same normalised change in this many repos of one team becomes a team-layer proposal.</summary>
    public int PromoteRepos { get; set; } = 2;

    /// <summary>The same normalised change in this many teams becomes an org (instance overlay) proposal.</summary>
    public int PromoteTeams { get; set; } = 2;

    /// <summary>At most this many signal groups are sent to the model per pass.</summary>
    public int MaxGroups { get; set; } = 20;

    /// <summary>Open one pull request per layer for the new proposals (the code host must be able to open pull requests).</summary>
    public bool OpenPullRequests { get; set; } = true;
}
