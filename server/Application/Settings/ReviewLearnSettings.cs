using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #191: the learn workflow (<c>Review:Learn</c>): learn signals (#190) grouped by check, path and repo, and a strong model asked
/// for the smallest check or prompt change that would have given the human's outcome, written on the narrowest layer and opened as one
/// pull request per layer. GitHub #204 (owner steer 2026-12-08: "self learning by default, without human intervention"): on by default,
/// every <see cref="IntervalMinutes"/> (60), with the A/B gate before the pull request and auto-merge when the A/B shows no regression;
/// each switch is overridable per layer (<see cref="ReviewBundleSourceSettings.LearnAutoMerge"/> and friends) and per repo
/// (<see cref="RepoTargets"/>), see <see cref="For"/>. A missing prerequisite skips the scheduled pass (logged once).
/// </summary>
public sealed class ReviewLearnSettings
{
    public const string DefaultChain = "completions-deep";

    /// <summary>The default <see cref="IntervalMinutes"/> (GitHub #204, owner steer 2026-12-08).</summary>
    public const int DefaultIntervalMinutes = 60;

    /// <summary>How often the scheduled pass runs; GitHub #204: 60 by default (it was 0); 0 runs it only on request.</summary>
    public int IntervalMinutes { get; set; } = DefaultIntervalMinutes;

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

    /// <summary>
    /// Open one pull request per layer for the new proposals (the code host must be able to open pull requests). GitHub #204: with
    /// <see cref="ReviewLearnEvalSettings.BeforePullRequest"/> the pull request is opened only after a passing A/B or a person's approval;
    /// off, no pull request is ever opened and the A/B (with the eval gate on) runs in place.
    /// </summary>
    public bool OpenPullRequests { get; set; } = true;

    /// <summary>GitHub #192: the A/B eval gate on each proposal (<c>Review:Learn:Eval</c>); off by default.</summary>
    public ReviewLearnEvalSettings Eval { get; set; } = new();

    /// <summary>The proposal goes to the narrowest layer covering its signals' scope (the repo's <c>.antiphon/review</c>, a team bundle).</summary>
    public const string TargetNarrowest = "narrowest";

    public static readonly IReadOnlyList<string> TargetLayers = [TargetNarrowest, "team", "org"];

    /// <summary>
    /// GitHub #204: where every proposal is written. <see cref="TargetNarrowest"/> (the default, today's behaviour), <c>team</c> (the run's
    /// team bundle) or <c>org</c> (the org bundle): a proposal narrower than the target is written into the target's bundle with its scope
    /// (repos or teams, and path globs) recorded in the file's front matter, so it applies only to runs of that scope, and its pull request
    /// goes to the repository that holds the bundle (a dedicated config repository) instead of the product repository.
    /// </summary>
    public string TargetLayer { get; set; } = TargetNarrowest;

    /// <summary>
    /// GitHub #204: the named config bundle every proposal is written into (repo, folder and the branch its pull requests target), read by
    /// runs as its <see cref="ReviewLearnTargetBundleSettings.Layer"/>. It must be the bundle runs read for that layer (the same repo and
    /// folder as <c>Review:Layers:Org</c> or the team's entry), else a proposal fails naming both. Null: <see cref="TargetLayer"/> alone.
    /// </summary>
    public ReviewLearnTargetBundleSettings? TargetBundle { get; set; }

    /// <summary>
    /// GitHub #204: per-repo targets over <see cref="TargetLayer"/> and <see cref="TargetBundle"/>. The most specific entry for the repo wins
    /// (<c>owner/name</c>, then <c>owner/*</c>, then <c>*</c>; the last of equal breadth) and replaces both for its repos. An entry may also
    /// (or only) override the learn switches for its repos (<see cref="ReviewLearnRepoTargetSettings.EvalEnabled"/>, <c>AutoMerge</c>,
    /// <c>BeforePullRequest</c>, <c>OpenPullRequests</c>); an entry that sets only switches leaves the target alone.
    /// </summary>
    public List<ReviewLearnRepoTargetSettings> RepoTargets { get; set; } = [];

    /// <summary>GitHub #204: where a proposal from <paramref name="repo"/> is written: the target layer and the named bundle, if any.</summary>
    public ReviewLearnTarget TargetFor(string repo)
    {
        var entry = RepoTargets.Select((e, index) => (Entry: e, Index: index, Rank: ReviewRepoInstructionsSettings.MatchSpecificity(e.Repos, repo)))
            .Where(e => e.Rank >= 0 && e.Entry.SetsTarget)
            .OrderByDescending(e => e.Rank).ThenByDescending(e => e.Index)
            .Select(e => e.Entry).FirstOrDefault();
        var (layer, bundle) = entry is null ? (TargetLayer, TargetBundle) : (entry.TargetLayer, entry.TargetBundle);
        var kind = (layer ?? "").Trim().ToLowerInvariant();
        if (bundle is not null)
            kind = bundle.LayerFor(kind);
        return new ReviewLearnTarget(kind is "team" or "org" ? kind : TargetNarrowest, bundle);
    }

    /// <summary>
    /// GitHub #204 (owner steer 2026-12-08): the learn switches for a proposal from <paramref name="repo"/> written on the
    /// <paramref name="layerKind"/> layer (of <paramref name="team"/>), each with the key that set it. The narrowest setting wins: the instance
    /// (<c>Review:Learn</c>), then the layer's bundle entry (<c>Review:Layers:Org</c>, then <c>Review:Layers:Teams:&lt;team&gt;</c> for a team
    /// or repo layer: <c>LearnEval</c>, <c>LearnAutoMerge</c>, <c>LearnBeforePullRequest</c>, <c>LearnOpenPullRequests</c>), then the repo's
    /// <see cref="RepoTargets"/> entries from the broadest to the most specific.
    /// </summary>
    public ReviewLearnEffective For(string repo, string? layerKind, string? team, ReviewLayerSettings? layers)
    {
        var eval = Eval ?? new ReviewLearnEvalSettings();
        var enabled = new ReviewLearnSwitch(eval.Enabled, "Review:Learn:Eval:Enabled");
        var autoMerge = new ReviewLearnSwitch(eval.AutoMerge, "Review:Learn:Eval:AutoMerge");
        var before = new ReviewLearnSwitch(eval.BeforePullRequest, "Review:Learn:Eval:BeforePullRequest");
        var open = new ReviewLearnSwitch(OpenPullRequests, "Review:Learn:OpenPullRequests");
        var kind = (layerKind ?? "").Trim().ToLowerInvariant();
        if (layers is not null)
        {
            if (layers.Org is { } org)
                Layer(org, "Review:Layers:Org");
            if (kind is "team" or "repo" && layers.TeamEntry(team) is { } entry)
                Layer(entry.Source, $"Review:Layers:Teams:{entry.Key}");
        }

        foreach (var (entry, index) in RepoTargets.Select((e, index) => (Entry: e, Index: index))
                     .Select(e => (e.Entry, e.Index, Rank: ReviewRepoInstructionsSettings.MatchSpecificity(e.Entry.Repos, repo)))
                     .Where(e => e.Rank >= 0).OrderBy(e => e.Rank).ThenBy(e => e.Index).Select(e => (e.Entry, e.Index)))
        {
            var key = $"Review:Learn:RepoTargets:{index}";
            Set(ref enabled, entry.EvalEnabled, $"{key}:EvalEnabled");
            Set(ref autoMerge, entry.AutoMerge, $"{key}:AutoMerge");
            Set(ref before, entry.BeforePullRequest, $"{key}:BeforePullRequest");
            Set(ref open, entry.OpenPullRequests, $"{key}:OpenPullRequests");
        }

        return new ReviewLearnEffective(enabled, autoMerge, before, open);

        void Layer(ReviewBundleSourceSettings source, string key)
        {
            Set(ref enabled, source.LearnEval, $"{key}:LearnEval");
            Set(ref autoMerge, source.LearnAutoMerge, $"{key}:LearnAutoMerge");
            Set(ref before, source.LearnBeforePullRequest, $"{key}:LearnBeforePullRequest");
            Set(ref open, source.LearnOpenPullRequests, $"{key}:LearnOpenPullRequests");
        }

        static void Set(ref ReviewLearnSwitch value, bool? over, string key)
        {
            if (over is { } v)
                value = new ReviewLearnSwitch(v, key);
        }
    }

    /// <summary>GitHub #204: whether the A/B gate is on anywhere: the instance, any layer's bundle entry or any repo entry.</summary>
    public bool EvalEnabledAnywhere(ReviewLayerSettings? layers) =>
        (Eval?.Enabled ?? false) || RepoTargets.Any(e => e.EvalEnabled == true)
        || layers is not null && (layers.Org?.LearnEval == true || layers.Teams.Values.Any(t => t.LearnEval == true));

    /// <summary>GitHub #204: why the targets cannot work, each naming its key; empty when they can. Refused at startup.</summary>
    public IReadOnlyList<string> Problems()
    {
        const string root = "Review:Learn";
        var problems = new List<string>();
        Check(root, TargetLayer, TargetBundle);
        for (var i = 0; i < RepoTargets.Count; i++)
        {
            var entry = RepoTargets[i];
            if (entry.Repos.All(string.IsNullOrWhiteSpace))
                problems.Add($"{root}:RepoTargets:{i} needs at least one entry in Repos (owner/name, owner/* or *).");
            Check($"{root}:RepoTargets:{i}", entry.TargetLayer, entry.TargetBundle);
        }

        return problems;

        void Check(string key, string? layer, ReviewLearnTargetBundleSettings? bundle)
        {
            if (layer is not null && !TargetLayers.Contains(layer.Trim().ToLowerInvariant()))
                problems.Add($"{key}:TargetLayer is '{layer}'; use {string.Join(", ", TargetLayers)}.");
            if (bundle is null)
                return;
            if (string.IsNullOrWhiteSpace(bundle.Repo))
                problems.Add($"{key}:TargetBundle needs a Repo (owner/name).");
            if (bundle.Layer is { } kind && kind.Trim().ToLowerInvariant() is not ("team" or "org"))
                problems.Add($"{key}:TargetBundle:Layer is '{kind}'; use team or org.");
        }
    }
}

/// <summary>GitHub #204: where one repo's proposals are written: <see cref="Layer"/> (<c>narrowest</c>, <c>team</c> or <c>org</c>) and the named bundle.</summary>
public sealed record ReviewLearnTarget(string Layer, ReviewLearnTargetBundleSettings? Bundle)
{
    public bool IsNarrowest => Layer == ReviewLearnSettings.TargetNarrowest;
}

/// <summary>GitHub #204: a named config bundle learn proposals are written into (<c>Review:Learn:TargetBundle</c>).</summary>
public sealed class ReviewLearnTargetBundleSettings
{
    /// <summary>The layer runs read the bundle as: <c>org</c> or <c>team</c>; null: the target layer when that is team or org, else org.</summary>
    public string? Layer { get; set; }

    public ReviewHost Host { get; set; } = ReviewHost.GitHub;

    /// <summary>The config repository (<c>owner/name</c>) that receives every proposal pull request.</summary>
    public string Repo { get; set; } = "";

    /// <summary>The bundle's folder in the repo (empty or <c>.</c>: the root); may hold <c>{team}</c> and <c>{org}</c>.</summary>
    public string? Path { get; set; }

    /// <summary>The branch proposal pull requests target; null: the repository's default branch.</summary>
    public string? Branch { get; set; }

    public string LayerFor(string targetLayer)
    {
        var kind = (Layer ?? "").Trim().ToLowerInvariant();
        return kind is "team" or "org" ? kind : targetLayer is "team" or "org" ? targetLayer : "org";
    }
}

/// <summary>GitHub #204: one <c>Review:Learn:RepoTargets</c> entry: the repos it covers and their target layer and bundle.</summary>
public sealed class ReviewLearnRepoTargetSettings
{
    public List<string> Repos { get; set; } = [];

    /// <summary><c>narrowest</c>, <c>team</c> or <c>org</c>; null: <c>narrowest</c> (or the bundle's layer).</summary>
    public string? TargetLayer { get; set; }

    public ReviewLearnTargetBundleSettings? TargetBundle { get; set; }

    /// <summary>GitHub #204 (owner steer 2026-12-08): the A/B gate for these repos' proposals; null: the layer's or the instance's.</summary>
    public bool? EvalEnabled { get; set; }

    /// <summary>GitHub #204 (owner steer 2026-12-08): auto-merge for these repos' proposals; null: the layer's or the instance's.</summary>
    public bool? AutoMerge { get; set; }

    /// <summary>GitHub #204 (owner steer 2026-12-08): the A/B before the pull request for these repos' proposals; null: the wider value.</summary>
    public bool? BeforePullRequest { get; set; }

    /// <summary>GitHub #204 (owner steer 2026-12-08): pull requests for these repos' proposals; null: the wider value.</summary>
    public bool? OpenPullRequests { get; set; }

    /// <summary>Whether the entry names a target: it sets a layer or bundle, or sets no switch (an entry with only switches leaves the target alone).</summary>
    public bool SetsTarget => TargetLayer is not null || TargetBundle is not null
        || EvalEnabled is null && AutoMerge is null && BeforePullRequest is null && OpenPullRequests is null;
}

/// <summary>GitHub #204 (owner steer 2026-12-08): one learn switch's value and the setting key that decided it.</summary>
public sealed record ReviewLearnSwitch(bool Value, string From)
{
    public string Describe() => $"{(Value ? "on" : "off")} ({From})";
}

/// <summary>GitHub #204 (owner steer 2026-12-08): the learn switches for one proposal (<see cref="ReviewLearnSettings.For"/>).</summary>
public sealed record ReviewLearnEffective(ReviewLearnSwitch EvalEnabled, ReviewLearnSwitch AutoMerge, ReviewLearnSwitch BeforePullRequest,
    ReviewLearnSwitch OpenPullRequests)
{
    /// <summary>Whether the pull request opens as soon as the proposal is written (else after a passing A/B or a person's approval).</summary>
    public bool OpensAtOnce(bool evalReady) => OpenPullRequests.Value && !(EvalEnabled.Value && evalReady && BeforePullRequest.Value);
}

/// <summary>
/// GitHub #192: the A/B eval gate (<c>Review:Learn:Eval</c>). With <see cref="Enabled"/>, each classified learn signal read by a learn pass
/// becomes (or updates) an eval case for its PR in <see cref="CaseSuite"/>, and each proposal in an open pull request (GitHub #204: or not yet
/// in one) is replayed as two eval variants over the golden set (<see cref="GoldenSuite"/>) plus its own cases: the current configuration,
/// and the configuration with the proposal's file merged. With <see cref="AutoMerge"/> the proposal's pull request is merged without a person
/// when no existing must-find or must-not-post regresses, its new cases pass and its classifier confidence is high; otherwise it goes to a
/// <c>LearnProposal</c> gate. Off, proposals stay <c>awaiting-eval</c>. GitHub #204 (owner steer 2026-12-08): <see cref="Enabled"/>,
/// <see cref="AutoMerge"/> and <see cref="BeforePullRequest"/> are on by default; the guards (locked and <c>requiresHuman</c> checks, a
/// regression, low classifier confidence, the cost caps) still send a proposal to a person.
/// </summary>
public sealed class ReviewLearnEvalSettings
{
    /// <summary>The A/B gate; GitHub #204: on by default (it needs <c>Review:EvalSuitesPath</c>; without it the gate is skipped).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The suite folder under <c>Review:EvalSuitesPath</c> that holds the learn cases, one per PR.</summary>
    public string CaseSuite { get; set; } = "learn";

    /// <summary>
    /// GitHub #387: the suite folder a person's corrections of reply readings (#190) become <c>replyIntent</c> cases in, one per reply; empty
    /// writes none. Written by the learn pass, like the cases of <see cref="CaseSuite"/>.
    /// </summary>
    public string ReplyIntentSuite { get; set; } = "reply-intent";

    /// <summary>
    /// The suite folder of the golden set every A/B replays; on request a missing folder replays only the proposal's cases. GitHub #204: the
    /// scheduled pass needs it (without a golden set an A/B cannot show "no regression"), so it is skipped while the folder is missing.
    /// </summary>
    public string GoldenSuite { get; set; } = "golden";

    /// <summary>Most an A/B of one proposal may cost (both variants, estimated before it starts); above it the A/B is refused and gated.</summary>
    public decimal MaxProposalUsd { get; set; } = 5m;

    /// <summary>Most the A/B runs started in one UTC day may cost (spent, or estimated while running); above it the A/B is refused and gated.</summary>
    public decimal MaxDailyUsd { get; set; } = 25m;

    /// <summary>The estimate for one case run whose case has no earlier run cost.</summary>
    public decimal CaseRunUsd { get; set; } = 0.5m;

    /// <summary>A proposal with a signal the classifier read below this confidence is gated, whatever the A/B says (a person's correction is sure).</summary>
    public double MinConfidence { get; set; } = 0.7;

    /// <summary>
    /// Merge a passing proposal's pull request (once every proposal in it passed or was approved). GitHub #204 (owner steer 2026-12-08, which
    /// reverses #204's first "off by default"): true by default; off, a passing proposal waits at a <c>LearnProposal</c> gate for a person,
    /// whose approval merges it. Even on, auto-merge never applies to a proposal that touches a locked or <c>requiresHuman</c> check, directly
    /// or indirectly (<c>autoMergeBlock</c>). Overridable per layer and per repo (<see cref="ReviewLearnSettings.For"/>).
    /// </summary>
    public bool AutoMerge { get; set; } = true;

    /// <summary>
    /// GitHub #204: A/B test a proposal before any pull request. The learn pass records new proposals as <c>proposed</c> without opening a pull
    /// request, the A/B evaluates the candidate layer in place (an eval variant with the proposal's file), the table is kept on the proposal in
    /// Antiphon, and the pull request is opened only after a passing A/B or a person's approval at its gate (with
    /// <see cref="ReviewLearnSettings.OpenPullRequests"/>), carrying the A/B table. True by default (owner steer 2026-12-08); false: pull
    /// requests are opened at once and A/B tested there.
    /// </summary>
    public bool BeforePullRequest { get; set; } = true;

    /// <summary>The merge method: <c>squash</c>, <c>rebase</c> or <c>merge</c>.</summary>
    public string MergeMethod { get; set; } = "squash";
}
