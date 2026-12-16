using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #174: layered configuration bundles, section <c>Review:Layers</c>. A bundle is one folder (a team repo, or one folder
/// of a shared prompts repo) at a pinned commit or a floating ref, holding <c>layer.yaml</c>, <c>policy.yaml</c>,
/// <c>workflow.yaml</c> (an overlay), <c>models.yaml</c>, <c>checks/</c>, <c>checks.patch.yaml</c>, <c>prompts/</c>, optional
/// <c>facets/&lt;name&gt;/</c> and <c>sources.lock</c>. Layers, lowest first: system defaults, the org/instance layer (today's instance
/// settings and files, then <see cref="Org"/>), the run's team (<see cref="Teams"/>; chosen by the run, <see cref="RepoTeams"/>, else
/// the repo's layer team), the language/framework facets whose selectors match the PR's production files (GitHub #175), the
/// repo's own <c>.antiphon/review/</c> at the base SHA, then one path bundle selected by glob from that repo's
/// <c>layer.yaml</c> <c>paths:</c> list, then run and eval overrides.
/// Nothing is configured by default, and then every run reads its configuration exactly as before.
/// </summary>
public sealed class ReviewLayerSettings
{
    public const string SectionName = "Review:Layers";

    /// <summary>The <see cref="Teams"/> entry used for a team with no entry of its own; its path takes <c>{team}</c> and <c>{org}</c>.</summary>
    public const string DefaultTeam = "default";

    /// <summary>The completion chain a re-merge uses when <see cref="MergeChain"/> is not set: name the top-tier chain this.</summary>
    public const string DefaultMergeChain = "completions-deep";

    /// <summary>The org layer's bundle, above the instance's own settings and files.</summary>
    public ReviewBundleSourceSettings? Org { get; set; }

    /// <summary>
    /// Team bundles by team (<c>org/team</c> or the team's slug), plus <see cref="DefaultTeam"/> with a path template such as
    /// <c>teams/{team}</c> for every other team. The team is the repo's layer team (GitHub #100, #160).
    /// </summary>
    public Dictionary<string, ReviewBundleSourceSettings> Teams { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Facet bundles: one source whose path holds <c>{facet}</c>, for example <c>facets/{facet}</c>; each folder there is a facet.
    /// GitHub #175: a facet applies to a run when the PR's production files match the globs or languages its <c>layer.yaml</c>
    /// <c>selectors</c> declare (a facet named after a known language, such as <c>csharp</c>, selects that language when it
    /// declares none); a run or eval variant can force or exclude facets.
    /// </summary>
    public ReviewBundleSourceSettings? Facets { get; set; }

    /// <summary>
    /// GitHub #175: the order facets apply in when several do (later wins), unless an org or team bundle's <c>layer.yaml</c>
    /// declares its own <c>facetOrder</c>. Facets not listed come after the listed ones, by name.
    /// </summary>
    public List<string> FacetOrder { get; set; } = [];

    /// <summary>
    /// GitHub #175: the explicit repo-to-team map, over the repo's layer team (GitHub #100, #160: stored, else the CODEOWNERS
    /// catch-all owner). The most specific entry for the repo wins (<c>owner/name</c>, then <c>owner/*</c>, then <c>*</c>; the
    /// last of equal breadth). An entry's <c>Paths</c> give a monorepo a team per path: the team owning most changed files wins.
    /// </summary>
    public List<ReviewLayerRepoTeamSettings> RepoTeams { get; set; } = [];

    /// <summary>
    /// Also read the repo's own bundle files that only layering uses (<c>.antiphon/review/workflow.yaml</c>, <c>models.yaml</c>,
    /// <c>checks.patch.yaml</c>, <c>layer.yaml</c>) when no other bundle is configured. With any bundle configured they are read anyway.
    /// </summary>
    public bool RepoBundle { get; set; }

    /// <summary>
    /// GitHub #220: a local folder of deck prompt files (<c>prompts/pr-deck/style.md</c>, <c>slide-&lt;kind&gt;.md</c> and <c>*.patch.md</c>),
    /// the instance layer, read before <see cref="Org"/>. Empty: no instance deck prompts. A company file overrides these; a repo file overrides both.
    /// </summary>
    public string? DeckPromptsPath { get; set; }

    /// <summary>
    /// The completion chain of the agent re-merge when an upstream bundle moves; null: <see cref="DefaultMergeChain"/>. GitHub #68: a
    /// bundle's own <see cref="ReviewBundleSourceSettings.MergeChain"/> (<c>Review:Layers:Teams:&lt;team&gt;:MergeChain</c>) wins for that layer.
    /// </summary>
    public string? MergeChain { get; set; }

    /// <summary>
    /// A re-merge with no conflict and at least this confidence (0 to 1) is approved without a person. GitHub #68 (owner steer 2026-12-08):
    /// overridable per layer: a bundle's <see cref="ReviewBundleSourceSettings.MergeMinConfidence"/> or its <c>layer.yaml</c>
    /// <c>merge: { minConfidence }</c>; the narrowest layer that sets it wins for that layer's re-merge.
    /// </summary>
    public double MergeMinConfidence { get; set; } = 0.8;

    /// <summary>
    /// GitHub #68 (layer overrides): the most changed lines (added plus removed, over the layer's files, without <c>sources.lock</c>) a re-merge
    /// may have and still be approved without a person; 0 (the default since the owner steer of 2026-12-08: self-learning by default): no limit.
    /// A re-merge that only moves the lock (every override current or drifted-clean) changes no file. Overridable per layer as
    /// <see cref="MergeMinConfidence"/> is (<see cref="ReviewBundleSourceSettings.MergeMaxDiffLines"/>, <c>layer.yaml</c> <c>merge: { maxDiffLines }</c>).
    /// </summary>
    public int MergeMaxDiffLines { get; set; }

    /// <summary>
    /// GitHub #302: how long, in seconds, the org and team bundles' <c>policy</c> is kept for the policy keys read per viewer or per team
    /// rather than per run (<c>queueFilters</c>, <c>queueSections</c>, <c>chasers</c>), so a queue page or a chaser tick does not read the
    /// layer repositories each time. 0 reads them every time.
    /// </summary>
    public int PolicyCacheSeconds { get; set; } = 300;

    /// <summary>How a re-merge proposal is delivered: kept as the watched source's draft for its gate (today's behaviour).</summary>
    public const string DeliverDraft = "draft";

    /// <summary>How a re-merge proposal is delivered: one labelled pull request per bundle per upstream move, to the bundle's repo.</summary>
    public const string DeliverPullRequest = "pull-request";

    /// <summary>
    /// GitHub #68: <see cref="DeliverDraft"/> (the default: the proposal waits at the source's gate) or <see cref="DeliverPullRequest"/>
    /// (one pull request per bundle per upstream move to the bundle's repo, labelled <see cref="MergeLabels"/>; an approved re-merge merges it).
    /// </summary>
    public string MergeDelivery { get; set; } = DeliverDraft;

    /// <summary>GitHub #68: the labels of a re-merge pull request; null or empty: <c>antiphon:layer-merge</c>.</summary>
    public List<string>? MergeLabels { get; set; }

    public const string DefaultMergeLabel = "antiphon:layer-merge";

    public IReadOnlyList<string> EffectiveMergeLabels =>
        MergeLabels?.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } labels
            ? labels : [DefaultMergeLabel];

    /// <summary>
    /// GitHub #68: the check set Antiphon reviews a re-merge pull request with (prompt and policy changes): an instance checks folder in place of
    /// <c>Review:InstanceChecksPath</c> and/or only these check ids, as an eval variant's check set. Neither set: the pull request is not reviewed.
    /// </summary>
    public string? MergeReviewChecksFolder { get; set; }

    public List<string> MergeReviewCheckIds { get; set; } = [];

    public bool ReviewsMergePullRequests => !string.IsNullOrWhiteSpace(MergeReviewChecksFolder) || MergeReviewCheckIds.Any(id => !string.IsNullOrWhiteSpace(id));

    /// <summary>The default <see cref="EvidenceSuite"/>: the golden set's folder under <c>Review:EvalSuitesPath</c>.</summary>
    public const string DefaultEvidenceSuite = "golden";

    /// <summary>
    /// GitHub #165 follow-up: the eval suite a layer bundle at a ref is compared on against the current pin (the golden set):
    /// <c>POST /api/review-evals/layer-candidates</c> without a suite, and the re-merge evidence (<see cref="MergeEvidence"/>). Null or blank:
    /// <see cref="DefaultEvidenceSuite"/>.
    /// </summary>
    public string? EvidenceSuite { get; set; }

    public string EffectiveEvidenceSuite => string.IsNullOrWhiteSpace(EvidenceSuite) ? DefaultEvidenceSuite : EvidenceSuite.Trim();

    /// <summary>
    /// GitHub #165 follow-up (evidence for GitHub #68): a re-merge pull request (<see cref="DeliverPullRequest"/>) gets the comparison of the
    /// layer at its branch with the current pin on <see cref="EvidenceSuite"/>, posted on it as a comment once both evals are scored. A
    /// re-merge approved without a person then waits for it, and is merged only when no must-find or must-not-post regresses; otherwise it
    /// goes to a person. False (the default): no evals are started, as before.
    /// </summary>
    public bool MergeEvidence { get; set; }

    public bool DeliversPullRequests => string.Equals(MergeDelivery?.Trim(), DeliverPullRequest, StringComparison.OrdinalIgnoreCase);

    /// <summary>GitHub #68: the merge chain of one bundle: its own, else <see cref="MergeChain"/>, else <see cref="DefaultMergeChain"/>.</summary>
    public string MergeChainFor(ReviewBundleSourceSettings? bundle) =>
        string.IsNullOrWhiteSpace(bundle?.MergeChain) ? EffectiveMergeChain : bundle.MergeChain.Trim();

    /// <summary>
    /// GitHub #181: the completion chain of the agent that turns a prompt change request (in plain words) into an anchored patch in the
    /// right layer; null: <see cref="DefaultMergeChain"/> (the top tier).
    /// </summary>
    public string? PromptChangeChain { get; set; }

    public string EffectivePromptChangeChain => string.IsNullOrWhiteSpace(PromptChangeChain) ? DefaultMergeChain : PromptChangeChain.Trim();

    /// <summary>
    /// GitHub #176 point 6: anchors the instance locks for every layer bundle: a layer's anchored prompt patch may append or prepend to
    /// them but not replace or remove them. Each entry is an anchor (<c>do-not-flag</c>, in every prompt) or <c>&lt;prompt&gt;#&lt;anchor&gt;</c>
    /// (<c>reviewer#severity-rubric</c>). The reviewer brief's <c>task</c> and <c>answer-format</c> are always locked.
    /// </summary>
    public List<string> LockAnchors { get; set; } = [];

    /// <summary>
    /// GitHub #179: the instance's guards for every layer below it (org, team, facets, the repo and a run's own overrides): checks no
    /// layer may disable, replace or weaken, workflow nodes no overlay may remove, skip or change, and a minimum reviewer model tier.
    /// Prompt anchors are <see cref="LockAnchors"/>; policy guards are <c>Review:Policy:Guards</c>. Any layer's <c>layer.yaml</c>
    /// <c>guards:</c> adds the same guards for the layers below it. Empty: no guard (today's behaviour).
    /// </summary>
    public ReviewLayerGuardSettings Guards { get; set; } = new();

    /// <summary>GitHub #160 follow-up: stored org and team policy layers are layers of their own in the database (today's behaviour).</summary>
    public const string PolicyEditsDatabase = "database";

    /// <summary>
    /// GitHub #160 follow-up: the org and team bundles' <c>policy.yaml</c> are the org and team policy layers. A stored org or team layer
    /// whose bundle is configured is the policy editor's copy (runs do not read it), and a write opens a pull request on the bundle.
    /// </summary>
    public const string PolicyEditsPullRequest = "pull-request";

    /// <summary>
    /// GitHub #160 follow-up: where the org and team policy layers live. <see cref="PolicyEditsDatabase"/> (the default): in the database
    /// (<c>/api/review-policy/layers</c>), each a layer before its bundle's <c>policy.yaml</c>. <see cref="PolicyEditsPullRequest"/>: in the
    /// bundle repo, reviewed and owned there and read at the bundle's pinned commit; <c>PUT /api/review-policy/layers/{org|team}/{key}</c>
    /// for a scope whose bundle is configured (<see cref="Org"/>, a <see cref="Teams"/> entry) opens a pull request writing the bundle's
    /// <c>policy.yaml</c> <c>policy:</c> section and keeps the revision (who, when, why, the pull request) as the editor's copy. A team
    /// with no bundle keeps its stored layer.
    /// </summary>
    public string PolicyEdits { get; set; } = PolicyEditsDatabase;

    public bool PolicyEditsOpenPullRequests => string.Equals(PolicyEdits?.Trim(), PolicyEditsPullRequest, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #160 follow-up: the bundle that owns the stored <paramref name="scope"/> layer <paramref name="key"/> with
    /// <see cref="PolicyEditsPullRequest"/>: the org bundle for <c>org</c>, the team's bundle for <c>team</c>; null in database mode or
    /// when that scope has no bundle (the stored layer is then a layer of its own, as before).
    /// </summary>
    public ReviewBundleSourceSettings? PolicyBundle(string scope, string key)
    {
        if (!PolicyEditsOpenPullRequests)
            return null;
        if (scope == "org")
            return Org;
        if (scope != "team" || string.IsNullOrWhiteSpace(key))
            return null;
        var slug = key.Contains('/') ? key[(key.IndexOf('/') + 1)..] : key;
        return Teams.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase)).Value
            ?? Teams.FirstOrDefault(t => string.Equals(t.Key, slug, StringComparison.OrdinalIgnoreCase)).Value
            ?? Teams.FirstOrDefault(t => string.Equals(t.Key, DefaultTeam, StringComparison.OrdinalIgnoreCase)).Value;
    }

    /// <summary>
    /// GitHub #204 (owner steer 2026-12-08): a team's bundle entry and its key: the entry named by the team (<c>org/team</c>), by its slug, or
    /// <see cref="DefaultTeam"/>; null when none.
    /// </summary>
    public (string Key, ReviewBundleSourceSettings Source)? TeamEntry(string? team)
    {
        if (string.IsNullOrWhiteSpace(team))
            return null;
        var slug = team.Contains('/') ? team[(team.IndexOf('/') + 1)..] : team;
        foreach (var name in new[] { team, slug, DefaultTeam })
        {
            var entry = Teams.FirstOrDefault(t => string.Equals(t.Key, name, StringComparison.OrdinalIgnoreCase));
            if (entry.Value is not null)
                return (entry.Key, entry.Value);
        }

        return null;
    }

    public bool IsConfigured => Org is not null || Teams.Count > 0 || Facets is not null || RepoBundle;

    public string EffectiveMergeChain => string.IsNullOrWhiteSpace(MergeChain) ? DefaultMergeChain : MergeChain.Trim();

    /// <summary>Why the layer sources cannot work, each naming its key; empty when they can. Refused at startup.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (Org is { } org)
            Check($"{SectionName}:Org", org, null);
        foreach (var (team, source) in Teams)
            Check($"{SectionName}:Teams:{team}", source, string.Equals(team, DefaultTeam, StringComparison.OrdinalIgnoreCase) ? "{team}" : null);
        if (Facets is { } facets)
            Check($"{SectionName}:Facets", facets, "{facet}");
        if (MergeMinConfidence is < 0 or > 1)
            problems.Add($"{SectionName}:MergeMinConfidence is {MergeMinConfidence}; use a value from 0 to 1.");
        if (MergeMaxDiffLines < 0)
            problems.Add($"{SectionName}:MergeMaxDiffLines is {MergeMaxDiffLines}; use 0 (no limit) or more.");
        if (PolicyCacheSeconds < 0)
            problems.Add($"{SectionName}:PolicyCacheSeconds is {PolicyCacheSeconds}; use 0 (read every time) or more.");
        if (!string.Equals(MergeDelivery?.Trim(), DeliverDraft, StringComparison.OrdinalIgnoreCase) && !DeliversPullRequests)
            problems.Add($"{SectionName}:MergeDelivery is '{MergeDelivery}'; use {DeliverDraft} or {DeliverPullRequest}.");
        if (!IsFacetName(EffectiveEvidenceSuite) || !char.IsAsciiLetterOrDigit(EffectiveEvidenceSuite[0]))
            problems.Add($"{SectionName}:EvidenceSuite ('{EvidenceSuite}') is not a suite folder name (letters, digits, '-', '_' or '.').");
        if (!string.Equals(PolicyEdits?.Trim(), PolicyEditsDatabase, StringComparison.OrdinalIgnoreCase) && !PolicyEditsOpenPullRequests)
            problems.Add($"{SectionName}:PolicyEdits is '{PolicyEdits}'; use {PolicyEditsDatabase} or {PolicyEditsPullRequest}.");
        for (var i = 0; i < FacetOrder.Count; i++)
        {
            if (!IsFacetName(FacetOrder[i]))
                problems.Add($"{SectionName}:FacetOrder:{i} ('{FacetOrder[i]}') is not a facet name (letters, digits, '-', '_' or '.').");
        }

        for (var i = 0; i < LockAnchors.Count; i++)
        {
            if (!IsLockAnchor(LockAnchors[i]))
                problems.Add($"{SectionName}:LockAnchors:{i}: '{LockAnchors[i]}' is not an anchor ('anchor' or '<prompt>#anchor', the prompt "
                    + "reviewer-brief, reviewer, check:<id>, template:<name>, pr-deck/style or pr-deck/slide-<kind>).");
        }

        problems.AddRange((Guards ?? new()).Problems($"{SectionName}:Guards"));

        for (var i = 0; i < RepoTeams.Count; i++)
        {
            var entry = RepoTeams[i];
            var key = $"{SectionName}:RepoTeams:{i}";
            if (entry.Repos.All(string.IsNullOrWhiteSpace))
                problems.Add($"{key} needs at least one entry in Repos (owner/name, owner/* or *).");
            if (string.IsNullOrWhiteSpace(entry.Team) && entry.Paths.Count == 0)
                problems.Add($"{key} needs a Team or Paths.");
            if (entry.Team is { Length: > 0 } team && !IsTeam(team))
                problems.Add($"{key}:Team '{team}' is not org/team.");
            foreach (var (glob, pathTeam) in entry.Paths)
            {
                if (string.IsNullOrWhiteSpace(glob) || glob.Contains('\\') || glob.TrimStart().StartsWith('/'))
                    problems.Add($"{key}:Paths '{glob}' is not a repo-relative glob with '/' separators.");
                if (!IsTeam(pathTeam))
                    problems.Add($"{key}:Paths:{glob} team '{pathTeam}' is not org/team.");
            }
        }

        return problems;

        void Check(string key, ReviewBundleSourceSettings source, string? template)
        {
            if (string.IsNullOrWhiteSpace(source.Repo))
                problems.Add($"{key} needs a Repo (owner/name).");
            if (string.IsNullOrWhiteSpace(source.Sha) && string.IsNullOrWhiteSpace(source.Ref))
                problems.Add($"{key} needs a Sha (a pin) or a Ref (floating).");
            if (template is not null && (source.Path ?? "").IndexOf(template, StringComparison.Ordinal) < 0)
                problems.Add($"{key}:Path '{source.Path}' needs '{template}' to name each bundle's folder.");
            if (source.MergeMinConfidence is < 0 or > 1)
                problems.Add($"{key}:MergeMinConfidence is {source.MergeMinConfidence}; use a value from 0 to 1.");
            if (source.MergeMaxDiffLines < 0)
                problems.Add($"{key}:MergeMaxDiffLines is {source.MergeMaxDiffLines}; use 0 (no limit) or more.");
        }
    }

    /// <summary>
    /// GitHub #176: a <see cref="LockAnchors"/> entry: an anchor id (letters, digits, <c>-</c>, <c>_</c>, <c>.</c>; starting with a letter
    /// or digit), optionally after <c>&lt;prompt&gt;#</c> where the prompt is <c>reviewer-brief</c>, <c>reviewer</c>,
    /// <c>reviewer-instructions</c>, <c>check:&lt;id&gt;</c>, <c>template:&lt;name&gt;</c>, <c>pr-deck/style</c> or <c>pr-deck/slide-&lt;kind&gt;</c>.
    /// </summary>
    public static bool IsLockAnchor(string? entry)
    {
        var text = (entry ?? "").Trim();
        var hash = text.LastIndexOf('#');
        var anchor = text[(hash + 1)..];
        if (anchor is not { Length: > 0 and <= 64 } || !char.IsAsciiLetterOrDigit(anchor[0]) || !anchor.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            return false;
        if (hash < 0)
            return true;
        var prompt = text[..hash].Trim();
        return prompt is "reviewer-brief" or "reviewer" or "reviewer-instructions" or "pr-deck/style"
            || prompt.StartsWith("pr-deck/slide-", StringComparison.Ordinal) && prompt["pr-deck/slide-".Length..] is "reviewer" or "release" or "summary" or "linked" or "release-range"
            || ((prompt.StartsWith("check:", StringComparison.OrdinalIgnoreCase) || prompt.StartsWith("template:", StringComparison.OrdinalIgnoreCase))
                && prompt[(prompt.IndexOf(':') + 1)..].Trim() is { Length: > 0 and <= 128 } name
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));
    }

    /// <summary>GitHub #175: a facet's name: 1 to 64 letters, digits, <c>-</c>, <c>_</c> or <c>.</c> (a folder name under the facets source).</summary>
    public static bool IsFacetName(string? name) =>
        name is { Length: > 0 and <= 64 } && name.Trim() == name && name != "." && name != ".."
        && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.');

    /// <summary>An <c>org/team</c> slug (an optional leading <c>@</c>), as team policy layers and trigger rules name teams.</summary>
    public static bool IsTeam(string? team) =>
        team?.Trim().TrimStart('@').Split('/') is [{ Length: > 0 } org, { Length: > 0 } slug]
        && (org + slug).All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
}

/// <summary>
/// GitHub #175: one entry of the explicit repo-to-team map (<c>Review:Layers:RepoTeams</c>): the repos it covers (<c>owner/name</c>,
/// <c>owner/*</c> or <c>*</c>, case-insensitive, as <c>Review:RepoReviewerInstructions</c> entries list them, so an entry moves over
/// as it is), the team for the whole repo, and per-path teams for a monorepo (glob to <c>org/team</c>; the most specific
/// matching glob, the longest, owns a path; a path no glob matches belongs to <see cref="Team"/>).
/// </summary>
public sealed class ReviewLayerRepoTeamSettings
{
    public List<string> Repos { get; set; } = [];

    public string? Team { get; set; }

    public Dictionary<string, string> Paths { get; set; } = new(StringComparer.Ordinal);

    /// <summary>How specifically the entry matches <paramref name="repo"/>: -1 not at all, 0 <c>*</c>, 1 <c>owner/*</c>, 2 the repo itself.</summary>
    public int Specificity(string repo) => ReviewRepoInstructionsSettings.MatchSpecificity(Repos, repo);
}

/// <summary>
/// GitHub #179: guards one layer sets for the layers below it (<c>Review:Layers:Guards</c> for the instance; a bundle's
/// <c>layer.yaml</c> <c>guards:</c> has the same keys plus <c>lockAnchors</c> and <c>policy</c>).
/// </summary>
public sealed class ReviewLayerGuardSettings
{
    /// <summary>Check id globs (<c>SEC-*</c>) a lower layer may not disable, replace, lower in severity or status, retrigger, or patch by replacing a section.</summary>
    public List<string> LockChecks { get; set; } = [];

    /// <summary>Check id globs whose <c>requiresHuman</c> a lower layer may raise to true but not lower (a locked check is raise-only too).</summary>
    public List<string> RequiresHumanRaiseOnly { get; set; } = [];

    /// <summary>Workflow node ids (the verify node, the human gate, the merge gate) a lower layer's overlay may not remove, skip, replace or change.</summary>
    public List<string> LockNodes { get; set; } = [];

    /// <summary>The lowest reviewer model tier per check category, check id glob or check folder glob; a lower route is raised to it.</summary>
    public ReviewMinModelTierSettings MinModelTier { get; set; } = new();

    public bool IsEmpty => LockChecks.Count == 0 && RequiresHumanRaiseOnly.Count == 0 && LockNodes.Count == 0 && MinModelTier.IsEmpty;

    /// <summary>Why the guards cannot work, each naming its key; empty when they can.</summary>
    public IReadOnlyList<string> Problems(string root)
    {
        var problems = new List<string>();
        foreach (var (name, list) in new[] { ("LockChecks", LockChecks), ("RequiresHumanRaiseOnly", RequiresHumanRaiseOnly), ("LockNodes", LockNodes) })
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(list[i]) || list[i].Length > 200)
                    problems.Add($"{root}:{name}:{i} is blank or over 200 characters.");
            }
        }

        foreach (var (scope, map) in MinModelTier.Scopes)
        {
            foreach (var (key, tier) in map)
            {
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(tier))
                    problems.Add($"{root}:MinModelTier:{scope}:{key} needs a key and a tier name.");
            }
        }

        return problems;
    }
}

/// <summary>GitHub #179: the minimum reviewer model tier by check category, check id glob, or check folder glob (as <c>Review:Reviewers:Paths</c>).</summary>
public sealed class ReviewMinModelTierSettings
{
    public Dictionary<string, string> Categories { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Checks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Paths { get; set; } = new(StringComparer.Ordinal);

    public bool IsEmpty => Categories.Count == 0 && Checks.Count == 0 && Paths.Count == 0;

    public IEnumerable<(string Scope, Dictionary<string, string> Map)> Scopes => [("categories", Categories), ("checks", Checks), ("paths", Paths)];
}

/// <summary>GitHub #174: where one bundle lives: a repo and folder on a code host, at a pinned commit or a floating ref.</summary>
public sealed class ReviewBundleSourceSettings
{
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;

    public string Repo { get; set; } = "";

    /// <summary>The bundle's folder in the repo (empty or <c>.</c>: the repo root); may hold <c>{team}</c>, <c>{org}</c> or <c>{facet}</c>.</summary>
    public string? Path { get; set; }

    /// <summary>The pinned commit: a run reads exactly this commit.</summary>
    public string? Sha { get; set; }

    /// <summary>A branch or tag, used without <see cref="Sha"/>: resolved to a commit at intake and stamped on the run.</summary>
    public string? Ref { get; set; }

    /// <summary>GitHub #68: the completion chain of this layer's agent re-merge, over <c>Review:Layers:MergeChain</c>; null: that one.</summary>
    public string? MergeChain { get; set; }

    /// <summary>GitHub #68 (owner steer 2026-12-08): this layer's re-merge confidence bar (0 to 1), over <c>Review:Layers:MergeMinConfidence</c>; null: that one.</summary>
    public double? MergeMinConfidence { get; set; }

    /// <summary>GitHub #68 (owner steer 2026-12-08): this layer's re-merge changed-line limit (0: no limit), over <c>Review:Layers:MergeMaxDiffLines</c>; null: that one.</summary>
    public int? MergeMaxDiffLines { get; set; }

    /// <summary>
    /// GitHub #204 (owner steer 2026-12-08): the learn A/B gate (<c>Review:Learn:Eval:Enabled</c>) for proposals written on this layer; null:
    /// the wider layer's or the instance's value.
    /// </summary>
    public bool? LearnEval { get; set; }

    /// <summary>GitHub #204 (owner steer 2026-12-08): <c>Review:Learn:Eval:AutoMerge</c> for proposals written on this layer; null: the wider value.</summary>
    public bool? LearnAutoMerge { get; set; }

    /// <summary>GitHub #204 (owner steer 2026-12-08): <c>Review:Learn:Eval:BeforePullRequest</c> for proposals written on this layer; null: the wider value.</summary>
    public bool? LearnBeforePullRequest { get; set; }

    /// <summary>GitHub #204 (owner steer 2026-12-08): <c>Review:Learn:OpenPullRequests</c> for proposals written on this layer; null: the wider value.</summary>
    public bool? LearnOpenPullRequests { get; set; }

    public ReviewBundleSourceSettings Clone() => new()
    {
        Host = Host, Repo = Repo, Path = Path, Sha = Sha, Ref = Ref, MergeChain = MergeChain, MergeMinConfidence = MergeMinConfidence,
        MergeMaxDiffLines = MergeMaxDiffLines, LearnEval = LearnEval, LearnAutoMerge = LearnAutoMerge, LearnBeforePullRequest = LearnBeforePullRequest,
        LearnOpenPullRequests = LearnOpenPullRequests,
    };
}
