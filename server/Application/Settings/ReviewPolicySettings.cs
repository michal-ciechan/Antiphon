namespace Antiphon.Server.Application.Settings;

/// <summary>
/// The review policy (design section 5) until <c>.antiphon/review/policy.yaml</c> is read: section
/// <c>Review:Policy</c>, with the design's defaults in code. List settings are null until
/// configured, so a configured list replaces the default instead of being appended to it; read the
/// <c>Effective*</c> members.
/// </summary>
public sealed class ReviewPolicySettings
{
    public const string SectionName = "Review:Policy";

    /// <summary><c>rounds.humanGateAfterBotOnlyRounds</c>: bot-only rounds before a human review opens.</summary>
    public int HumanGateAfterBotOnlyRounds { get; set; } = 3;

    /// <summary><c>rounds.post</c>: the posting bar per round; the last row applies to every later round.</summary>
    public List<ReviewRoundBarSettings>? Post { get; set; }

    /// <summary>
    /// GitHub #200: <c>Review:Policy:Rounds</c>, how a later round treats findings raised in an earlier one. Null (the default) is
    /// <c>CarryForward: raisedRound</c>. Left out of the policy tree while unset, so no policy hash moves.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewRoundsSettings? Rounds { get; set; }

    /// <summary>GitHub #200: the carry-forward rule in force: <see cref="ReviewRoundsSettings.CarryForward"/>, else <c>raisedRound</c>.</summary>
    public string EffectiveCarryForward => ReviewCarryForward.Parse(Rounds?.CarryForward) ?? ReviewCarryForward.RaisedRound;

    /// <summary>
    /// GitHub #218: <c>Review:Policy:Deck</c> (<c>deck</c> in a policy layer), when the PR explainer deck is generated: <c>lazy</c> (on first
    /// open, the default), <c>auto</c> (when the run publishes) or <c>never</c>. Left out of the policy tree while unset, so no policy hash moves.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewDeckPolicySettings? Deck { get; set; }

    /// <summary><c>rounds.bypassCategories</c> (D-35): bypass the posting bar in any round, subject to the outside scope rule (#348).</summary>
    public List<string>? BypassCategories { get; set; }

    /// <summary>
    /// Check ids that always get a reviewer of their own (GitHub #73), with none of a bypass category's posting rules;
    /// a check can also ask for it with <c>group: own</c> in its front matter.
    /// </summary>
    public List<string> OwnGroupChecks { get; set; } = [];

    /// <summary><c>approval.humanRequiredWhen.categories</c>, matched against the run's categories.</summary>
    public List<string>? HumanRequiredCategories { get; set; }

    /// <summary>Extension calls evaluated at the human approval question and before bot approval.</summary>
    public List<string> ApprovalExtensionCalls { get; set; } = [];

    /// <summary><c>approval.humanRequiredWhen.blastRadius.external_contract</c> on the 1-5 scale (p 0.6 maps to 3; 4 is p &gt;= 0.625).</summary>
    public int HumanRequiredExternalContractAtLeast { get; set; } = 4;

    /// <summary><c>approval.humanRequiredWhen.blastRadius.reversal_after_months</c>, 1-5.</summary>
    public int HumanRequiredReversalAtLeast { get; set; } = 4;

    /// <summary>
    /// <c>approval.humanRequiredWhen.size</c>: these size buckets of the counted size (GitHub #137, <see cref="SizeExclude"/>)
    /// are large. Configuration binds <c>[]</c> as unset, so <c>["none"]</c> (alone) means no size gate.
    /// </summary>
    public List<string>? LargeSizes { get; set; }

    /// <summary>The sentinel a list setting that cannot be bound empty uses for "no entries" (<c>LargeSizes</c>, <c>SizeExclude:Classes</c>).</summary>
    public const string NoneSentinel = "none";

    /// <summary>
    /// GitHub #137: files that do not count toward the PR size. Null (the default) leaves out the snapshot/fixture and
    /// generated classes of <c>Review:Files</c>; the total over every file is still recorded and shown.
    /// </summary>
    public ReviewSizeExcludeSettings? SizeExclude { get; set; }

    /// <summary>
    /// GitHub #338: how a file the PR deletes outright counts toward the counted size: <c>full</c> (every line, as before),
    /// <c>weighted:&lt;0..1&gt;</c> (that share of its lines) or <c>none</c>. Null is <see cref="DefaultSizeCountDeletedFiles"/>
    /// (<c>none</c>): a removal PR is judged on what it adds and changes, and the risk of a removal (what still depends on the code) is
    /// the categoriser's and the checks', not the line count's. Lines a modified file loses still count. Set per repo under
    /// <c>Repos:&lt;repo&gt;</c> and in policy layers (<c>sizeCountDeletedFiles</c>); lowering it in a layer is a gate change.
    /// </summary>
    public string? SizeCountDeletedFiles { get; set; }

    /// <summary>
    /// GitHub #338: the default <see cref="SizeCountDeletedFiles"/>: files deleted outright do not count, so the size gate reads the
    /// added and modified lines (the issue's "the gate reads the first number by default").
    /// </summary>
    public const string DefaultSizeCountDeletedFiles = NoneSentinel;

    /// <summary>
    /// GitHub #362: the run-level findings raised when the owning team or the PR's human author cannot be resolved. Null keeps the
    /// defaults (both on at major, shown as advice that does not hold the approval bar). Set per repo under <c>Repos:&lt;repo&gt;</c> (the
    /// whole object) and in policy layers (<c>ownership</c>).
    /// </summary>
    public ReviewOwnershipSettings? Ownership { get; set; }

    /// <summary><c>approval.humanRequiredWhen.concededDisputes</c>.</summary>
    public int HumanRequiredConcededDisputesAtLeast { get; set; } = 2;

    /// <summary><c>approval.humanRequiredWhen.unverifiedHighSeverity</c>.</summary>
    public bool HumanRequiredWhenUnverifiedHighSeverity { get; set; } = true;

    /// <summary>
    /// GitHub #295: a person approves a run whose diff coverage has changed production files no reviewer saw (neither whole in a pack
    /// nor opened). Off by default: the run is flagged and the summary comment names them either way.
    /// </summary>
    public bool HumanRequiredWhenProductionUnseen { get; set; }

    /// <summary>GitHub #295: the regex-checks step matches the added lines of this many changed files, in diff order; the rest are reported in the diff coverage.</summary>
    public int RegexMaxFiles { get; set; } = 300;

    /// <summary><c>baseDrift.affectedThreshold</c> (D-18): p(yes) at or above it is affected.</summary>
    public double BaseDriftAffectedThreshold { get; set; } = 0.35;

    /// <summary><c>afterApproval.keepUpToDate</c> (D-37 option B): compare the merge base with the base tip.</summary>
    public bool KeepUpToDate { get; set; } = true;

    /// <summary>Base commits touching these paths overlap a PR whatever it changed (design 4.13 step 1).</summary>
    public List<string>? ContractGlobs { get; set; }

    /// <summary>A candidate check is selected when p(applies) is at or above this.</summary>
    public double SelectThreshold { get; set; } = 0.5;

    /// <summary>Fallback for <see cref="FactsDropBelow"/>.</summary>
    public double VerifyDropBelow { get; set; } = 0.5;

    /// <summary>Lower facts drop the finding unless it bypasses the bar in the diff. An outside tie stays advice (#348).</summary>
    public double? FactsDropBelow { get; set; }

    /// <summary>
    /// Lower worth demotes ordinary minors and nits in the diff. Outside it, every severity needs facts above the floor
    /// and worth at least this high to qualify for a proxy. Missing scores keep the finding as nonblocking advice.
    /// </summary>
    public double WorthSummaryBelow { get; set; } = 0.5;

    /// <summary>
    /// GitHub #267, opt-in: a verified major (not a bypass finding) the verifier rates worth below this is advice. It is placed like a
    /// minor the worth rule demotes (the summary, or inline as advice with <see cref="WorthDemotedInline"/>), flagged
    /// <c>worth-advice</c>, never blocks bot approval or the human gate, and is counted apart from the run's open findings
    /// (<c>openAdvice</c>). Null (the default) keeps GitHub #108's rule: a major whose facts hold is kept whatever its worth.
    /// This setting never demotes blockers. The outside scope rule (#348) applies first, even when this is unset.
    /// </summary>
    public double? WorthAdviceBelow { get; set; }

    /// <summary>
    /// GitHub #381: what a finding outside the PR's diff does when the verifier links it to the change: <c>advice</c> (unset: never
    /// blocks), <c>blockersGate</c> (one at <see cref="OutOfDiffBlockAtLeast"/> or above opens the human gate instead of blocking, the rest
    /// is advice) or <c>block</c> (the normal round bar and approval rules). Findings the verifier rates unrelated, or could not rate, are advice in
    /// every mode (#348). Set per repo and in policy layers; a less strict mode is a gate change.
    /// </summary>
    public string? OutOfDiffFindings { get; set; }

    /// <summary>GitHub #381: the lowest severity that asks a person under <c>OutOfDiffFindings: blockersGate</c>: <c>blocker</c> (unset) or <c>major</c>.</summary>
    public string? OutOfDiffBlockAtLeast { get; set; }

    /// <summary>
    /// GitHub #193: when true, a finding whose line is in the diff and that the worth rule (<see cref="WorthSummaryBelow"/>) would
    /// list in the summary only is posted inline instead, as advice: its comment opens with the verifier's worth score. Off (the
    /// default) keeps the summary-only placement. Out-of-diff findings the worth rule demoted still stay in the summary.
    /// </summary>
    public bool WorthDemotedInline { get; set; }

    /// <summary>The group suffix budget: the selected checks' <c>@model</c> sections, in estimated tokens.</summary>
    public int GroupTokenBudget { get; set; } = 6000;

    /// <summary>
    /// GitHub #153: how checks routed to a chosen reviewer model (GitHub #143, <c>Review:Reviewers</c>) are grouped.
    /// <c>split</c> (the default, as before): one partition per model, so each routed category combination gets reviewers of its
    /// own next to the severity groups. <c>absorb</c>: a check routed to a tier stays in the group it would join without the
    /// route, and the group runs on the most capable tier any of its checks needs (a route only raises a group, never lowers
    /// it); chain and profile routes still split. <c>merge</c>: all checks routed to the same model share one reviewer per PR
    /// (split only by <see cref="GroupTokenBudget"/>) instead of one per category combination. Any other value stops startup.
    /// </summary>
    public string RoutedGrouping { get; set; } = "split";

    /// <summary>
    /// GitHub #210: whether checks with <c>status: shadow</c> run. On (the default, so new and learned checks are measured on live
    /// traffic): a shadow check is selected like an active one, reviewed by reviewers of its own (its own groups, keyed
    /// <c>shadow-&lt;group&gt;</c>, so the real review's packs, prompts and answers are unchanged), and its findings are recorded on
    /// the run and in the trace only: never verified, stored, posted, or counted toward approval, blocking or a gate. Off: shadow
    /// checks are not selected, as before. Settable per repo under <c>Repos</c> and by any policy layer (<c>shadowChecks</c>).
    /// </summary>
    public bool ShadowChecks { get; set; } = true;

    /// <summary>
    /// GitHub #163: what a round reviews after the base moved (the author merged the base in, or rebased). <c>interdiff</c> (the
    /// default): only the files whose PR diff changed against the previous round's PR diff (compared by patch id, so hunk
    /// offsets and base context do not count) and files new to the PR; the whole change only when the previous round's diff
    /// cannot be read. <c>full</c>: the whole change again, as before. Any other value stops startup.
    /// </summary>
    public string BaseMovedScope { get; set; } = ReviewBaseMovedScope.Interdiff;

    /// <summary>
    /// The diff a decision or the verifier is shown, in characters (GitHub #77): categorise, select and the still-present
    /// check get a window of it by file priority; the verifier gets each finding's own files within it.
    /// </summary>
    public int DiffWindowChars { get; set; } = 24_000;

    /// <summary>The diff's share of the pack prefix, in estimated tokens (four characters each).</summary>
    public int PackDiffTokenBudget { get; set; } = 24_000;

    /// <summary>
    /// GitHub #295: while the whole diff is at most this many estimated tokens, every reviewer group's pack carries it whole, past
    /// <see cref="PackDiffTokenBudget"/>; over it the shared budget applies and the files it cuts to hunk headers are shared out among the
    /// groups (<see cref="PackShardTokenBudget"/>). 0 (the default) is off. At most three quarters of <see cref="ReviewerContextTokens"/>.
    /// </summary>
    public int FullDiffTokens { get; set; }

    /// <summary>
    /// GitHub #295: each reviewer group's share of the diff the shared budget cut to hunk headers, in estimated tokens. Each changed
    /// production file is whole in at least one group's pack (the group whose checks point at it most, else the one with the most room; a
    /// group runs over rather than leave one unseen). 0 turns sharding off. At most three quarters of <see cref="ReviewerContextTokens"/>.
    /// </summary>
    public int PackShardTokenBudget { get; set; } = 24_000;

    /// <summary>GitHub #295: the reviewer models' context window in tokens, which <see cref="FullDiffTokens"/> and <see cref="PackShardTokenBudget"/> must fit.</summary>
    public int ReviewerContextTokens { get; set; } = 200_000;

    /// <summary>
    /// GitHub #327: pack budgets by the size of the change under review, so a large PR buys coverage without raising every run's budget.
    /// The tier with the highest <see cref="ReviewPackTier.MinChangedTokens"/> at or under the scope's diff (in estimated tokens, four
    /// characters each) sets its fields over <see cref="PackDiffTokenBudget"/>, <see cref="PackShardTokenBudget"/> and
    /// <see cref="FullDiffTokens"/>; a field it leaves unset keeps the plain value. Null or empty (the default): no tiers.
    /// </summary>
    public List<ReviewPackTier>? PackTiers { get; set; }

    /// <summary>GitHub #327: the pack budgets for a scope whose diff is <paramref name="changedTokens"/> estimated tokens.</summary>
    public ReviewPackBudget PackBudgetFor(long changedTokens)
    {
        var tier = (PackTiers ?? []).Where(t => t.MinChangedTokens <= changedTokens).MaxBy(t => t.MinChangedTokens);
        return new(tier?.PackDiffTokenBudget ?? PackDiffTokenBudget, tier?.PackShardTokenBudget ?? PackShardTokenBudget,
            tier?.FullDiffTokens ?? FullDiffTokens, changedTokens, tier?.MinChangedTokens);
    }

    /// <summary>
    /// GitHub #71: changed files at most this many characters long are added whole to every pack (read at the head),
    /// within the diff budget, for reviewers without a checkout. 0 (the default) adds none.
    /// </summary>
    public int PackWholeFileMaxChars { get; set; }

    /// <summary>
    /// What a failed step does, by workflow node id, over the workflow's own <c>onFailure</c>:
    /// <c>continue</c> (the run goes on, the step shows failed-continued) or <c>stop</c> (the run fails).
    /// For example <c>Review:Policy:OnFailure:publish = continue</c>.
    /// </summary>
    public Dictionary<string, string> OnFailure { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When true, a commit status GitHub refuses fails the step that posted it. Off by default: a
    /// status is a courtesy to the PR, so a refused one is noted on the step and the run goes on.
    /// </summary>
    public bool StatusesRequired { get; set; }

    /// <summary>
    /// Repos (<c>owner/name</c>) where a PR's author may decide its own gates: a team of one, or a
    /// repo whose owners review their own work (design 12). Elsewhere the author is refused.
    /// </summary>
    public List<string> AuthorMayDecideRepos { get; set; } = [];

    public bool AuthorMayDecide(string repo) =>
        AuthorMayDecideRepos.Any(r => string.Equals(r.Trim(), repo, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Gates switched off, by workflow node id: the repos (<c>owner/name</c>, or <c>*</c> for all) where
    /// that gate passes without a person. Only a gate the workflow marks <c>optional: true</c> can be
    /// switched off. For example <c>Review:Policy:GatesOff:merge-gate:0 = owner/name</c>: Antiphon then
    /// merges that repo's approved PRs itself (design 4.12). Every gate is on by default.
    /// </summary>
    public Dictionary<string, List<string>> GatesOff { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool GateOff(string nodeId, string repo) =>
        GatesOff.TryGetValue(nodeId, out var repos)
        && repos.Any(r => r.Trim() == "*" || string.Equals(r.Trim(), repo, StringComparison.OrdinalIgnoreCase));

    /// <summary>How Antiphon merges: <c>rebase</c> (the default, no merge commit), <c>squash</c> or <c>merge</c>.</summary>
    public string MergeMethod { get; set; } = "rebase";

    /// <summary>
    /// Simple-change rules (GitHub #86): a PR whose every changed file one rule explains skips categorise,
    /// select and review and goes straight to the approval question. Usually set per repo under <see cref="Repos"/>.
    /// </summary>
    public List<ReviewSimpleChangeRule>? SimpleChange { get; set; }

    /// <summary>
    /// GitHub #95: where a version bump in this repo points to source. A changed value under one of an entry's keys is
    /// reviewed as the source range it ships. Usually set per repo under <see cref="Repos"/>.
    /// </summary>
    public List<ReviewShippedSource>? ShippedSources { get; set; }

    /// <summary>
    /// CARD-2418 (D-5): Helm `Chart.yaml` dependencies and kustomize `images` entries, where one file names several artefacts. A
    /// sequence entry whose name is in an entry's <see cref="ReviewShippedNamedSource.Repos"/> and whose version text changed is a
    /// bump in that repo. Usually set per repo under <see cref="Repos"/>.
    /// </summary>
    public List<ReviewShippedNamedSource>? ShippedNamedSources { get; set; }

    /// <summary>
    /// GitHub #232: first-party packages whose source reviewers and the verifier may read. A package the change's projects resolve
    /// whose id starts with an entry's <see cref="ReviewPackageSource.IdPrefix"/> is checked out read-only from the entry's repo at
    /// the tag its version maps to. Lists merge by <c>idPrefix</c>; usually set at the instance or a team layer.
    /// </summary>
    public List<ReviewPackageSource>? PackageSources { get; set; }

    /// <summary>
    /// GitHub #93: how a finding anchored outside the diff is posted. <c>off</c> (the default, the legacy placement): in the
    /// summary; <c>same-file</c>: a thread on an innocent diff line of its own file when the file is in the diff; <c>any-file</c>:
    /// also on another changed file.
    /// </summary>
    public string ProxyAnchor { get; set; } = "off";

    /// <summary>
    /// GitHub #93: who picks a proxy thread's host line. <c>rules</c> (the default): the fixed rules (a blank line, then a comment
    /// or closing bracket, then the file's first diff line). <c>model</c>: one cheap-tier completion per publish picks, for every
    /// proxied finding, the candidate line where a reader best sees the connection; an invalid, refused or low-probability answer
    /// (or no configured chain, or a failed call) falls back to the rules for that finding.
    /// </summary>
    public string ProxyAnchorPicker { get; set; } = "rules";

    /// <summary>
    /// GitHub #262: what collate does with a candidate that another reviewer's open thread already raises (same file, close, similar
    /// title, or the semantic pass). <c>drop</c> (the default): it is not posted and <c>findings/dropped</c> names the thread.
    /// <c>reply</c>: the same, and publish also replies on that thread with Antiphon's evidence (its finding and suggested change).
    /// </summary>
    public string ExternalTwin { get; set; } = "drop";

    /// <summary>
    /// GitHub #92: post a summary-only finding at minor or above in full (the reason it is not inline, its body and suggested
    /// change, folded) instead of its title alone. On by default (operator decision 2026-12-01): a major outside the diff
    /// posted as a title only was the bug. False restores the one-line legacy summary.
    /// </summary>
    public bool SummaryOnlyDetails { get; set; } = true;

    /// <summary>
    /// GitHub #278: the shape of the review summary, the bot approval and the gate round summary. Null or <c>default</c> (the default)
    /// posts every body exactly as before. <c>compact</c> folds each default body into one <c>&lt;details&gt;</c> block whose summary line is
    /// a verdict emoji, a link to the run, the round, the verdict, the open counts and (when ShowCost shows figures) the cost, with the
    /// GitHub #233 cost details nested last. An authored template keeps its own shape. Overridable per repo (<c>Repos</c>) and in a
    /// policy layer (<c>summaryShape</c>). Unset, it is left out of the policy tree, so no policy hash moves.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SummaryShape { get; set; }

    /// <summary>
    /// GitHub #282: whether bot approval waits for the PR's status checks: <c>required</c> (the base branch's required checks and
    /// <see cref="RequiredChecks"/>), <c>all</c> (every check reported on the head) or <c>off</c>. Unset is <c>required</c>. Unset values
    /// of the five checks keys are left out of the policy tree, so no policy hash moves. GitHub #337: <c>watch</c> reads the same checks as
    /// <c>required</c> but approves while they run (a failed one still holds the approval) and keeps reading them after the approval
    /// (<see cref="WatchOnFailure"/>); the merge step still merges only once they passed.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WaitForChecks { get; set; }

    /// <summary>
    /// GitHub #337: under <c>WaitForChecks: watch</c>, what a required check that fails after the bot approved does: <c>comment</c> (unset)
    /// posts one PR comment naming it; <c>status</c> also sets <c>antiphon/approval</c> to failure, and back to success once every awaited
    /// check passed; <c>dismiss</c> also dismisses the bot's approval. Unset is left out of the policy tree.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WatchOnFailure { get; set; }

    /// <summary>
    /// GitHub #334: <c>approve</c> accepts an eligible submission on the reviewed head. Only a newly opening gate
    /// may also carry an approval from a clean ancestor. <c>flag</c> (default) shows approvals without deciding,
    /// and <c>ignore</c> leaves gates alone. Unset is omitted from the policy tree.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AcceptHostApproval { get; set; }

    /// <summary>
    /// GitHub #371: a person's approval stays when the author's change since it is at most this many lines, added and removed together and
    /// counted from the head the person approved. The bot still reviews every push. Unset or 0 (off) asks the person again after any push, as
    /// before. Unset is omitted from the policy tree.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? SmallPushLines { get; set; }

    /// <summary>
    /// GitHub #343: what a person's Approve at an approval or review gate posts on the code host besides <c>antiphon/approval</c>.
    /// <c>review</c>: the bot submits an approving review at the reviewed head that names the person and the gate (under the same rules as
    /// <c>bot-approve</c>: the reviewed head only, never a second approval of one head), so a branch that requires an approving review can
    /// merge. <c>none</c> (default) sets the status only. Unset is omitted from the policy tree.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GateApprovePostsReview { get; set; }

    /// <summary>GitHub #282: a failed awaited check keeps the bot from approving (unset: true); false approves over it, naming it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? FailedChecksBlock { get; set; }

    /// <summary>GitHub #282: minutes a run waits for pending checks before it carries on to a person's approval (unset: 120).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ChecksTimeoutMinutes { get; set; }

    /// <summary>GitHub #282: check names (<c>*</c> matches any run of characters) awaited besides the branch protection's.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? RequiredChecks { get; set; }

    /// <summary>GitHub #282: check names (<c>*</c> globs) never awaited; Antiphon's own <c>antiphon/*</c> statuses always are not.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? IgnoreChecks { get; set; }

    /// <summary>
    /// GitHub #278 (operator follow-up): the layout <c>SummaryShape</c> <c>layout</c> posts: whether the body is folded, the title template
    /// (placeholders and <c>{{#if x}}...{{/if}}</c>), which sections show and in what order, which nest as their own folded block, the
    /// verdict emoji, and the approval and gate comments' own title and sections. Each layer (instance, org, team, repo) overrides it key
    /// by key. Its emoji also apply to the <c>verdict.emoji</c> template slot. Unset, it is left out of the policy tree.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewSummaryLayoutSettings? SummaryLayout { get; set; }

    /// <summary>
    /// GitHub #280: named filters the review queue and runs list offer as toggle chips, each a query in the review list query syntax
    /// (<c>docs/features/012-review-engine/queue-filters.md</c>), on or off by default. The instance, then the viewer's org and team
    /// layers, add rows; a layer's row replaces an earlier one of the same name, and a row with <c>$delete: true</c> removes it. Unset, it
    /// is left out of the policy tree.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ReviewQueueFilterSettings>? QueueFilters { get; set; }

    /// <summary>
    /// GitHub #281: the runs list's and review queue's sections, each a query in the review list query syntax, collapsed or shown by default.
    /// A run goes to the first matching section, or to every matching one that sets <c>Repeat</c>; runs no section takes stay in the
    /// built-in sections (waiting for me, my teams, anyone, everything else), which a row with <c>BuiltIn</c> reorders, renames, collapses
    /// or hides. Layered like <see cref="QueueFilters"/>. Unset, it is left out of the policy tree.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ReviewQueueSectionSettings>? QueueSections { get; set; }

    /// <summary>
    /// GitHub #284: the review chasers: a scheduled team digest of clean PRs waiting for an approval or a merge, and a personal digest to
    /// each author of the PRs they must act on. An org or team layer's <c>chasers</c> sets its own team digest key by key (channel, times,
    /// time zone, <c>off</c>). Unset, the defaults apply (see <see cref="ReviewChaserSettings"/>) and it is left out of the policy tree.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewChasersSettings? Chasers { get; set; }

    /// <summary>
    /// GitHub #298: the review stats digests: a scheduled daily and weekly team digest (volume, speed, quality, cost, hot spots, people)
    /// and a personal one per person, numbers and trends with a link to the matching stats page. An org or team layer's
    /// <c>statsDigests</c> sets its own team digest key by key. Unset (and no layer sets it), no stats digest is sent.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewStatsDigestsSettings? StatsDigests { get; set; }

    /// <summary>
    /// GitHub #91: the approval bar, separate from the posting bar. Null (the default) keeps the legacy rule: every open
    /// finding above the round's posting bar blocks bot approval. With <c>BlockAtLeast</c> set, an open finding below it
    /// (or below <c>BlockMinConfidence</c>) is posted as advice and does not block; blockers and bypass findings always block.
    /// </summary>
    public ReviewApprovalSettings? Approval { get; set; }

    /// <summary>
    /// GitHub #89: collate merges findings from different checks in the same file within this many lines whose titles
    /// overlap (see <see cref="CrossCheckDedupeTitleOverlap"/>), keeping the stronger and noting the others. -1 turns the
    /// whole cross-check pass off, including the wide window and the same-hunk rule (GitHub #224).
    /// </summary>
    public int CrossCheckDedupeLines { get; set; } = 3;

    /// <summary>GitHub #89: the share of the shorter title's words (stop words aside) two findings must share to merge.</summary>
    public double CrossCheckDedupeTitleOverlap { get; set; } = 0.5;

    /// <summary>
    /// GitHub #224: when titles overlap at least <see cref="CrossCheckDedupeWideTitleOverlap"/>, findings this many lines
    /// apart still merge (a method-sized span; the reported pairs were 22 and 27 lines apart). Findings in one diff hunk
    /// merge at the ordinary overlap whatever the distance. 0 leaves only the ordinary window and the hunk rule.
    /// </summary>
    public int CrossCheckDedupeWideLines { get; set; } = 80;

    /// <summary>GitHub #224: the title overlap that opens <see cref="CrossCheckDedupeWideLines"/>.</summary>
    public double CrossCheckDedupeWideTitleOverlap { get; set; } = 0.6;

    /// <summary>GitHub #88: every new run is a dry run (nothing sent to the code host), for shadowing a repo before going live.</summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// GitHub #145: every run started before this moment is a dry run, and runs start live from then on, so a newly polled
    /// repo starts silent and goes live on its own. A date without a time is midnight UTC, and a time without an offset is
    /// UTC. Null (the default) shadows nothing; <see cref="DryRun"/> true keeps every run dry whatever the date.
    /// </summary>
    public DateTime? ShadowUntil { get; set; }

    /// <summary>GitHub #88/#145: whether a run started at <paramref name="utcNow"/> is a dry run under this policy.</summary>
    public bool IsDryRunAt(DateTime utcNow) => DryRun || (ShadowUntil is { } until && utcNow < AsUtc(until));

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>GitHub #80: where the AnalyseSarif step reads static-analysis SARIF; null runs nothing.</summary>
    public ReviewSarifSettings? Sarif { get; set; }

    /// <summary>
    /// GitHub #142: the FileConventions step (line endings, final newline, trailing whitespace and indentation against the
    /// repo's .gitattributes, .editorconfig and .yamllint). On by default; null takes the defaults.
    /// </summary>
    public ReviewFileConventionsSettings? FileConventions { get; set; }

    /// <summary>
    /// GitHub #117: where the facts behind an approval rationale come from (path patterns, static facts per app, a change
    /// ticket pattern). Null derives no facts; registered <c>IReviewFactsSource</c> extensions still run.
    /// </summary>
    public ReviewFactsSettings? Facts { get; set; }

    /// <summary>
    /// GitHub #117: the "no human needed" path of needs-human-approval: its rationale template, the policy clause it cites, and
    /// facts every bot approval requires.
    /// </summary>
    public ReviewNoHumanSettings? NoHuman { get; set; }

    /// <summary>GitHub #66: reconcile replies on other reviewers' threads with its verdict (addressed or still open).</summary>
    public bool ReplyToOthersThreads { get; set; } = true;

    /// <summary>
    /// CARD-2154 (GitHub #66): whose threads get a verdict reply while <see cref="ReplyToOthersThreads"/> is on: <c>off</c> (no
    /// one), <c>bots</c> (a login ending in <c>[bot]</c>, or Antiphon's own; the default) or <c>all</c>. A thread whose author is not
    /// known (no <c>external:</c> check) is a person's. Instance-only, like the other thread-verdict settings.
    /// </summary>
    public string OthersReplyAudience { get; set; } = ReviewOthersReplyAudience.Bots;

    /// <summary>GitHub #66: reconcile resolves another reviewer's thread it finds addressed. Off: it only replies.</summary>
    public bool ResolveOthersThreads { get; set; }

    /// <summary>GitHub #66: the decision chain that judges other reviewers' threads.</summary>
    public string ThreadVerdictChain { get; set; } = "decisions-default";

    /// <summary>
    /// CARD-2154 (D-4): resolve another reviewer's thread judged addressed (with a citation) when its author has approved the PR
    /// since the thread was opened, even with <see cref="ResolveOthersThreads"/> off. Off by default. Instance-only.
    /// </summary>
    public bool ResolveOthersOnAuthorApproval { get; set; }

    /// <summary>
    /// CARD-2154 (D-5): judge other reviewers' threads on each reviewed push after the first (the <c>thread-verdicts</c> node) and
    /// when a run ends on merge or close, not only on reconcile. Off by default: no decision call beyond reconcile. Instance-only.
    /// </summary>
    public bool AutoThreadVerdicts { get; set; }

    /// <summary>
    /// GitHub #65: when a run ends on merge or close after an unreviewed push, findings the anchor rule kept open are asked
    /// <c>still_present</c> on the change since the last review (the thread-verdict chain); a confident no fixes them.
    /// </summary>
    public bool FinishModelCheck { get; set; }

    /// <summary>GitHub #65: post the finish report (what was fixed and what is left) as a PR comment on merge or close.</summary>
    public bool FinishComment { get; set; }

    /// <summary>
    /// GitHub #115: the fix check. On every re-review (the <c>fix-verify</c> node), and in reconcile and the finish check, each
    /// still-open finding is judged against the author's own change since it was raised. On by default.
    /// </summary>
    public ReviewFixVerifySettings FixVerify { get; set; } = new();

    /// <summary>
    /// GitHub #389: when a round counts as reviewed for the #291 coverage guard (<c>Review:Policy:Coverage</c>): an incremental round
    /// that only removes lines keeps the earlier round's coverage, and an incremental round that selects no check runs a cheap fallback
    /// reviewer instead of asking a person. Settable per repo (<c>Review:Policy:Repos:&lt;repo&gt;:Coverage</c>) and in policy layers.
    /// </summary>
    public ReviewCoverageSettings Coverage { get; set; } = new();

    /// <summary>
    /// GitHub #190: how a person's reply on Antiphon's own finding thread is classified (fixed, false positive, wrong direction,
    /// standing instruction, ...). <c>Review:Policy:ReplyIntent</c>; the team and repo layers can change it too (GitHub #388).
    /// </summary>
    public ReviewReplyIntentSettings ReplyIntent { get; set; } = new();

    /// <summary>
    /// GitHub #335: what a person's reaction on Antiphon's finding comment means (useful, noise, or nothing) and how much it counts.
    /// Instance-wide (<c>Review:Policy:Reactions</c>).
    /// </summary>
    public ReviewReactionSettings Reactions { get; set; } = new();

    /// <summary>
    /// GitHub #228: how a disputed finding is settled (<c>Review:Policy:Disputes</c>): the dispute adjudicator, and what the PR
    /// author's own accepted-risk or by-design reply does on a non-blocker. Settable per repo
    /// (<c>Review:Policy:Repos:&lt;repo&gt;:Disputes</c>) and in policy layers.
    /// </summary>
    public ReviewDisputeSettings Disputes { get; set; } = new();

    /// <summary>
    /// GitHub #114: run cost, tokens, models and duration on the PR, from the usage stored on the node executions (no model
    /// call). <c>off</c> (the default) posts every body exactly as before and renders the usage slots empty; <c>summary</c>
    /// renders the <c>cost.*</c>, <c>tokens.*</c>, <c>calls</c> and <c>models</c> slots in a Publish summary template;
    /// <c>footer</c> also adds one fixed line to the default summary and to the bot approval body. Any other value stops startup.
    /// </summary>
    public string ShowCost { get; set; } = "off";

    /// <summary>GitHub #114: the symbol in front of every amount (at most 8 characters). Amounts are USD.</summary>
    public string CostCurrencySymbol { get; set; } = "$";

    /// <summary>GitHub #114: <c>compact</c> (a list, the default) or <c>table</c> for the <c>cost.byStage</c> and <c>cost.byModel</c> slots.</summary>
    public string CostLayout { get; set; } = "compact";

    /// <summary>
    /// GitHub #201 (the issue's <c>ShowCost:TurnsWarnAt</c>): with <c>ShowCost</c> <c>footer</c>, a reviewer call of this many agent turns
    /// or more gets its own line under the cost line (its turns, tool calls, file reads and reads of files not in the pack, with a
    /// link to its transcript); a capped call always does. Null (the default) is 20; 0 calls out capped calls only. Overridable per
    /// repo (<c>Repos</c>) and in a policy layer or run override (<c>costTurnsWarnAt</c>). Unset, it is left out of the policy tree,
    /// so no policy hash moves.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? CostTurnsWarnAt { get; set; }

    /// <summary>
    /// GitHub #157: the credential profile (<c>Review:Credentials:Profiles</c>) this instance's runs use when neither the run
    /// nor its trigger source names one; null is <c>Default</c> (each provider's own key). A repo entry can set its own.
    /// </summary>
    public string? CredentialProfile { get; set; }

    /// <summary>
    /// GitHub #196: declared risk tiers per path (<c>low</c>, <c>standard</c>, <c>high</c> or a tier named here). A tier applies to
    /// the run only when every changed production file falls in it (a mixed change takes its highest-risk tier), and the tier's
    /// policy block (approval bar, human-gate thresholds, posting rows) is then a layer after the repo file. Null (the default)
    /// declares nothing and changes nothing: no policy hash moves, since an unset value is left out of the policy tree.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewRiskTierSettings? RiskTiers { get; set; }

    /// <summary>
    /// Per-repo approval rules over this instance policy, keyed by <c>owner/name</c> (<c>*</c> and <c>?</c>
    /// globs allowed). A repo entry replaces each rule it sets and leaves the others at the instance value.
    /// An exact key wins over a glob; among globs the one with the most literal characters wins. A repo cannot set an empty
    /// list: configuration binding drops <c>[]</c>, so the repo keeps the instance list.
    /// </summary>
    public Dictionary<string, ReviewRepoPolicySettings> Repos { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #160: bounds the instance puts on every layer above it (org, team, graph, repo file, run overrides). Each guard
    /// names a policy path in the layered JSON form (camelCase, <c>post[*].minConfidence</c>, <c>approval.blockMinConfidence</c>,
    /// <c>humanRequiredCategories</c>); a layer that breaks one is refused (an API write or run override: 400) or left out
    /// (a stored layer or the repo file, with a warning on the run's policy).
    /// </summary>
    public List<ReviewPolicyGuard> Guards { get; set; } = [];

    /// <summary>
    /// GitHub #160: when true, a configured list with a natural key (<c>Post</c> rows by round, <c>SimpleChange</c> by id,
    /// <c>ShippedSources</c> by source repo) merges into the defaults by that key, so setting <c>Post:0</c> for round 1 keeps
    /// rounds 2 and 3. False (the default) keeps the configuration binder's behaviour: a configured list replaces the default.
    /// Layers above the instance always merge by key.
    /// </summary>
    public bool MergeLists { get; set; }

    /// <summary>
    /// GitHub #160: set on a policy resolved from layers (stamped on a run): the source <see cref="ForRepo"/> reports, since
    /// the repo entry is already applied.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LayeredSource { get; set; }

    /// <summary>The policy for <paramref name="repo"/>, and where it came from: <c>instance</c> or <c>Review:Policy:Repos:&lt;key&gt;</c>.</summary>
    public ReviewEffectivePolicy ForRepo(string repo)
    {
        var key = MatchRepo(repo);
        if (key is null)
            return new(this, LayeredSource ?? "instance");

        var entry = Repos[key];
        var policy = (ReviewPolicySettings)MemberwiseClone();
        policy.Repos = new(StringComparer.OrdinalIgnoreCase);
        policy.HumanRequiredCategories = entry.HumanRequiredCategories ?? HumanRequiredCategories;
        policy.ApprovalExtensionCalls = entry.ApprovalExtensionCalls ?? ApprovalExtensionCalls;
        policy.LargeSizes = entry.LargeSizes ?? LargeSizes;
        policy.SizeCountDeletedFiles = entry.SizeCountDeletedFiles ?? SizeCountDeletedFiles;
        policy.Ownership = entry.Ownership ?? Ownership;
        policy.SizeExclude = entry.SizeExclude is { } sizeExclude
            ? new ReviewSizeExcludeSettings { Classes = sizeExclude.Classes ?? SizeExclude?.Classes, Globs = sizeExclude.Globs ?? SizeExclude?.Globs }
            : SizeExclude;
        policy.HumanRequiredExternalContractAtLeast = entry.HumanRequiredExternalContractAtLeast ?? HumanRequiredExternalContractAtLeast;
        policy.HumanRequiredReversalAtLeast = entry.HumanRequiredReversalAtLeast ?? HumanRequiredReversalAtLeast;
        policy.HumanRequiredConcededDisputesAtLeast = entry.HumanRequiredConcededDisputesAtLeast ?? HumanRequiredConcededDisputesAtLeast;
        policy.HumanRequiredWhenUnverifiedHighSeverity = entry.HumanRequiredWhenUnverifiedHighSeverity ?? HumanRequiredWhenUnverifiedHighSeverity;
        policy.HumanRequiredWhenProductionUnseen = entry.HumanRequiredWhenProductionUnseen ?? HumanRequiredWhenProductionUnseen;
        policy.FactsDropBelow = entry.FactsDropBelow ?? FactsDropBelow;
        policy.WorthSummaryBelow = entry.WorthSummaryBelow ?? WorthSummaryBelow;
        policy.WorthAdviceBelow = entry.WorthAdviceBelow ?? WorthAdviceBelow;
        policy.OutOfDiffFindings = entry.OutOfDiffFindings ?? OutOfDiffFindings;
        policy.OutOfDiffBlockAtLeast = entry.OutOfDiffBlockAtLeast ?? OutOfDiffBlockAtLeast;
        policy.WorthDemotedInline = entry.WorthDemotedInline ?? WorthDemotedInline;
        policy.SimpleChange = entry.SimpleChange ?? SimpleChange;
        policy.ShippedSources = entry.ShippedSources ?? ShippedSources;
        policy.ShippedNamedSources = entry.ShippedNamedSources ?? ShippedNamedSources;
        policy.PackageSources = entry.PackageSources ?? PackageSources;
        policy.ProxyAnchor = entry.ProxyAnchor ?? ProxyAnchor;
        policy.ProxyAnchorPicker = entry.ProxyAnchorPicker ?? ProxyAnchorPicker;
        policy.ExternalTwin = entry.ExternalTwin ?? ExternalTwin;
        policy.SummaryOnlyDetails = entry.SummaryOnlyDetails ?? SummaryOnlyDetails;
        policy.SummaryShape = entry.SummaryShape ?? SummaryShape;
        policy.WaitForChecks = entry.WaitForChecks ?? WaitForChecks;
        policy.WatchOnFailure = entry.WatchOnFailure ?? WatchOnFailure;
        policy.AcceptHostApproval = entry.AcceptHostApproval ?? AcceptHostApproval;
        policy.SmallPushLines = entry.SmallPushLines ?? SmallPushLines;
        policy.GateApprovePostsReview = entry.GateApprovePostsReview ?? GateApprovePostsReview;
        policy.FailedChecksBlock = entry.FailedChecksBlock ?? FailedChecksBlock;
        policy.ChecksTimeoutMinutes = entry.ChecksTimeoutMinutes ?? ChecksTimeoutMinutes;
        policy.RequiredChecks = entry.RequiredChecks ?? RequiredChecks;
        policy.IgnoreChecks = entry.IgnoreChecks ?? IgnoreChecks;
        policy.SummaryLayout = entry.SummaryLayout ?? SummaryLayout;
        policy.Approval = entry.Approval ?? Approval;
        policy.CrossCheckDedupeLines = entry.CrossCheckDedupeLines ?? CrossCheckDedupeLines;
        policy.CrossCheckDedupeWideLines = entry.CrossCheckDedupeWideLines ?? CrossCheckDedupeWideLines;
        policy.CrossCheckDedupeWideTitleOverlap = entry.CrossCheckDedupeWideTitleOverlap ?? CrossCheckDedupeWideTitleOverlap;
        policy.DryRun = entry.DryRun ?? DryRun;
        policy.ShadowUntil = entry.ShadowUntil ?? ShadowUntil;
        policy.Sarif = entry.Sarif ?? Sarif;
        policy.FileConventions = entry.FileConventions ?? FileConventions;
        policy.Facts = entry.Facts ?? Facts;
        policy.NoHuman = entry.NoHuman ?? NoHuman;
        policy.ShowCost = entry.ShowCost ?? ShowCost;
        policy.CostCurrencySymbol = entry.CostCurrencySymbol ?? CostCurrencySymbol;
        policy.CostLayout = entry.CostLayout ?? CostLayout;
        policy.CostTurnsWarnAt = entry.CostTurnsWarnAt ?? CostTurnsWarnAt;
        policy.RoutedGrouping = entry.RoutedGrouping ?? RoutedGrouping;
        policy.ShadowChecks = entry.ShadowChecks ?? ShadowChecks;
        policy.BaseMovedScope = entry.BaseMovedScope ?? BaseMovedScope;
        policy.FullDiffTokens = entry.FullDiffTokens ?? FullDiffTokens;
        policy.PackShardTokenBudget = entry.PackShardTokenBudget ?? PackShardTokenBudget;
        policy.PackDiffTokenBudget = entry.PackDiffTokenBudget ?? PackDiffTokenBudget;
        policy.PackTiers = entry.PackTiers ?? PackTiers;
        policy.CredentialProfile = entry.CredentialProfile ?? CredentialProfile;
        policy.RiskTiers = entry.RiskTiers ?? RiskTiers;
        policy.Rounds = entry.Rounds ?? Rounds;
        policy.Deck = entry.Deck ?? Deck;
        policy.FixVerify = (FixVerify ?? new()).With(entry.FixVerify);
        policy.Disputes = (Disputes ?? new()).With(entry.Disputes);
        policy.Coverage = (Coverage ?? new()).With(entry.Coverage);
        return new(policy, $"{SectionName}:Repos:{key}");
    }

    private string? MatchRepo(string repo)
    {
        repo = repo.Trim();
        if (Repos.Keys.FirstOrDefault(k => !IsGlob(k) && string.Equals(k.Trim(), repo, StringComparison.OrdinalIgnoreCase)) is { } exact)
            return exact;
        return Repos.Keys
            .Where(k => IsGlob(k) && GlobMatches(k.Trim(), repo))
            .OrderByDescending(k => k.Count(c => c is not '*' and not '?'))
            .ThenBy(k => k, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static bool IsGlob(string key) => key.IndexOfAny(['*', '?']) >= 0;

    private static bool GlobMatches(string pattern, string value) => System.Text.RegularExpressions.Regex.IsMatch(value,
        "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public IReadOnlyList<ReviewRoundBarSettings> EffectivePost => Post is { Count: > 0 } post
        ? post.OrderBy(p => p.Round).ToList()
        :
        [
            new() { Round = 1, MinSeverity = "nit", MinConfidence = 0.5, MaxNits = 5, NitsInline = false },
            new() { Round = 2, MinSeverity = "minor", MinConfidence = 0.65 },
            new() { Round = 3, MinSeverity = "major", MinConfidence = 0.8 },
        ];

    public IReadOnlyList<string> EffectiveBypassCategories => BypassCategories ?? ["security", "data-loss"];

    public IReadOnlyList<string> EffectiveHumanRequiredCategories =>
        HumanRequiredCategories ?? ["migration", "auth", "security", "public-api", "infra", "session-runtime"];

    /// <summary>The large size buckets; empty (no size gate) when <see cref="LargeSizes"/> lists <c>none</c>.</summary>
    public IReadOnlyList<string> EffectiveLargeSizes => LargeSizes switch
    {
        null => ["L", "XL"],
        { } sizes when sizes.Any(s => string.Equals(s?.Trim(), NoneSentinel, StringComparison.OrdinalIgnoreCase)) => [],
        { } sizes => sizes,
    };

    public IReadOnlyList<string> EffectiveContractGlobs => ContractGlobs
        ?? ["**/*.proto", "**/openapi*.*", "**/*.graphql", "**/Migrations/**", "**/migrations/**", "**/*.sql"];
}

/// <summary>
/// One <c>Review:Policy:Repos:&lt;repo&gt;</c> entry: the approval rules (design 4.10) that repo sets for
/// itself. A null member keeps the instance value; a set list replaces the instance list.
/// </summary>
/// <summary>
/// GitHub #327: one pack size tier: for a change of at least <see cref="MinChangedTokens"/> estimated tokens, the pack budgets it sets.
/// </summary>
public sealed class ReviewPackTier
{
    /// <summary>The smallest change (the scope's diff, in estimated tokens) the tier applies to; 0 or more, one tier per value.</summary>
    public int MinChangedTokens { get; set; }

    /// <summary>The tier's <see cref="ReviewPolicySettings.PackDiffTokenBudget"/>; null keeps the plain value.</summary>
    public int? PackDiffTokenBudget { get; set; }

    /// <summary>The tier's <see cref="ReviewPolicySettings.PackShardTokenBudget"/>; null keeps the plain value.</summary>
    public int? PackShardTokenBudget { get; set; }

    /// <summary>The tier's <see cref="ReviewPolicySettings.FullDiffTokens"/>; null keeps the plain value.</summary>
    public int? FullDiffTokens { get; set; }
}

/// <summary>
/// GitHub #327: the pack budgets a scope gets (estimated tokens): the shared diff budget, each group's shard budget and the whole-diff
/// limit, the scope's diff size and the tier that set them (its <c>MinChangedTokens</c>; null when no tier applied).
/// </summary>
public sealed record ReviewPackBudget(int DiffTokens, int ShardTokens, int FullDiffTokens, long ChangedTokens, int? Tier);

public sealed class ReviewRepoPolicySettings
{
    public List<string>? HumanRequiredCategories { get; set; }
    public List<string>? ApprovalExtensionCalls { get; set; }

    /// <summary><c>["none"]</c> turns the size gate off for this repo (an empty list binds as unset).</summary>
    public List<string>? LargeSizes { get; set; }

    /// <summary>GitHub #137: each member set replaces the instance member; a member left unset keeps the instance value.</summary>
    public ReviewSizeExcludeSettings? SizeExclude { get; set; }

    /// <summary>GitHub #338: this repo's <see cref="ReviewPolicySettings.SizeCountDeletedFiles"/>; unset keeps the instance value.</summary>
    public string? SizeCountDeletedFiles { get; set; }

    /// <summary>GitHub #362: this repo's <see cref="ReviewPolicySettings.Ownership"/> (replaces the instance's); unset keeps it.</summary>
    public ReviewOwnershipSettings? Ownership { get; set; }

    public int? HumanRequiredExternalContractAtLeast { get; set; }

    public int? HumanRequiredReversalAtLeast { get; set; }

    public int? HumanRequiredConcededDisputesAtLeast { get; set; }

    public bool? HumanRequiredWhenUnverifiedHighSeverity { get; set; }

    /// <summary>GitHub #295: this repo's <see cref="ReviewPolicySettings.HumanRequiredWhenProductionUnseen"/>.</summary>
    public bool? HumanRequiredWhenProductionUnseen { get; set; }

    public double? FactsDropBelow { get; set; }

    public double? WorthSummaryBelow { get; set; }

    /// <summary>GitHub #267: this repo's <see cref="ReviewPolicySettings.WorthAdviceBelow"/>.</summary>
    public double? WorthAdviceBelow { get; set; }

    /// <summary>GitHub #381: this repo's <see cref="ReviewPolicySettings.OutOfDiffFindings"/>.</summary>
    public string? OutOfDiffFindings { get; set; }

    /// <summary>GitHub #381: this repo's <see cref="ReviewPolicySettings.OutOfDiffBlockAtLeast"/>.</summary>
    public string? OutOfDiffBlockAtLeast { get; set; }

    /// <summary>GitHub #193: this repo's <see cref="ReviewPolicySettings.WorthDemotedInline"/>.</summary>
    public bool? WorthDemotedInline { get; set; }

    public List<ReviewSimpleChangeRule>? SimpleChange { get; set; }

    public List<ReviewShippedSource>? ShippedSources { get; set; }

    /// <summary>CARD-2418 (D-5): this repo's <see cref="ReviewPolicySettings.ShippedNamedSources"/>.</summary>
    public List<ReviewShippedNamedSource>? ShippedNamedSources { get; set; }

    /// <summary>GitHub #232: this repo's <see cref="ReviewPolicySettings.PackageSources"/>.</summary>
    public List<ReviewPackageSource>? PackageSources { get; set; }

    public string? ProxyAnchor { get; set; }

    /// <summary>GitHub #93: this repo's <see cref="ReviewPolicySettings.ProxyAnchorPicker"/>.</summary>
    public string? ProxyAnchorPicker { get; set; }

    /// <summary>GitHub #262: this repo's <see cref="ReviewPolicySettings.ExternalTwin"/>.</summary>
    public string? ExternalTwin { get; set; }

    public bool? SummaryOnlyDetails { get; set; }

    /// <summary>GitHub #278: this repo's <see cref="ReviewPolicySettings.SummaryShape"/>.</summary>
    public string? SummaryShape { get; set; }

    /// <summary>GitHub #282: this repo's <see cref="ReviewPolicySettings.WaitForChecks"/>.</summary>
    public string? WaitForChecks { get; set; }

    /// <summary>GitHub #337: this repo's <see cref="ReviewPolicySettings.WatchOnFailure"/>.</summary>
    public string? WatchOnFailure { get; set; }

    /// <summary>GitHub #334: this repo's <see cref="ReviewPolicySettings.AcceptHostApproval"/>.</summary>
    public string? AcceptHostApproval { get; set; }

    /// <summary>GitHub #371: this repo's <see cref="ReviewPolicySettings.SmallPushLines"/>; 0 turns it off here.</summary>
    public int? SmallPushLines { get; set; }

    /// <summary>GitHub #343: this repo's <see cref="ReviewPolicySettings.GateApprovePostsReview"/>.</summary>
    public string? GateApprovePostsReview { get; set; }

    /// <summary>GitHub #282: this repo's <see cref="ReviewPolicySettings.FailedChecksBlock"/>.</summary>
    public bool? FailedChecksBlock { get; set; }

    /// <summary>GitHub #282: this repo's <see cref="ReviewPolicySettings.ChecksTimeoutMinutes"/>.</summary>
    public int? ChecksTimeoutMinutes { get; set; }

    /// <summary>GitHub #282: this repo's <see cref="ReviewPolicySettings.RequiredChecks"/>, whole.</summary>
    public List<string>? RequiredChecks { get; set; }

    /// <summary>GitHub #282: this repo's <see cref="ReviewPolicySettings.IgnoreChecks"/>, whole.</summary>
    public List<string>? IgnoreChecks { get; set; }

    /// <summary>GitHub #278: this repo's <see cref="ReviewPolicySettings.SummaryLayout"/>, whole.</summary>
    public ReviewSummaryLayoutSettings? SummaryLayout { get; set; }

    public ReviewApprovalSettings? Approval { get; set; }

    public int? CrossCheckDedupeLines { get; set; }

    /// <summary>GitHub #224: this repo's <see cref="ReviewPolicySettings.CrossCheckDedupeWideLines"/>.</summary>
    public int? CrossCheckDedupeWideLines { get; set; }

    /// <summary>GitHub #224: this repo's <see cref="ReviewPolicySettings.CrossCheckDedupeWideTitleOverlap"/>.</summary>
    public double? CrossCheckDedupeWideTitleOverlap { get; set; }

    public bool? DryRun { get; set; }

    /// <summary>GitHub #145: this repo's runs are dry runs until this moment (see the instance <c>ShadowUntil</c>).</summary>
    public DateTime? ShadowUntil { get; set; }

    public ReviewSarifSettings? Sarif { get; set; }

    /// <summary>GitHub #142: replaces the instance <c>FileConventions</c> whole.</summary>
    public ReviewFileConventionsSettings? FileConventions { get; set; }

    /// <summary>GitHub #117: replaces the instance <c>Facts</c> whole.</summary>
    public ReviewFactsSettings? Facts { get; set; }

    /// <summary>GitHub #117: replaces the instance <c>NoHuman</c> whole.</summary>
    public ReviewNoHumanSettings? NoHuman { get; set; }

    /// <summary>GitHub #114: <c>off</c>, <c>summary</c> or <c>footer</c> for this repo.</summary>
    public string? ShowCost { get; set; }

    /// <summary>GitHub #114: the currency symbol for this repo.</summary>
    public string? CostCurrencySymbol { get; set; }

    /// <summary>GitHub #114: <c>compact</c> or <c>table</c> for this repo.</summary>
    public string? CostLayout { get; set; }

    /// <summary>GitHub #201: this repo's <see cref="ReviewPolicySettings.CostTurnsWarnAt"/>.</summary>
    public int? CostTurnsWarnAt { get; set; }

    /// <summary>GitHub #153: <c>split</c>, <c>absorb</c> or <c>merge</c> for this repo (see the instance <c>RoutedGrouping</c>).</summary>
    public string? RoutedGrouping { get; set; }

    /// <summary>GitHub #210: whether this repo's runs review shadow checks (see the instance <c>ShadowChecks</c>).</summary>
    public bool? ShadowChecks { get; set; }

    /// <summary>GitHub #163: <c>interdiff</c> or <c>full</c> for this repo (see the instance <c>BaseMovedScope</c>).</summary>
    public string? BaseMovedScope { get; set; }

    /// <summary>GitHub #157: this repo's credential profile (see the instance <c>CredentialProfile</c>).</summary>
    public string? CredentialProfile { get; set; }

    /// <summary>
    /// GitHub #196: this repo's risk tiers at the instance layer (replaces the instance <c>RiskTiers</c>): an administrator's
    /// path-scoped tier declarations, which no repo-layer guard caps.
    /// </summary>
    public ReviewRiskTierSettings? RiskTiers { get; set; }

    /// <summary>GitHub #295: this repo's <see cref="ReviewPolicySettings.FullDiffTokens"/>.</summary>
    public int? FullDiffTokens { get; set; }

    /// <summary>GitHub #295: this repo's <see cref="ReviewPolicySettings.PackShardTokenBudget"/>.</summary>
    public int? PackShardTokenBudget { get; set; }

    /// <summary>GitHub #327: this repo's <see cref="ReviewPolicySettings.PackDiffTokenBudget"/>.</summary>
    public int? PackDiffTokenBudget { get; set; }

    /// <summary>GitHub #327: this repo's <see cref="ReviewPolicySettings.PackTiers"/> (replaces the instance tiers whole).</summary>
    public List<ReviewPackTier>? PackTiers { get; set; }

    /// <summary>GitHub #200: this repo's <c>Rounds</c> (replaces the instance <c>Rounds</c> whole).</summary>
    public ReviewRoundsSettings? Rounds { get; set; }

    /// <summary>GitHub #218: this repo's <c>Deck</c> (replaces the instance <c>Deck</c> whole).</summary>
    public ReviewDeckPolicySettings? Deck { get; set; }

    /// <summary>GitHub #66: this repo's fix-check reply settings; each member set replaces the instance member.</summary>
    public ReviewRepoFixVerifySettings? FixVerify { get; set; }

    /// <summary>GitHub #228: this repo's dispute settings; each member set replaces the instance member.</summary>
    public ReviewRepoDisputeSettings? Disputes { get; set; }

    /// <summary>GitHub #389: this repo's coverage settings; each member set replaces the instance member.</summary>
    public ReviewRepoCoverageSettings? Coverage { get; set; }
}

/// <summary>GitHub #200: <c>Review:Policy:Rounds</c> (and <c>rounds</c> in a policy layer).</summary>
public sealed class ReviewRoundsSettings
{
    /// <summary>
    /// Which bar an open finding raised in an earlier round is held to. <c>raisedRound</c> (the default): the bar of the round that
    /// raised it, compared with the score it was placed on, until a person or the fix check changes its state (fixed, dismissed,
    /// deferred, outdated); a finding placed below that bar stays out. <c>currentRound</c>: the current round's row, as before
    /// GitHub #200, so a later, stricter row can drop it. Any other value stops startup.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CarryForward { get; set; }
}

/// <summary>
/// GitHub #218: <c>Review:Policy:Deck</c> (<c>deck</c> in a policy layer or <c>.antiphon/review/policy.yaml</c>): when the PR explainer
/// deck is generated. <see cref="Kinds"/> sets one deck kind (GitHub #219), over <see cref="Generation"/>.
/// </summary>
public sealed class ReviewDeckPolicySettings
{
    /// <summary><c>lazy</c>, <c>auto</c> or <c>never</c> (<see cref="ReviewDeckGenerationMode"/>); null keeps the layer below.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Generation { get; set; }

    /// <summary>
    /// Per deck kind (GitHub #219: <c>reviewer</c>, <c>release</c>, <c>summary</c>, <c>linked</c>, <c>release-range</c>): the same values,
    /// over <see cref="Generation"/> for that kind. A general <c>auto</c> writes only the reviewer deck at publish; another per-PR kind is
    /// written at publish only by its own <c>auto</c> here. Decks over several pull requests are only made on request.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Kinds { get; set; }

    /// <summary>
    /// GitHub #219: <c>deck.commentCard</c>. True adds a link to the run's summary card (with a short text preview) to the PR comment, when
    /// <c>Review:PublicBaseUrl</c> is set and the summary card is not <c>never</c>. Null reads as false: the comment is unchanged.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? CommentCard { get; set; }

    /// <summary>
    /// GitHub #218 follow-up: <c>deck.incremental</c>. When a PR already has a deck at an earlier head, a new deck is an update of it (the
    /// latest pack, the interdiff and the previous deck; unchanged slides carried over) rather than a rebuild. Null reads as true (the
    /// default); false always writes decks from scratch.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Incremental { get; set; }

    /// <summary>
    /// GitHub #218 follow-up: <c>deck.budgetChars</c>, the input budget of one incremental deck call in characters (pack, interdiff and
    /// previous deck). Above it the inputs are split: named inputs per slide and per file, then one call per touched slide group plus a
    /// merge call. Null reads as <see cref="DefaultBudgetChars"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? BudgetChars { get; set; }

    /// <summary>The default <see cref="BudgetChars"/>: about 20k tokens of input.</summary>
    public const int DefaultBudgetChars = 80_000;

    /// <summary>The smallest <see cref="BudgetChars"/> accepted.</summary>
    public const int MinBudgetChars = 500;

    /// <summary>
    /// GitHub #311: whole file sections in a per-PR deck's diff. Outlines, individual slides and the summary card use one third.
    /// Hunk headers and summary lines sit outside this budget. Null inherits the lower layer or <see cref="DefaultDiffChars"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? DiffChars { get; set; }

    public const int DefaultDiffChars = 24_000;
    public const int MinDiffChars = 500;

    /// <summary>
    /// GitHub #218 (reopened): <c>deck.perSlide</c>. True (null reads as true): a lazy open makes one small outline call and stores the deck
    /// with each model-written slide pending; opening a slide writes that slide only (one call), cached in the deck for every later viewer.
    /// False: a lazy open writes every slide in one call (the first cut's behaviour). On-demand generation, rebuilds, incremental updates,
    /// auto decks and decks over several pull requests always write whole decks.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? PerSlide { get; set; }

    /// <summary>
    /// GitHub #218 (reopened): <c>deck.prefetchNext</c>. True: opening slide N in the Deck tab also opens slide N+1 in the background, so it is
    /// ready when the reader moves on (one more slide call). Null reads as false (the default): only the slide being viewed is written.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? PrefetchNext { get; set; }

    /// <summary>
    /// GitHub #218 (reopened): <c>deck.chain</c>, the completion chain lazy and auto decks (outline, slide, whole deck and regenerate calls)
    /// run on when the workflow has no deck node, so the deck's model can be set apart from verify. Null keeps the default completion chain
    /// (<c>completions-cheap</c>), as before. A graph's deck node uses its own chain.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Chain { get; set; }

    /// <summary>
    /// GitHub #218 (reopened): <c>deck.timeoutSeconds</c>, the time one deck call may take on each provider of its chain, in place of the
    /// provider's own <c>TimeoutSeconds</c> (which verify shares). Null keeps the provider's. A whole deck writes about 11k output tokens, so
    /// a slow model needs more than the 120 s default; a per-slide call is far smaller.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? TimeoutSeconds { get; set; }

    /// <summary>The smallest <see cref="TimeoutSeconds"/> accepted.</summary>
    public const int MinTimeoutSeconds = 5;

    /// <summary>
    /// GitHub #314: <c>deck.outlines</c>, per per-PR kind (<c>reviewer</c>, <c>release</c>), the deck's slides in order in place of the
    /// built-in set. Each entry names one slide (<c>change</c>, <c>story</c>, <c>flows</c>, <c>read-first</c>, <c>questions</c>,
    /// <c>rollout</c>, <c>tests</c>; on a release deck also <c>config</c>, <c>rollback</c>, <c>watch</c>, <c>post-release</c>), with an
    /// optional word limit; a slide left out is not made. Null, or no entry for a kind, keeps that kind's built-in slides.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<ReviewDeckOutlineSlideSettings>>? Outlines { get; set; }

    /// <summary>
    /// GitHub #316: <c>deck.questions</c>, what a reviewer deck seeds as questions: <c>findings</c> (the verified findings only),
    /// <c>checks</c> (only the selected checks no finding answers), <c>both</c> (null reads as both, as before) or <c>none</c> (no
    /// Questions slide; the model's own questions are left out too). A reviewer outline without a <c>questions</c> slide seeds none.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Questions { get; set; }

    /// <summary>GitHub #316: <c>deck.findingsChip</c>. False leaves the verified-findings chip out of a deck's PR block; null reads as true.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? FindingsChip { get; set; }
}

/// <summary>GitHub #314: one slide of a <c>deck.outlines</c> entry.</summary>
public sealed class ReviewDeckOutlineSlideSettings
{
    /// <summary>The slide: <c>change</c>, <c>story</c>, <c>flows</c>, <c>read-first</c>, <c>questions</c>, <c>rollout</c>, <c>tests</c>, ...</summary>
    public string Slide { get; set; } = "";

    /// <summary>
    /// The most words of prose the slide may hold (summary, plan steps, questions, cards); the model is told, and code leaves out the
    /// last items over it. Flows, hunks, file lists and test rows are not counted. Null: no limit.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Words { get; set; }

    /// <summary>On the <c>change</c> slide: false leaves out the file list. Null reads as true.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Files { get; set; }
}

/// <summary>
/// GitHub #218: the values of <see cref="ReviewDeckPolicySettings.Generation"/>, lowest first: <c>never</c> (no deck, no generation),
/// <c>lazy</c> (one call on first open, the default), <c>auto</c> (one call when the run publishes). A guard's raiseOnly/lowerOnly
/// compares by this order.
/// </summary>
public static class ReviewDeckGenerationMode
{
    public const string Never = "never";
    public const string Lazy = "lazy";
    public const string Auto = "auto";

    public static readonly IReadOnlyList<string> All = [Never, Lazy, Auto];

    /// <summary>The canonical value, matched exactly; null for an unknown one.</summary>
    public static string? Parse(string? value) => All.FirstOrDefault(v => string.Equals(v, value, StringComparison.Ordinal));

    /// <summary>The order of <paramref name="value"/> (never 0, lazy 1, auto 2); -1 for an unknown value.</summary>
    public static int Rank(string? value) => Parse(value) is { } known ? All.ToList().IndexOf(known) : -1;
}

/// <summary>GitHub #200: the values of <see cref="ReviewRoundsSettings.CarryForward"/>.</summary>
public static class ReviewCarryForward
{
    public const string RaisedRound = "raisedRound";
    public const string CurrentRound = "currentRound";

    public static readonly IReadOnlyList<string> All = [RaisedRound, CurrentRound];

    /// <summary>The canonical value, matched exactly; null for an unknown one.</summary>
    public static string? Parse(string? value) => All.FirstOrDefault(v => string.Equals(v, value, StringComparison.Ordinal));
}

/// <summary>
/// GitHub #196: <c>Review:Policy:RiskTiers</c> (and <c>riskTiers</c> in a policy layer). <see cref="Tiers"/> defines named tiers over
/// the built-in <c>low</c> (rank 10, Majors and below are advice), <c>standard</c> (rank 20, no change) and <c>high</c> (rank 30, no
/// change until a policy is given); <see cref="Paths"/> declares the tier of parts of the tree; <see cref="LabelRules"/> and
/// <see cref="FactRules"/> map PR labels and path facts to a tier, and only raise it unless <see cref="SourcesMayLower"/>.
/// The last three are the instance's alone: a layer that sets them is left out.
/// </summary>
public sealed class ReviewRiskTierSettings
{
    /// <summary>Named tiers, merged by <c>name</c> over the built-in ones; a row's unset fields keep the built-in tier's.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ReviewRiskTierDefinition>? Tiers { get; set; }

    /// <summary>The tier of a changed file no declaration matches; null is <c>standard</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultTier { get; set; }

    /// <summary>Path declarations at this layer (the instance, a repo entry, an org or team layer); the repo file adds its own.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ReviewRiskTierPath>? Paths { get; set; }

    /// <summary>Instance only: a PR label that puts the change in a tier (for example a risk-category label).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ReviewRiskTierLabelRule>? LabelRules { get; set; }

    /// <summary>Instance only: a path fact (<c>Facts:PathPatterns</c>, or a static <c>Facts:Apps</c> fact) that puts a file in a tier.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ReviewRiskTierFactRule>? FactRules { get; set; }

    /// <summary>Instance only: a label or fact rule may also lower the tier (by default they only raise it).</summary>
    public bool SourcesMayLower { get; set; }
}

/// <summary>GitHub #196: one named risk tier: its rank (higher is riskier), why it exists and the policy block it applies.</summary>
public sealed class ReviewRiskTierDefinition
{
    public string Name { get; set; } = "";

    /// <summary>
    /// GitHub #248: other names for the tier (<c>[cat-d, catd, scripts]</c>), matched case-insensitively wherever a tier is named: a
    /// path declaration, a label or fact rule, <c>DefaultTier</c>. Each resolves to <see cref="Name"/>. Two tiers sharing an alias, or
    /// an alias that is another tier's name, is a configuration error. Null keeps the built-in tier's (none).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Aliases { get; set; }

    /// <summary>Higher is riskier; a mixed change takes the tier of highest rank. Required for a tier that is not built in.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Rank { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Ref { get; set; }

    /// <summary>What the tier sets when it applies; null keeps the built-in tier's block (none for a new tier), <c>{}</c> sets nothing.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewRiskTierPolicy? Policy { get; set; }
}

/// <summary>
/// GitHub #196: a tier's policy block: the approval bar, the human-gate thresholds and the posting rows, in the shape (and with the
/// meaning) of the same <c>Review:Policy</c> keys. Applied as one layer; guards cap it unless the instance alone chose the tier.
/// </summary>
public sealed class ReviewRiskTierPolicy
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewApprovalSettings? Approval { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ReviewRoundBarSettings>? Post { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? HumanRequiredCategories { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LargeSizes { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? HumanRequiredExternalContractAtLeast { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? HumanRequiredReversalAtLeast { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? HumanRequiredConcededDisputesAtLeast { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? HumanRequiredWhenUnverifiedHighSeverity { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? HumanGateAfterBotOnlyRounds { get; set; }
}

/// <summary>GitHub #196: a path declaration: changed files matching <see cref="Match"/> are in <see cref="Tier"/>.</summary>
public sealed class ReviewRiskTierPath
{
    public List<string> Match { get; set; } = [];

    public string Tier { get; set; } = "";

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Ref { get; set; }
}

/// <summary>GitHub #196: a PR carrying <see cref="Label"/> (matched ignoring case) is in <see cref="Tier"/>.</summary>
public sealed class ReviewRiskTierLabelRule
{
    public string Label { get; set; } = "";

    public string Tier { get; set; } = "";
}

/// <summary>GitHub #196: a changed file whose fact <see cref="Fact"/> (for example <c>env</c> or <c>app.riskCategory</c>) has <see cref="Value"/> is in <see cref="Tier"/>.</summary>
public sealed class ReviewRiskTierFactRule
{
    public string Fact { get; set; } = "";

    public string Value { get; set; } = "";

    public string Tier { get; set; } = "";
}

/// <summary>
/// GitHub #115: <c>Review:Policy:FixVerify</c>. Each still-open finding (Open, WillFix, Disputed) whose file or related files the
/// author changed since it was raised is asked "fixed, partly, not fixed or outdated?" through <see cref="Chain"/>, given the
/// author's own commits (base commits left out), the hunks around the finding, where its anchor is now and the thread replies.
/// An answer at or above <see cref="Threshold"/> is accepted; a lower one is asked again through <see cref="EscalationChain"/>,
/// and a finding still below it stays open, unverified: replied on its thread by the way it leaned when the answer is at or above
/// <see cref="ReplyMinConfidence"/> (GitHub #66, <see cref="ReplyOnUnverified"/>), else noted on the finding only.
/// </summary>
public sealed class ReviewFixVerifySettings
{
    /// <summary>
    /// On by default: GitHub #115 is a bug (fixed findings stayed open and kept blocking the run), and the check costs one
    /// batched cheap-model call per re-review only when an open finding's files changed. False restores the delta-only recheck.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The confidence a verdict needs to be acted on (0 to 1).</summary>
    public double Threshold { get; set; } = 0.8;

    /// <summary>The cheap decision chain asked first; a workflow node's <c>chain</c> param overrides it.</summary>
    public string Chain { get; set; } = "decisions-default";

    /// <summary>A repository-admitted extension name to consult before the model chain.</summary>
    public string? Extension { get; set; }

    /// <summary>
    /// The strong decision chain a verdict below <see cref="Threshold"/> is escalated to. Not configured by default
    /// (<c>Review:Decisions:Chains</c>); without it a low-confidence verdict leaves the finding open, noted as unverified.
    /// </summary>
    public string? EscalationChain { get; set; } = "decisions-strong";

    /// <summary>The most author commits read one by one; a longer range falls back to one diff over it.</summary>
    public int MaxCommits { get; set; } = 30;

    /// <summary>
    /// The evidence shown per finding, in characters. Hunks that do not fit are listed on the verdict (<c>Dropped</c>). GitHub #326:
    /// settable per repo (<c>Review:Policy:Repos:&lt;repo&gt;:FixVerify</c>).
    /// </summary>
    public int EvidenceChars { get; set; } = 6000;

    /// <summary>
    /// GitHub #326: the evidence budget of the escalation, for a finding whose hunks did not all fit <see cref="EvidenceChars"/>: the
    /// strong chain is asked with more of the change, not the same state. The larger of the two applies. Settable per repo.
    /// </summary>
    public int EscalationEvidenceChars { get; set; } = 12000;

    /// <summary>
    /// GitHub #146: trust the author. Off (the default): a person's <c>Fixed</c> is a claim; finding sync replies "the next push
    /// rechecks it" and leaves the thread open, and the next fix check (or the finish check) confirms it, which resolves the
    /// thread, or rejects it, which reopens the finding. On: finding sync resolves the thread on the person's <c>Fixed</c> at
    /// once, and the claim is final: no later check rechecks or reopens it. Instance-wide (<c>Review:Policy:FixVerify</c>);
    /// independent of <see cref="Enabled"/>.
    /// </summary>
    public bool TrustAuthorFixed { get; set; }

    /// <summary>
    /// GitHub #66: a verdict below <see cref="Threshold"/> whose answer is at or above <see cref="ReplyMinConfidence"/> is replied on
    /// the finding's thread, worded by the way it leaned ("Looks addressed, not confirmed (p=0.60)", "Probably not fixed (p=0.45)"),
    /// without changing the finding's state; a finding with no thread gets the same line in the round summary. On by default; off
    /// leaves only a note on the finding, as before.
    /// </summary>
    public bool ReplyOnUnverified { get; set; } = true;

    /// <summary>
    /// GitHub #66: the floor (0 to 1) an unverified answer needs for <see cref="ReplyOnUnverified"/> to reply; a lower one is a note on
    /// the finding only. Settable per repo (<c>Review:Policy:Repos:&lt;repo&gt;:FixVerify</c>), team, repo file and run overrides.
    /// </summary>
    public double ReplyMinConfidence { get; set; } = 0.3;

    /// <summary>
    /// GitHub #266 point 5, opt-in: an unverified answer that leans outdated, at or above <see cref="ReplyMinConfidence"/>, on a finding
    /// whose flagged line is gone at the head leaves the finding open but flagged <c>outdated-lean</c>: advice that no longer blocks
    /// bot approval (a blocker or bypass finding is never flagged). A later check that answers another way takes the flag back. Off
    /// (the default) keeps such a finding blocking until a person dismisses it. Settable per repo.
    /// </summary>
    public bool OutdatedLeanAdvice { get; set; }

    /// <summary>GitHub #66: a copy with the members a <c>Review:Policy:Repos</c> entry sets.</summary>
    public ReviewFixVerifySettings With(ReviewRepoFixVerifySettings? repo)
    {
        if (repo is null)
            return this;
        var copy = (ReviewFixVerifySettings)MemberwiseClone();
        copy.ReplyOnUnverified = repo.ReplyOnUnverified ?? ReplyOnUnverified;
        copy.ReplyMinConfidence = repo.ReplyMinConfidence ?? ReplyMinConfidence;
        copy.OutdatedLeanAdvice = repo.OutdatedLeanAdvice ?? OutdatedLeanAdvice;
        copy.EvidenceChars = repo.EvidenceChars ?? EvidenceChars;
        copy.EscalationEvidenceChars = repo.EscalationEvidenceChars ?? EscalationEvidenceChars;
        return copy;
    }
}

/// <summary>GitHub #66: a <c>Review:Policy:Repos:&lt;repo&gt;:FixVerify</c> entry; a member left unset keeps the instance value.</summary>
public sealed class ReviewRepoFixVerifySettings
{
    public bool? ReplyOnUnverified { get; set; }

    public double? ReplyMinConfidence { get; set; }

    /// <summary>GitHub #266 point 5: this repo's <see cref="ReviewFixVerifySettings.OutdatedLeanAdvice"/>.</summary>
    public bool? OutdatedLeanAdvice { get; set; }

    /// <summary>GitHub #326: this repo's <see cref="ReviewFixVerifySettings.EvidenceChars"/>.</summary>
    public int? EvidenceChars { get; set; }

    /// <summary>GitHub #326: this repo's <see cref="ReviewFixVerifySettings.EscalationEvidenceChars"/>.</summary>
    public int? EscalationEvidenceChars { get; set; }
}

/// <summary>
/// GitHub #228: <c>Review:Policy:Disputes</c>. A finding a person disputes (a reply read as false positive or by design, or a
/// Dispute response) is settled right after the thread sync that recorded it: the adjudicator (<see cref="Chain"/>) reads the
/// finding, its thread and the dispute, then concedes (the finding is dismissed with FalsePositive, ByDesign or AcceptedRisk, its
/// thread resolved, a learn signal recorded), holds (the finding is open again, with a reply that says why) or escalates to the
/// run's <c>DisputedFindings</c> gate, where a person decides. An answer below <see cref="Threshold"/>, no answer, a blocker it
/// would concede (a person clears a blocker, design 11.6) and a dispute after <see cref="MaxHolds"/> holds all escalate.
/// </summary>
public sealed class ReviewDisputeSettings
{
    /// <summary><c>accept</c>: the author's accepted-risk or by-design reply settles a non-blocker like a resolved thread.</summary>
    public const string Accept = "accept";

    /// <summary><c>adjudicate</c> (the default): the adjudicator settles it like any other dispute.</summary>
    public const string Adjudicate = "adjudicate";

    /// <summary><c>hold</c>: the finding stays disputed and blocking until a person settles it; the adjudicator does not run on it.</summary>
    public const string Hold = "hold";

    /// <summary>On by default: without it a disputed finding stays open and blocking until a person settles it (the GitHub #228 bug).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// What the PR author's own reply read as by design or accepted risk does on a non-blocker: <see cref="Accept"/>,
    /// <see cref="Adjudicate"/> (the default) or <see cref="Hold"/>. A blocker always goes to the adjudicator, which escalates rather
    /// than concedes it: a blocker keeps the NotABlocker rule.
    /// </summary>
    public string AuthorAcceptsRisk { get; set; } = Adjudicate;

    /// <summary>GitHub #254 <see cref="AcceptedReply"/>: the finding stays open; the fix check notes "still present" instead of replying.</summary>
    public const string Quiet = "quiet";

    /// <summary>
    /// GitHub #254: what a trusted person's reply read as accepted (it agrees the finding is right and says nothing about a fix) does:
    /// <see cref="Quiet"/> (the default) keeps the finding open, because it is still right and not fixed, and the fix check stops
    /// replying "still present" to someone who already agreed; <see cref="Accept"/> also settles a non-blocker like a resolved thread
    /// (Accepted). A blocker stays open either way (the NotABlocker rule). A deferred reply always defers a non-blocker.
    /// </summary>
    public string AcceptedReply { get; set; } = Quiet;

    /// <summary>The decision chain the adjudicator asks.</summary>
    public string Chain { get; set; } = "decisions-default";

    /// <summary>The confidence a concede or hold needs (0 to 1); a lower one escalates to the gate.</summary>
    public double Threshold { get; set; } = 0.8;

    /// <summary>The holds a finding may get; a dispute after that many escalates without a model call.</summary>
    public int MaxHolds { get; set; } = 1;

    /// <summary>The <see cref="AuthorAcceptsRisk"/> mode, read case-insensitively; an unknown value reads as <see cref="Adjudicate"/>.</summary>
    public string AuthorMode() => AuthorAcceptsRisk?.Trim().ToLowerInvariant() switch
    {
        Accept => Accept,
        Hold => Hold,
        _ => Adjudicate,
    };

    /// <summary>The <see cref="AcceptedReply"/> mode, read case-insensitively; an unknown value reads as <see cref="Quiet"/>.</summary>
    public string AcceptedMode() => string.Equals(AcceptedReply?.Trim(), Accept, StringComparison.OrdinalIgnoreCase) ? Accept : Quiet;

    /// <summary>A copy with the members a <c>Review:Policy:Repos</c> entry sets.</summary>
    public ReviewDisputeSettings With(ReviewRepoDisputeSettings? repo)
    {
        if (repo is null)
            return this;
        var copy = (ReviewDisputeSettings)MemberwiseClone();
        copy.Enabled = repo.Enabled ?? Enabled;
        copy.AuthorAcceptsRisk = repo.AuthorAcceptsRisk ?? AuthorAcceptsRisk;
        copy.AcceptedReply = repo.AcceptedReply ?? AcceptedReply;
        copy.Chain = repo.Chain ?? Chain;
        copy.Threshold = repo.Threshold ?? Threshold;
        copy.MaxHolds = repo.MaxHolds ?? MaxHolds;
        return copy;
    }
}

/// <summary>GitHub #228: a <c>Review:Policy:Repos:&lt;repo&gt;:Disputes</c> entry; a member left unset keeps the instance value.</summary>
public sealed class ReviewRepoDisputeSettings
{
    public bool? Enabled { get; set; }

    public string? AuthorAcceptsRisk { get; set; }

    public string? AcceptedReply { get; set; }

    public string? Chain { get; set; }

    public double? Threshold { get; set; }

    public int? MaxHolds { get; set; }
}

/// <summary>
/// GitHub #389: <c>Review:Policy:Coverage</c>, what satisfies the #291 guard ("never bot-approve unless a reviewer that is not a
/// shadow one saw the current change") on a round that reviews little or nothing itself.
/// </summary>
public sealed class ReviewCoverageSettings
{
    /// <summary>The <see cref="FallbackCheck"/> value that turns the fallback reviewer off.</summary>
    public const string None = "none";

    /// <summary>The built-in correctness seed check, the default <see cref="FallbackCheck"/>.</summary>
    public const string DefaultFallbackCheck = "SEED-0001";

    /// <summary>
    /// On by default: an incremental round (or a moved-base interdiff) whose own change only removes lines (every changed file is
    /// deleted, or loses lines and gains none; no rename, binary change or submodule move) keeps the coverage of the round it is
    /// relative to, which must itself be covered. False: such a round must be reviewed itself, as before.
    /// </summary>
    public bool CarryOver { get; set; } = true;

    /// <summary>
    /// The check run, with no applies question, when an incremental round's own change still needs a review but select picked no
    /// check, so a reviewer covers it instead of a person. It must be an active check of the run (the seeds are loaded by default,
    /// Review:IncludeSeeds). <see cref="None"/> (or empty) turns the fallback off.
    /// </summary>
    public string? FallbackCheck { get; set; } = DefaultFallbackCheck;

    /// <summary>The reviewer tier the fallback check runs on (default <c>cheap</c>); it must be a configured tier (Review:Agents:Tiers).</summary>
    public string FallbackTier { get; set; } = "cheap";

    /// <summary>The fallback check's id, or null when it is turned off.</summary>
    public string? FallbackCheckId() =>
        FallbackCheck?.Trim() is { Length: > 0 } id && !string.Equals(id, None, StringComparison.OrdinalIgnoreCase) ? id : null;

    /// <summary>A copy with the members a <c>Review:Policy:Repos</c> entry sets.</summary>
    public ReviewCoverageSettings With(ReviewRepoCoverageSettings? repo)
    {
        if (repo is null)
            return this;
        var copy = (ReviewCoverageSettings)MemberwiseClone();
        copy.CarryOver = repo.CarryOver ?? CarryOver;
        copy.FallbackCheck = repo.FallbackCheck ?? FallbackCheck;
        copy.FallbackTier = repo.FallbackTier ?? FallbackTier;
        return copy;
    }
}

/// <summary>GitHub #389: a <c>Review:Policy:Repos:&lt;repo&gt;:Coverage</c> entry; a member left unset keeps the instance value.</summary>
public sealed class ReviewRepoCoverageSettings
{
    public bool? CarryOver { get; set; }

    public string? FallbackCheck { get; set; }

    public string? FallbackTier { get; set; }
}

/// <summary>
/// GitHub #190: <c>Review:Policy:ReplyIntent</c>. A reply the regexes read as an unambiguous "fixed" or "by design" (one short
/// sentence) keeps that reading with no model call; every other reply is asked, in one batched decision call per thread sync,
/// what it means, whether it also gives a standing instruction, and where that applies. A refused answer, or a chain that is
/// down, falls back to the regexes. Each classified reply is stored on its finding event and as a learn signal.
/// </summary>
public sealed class ReviewReplyIntentSettings
{
    /// <summary>On by default: three regexes stored corrections and standing instructions as plain replies (the bug). False: regexes only.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The cheap decision chain asked.</summary>
    public string Chain { get; set; } = "decisions-default";

    /// <summary>A reply is also a standing instruction at or above this p(yes) (0 to 1).</summary>
    public double StandingThreshold { get; set; } = 0.5;

    /// <summary>
    /// GitHub #382: the confidence a model's "fixed" needs (0 to 1) when no commit of the pull request backs it; a lower one is recorded
    /// as other, with the model's answer kept. Null (the default) has no bar: it is a claim the next fix check decides, whatever its
    /// confidence.
    /// </summary>
    public double? FixedMinConfidence { get; set; }

    /// <summary>
    /// GitHub #383: the accounts of coding agents the team asks for fixes (logins; <c>*</c> matches any run of characters). An agent's
    /// "I am working on this request" is a request in progress, never a fix. GitHub apps (<c>[bot]</c>) always count.
    /// </summary>
    public List<string>? AgentAccounts { get; set; }

    /// <summary>
    /// GitHub #385: accounts whose replies are never read (logins; <c>*</c> matches any run of characters), such as another review bot that
    /// posts status tables. They are recorded as other and change nothing.
    /// </summary>
    public List<string>? IgnoreAccounts { get; set; }

    /// <summary>
    /// GitHub #387: other descriptions of the outcomes the classifier chooses from, by outcome (<c>fixed</c>, <c>will_fix</c>, ...); an empty
    /// one is not offered. Null (the default), and an outcome not named, keep the built-in text. Compare a change with a reply-intent eval
    /// before you set it.
    /// </summary>
    public Dictionary<string, string>? Options { get; set; }

    /// <summary>
    /// GitHub #388: the whole list of outcomes the classifier chooses from, in place of the built-in one: names, descriptions, and the
    /// finding action each is recorded as. It must keep <c>other</c>. Layers merge it by name. Null (the default) offers the built-in list.
    /// Not together with <see cref="Options"/>.
    /// </summary>
    public List<ReviewReplyOutcomeSettings>? Outcomes { get; set; }

    /// <summary>
    /// GitHub #388: the score (0 to 1) the first model's answer needs to stand; a lower one is decided by <see cref="Judge"/>. It belongs to
    /// reply intents alone: while a bar is set, the providers' own thresholds do not escalate the outcome question. Null (the default) has no
    /// bar. A layer or run without review policy administration may raise it, not lower it.
    /// </summary>
    public double? MinConfidence { get; set; }

    /// <summary>GitHub #388: the bar of single outcomes, by name (<c>fixed: 0.85</c>); an outcome not named, or null, has <see cref="MinConfidence"/>.</summary>
    public Dictionary<string, double?>? MinConfidenceByOutcome { get; set; }

    /// <summary>GitHub #388: who decides a reply below the bar, with more to read than the first model. Null (the default) asks nobody.</summary>
    public ReviewReplyJudgeSettings? Judge { get; set; }

    /// <summary>GitHub #387: the question about a reply's outcome, with <c>{reply}</c> for its number; null asks the built-in one.</summary>
    public string? Question { get; set; }

    /// <summary>GitHub #387: the question whether a reply is a standing instruction, with <c>{reply}</c>; null asks the built-in one.</summary>
    public string? StandingQuestion { get; set; }

    /// <summary>
    /// A completion chain that rewrites the reply as the instruction text; null (the default) takes the reply itself, quoted
    /// lines left out. A failed rewrite also takes the reply.
    /// </summary>
    public string? InstructionChain { get; set; }
}

/// <summary>GitHub #388: one outcome of <see cref="ReviewReplyIntentSettings.Outcomes"/>.</summary>
public sealed class ReviewReplyOutcomeSettings
{
    /// <summary>The name the classifier answers: lower-case letters, digits and <c>_</c>.</summary>
    public string Name { get; set; } = "";

    /// <summary>What it means, as the classifier is told; a built-in name may leave it out and keeps its own text.</summary>
    public string? Description { get; set; }

    /// <summary>
    /// What a reply with this outcome is recorded as: <c>Fixed</c> (backed by a commit of the pull request, else a claim the next fix check
    /// decides), <c>FixClaim</c> (always such a claim), <c>WillFix</c>, <c>Accepted</c>, <c>Defer</c>, <c>Dispute</c>, <c>Question</c> or
    /// <c>Reply</c>. A built-in name may leave it out and keeps its own.
    /// </summary>
    public string? Action { get; set; }
}

/// <summary>GitHub #388: <c>Review:Policy:ReplyIntent:Judge</c>, the second reader of a reply the first model was not sure of.</summary>
public sealed class ReviewReplyJudgeSettings
{
    public const int MinEvidenceChars = 2000;
    public const int MaxEvidenceChars = 200000;

    /// <summary>The decision chain asked (<c>Review:Decisions:Chains</c>), one call per reply.</summary>
    public string Chain { get; set; } = "";

    /// <summary>
    /// How much of the thread, the pull request's later commits, the commits the reply cites and the pull requests it names the judge is
    /// shown, in characters. The finding and the reply come on top.
    /// </summary>
    public int EvidenceChars { get; set; } = 24000;
}

/// <summary>
/// GitHub #95: one deployed artefact and its source. A changed value at one of <see cref="Keys"/> in a file matching
/// <see cref="Files"/> is a version bump; <see cref="RefTemplate"/> turns each version into a ref in <see cref="SourceRepo"/>.
/// </summary>
public sealed class ReviewShippedSource
{
    public List<string> Files { get; set; } = [];

    /// <summary>Dotted YAML keys, as in simple-change rules, for example <c>**.image.tag</c>.</summary>
    public List<string> Keys { get; set; } = [];

    /// <summary><c>owner/name</c> of the repo the artefact is built from.</summary>
    public string SourceRepo { get; set; } = "";

    /// <summary>The ref for a version: <c>{version}</c> (the default) or, for example, <c>v{version}</c> or <c>release/{version}</c>.</summary>
    public string RefTemplate { get; set; } = "{version}";

    /// <summary>
    /// CARD-2418 (D-6): the CI workflow that builds each version, as one file name (<c>release.yml</c>: letters, digits, <c>.</c>,
    /// <c>_</c>, <c>-</c>) or a numeric workflow id. Set: each version maps to the head SHA of that workflow's newest run named for it
    /// (or run on its <see cref="RefTemplate"/> branch), with the code host's token and timeout, and a version with no run leaves the
    /// range unresolved instead of comparing <see cref="RefTemplate"/> refs. Empty (the default): the refs come from
    /// <see cref="RefTemplate"/>.
    /// </summary>
    public string? Workflow { get; set; }

    /// <summary>
    /// CARD-2418 (D-7): the OCI registry the image is pushed to, as an <c>https</c> URI (<c>https://ghcr.io</c>), from configuration only;
    /// the registry written in the deployment file is never called. With <see cref="ImageRepository"/> set too, and the host in
    /// <c>Review:Oci:AllowHosts</c>, each version is read as a tag of that image and its <c>org.opencontainers.image.revision</c> label
    /// is the commit compared. A missing label (or a host that is not allowlisted) compares the <see cref="RefTemplate"/> refs; a failed
    /// read leaves the range unresolved. Ignored when <see cref="Workflow"/> is set.
    /// </summary>
    public string? ImageRegistry { get; set; }

    /// <summary>CARD-2418 (D-7): the image's repository on <see cref="ImageRegistry"/>, for example <c>acme/orders</c>.</summary>
    public string? ImageRepository { get; set; }

    /// <summary>
    /// CARD-2418 (D-9): the lower environment (a GitHub deployment environment name, such as <c>staging</c>) a build is soaked in
    /// before it ships. Set: each resolved range reads that environment's newest 20 deployments on the source repo, with the code
    /// host's token and timeout, and the section says whether the range's head commit was deployed there successfully. Empty (the
    /// default): nothing is requested and the section says no lower environment is configured.
    /// </summary>
    public string? SoakEnvironment { get; set; }
}

/// <summary>
/// CARD-2418 (D-5): a file that names several artefacts in one YAML sequence, each mapped by name to its source repo. Helm:
/// <see cref="Sequence"/> `dependencies`, <see cref="NameField"/> `name`, <see cref="VersionField"/> `version` (the defaults).
/// Kustomize: `images`, `name`, `newTag`, with <see cref="PairField"/> `newName`. An entry is keyed by its
/// <see cref="PairField"/> value when that is set and non-empty, otherwise by its <see cref="NameField"/> value. An entry whose key
/// is in <see cref="Repos"/> and whose version text changed between the base and the head is a bump; an added or removed entry, a
/// quoting-only change and a key absent from <see cref="Repos"/> are not, and nothing in the file (a chart's `repository:` URL
/// included) is ever requested.
/// </summary>
public sealed class ReviewShippedNamedSource
{
    public List<string> Files { get; set; } = [];

    /// <summary>The top-level sequence key: `dependencies` (Helm, the default) or `images` (kustomize).</summary>
    public string Sequence { get; set; } = "dependencies";

    /// <summary>The entry field that names the artefact: `name` (the default).</summary>
    public string NameField { get; set; } = "name";

    /// <summary>The entry field that holds the version: `version` (the default) or `newTag`.</summary>
    public string VersionField { get; set; } = "version";

    /// <summary>The entry field that, when set and non-empty, keys the entry instead of <see cref="NameField"/>: kustomize `newName`.</summary>
    public string? PairField { get; set; }

    /// <summary>Entry key (a chart name or an image name) to its source repo and ref template; matched ordinally.</summary>
    public Dictionary<string, ReviewShippedNamedRepo> Repos { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>CARD-2418 (D-5): the source repo one named artefact is built from, and the ref each of its versions maps to.</summary>
public sealed class ReviewShippedNamedRepo
{
    /// <summary><c>owner/name</c> of the repo the artefact is built from.</summary>
    public string SourceRepo { get; set; } = "";

    /// <summary>The ref for a version: <c>{version}</c> (the default) or, for example, <c>v{version}</c>.</summary>
    public string RefTemplate { get; set; } = "{version}";
}

/// <summary>
/// GitHub #232: where a first-party package's source lives. A resolved package whose id starts with <see cref="IdPrefix"/>
/// (case-insensitive; the longest matching prefix wins) maps to <see cref="Repo"/> at the tag <see cref="TagPattern"/> names.
/// </summary>
public sealed class ReviewPackageSource
{
    /// <summary>The package id prefix, for example <c>Acme.Identity</c> or <c>Acme.</c>.</summary>
    public string IdPrefix { get; set; } = "";

    /// <summary><c>owner/name</c> of the repo the packages are built from, on the code host <see cref="Host"/> names.</summary>
    public string Repo { get; set; } = "";

    /// <summary>
    /// GitHub #253: the code host id (<c>Review:CodeHosts:Hosts</c>) <see cref="Repo"/> is read on, with that host's credential. Empty:
    /// the host <c>Review:CodeHosts:Repos</c> names for <see cref="Repo"/>, else the reviewed repo's host, or <c>github</c> when the
    /// reviewed repo is on a local host (an eval's pinned commit pair), whose credential reads no other repo.
    /// </summary>
    public string? Host { get; set; }

    /// <summary>The tag for a version: <c>v{version}</c> (the default), or for example <c>{id}/{version}</c> or <c>release-{version}</c>.</summary>
    public string TagPattern { get; set; } = "v{version}";

    /// <summary>Folders of <see cref="Repo"/> that hold the package source (a monorepo); empty: the whole repo.</summary>
    public List<string> Paths { get; set; } = [];
}

/// <summary>
/// One simple-change rule: every changed file must match <see cref="Files"/>, every changed YAML key must match
/// one of <see cref="AllowedKeys"/> (dotted, <c>*</c> one segment, <c>**</c> any) or a <see cref="KeyBounds"/> key, and, when
/// set, every new value must match <see cref="ValuePattern"/> (for example a release tag, not a branch or pre-release build),
/// or its key's bound.
/// </summary>
public sealed class ReviewSimpleChangeRule
{
    public string Id { get; set; } = "";

    public List<string> Files { get; set; } = [];

    public List<string> AllowedKeys { get; set; } = [];

    public string? ValuePattern { get; set; }

    /// <summary>
    /// GitHub #365: keys allowed with a bound of their own, for example <c>{ Key: "**.LingerMs", Min: 0, Max: 1000 }</c>. A changed key
    /// a bound's <see cref="ReviewSimpleChangeKeyBound.Key"/> matches is allowed and is checked by the first such bound alone, in
    /// order; <see cref="ValuePattern"/> checks the other keys. A value outside its bound follows <see cref="OnPatternMismatch"/>.
    /// </summary>
    public List<ReviewSimpleChangeKeyBound> KeyBounds { get; set; } = [];

    /// <summary>
    /// GitHub #365: a lane, the check ids a PR this rule explains is still reviewed by (a cheap model check of the values, say). Empty
    /// (the default): the PR skips categorise, select and review (<c>simple-change[simple]</c>). Set: the run takes
    /// <c>simple-change[lane]</c>, skips categorise, selects exactly these active checks with no selector question, and reviews them
    /// as usual, so a finding at or above the approval bar blocks the bot approval and a check with <c>requiresHuman</c> needs a person.
    /// An open finding or regex finding of a lane check keeps the lane; one of any other check, a lane check missing from the catalogue,
    /// or a workflow with no <c>simple-change[lane]</c> edge takes the normal review.
    /// </summary>
    public List<string> Checks { get; set; } = [];

    /// <summary>
    /// GitHub #99: what a value that fails <see cref="ValuePattern"/> does when every changed key is allowed. <c>review</c>
    /// (the default): the normal review decides. <c>human</c>: the PR still gets the normal review, and a person must approve it.
    /// </summary>
    public string OnPatternMismatch { get; set; } = "review";

    /// <summary>
    /// GitHub #141: when false (the default), every raw line that changes (line endings, whitespace, comments and order
    /// included) must be a line of a changed allowed key, and a line-ending change is named in the reason. True compares the
    /// parsed YAML only, as before: formatting, comment and line-ending changes beside an allowed change stay simple.
    /// </summary>
    public bool AllowFormattingChanges { get; set; }

    /// <summary>
    /// GitHub #117: the business-terms reason recorded when this rule lets a PR through without a person, with <c>{{slot}}</c>
    /// substitution (<c>env</c>, <c>app.*</c>, <c>old</c>, <c>new</c>, <c>policy.ref</c>, <c>rule.id</c>, <c>change.ticket</c>
    /// and every other fact). A slot with no value renders as <c>{{name?}}</c>.
    /// </summary>
    public string? Rationale { get; set; }

    /// <summary>GitHub #117: the policy clause this rule's rationale cites (<c>{{policy.ref}}</c>); null uses <c>NoHuman:PolicyRef</c>.</summary>
    public string? PolicyRef { get; set; }

    /// <summary>
    /// GitHub #117: facts a PR this rule explains must have to go without a person, for example
    /// <c>{ "app.riskCategory": ["C"] }</c>. A missing fact, or a value outside the list, needs a human (fail closed).
    /// </summary>
    public Dictionary<string, List<string>>? RequireFacts { get; set; }
}

/// <summary>
/// GitHub #365: one key a simple-change rule allows with its own bound. Every set part must hold: the new value matches
/// <see cref="Pattern"/>, reads as a number within <see cref="Min"/> and <see cref="Max"/>, and is at most <see cref="MaxFactor"/>
/// times larger or smaller than the old value (a unit mistake, such as seconds written as milliseconds). A bound with no part set
/// allows the key with no value check.
/// </summary>
public sealed class ReviewSimpleChangeKeyBound
{
    /// <summary>The dotted key pattern, as in <see cref="ReviewSimpleChangeRule.AllowedKeys"/>.</summary>
    public string Key { get; set; } = "";

    /// <summary>A regular expression the new value must match; it replaces the rule's <c>ValuePattern</c> for this key.</summary>
    public string? Pattern { get; set; }

    /// <summary>The smallest number the new value may be (inclusive).</summary>
    public decimal? Min { get; set; }

    /// <summary>The largest number the new value may be (inclusive).</summary>
    public decimal? Max { get; set; }

    /// <summary>
    /// At least 1: how many times larger or smaller than the old value the new value may be. A new key, an old value of 0 or one that
    /// is not a number, and a change of sign have no factor, so they fail the bound.
    /// </summary>
    public decimal? MaxFactor { get; set; }
}

/// <summary>
/// GitHub #117: the facts an approval rationale and <c>RequireFacts</c> read. Path facts come from named captures in
/// <see cref="PathPatterns"/>; <see cref="Apps"/> is the built-in static facts source; <see cref="ChangeTicketPattern"/>
/// finds a change ticket in the PR title, description or head branch.
/// </summary>
public sealed class ReviewFactsSettings
{
    /// <summary>
    /// Path patterns with named captures, for example <c>tenants/&lt;team&gt;/&lt;cluster&gt;_&lt;env&gt;/apps/&lt;app&gt;/</c>.
    /// <c>&lt;name&gt;</c> captures text within one path segment, <c>*</c> is any text in a segment and <c>**</c> crosses
    /// segments. A pattern ending in <c>/</c> matches a folder and everything under it. Each changed file takes the first
    /// pattern it matches. The capture <c>app</c> is also the fact <c>app.name</c>.
    /// </summary>
    public List<string> PathPatterns { get; set; } = [];

    /// <summary>Static facts by app name, each key read as <c>app.&lt;key&gt;</c>: <c>{ "web": { "riskCategory": "C", "owner": "team-web" } }</c>.</summary>
    public Dictionary<string, Dictionary<string, string>> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A regular expression over the PR title, description and head branch; each match is the fact <c>change.ticket</c>
    /// (its <c>ticket</c> group when the pattern has one, else the whole match). Null looks for none.
    /// </summary>
    public string? ChangeTicketPattern { get; set; }
}

/// <summary>GitHub #117: the "no human needed" policy path of needs-human-approval.</summary>
public sealed class ReviewNoHumanSettings
{
    /// <summary>The rationale template when no matched simple-change rule has one of its own (the same slots as a rule's).</summary>
    public string? Rationale { get; set; }

    /// <summary>The policy clause the rationale cites (<c>{{policy.ref}}</c>).</summary>
    public string? PolicyRef { get; set; }

    /// <summary>Facts every PR must have to be approved without a person; a missing or other value needs a human (fail closed).</summary>
    public Dictionary<string, List<string>>? RequireFacts { get; set; }
}

/// <summary>
/// GitHub #142: the deterministic FileConventions step, section <c>Review:Policy:FileConventions</c> (or a repo entry's, which
/// replaces it whole). It compares each changed file at the head with the repo's declared text conventions and with its own
/// base, with no model call.
/// </summary>
public sealed class ReviewFileConventionsSettings
{
    public const string LineEndingsRule = "line-endings";
    public const string FinalNewlineRule = "final-newline";
    public const string TrailingWhitespaceRule = "trailing-whitespace";
    public const string IndentStyleRule = "indent-style";

    /// <summary>GitHub #195: added space-indented lines indent by a multiple of the standard's width. Off unless <c>Rules:indent-size:Enabled</c> is true.</summary>
    public const string IndentSizeRule = "indent-size";

    public static readonly IReadOnlyList<string> RuleNames = [LineEndingsRule, FinalNewlineRule, TrailingWhitespaceRule, IndentStyleRule, IndentSizeRule];

    /// <summary>GitHub #186: .gitattributes, then .yamllint, then the files stored at the base, then EditorConfig (the default).</summary>
    public const string AutoLineEndings = "auto";

    /// <summary>GitHub #186: only .gitattributes <c>text</c>/<c>eol</c> (LF in the repository); other files have no line-ending standard.</summary>
    public const string GitAttributesLineEndings = "gitattributes";

    /// <summary>GitHub #186: only the files stored at the base: the folder's majority, else the repository's for the extension.</summary>
    public const string BlobsLineEndings = "blobs";

    /// <summary>GitHub #186: EditorConfig <c>end_of_line</c> taken as the stored standard after .gitattributes and .yamllint (the behaviour before #186).</summary>
    public const string EditorConfigLineEndings = "editorconfig";

    /// <summary>GitHub #186: no line-endings finding at all, not even a flip from the base.</summary>
    public const string OffLineEndings = "off";

    public static readonly IReadOnlyList<string> LineEndingSources =
        [AutoLineEndings, GitAttributesLineEndings, BlobsLineEndings, EditorConfigLineEndings, OffLineEndings];

    /// <summary>False skips the step (it succeeds with no findings).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The severity of every finding: <c>nit</c>, <c>minor</c> (default), <c>major</c> or <c>blocker</c>.</summary>
    public string Severity { get; set; } = "minor";

    /// <summary>A severity per rule (<c>line-endings</c>, <c>final-newline</c>, <c>trailing-whitespace</c>, <c>indent-style</c>, <c>indent-size</c>), over <see cref="Severity"/>.</summary>
    public Dictionary<string, string> RuleSeverities { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #195: per rule (<c>Rules:indent-style:Enabled</c>, <c>Rules:indent-style:Exclude</c>), a switch and path globs
    /// that turn one rule off (for those paths) while the others still run. Every rule is on by default except <c>indent-size</c>.
    /// </summary>
    public Dictionary<string, ReviewFileConventionRuleSettings> Rules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #195: changed files whose path matches one of these globs (EditorConfig syntax, e.g. <c>**/*.sln</c>; a glob with
    /// no <c>/</c> matches the name at any depth) are not checked at all, and are counted in the summary.
    /// </summary>
    public List<string> Exclude { get; set; } = [];

    /// <summary>
    /// GitHub #195: for an edited file, a style the file itself follows at the base (at least <see cref="FileStyleThreshold"/>
    /// of at least <see cref="FileStyleMinLines"/> lines) wins over a config or inferred value it disagrees with, for indent style
    /// and size, line endings (with <c>LineEndingsSource</c> <c>auto</c> or <c>blobs</c>), final newline and trailing
    /// whitespace. New files, and files with no dominant style, keep the config's standard. On by default.
    /// </summary>
    public bool PreferExistingFileStyle { get; set; } = true;

    /// <summary>GitHub #195: the share of a file's lines at the base that makes a style dominant, above 0.5 and at most 1 (default 0.8).</summary>
    public double FileStyleThreshold { get; set; } = 0.8;

    /// <summary>GitHub #195: the fewest lines at the base (indented, terminated or non-empty, per rule) that can show a dominant style (default 3).</summary>
    public int FileStyleMinLines { get; set; } = 3;

    /// <summary>At most this many changed files are checked per run, in path order.</summary>
    public int MaxFiles { get; set; } = 300;

    /// <summary>A file larger than this many characters at the head is skipped.</summary>
    public int MaxFileChars { get; set; } = 1_000_000;

    /// <summary>
    /// When no config declares a rule, at most this many sibling files in the changed file's folder are read (at the base) to
    /// infer the folder's majority style. 0 turns inference off.
    /// </summary>
    public int InferenceSamples { get; set; } = 5;

    /// <summary>
    /// GitHub #186: where the line-endings standard comes from: <c>auto</c> (default), <c>gitattributes</c>, <c>blobs</c>,
    /// <c>editorconfig</c> or <c>off</c> (no line-endings rule). EditorConfig describes the working tree; with a client's
    /// <c>core.autocrlf</c> git stores LF whatever it says, so <c>auto</c> lets the stored files at the base win over it.
    /// </summary>
    public string LineEndingsSource { get; set; } = AutoLineEndings;

    /// <summary>
    /// GitHub #186: at most this many files with a changed file's extension, spread across the repository, are read at the base
    /// to learn the stored line endings when the folder shows no majority, and to check EditorConfig against them once per run.
    /// 0 turns the repository sample off.
    /// </summary>
    public int RepositorySamples { get; set; } = 20;

    /// <summary>GitHub #186: <see cref="LineEndingsSource"/> trimmed and lower-cased; <c>auto</c> when empty.</summary>
    public string LineEndingsSourceName() =>
        string.IsNullOrWhiteSpace(LineEndingsSource) ? AutoLineEndings : LineEndingsSource.Trim().ToLowerInvariant();

    /// <summary>The severity for <paramref name="rule"/>: its <see cref="RuleSeverities"/> row, else <see cref="Severity"/>.</summary>
    public string SeverityFor(string rule) =>
        RuleSeverities.TryGetValue(rule, out var severity) && !string.IsNullOrWhiteSpace(severity) ? severity.Trim().ToLowerInvariant()
            : (Severity ?? "minor").Trim().ToLowerInvariant();

    /// <summary>GitHub #195: whether <paramref name="rule"/> is on (its <see cref="Rules"/> row, else on except <c>indent-size</c>).</summary>
    public bool RuleOn(string rule) =>
        Rules.TryGetValue(rule, out var row) && row?.Enabled is { } enabled ? enabled : rule != IndentSizeRule;

    /// <summary>GitHub #195: the <c>Exclude</c> globs of <paramref name="rule"/>'s <see cref="Rules"/> row (none without one).</summary>
    public IReadOnlyList<string> RuleExclude(string rule) =>
        Rules.TryGetValue(rule, out var row) && row?.Exclude is { } globs ? globs : [];

    /// <summary>Each unusable value, prefixed with <paramref name="prefix"/>; empty when the settings are valid.</summary>
    public IReadOnlyList<string> Problems(string prefix)
    {
        var problems = new List<string>();
        if (!IsSeverity(Severity))
            problems.Add($"{prefix}:Severity '{Severity}' is not nit, minor, major or blocker.");
        foreach (var (rule, severity) in RuleSeverities)
        {
            if (!RuleNames.Contains(rule, StringComparer.OrdinalIgnoreCase))
                problems.Add($"{prefix}:RuleSeverities:{rule} is not a rule; use one of {string.Join(", ", RuleNames)}.");
            else if (!IsSeverity(severity))
                problems.Add($"{prefix}:RuleSeverities:{rule} '{severity}' is not nit, minor, major or blocker.");
        }

        foreach (var (rule, row) in Rules)
        {
            if (!RuleNames.Contains(rule, StringComparer.OrdinalIgnoreCase))
                problems.Add($"{prefix}:Rules:{rule} is not a rule; use one of {string.Join(", ", RuleNames)}.");
            else if (row?.Exclude?.Any(string.IsNullOrWhiteSpace) == true)
                problems.Add($"{prefix}:Rules:{rule}:Exclude has an empty glob.");
        }

        if (Exclude?.Any(string.IsNullOrWhiteSpace) == true)
            problems.Add($"{prefix}:Exclude has an empty glob.");
        if (!(FileStyleThreshold > 0.5 && FileStyleThreshold <= 1))
            problems.Add($"{prefix}:FileStyleThreshold must be above 0.5 and at most 1.");
        if (FileStyleMinLines < 1)
            problems.Add($"{prefix}:FileStyleMinLines must be 1 or more.");

        if (MaxFiles < 1)
            problems.Add($"{prefix}:MaxFiles must be 1 or more.");
        if (MaxFileChars < 1)
            problems.Add($"{prefix}:MaxFileChars must be 1 or more.");
        if (InferenceSamples < 0)
            problems.Add($"{prefix}:InferenceSamples must be 0 or more.");
        if (!LineEndingSources.Contains(LineEndingsSourceName(), StringComparer.Ordinal))
            problems.Add($"{prefix}:LineEndingsSource '{LineEndingsSource}' is not one of {string.Join(", ", LineEndingSources)}.");
        if (RepositorySamples < 0)
            problems.Add($"{prefix}:RepositorySamples must be 0 or more.");
        return problems;

        static bool IsSeverity(string? value) => value?.Trim().ToLowerInvariant() is "nit" or "minor" or "major" or "blocker";
    }
}

/// <summary>GitHub #195: one FileConventions rule's row under <c>Rules:&lt;rule&gt;</c>.</summary>
public sealed class ReviewFileConventionRuleSettings
{
    /// <summary>False turns the rule off (the other rules still run); null keeps the default (on, except <c>indent-size</c>).</summary>
    public bool? Enabled { get; set; }

    /// <summary>Paths this rule does not check (EditorConfig globs, e.g. <c>**/*.sln</c>); the other rules still check them.</summary>
    public List<string> Exclude { get; set; } = [];
}

/// <summary>GitHub #80: a SARIF source for the AnalyseSarif step, and how its diagnostics become findings.</summary>
public sealed class ReviewSarifSettings
{
    /// <summary>A local file per head, e.g. <c>D:\sarif\{repo}\{sha}.sarif</c>; <c>{repo}</c> is owner_name.</summary>
    public string? PathTemplate { get; set; }

    /// <summary>A SARIF file in the repo, read at the head (when the PathTemplate has none).</summary>
    public string? RepoPath { get; set; }

    /// <summary>GitHub #80: when no file has it, read the code host's code scanning analysis for the head (GitHub code scanning).</summary>
    public bool CodeScanning { get; set; }

    /// <summary>GitHub #80: <c>inline</c> (default) posts analyzer findings like any other; <c>summary</c> lists them in the summary only.</summary>
    public string Placement { get; set; } = "inline";

    /// <summary>At most this many analyzer findings per run, errors first, so a noisy analyzer cannot flood a PR.</summary>
    public int MaxFindings { get; set; } = 20;

    /// <summary>SARIF level to finding severity.</summary>
    public Dictionary<string, string> LevelSeverities { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["error"] = "major",
        ["warning"] = "minor",
        ["note"] = "nit",
    };
}

/// <summary>
/// GitHub #137: <c>Review:Policy:SizeExclude</c>, the files left out of the counted PR size (the size bucket the large-PR
/// gate reads). The total over every file is recorded beside it.
/// </summary>
/// <summary>GitHub #362: <c>Review:Policy:Ownership</c>: the unresolved-team and unresolved-author findings.</summary>
public sealed class ReviewOwnershipSettings
{
    /// <summary>No owner team resolved after CODEOWNERS and every <c>Review:Owners</c> fallback.</summary>
    public ReviewOwnershipFlagSettings? UnresolvedTeam { get; set; }

    /// <summary>A service account opened the PR and author resolution (GitHub #346) named no person.</summary>
    public ReviewOwnershipFlagSettings? UnresolvedAuthor { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public ReviewOwnershipFlagSettings Team => UnresolvedTeam ?? new();

    [System.Text.Json.Serialization.JsonIgnore]
    public ReviewOwnershipFlagSettings Author => UnresolvedAuthor ?? new();

    /// <summary>Why the settings cannot work, each naming its key.</summary>
    public IEnumerable<string> Problems(string prefix) =>
        (UnresolvedTeam?.Problems($"{prefix}:UnresolvedTeam") ?? []).Concat(UnresolvedAuthor?.Problems($"{prefix}:UnresolvedAuthor") ?? []);
}

/// <summary>GitHub #362: one ownership finding's severity (or <c>off</c>), whether it holds the approval bar, and excluded authors.</summary>
public sealed class ReviewOwnershipFlagSettings
{
    public const string Off = "off";
    public const string DefaultSeverity = "major";

    /// <summary><c>nit</c>, <c>minor</c>, <c>major</c> or <c>blocker</c>; <c>off</c> raises nothing. Null is major.</summary>
    public string? Severity { get; set; }

    /// <summary>False (the default): the finding is advice and does not hold the approval bar; true: it counts like any finding.</summary>
    public bool BlocksApproval { get; set; }

    /// <summary>Opener logins (globs, <c>*</c> any run of characters) that are never flagged, for example <c>renovate*</c>.</summary>
    public List<string>? ExcludeAuthors { get; set; }

    /// <summary>The severity in force, or null when <c>off</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Domain.Enums.ReviewSeverity? EffectiveSeverity =>
        string.Equals(Severity?.Trim(), Off, StringComparison.OrdinalIgnoreCase) ? null
        : Enum.TryParse<Domain.Enums.ReviewSeverity>(Severity?.Trim() ?? DefaultSeverity, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : Domain.Enums.ReviewSeverity.Major;

    public IEnumerable<string> Problems(string prefix)
    {
        var value = Severity?.Trim();
        if (value is not null && !string.Equals(value, Off, StringComparison.OrdinalIgnoreCase)
            && !(Enum.TryParse<Domain.Enums.ReviewSeverity>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) && !int.TryParse(value, out _)))
            yield return $"{prefix}:Severity '{Severity}' is not off, nit, minor, major or blocker.";
        for (var i = 0; i < (ExcludeAuthors?.Count ?? 0); i++)
            if (string.IsNullOrWhiteSpace(ExcludeAuthors![i]))
                yield return $"{prefix}:ExcludeAuthors:{i} is blank; give a login or a glob such as renovate*.";
    }
}

public sealed class ReviewSizeExcludeSettings
{
    /// <summary>
    /// File classes of <c>Review:Files</c> (<c>Test</c>, <c>Config</c>, <c>Docs</c>, <c>Snapshot</c>, <c>Generated</c>) that do
    /// not count. Null (and <c>[]</c>, which binds as null) keeps the default <c>Snapshot</c> and <c>Generated</c>;
    /// <c>["none"]</c> excludes no class. <c>Production</c> or an unknown name stops startup.
    /// </summary>
    public List<string>? Classes { get; set; }

    /// <summary>
    /// Extra globs (repo-relative, <c>/</c> separators, case-sensitive, <c>*</c> and <c>**</c>) whose files do not count,
    /// whatever their class. Null excludes none beyond <see cref="Classes"/>.
    /// </summary>
    public List<string>? Globs { get; set; }
}

/// <summary>GitHub #91: which open findings stop bot approval.</summary>
public sealed class ReviewApprovalSettings
{
    /// <summary>
    /// The lowest severity that blocks approval: nit, minor, major or blocker. GitHub #249: <c>none</c> means no open finding blocks
    /// bot approval, blockers included; findings are still raised, posted and fix-checked, and the human gates still apply.
    /// </summary>
    public string? BlockAtLeast { get; set; }

    /// <summary>The lowest confidence that blocks approval; null takes any.</summary>
    public double? BlockMinConfidence { get; set; }

    /// <summary>
    /// GitHub #198: how much of the structured rationale (change, checks, human-gate rules, path policy and risk tier, advice,
    /// verify) a bot approval carries, folded in a details block: <c>minimal</c> (none: the pre-#198 body byte for byte),
    /// <c>standard</c> (counts and the notable items) or <c>full</c> (every check, rule and fact). Null is <c>standard</c>.
    /// </summary>
    public string? RationaleDetail { get; set; }
}

/// <summary>
/// <summary>GitHub #280: one named filter of <c>Review:Policy:QueueFilters</c> (or a viewer's own saved filter).</summary>
public sealed class ReviewQueueFilterSettings
{
    public const string On = "on";
    public const string Off = "off";

    /// <summary>The chip's label, unique within the list (case ignored).</summary>
    public string Name { get; set; } = "";

    /// <summary>The filter, in the review list query syntax, e.g. <c>-author:*[bot]</c>.</summary>
    public string Query { get; set; } = "";

    /// <summary><c>on</c> or <c>off</c>: whether the chip starts toggled on.</summary>
    public string Default { get; set; } = Off;

    /// <summary>An optional icon name the UI shows on the chip (robot, user, users, alert, clock, star, filter, flag).</summary>
    public string? Icon { get; set; }
}

/// <summary>
/// GitHub #281: one section of <c>Review:Policy:QueueSections</c> (or a viewer's own section): a query, or one of the built-in sections.
/// Unset <see cref="Order"/>, <see cref="Collapsed"/> and <see cref="Hidden"/> keep the defaults (a built-in's own, else order 60, open and
/// shown).
/// </summary>
public sealed class ReviewQueueSectionSettings
{
    /// <summary>
    /// The built-in sections, by key: waiting for me, the viewer's own PRs waiting on others (GitHub #288), one per team of the viewer's,
    /// one per other owner team (GitHub #285), waiting for anyone, awaiting fixes, running, queued, failed, evals and dry runs, everything
    /// else, finished.
    /// </summary>
    public static readonly IReadOnlyList<string> BuiltIns =
        ["me", "my-prs", "teams", "other-teams", "anyone", "fixes", "running", "queued", "failed", "evals", "rest", "finished"];

    /// <summary>The order a section without one takes: after the built-in waiting sections, before everything else.</summary>
    public const int DefaultOrder = 60;

    /// <summary>The section's title, unique within the list (case ignored); a later layer's row of the same name replaces it.</summary>
    public string Name { get; set; } = "";

    /// <summary>The runs the section takes, in the review list query syntax, e.g. <c>bot:true</c>. Not set on a built-in row.</summary>
    public string? Query { get; set; }

    /// <summary><c>me</c>, <c>teams</c>, <c>anyone</c> or <c>rest</c>: this row sets that built-in section's title, order and defaults.</summary>
    public string? BuiltIn { get; set; }

    /// <summary>Lower first. Built-ins: me 10, teams 30, anyone 40, rest 100; a section without an order takes 60.</summary>
    public int? Order { get; set; }

    /// <summary>Whether the section starts collapsed (a viewer can open it). Everything else starts collapsed; the rest open.</summary>
    public bool? Collapsed { get; set; }

    /// <summary>Whether the section starts hidden, with its runs (a viewer can show it).</summary>
    public bool? Hidden { get; set; }

    /// <summary>The run also stays in the next sections, built-in ones included, instead of leaving them.</summary>
    public bool Repeat { get; set; }
}

/// <summary>
/// GitHub #278 (operator follow-up): <c>Review:Policy:SummaryLayout</c>, the layout of the review summary (top level), the bot approval
/// (<see cref="Approval"/>) and the gate round summary (<see cref="Gate"/>) when <c>SummaryShape</c> is <c>layout</c>. Every key is
/// optional; docs/features/012-review-engine/summary-layouts.md lists the placeholders, sections and defaults.
/// </summary>
public sealed class ReviewSummaryLayoutSettings
{
    /// <summary>Fold the body into one <c>&lt;details&gt;</c> block under the title (the default), or post the title as the first line.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Collapsed { get; set; }

    /// <summary>The review summary's title: one line of text, inline placeholders and <c>{{#if x}}...{{/if}}</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }

    /// <summary>The review summary's sections, in order; a section left out is not posted. It must name <c>findings</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Sections { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewSummaryLayoutNested? Nested { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewSummaryLayoutEmoji? Emoji { get; set; }

    /// <summary>The bot approval's own title and sections (it must name <c>advice</c>).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewSummaryLayoutComment? Approval { get; set; }

    /// <summary>The gate round summary's own title and sections (it must name <c>humanReasons</c>).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewSummaryLayoutComment? Gate { get; set; }
}

/// <summary>GitHub #278: which sections sit in their own folded block inside the layout.</summary>
public sealed class ReviewSummaryLayoutNested
{
    /// <summary>The cost and cache details as their own folded block under the cost headline (the default); false lists them open.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Cost { get; set; }

    /// <summary>The findings below this round's bar listed in their own folded block; false (the default) posts their count only.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? BelowBar { get; set; }
}

/// <summary>GitHub #278: the verdict emoji; unset keeps ✅ approved (and clean), ❌ blockers, ⚠️ major, 👤 human required, 💬 minor only.</summary>
public sealed class ReviewSummaryLayoutEmoji
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Approved { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Blockers { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Major { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? HumanRequired { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MinorOnly { get; set; }
}

/// <summary>GitHub #278: the approval or gate comment's own layout; unset keys take that comment's defaults, and the summary's fold.</summary>
public sealed class ReviewSummaryLayoutComment
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Collapsed { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Sections { get; set; }
}

/// <summary>The policy that applies to one repo and its source: <c>instance</c> or the <c>Repos</c> entry's key.</summary>
public sealed record ReviewEffectivePolicy(ReviewPolicySettings Policy, string Source);

/// <summary>
/// GitHub #160: one <c>Review:Policy:Guards</c> entry. <see cref="Path"/> is a policy path in the layered JSON form; <c>*</c>
/// matches one property and <c>[*]</c> one keyed row (<c>post[*].minConfidence</c>), and a guard on an object covers every
/// value under it. Layers above the instance must keep to it.
/// </summary>
public sealed class ReviewPolicyGuard
{
    public string Path { get; set; } = "";

    /// <summary>No layer above the instance may change the value.</summary>
    public bool Locked { get; set; }

    /// <summary>A number may not be set below this.</summary>
    public double? Min { get; set; }

    /// <summary>A number may not be set above this.</summary>
    public double? Max { get; set; }

    /// <summary>
    /// GitHub #196: a severity (<c>nit</c> &lt; <c>minor</c> &lt; <c>major</c> &lt; <c>blocker</c>) may not be set below this. In a
    /// <c>layer.yaml</c> guard, <c>min: minor</c> reads as this.
    /// </summary>
    public string? MinSeverity { get; set; }

    /// <summary>
    /// GitHub #196: a severity may not be set above this, for example <c>approval.blockAtLeast</c> at most <c>major</c>: a layer (or a
    /// repo-declared risk tier) may relax the approval bar to Minors-are-advice but not further. In a <c>layer.yaml</c> guard,
    /// <c>max: major</c> reads as this.
    /// </summary>
    public string? MaxSeverity { get; set; }

    /// <summary>
    /// A layer may only raise the value above the instance value: a larger number, false to true, a higher severity (GitHub #196),
    /// or a list with items added and none removed (for example <c>humanRequiredCategories</c>).
    /// </summary>
    public bool RaiseOnly { get; set; }

    /// <summary>
    /// A layer may only lower the value below the instance value: a smaller number, true to false, or a list with items
    /// removed and none added (for example <c>humanRequiredExternalContractAtLeast</c>, where lower asks a person sooner).
    /// </summary>
    public bool LowerOnly { get; set; }
}

/// <summary>One row of <c>rounds.post</c>: the bar from <see cref="Round"/> on, until the next row.</summary>
public sealed class ReviewRoundBarSettings
{
    public int Round { get; set; } = 1;

    /// <summary><c>nit</c>, <c>minor</c>, <c>major</c> or <c>blocker</c>.</summary>
    public string MinSeverity { get; set; } = "nit";

    public double MinConfidence { get; set; }

    /// <summary>At most this many nits are posted (in the summary unless <see cref="NitsInline"/>); null is no cap.</summary>
    public int? MaxNits { get; set; }

    public bool NitsInline { get; set; } = true;

    /// <summary>
    /// GitHub #155: which score <see cref="MinConfidence"/> is compared with: <c>reviewer</c> (the default, the reviewer's own
    /// confidence), <c>facts</c> (the verifier's facts score; a finding it did not score is below the bar), <c>max</c> (the higher
    /// of the two) or <c>factsWhenVerified</c> (facts when the verifier scored the finding, else the reviewer's).
    /// </summary>
    public string PlacementScore { get; set; } = ReviewPlacementScore.Reviewer;

    /// <summary>
    /// GitHub #155 follow-up: whether a finding this row placed on the verifier's facts score may block. Facts answer "is it true",
    /// not "should it block". Null or <c>placement</c> (the default, the behaviour before): it blocks like any finding that clears
    /// the bar. <c>worthFloor</c>: it blocks only when the verifier's worth score is at least <see cref="FactsBlockWorthAtLeast"/>.
    /// <c>minFactsWorth</c>: it blocks only when min(facts, worth) clears <see cref="MinConfidence"/> (and the approval bar's
    /// <c>BlockMinConfidence</c>). A finding the rule holds back is still shown (inline or in the summary) as advice, and the
    /// summaries say so. Blockers, bypass findings, findings placed on the reviewer's confidence and findings with no stored worth
    /// score block as before. Any other value stops startup. Unset, it is left out of the policy tree, so no policy hash moves.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FactsBlock { get; set; }

    /// <summary>GitHub #155 follow-up: the worth floor (0 to 1) of <c>FactsBlock: worthFloor</c>; required with it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? FactsBlockWorthAtLeast { get; set; }
}

/// <summary>GitHub #155 follow-up: the values of <see cref="ReviewRoundBarSettings.FactsBlock"/>.</summary>
public static class ReviewFactsBlock
{
    public const string Placement = "placement";
    public const string WorthFloor = "worthFloor";
    public const string MinFactsWorth = "minFactsWorth";

    public static readonly IReadOnlyList<string> All = [Placement, WorthFloor, MinFactsWorth];

    /// <summary>The canonical value, matched exactly; null (unset) is <see cref="Placement"/>, and an unknown value is null.</summary>
    public static string? Parse(string? value) =>
        value is null ? Placement : All.FirstOrDefault(v => string.Equals(v, value, StringComparison.Ordinal));
}

/// <summary>GitHub #155: the values of <see cref="ReviewRoundBarSettings.PlacementScore"/> and the score names a finding records.</summary>
public static class ReviewPlacementScore
{
    public const string Reviewer = "reviewer";
    public const string Facts = "facts";
    public const string Max = "max";
    public const string FactsWhenVerified = "factsWhenVerified";

    public static readonly IReadOnlyList<string> All = [Reviewer, Facts, Max, FactsWhenVerified];

    /// <summary>The canonical value, matched exactly; null for an unknown one.</summary>
    public static string? Parse(string? value) => All.FirstOrDefault(v => string.Equals(v, value, StringComparison.Ordinal));
}

/// <summary>GitHub #163: the values of <see cref="ReviewPolicySettings.BaseMovedScope"/>.</summary>
public static class ReviewBaseMovedScope
{
    public const string Interdiff = "interdiff";
    public const string Full = "full";

    public static readonly IReadOnlyList<string> All = [Interdiff, Full];

    /// <summary>The canonical value, matched exactly; null for an unknown one.</summary>
    public static string? Parse(string? value) => All.FirstOrDefault(v => string.Equals(v, value, StringComparison.Ordinal));
}

/// <summary>CARD-2154: the values of <see cref="ReviewPolicySettings.OthersReplyAudience"/>.</summary>
public static class ReviewOthersReplyAudience
{
    public const string Off = "off";
    public const string Bots = "bots";
    public const string All = "all";

    public static readonly IReadOnlyList<string> Values = [Off, Bots, All];
}

/// <summary>GitHub #284: <c>Review:Policy:Chasers</c>: the team digest and the personal digest.</summary>
public sealed class ReviewChasersSettings
{
    /// <summary>Clean PRs waiting for an approval, a human review or a merge, one message per owning team.</summary>
    public ReviewChaserSettings? Team { get; set; }

    /// <summary>The PRs each author must act on, as a direct message to their linked chat accounts.</summary>
    public ReviewChaserSettings? Personal { get; set; }
}

/// <summary>
/// GitHub #284: one chaser. Every key is optional; unset keys take the defaults in brackets. Schedules are typed, as schedules are
/// everywhere in Antiphon (CARD-0057 D2: no cron): <see cref="Times"/> on <see cref="Days"/> in <see cref="TimeZone"/>.
/// </summary>
public sealed class ReviewChaserSettings
{
    /// <summary>[true] false turns this chaser off (a team layer sets it for its team only).</summary>
    public bool? Enabled { get; set; }

    /// <summary>[09:30] Local times, <c>HH:mm</c>, it goes out at; two or more for twice daily.</summary>
    public List<string>? Times { get; set; }

    /// <summary>[Mon-Fri] Days it goes out on: <c>Mon-Fri</c>, <c>Daily</c>, or names such as <c>Mon,Wed,Fri</c>.</summary>
    public string? Days { get; set; }

    /// <summary>[UTC] IANA (or Windows) time zone of <see cref="Times"/>. A person's own (Inbox preferences) wins for their digest.</summary>
    public string? TimeZone { get; set; }

    /// <summary>
    /// Team digest only: where it is posted, <c>provider:conversationId</c> (for example <c>slack:C0123ABC</c> or <c>teams:19:abc@thread</c>).
    /// Unset: no chat message (the <c>review.digest.ready</c> event still carries it).
    /// </summary>
    public string? Channel { get; set; }

    /// <summary>Team digest only: a channel per team (<c>org/team</c> to <c>provider:conversationId</c>), over <see cref="Channel"/>.</summary>
    public Dictionary<string, string>? Channels { get; set; }

    /// <summary>Personal digest only. A nonempty list limits recipients to members of any listed <c>org/team</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Teams { get; set; }

    /// <summary>[4 for teams, 2 for authors] Only PRs waiting at least this many hours.</summary>
    public double? MinWaitHours { get; set; }

    /// <summary>[none] Authors (<c>*</c> wildcards) whose PRs are never chased, for example a dependency bot.</summary>
    public List<string>? ExcludeAuthors { get; set; }

    /// <summary>[none] Repositories (<c>owner/name</c>, <c>*</c> wildcards) that opt out.</summary>
    public List<string>? ExcludeRepos { get; set; }

    /// <summary>[true] Nothing is sent when there is nothing to list.</summary>
    public bool? QuietWhenEmpty { get; set; }

    /// <summary>[10] Lines listed before "+N more" (1 to 50).</summary>
    public int? MaxLines { get; set; }

    /// <summary>[false] Team digest only: name the code owners who could approve on each line.</summary>
    public bool? MentionOwners { get; set; }

    /// <summary>[20] An identical list (the same PRs and actions) is not sent again within this many hours.</summary>
    public double? RepeatAfterHours { get; set; }

    /// <summary>
    /// GitHub #333, team digest only: [one section, the team's clean PRs at a gate] the digest's sections, each a review list query
    /// (GitHub #280) in which <c>@team</c> stands for the team. A PR is listed in the first section it matches; <see cref="QuietWhenEmpty"/>
    /// leaves an empty section out. A layer that sets it replaces the whole list.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ReviewChaserSectionSettings>? Sections { get; set; }
}

/// <summary>
/// GitHub #335: <c>Review:Policy:Reactions</c>. A reaction on a finding comment that is in <see cref="Positive"/> says the finding was
/// useful, one in <see cref="Negative"/> says it may be noise or a false positive; any other (by default <c>eyes</c>, which Antiphon uses
/// for command acks, and <c>laugh</c>) is ignored. Each counted reaction writes a learn signal. Reactions never close or dismiss a finding.
/// </summary>
public sealed class ReviewReactionSettings
{
    /// <summary>GitHub's reaction names, as its REST API spells them.</summary>
    public static readonly IReadOnlyList<string> Names = ["+1", "-1", "laugh", "hooray", "confused", "heart", "rocket", "eyes"];

    /// <summary>[true] false stops reading reactions.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>[+1, heart, rocket, hooray] Reactions that say the finding was useful.</summary>
    public List<string>? Positive { get; set; }

    /// <summary>[-1, confused] Reactions that say the finding may be noise or a false positive.</summary>
    public List<string>? Negative { get; set; }

    public static readonly IReadOnlyList<string> DefaultPositive = ["+1", "heart", "rocket", "hooray"];
    public static readonly IReadOnlyList<string> DefaultNegative = ["-1", "confused"];

    /// <summary>
    /// [0.5] How much the PR author's reaction counts toward a learn proposal, against 1 for anyone else's (the author's own "not a
    /// problem" weighs less, as their accepted-risk reply does at a dispute).
    /// </summary>
    public double AuthorWeight { get; set; } = 0.5;

    /// <summary>[20] At most this many comments' reactions are read in one sync (only those whose count changed are read at all).</summary>
    public int MaxReadsPerSync { get; set; } = 20;
}

/// <summary>GitHub #333: one section of a team digest: its heading, the list query it shows and its lines before "+N more".</summary>
public sealed class ReviewChaserSectionSettings
{
    /// <summary>The section's heading, for example <c>Waiting for the team to decide a gate</c>.</summary>
    public string? Title { get; set; }

    /// <summary>A review list query; <c>@team</c> is the team, for example <c>owner:@team gate:human-review,approval clean:false</c>.</summary>
    public string? Query { get; set; }

    /// <summary>[the chaser's MaxLines] Lines listed before "+N more" (1 to 50).</summary>
    public int? MaxLines { get; set; }
}

/// <summary>GitHub #298: <c>Review:Policy:StatsDigests</c>: the team and personal review stats digests.</summary>
public sealed class ReviewStatsDigestsSettings
{
    /// <summary>One digest per team (each run counts under its first code-owner team, as the #276 cost report with <c>teamBy=owner</c>).</summary>
    public ReviewStatsTeamDigestSettings? Team { get; set; }

    /// <summary>One digest per person (their PRs, the gates they handled), as a direct message to their linked chat accounts.</summary>
    public ReviewStatsPersonalDigestSettings? Personal { get; set; }

    /// <summary>[none] Authors (<c>*</c> wildcards) whose PRs every stats digest and stats page leaves out, for example a dependency bot.</summary>
    public List<string>? ExcludeAuthors { get; set; }
}

/// <summary>
/// GitHub #298: one stats digest schedule. Schedules are typed, as every schedule in Antiphon (CARD-0057 D2: no cron): <see cref="Times"/>
/// on <see cref="Days"/>. A daily digest covers the 24 hours before its time, a weekly one the 7 days before it.
/// </summary>
public sealed class ReviewStatsDigestScheduleSettings
{
    /// <summary>[true for team daily and weekly and personal weekly; false for personal daily] false turns this digest off.</summary>
    public bool? Enabled { get; set; }

    /// <summary>[09:00] Local times, <c>HH:mm</c>.</summary>
    public List<string>? Times { get; set; }

    /// <summary>[Mon-Fri daily, Mon weekly] Days it goes out on: <c>Mon-Fri</c>, <c>Daily</c>, or names such as <c>Mon,Wed,Fri</c>.</summary>
    public string? Days { get; set; }

    /// <summary>
    /// [daily: volume, speed, cost; weekly: volume, speed, quality, cost, hotspots, people] The sections it shows, in this order. A
    /// personal digest has no hot spots or people sections and adds <c>handled</c> (the reviews and gates the person handled).
    /// </summary>
    public List<string>? Sections { get; set; }

    /// <summary>[none] The spend cap of this digest's period (USD); the cost section shows the spend against it.</summary>
    public decimal? CostCapUsd { get; set; }
}

/// <summary>GitHub #298: <c>Review:Policy:StatsDigests:Team</c>.</summary>
public sealed class ReviewStatsTeamDigestSettings
{
    /// <summary>[true] false turns the team digests off (an org or team layer sets <c>off: true</c> for its own).</summary>
    public bool? Enabled { get; set; }

    public ReviewStatsDigestScheduleSettings? Daily { get; set; }

    public ReviewStatsDigestScheduleSettings? Weekly { get; set; }

    /// <summary>[UTC] IANA (or Windows) time zone of the times.</summary>
    public string? TimeZone { get; set; }

    /// <summary>Where it is posted, <c>provider:conversationId</c>; unset, only the <c>review.stats.digest</c> event carries it.</summary>
    public string? Channel { get; set; }

    /// <summary>A channel per team (<c>org/team</c> to <c>provider:conversationId</c>), over <see cref="Channel"/>.</summary>
    public Dictionary<string, string>? Channels { get; set; }

    /// <summary>[weekly] When the people section (top approvers, gate pick-ups, many rounds per PR) may show: weekly, always or never.</summary>
    public string? People { get; set; }

    /// <summary>[8] A PR waiting at a human gate longer than this many working hours at the end of the period is counted as waiting.</summary>
    public double? WaitingHours { get; set; }
}

/// <summary>GitHub #298: <c>Review:Policy:StatsDigests:Personal</c>.</summary>
public sealed class ReviewStatsPersonalDigestSettings
{
    /// <summary>[true] false turns the personal digests off.</summary>
    public bool? Enabled { get; set; }

    /// <summary>[off] The daily personal digest (on with <c>Enabled: true</c>).</summary>
    public ReviewStatsDigestScheduleSettings? Daily { get; set; }

    public ReviewStatsDigestScheduleSettings? Weekly { get; set; }

    /// <summary>[true] Only people who opted in get one (Inbox preferences); false sends it to everyone who did not opt out.</summary>
    public bool? OptIn { get; set; }

    /// <summary>[UTC] The time zone of the times for a person who set none in their Inbox preferences.</summary>
    public string? TimeZone { get; set; }
}
