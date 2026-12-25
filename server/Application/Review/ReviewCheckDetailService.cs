using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #202: one section of a check file (<c># @model: Prompt</c>, <c># @model: Do not flag</c>, <c># @humans: Why</c>).</summary>
public sealed record ReviewCheckDetailSection(string Audience, string Name, string Body);

/// <summary>GitHub #202: a finding a check raised (on the run in context, or among its recent runs).</summary>
public sealed record ReviewCheckDetailFinding(Guid RunId, string Key, string Title, string Severity, string Status);

/// <summary>
/// GitHub #202: a recent run where the check was a candidate (<see cref="Selected"/> or not) or raised findings: the run, whether the
/// check was selected and why (<see cref="Reason"/>, the select step's reason), and how many findings it raised there.
/// </summary>
public sealed record ReviewCheckRecentRun(Guid RunId, string Repo, int? PrNumber, string Title, string Status, DateTime? At, bool? Selected,
    string? Reason, int Findings, int Dismissed, bool? ShadowSelected = null, string? Url = null);

/// <summary>
/// GitHub #202: a check's rates over the recent window (<see cref="WindowDays"/>) in the runs the viewer may read: the runs it was
/// selected in and those where it raised findings, <see cref="FindingRate"/> (runs with findings over runs selected; null when it
/// was never selected), its findings and how many were dismissed or disputed, <see cref="DismissalRate"/> (dismissed over
/// findings; null without findings). GitHub #210: the shadow fields are null when the loaded rows have no shadow record.
/// </summary>
public sealed record ReviewCheckStats(int WindowDays, int RunsSelected, int RunsWithFindings, double? FindingRate, int Findings, int Dismissed,
    int Disputed, double? DismissalRate, int? ShadowRuns = null, int? ShadowCandidateRuns = null, double? CandidateRate = null,
    int? ShadowSelectedRuns = null, double? ShadowSelectedRate = null, int? ShadowPass = null, int? ShadowFinding = null,
    int? ShadowUnverified = null, int? ShadowNotApplicable = null)
{
    /// <summary>GitHub #335: people's reactions on the check's findings in the window that say useful, and noise.</summary>
    public int ReactionsPositive { get; init; }

    public int ReactionsNegative { get; init; }

    /// <summary>GitHub #335: positive reactions over positive and negative; null without any.</summary>
    public double? ReactionPrecision { get; init; }

    /// <summary>
    /// GitHub #366: the eval case runs and dry runs in the window where the check was a candidate or raised findings. Every other figure
    /// and the recent runs count live runs only, so an A/B eval that forces the check on does not read as production selections.
    /// </summary>
    public int EvalRuns { get; init; }
}

/// <summary>
/// GitHub #202: the check on one run: whether the select step picked it (<see cref="Selected"/>, null when it was not a candidate),
/// why (<see cref="Trigger"/> the trigger that matched, <see cref="Probability"/> the selector's answer, <see cref="Reason"/> the whole
/// reason) and its result: <see cref="Result"/> is the reviewers' status (<c>pass</c>, <c>finding</c>, <c>n/a</c>, <c>unverified</c>),
/// <c>not selected</c>, or null when no reviewer reported it yet.
/// </summary>
public sealed record ReviewCheckRunContext(Guid RunId, int? Iteration, bool? Selected, string? Trigger, double? Probability, string? Reason,
    string? Result, string? ResultDetail, IReadOnlyList<ReviewCheckDetailFinding> Findings);

/// <summary>
/// GitHub #202: <c>GET /api/review-checks/{id}</c>: a check's definition (title, category, severity, requiresHuman, triggers, model), its
/// source (the layer whose definition is read, its kind, the file and its link, the layer's commit and the content hash), its full text
/// section by section, its recent runs and rates, and with a run its context there. <see cref="From"/> says where it was resolved:
/// <c>run</c> (the run's stamped configuration) or <c>instance</c> (the instance catalogue: built-in, instance and pinned sources).
/// </summary>
public sealed class ReviewCheckDetailDto
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Category { get; init; }
    public required string Severity { get; init; }
    public required string Status { get; init; }
    public bool RequiresHuman { get; init; }
    public IReadOnlyList<string> Flags { get; init; } = [];
    public required ReviewCheckTriggers Triggers { get; init; }
    public IReadOnlyList<string> RelatedFiles { get; init; } = [];

    /// <summary>The model the check runs on (<c>tier deep</c>, <c>chain x</c>) and the rule that chose it; the severity rule when none.</summary>
    public string? Model { get; init; }

    public ReviewEffectiveModelRow? Route { get; init; }

    /// <summary>One line on what the check is for: its <c>@humans</c> text, else its selector, else its title.</summary>
    public required string Purpose { get; init; }

    /// <summary>The layer whose definition is read (<c>seed</c>, <c>instance</c>, <c>team acme/payments@sha12</c>, <c>repo@sha12</c>).</summary>
    public required string Layer { get; init; }

    /// <summary><c>system</c>, <c>instance</c>, <c>org</c>, <c>team</c>, <c>facet</c>, <c>repo</c> or <c>run</c>.</summary>
    public required string LayerKind { get; init; }

    public required string Action { get; init; }
    public required string Source { get; init; }
    public string? File { get; init; }
    public string? Link { get; init; }
    public string? Commit { get; init; }
    public string? CommitLink { get; init; }
    public string PromptHash { get; init; } = "";
    public string? DerivedFrom { get; init; }
    public string? Replaced { get; init; }
    public IReadOnlyList<string> PatchedBy { get; init; } = [];
    public IReadOnlyList<ReviewEffectiveField> Fields { get; init; } = [];
    public string? Lock { get; init; }
    public string? Guard { get; init; }

    /// <summary>The layers the run read, for the layer badges (empty for the instance view).</summary>
    public IReadOnlyList<ReviewEffectiveLayer> Layers { get; init; } = [];

    public IReadOnlyList<ReviewCheckDetailSection> Sections { get; init; } = [];
    public string Text { get; init; } = "";

    /// <summary><c>run</c> or <c>instance</c>.</summary>
    public required string From { get; init; }

    /// <summary>The run whose configuration the check was read from (the requested run, or the newest live run that used it).</summary>
    public Guid? ConfigRunId { get; init; }

    /// <summary>
    /// GitHub #366: <c>live</c>, <c>eval</c> or <c>dry-run</c>, the kind of <see cref="ConfigRunId"/>; null for the instance catalogue.
    /// A check only a layer bundle or a repo defines is read from the newest live run that used it, and from an eval or dry run only
    /// when no live run in the window did, since an eval variant or a dry run's enableChecks may have changed its status.
    /// </summary>
    public string? ConfigRunKind { get; init; }

    public ReviewCheckRunContext? Run { get; init; }
    public IReadOnlyList<ReviewCheckRecentRun> RecentRuns { get; init; } = [];
    public required ReviewCheckStats Stats { get; init; }
    public IReadOnlyList<string> Problems { get; init; } = [];
}

/// <summary>
/// GitHub #202: a check's detail page and hover card. With a run, the check as that run's stamped configuration resolved it (the run's
/// read rules apply: a run the viewer cannot read is not found). Without one, the instance catalogue's check (built-in, instance and
/// pinned sources, which every review reader may see); a check only a layer bundle or a repo defines is read from the newest run in the
/// viewer's scope that used it, so a repo-layer check is visible only to viewers who can read that repo. Recent runs and rates count
/// only runs in the viewer's scope. GitHub #366: and only live runs; eval case runs and dry runs are counted apart
/// (<see cref="ReviewCheckStats.EvalRuns"/>) and give the definition only when no live run used the check.
/// </summary>
public sealed class ReviewCheckDetailService(
    ReviewEffectiveConfigService config,
    ReviewCheckCatalogue catalogue,
    IReviewStore runs,
    IReviewCheckStore store,
    ReviewReadScope reads,
    ReviewViewer viewer,
    IOptions<ReviewReviewerSettings> reviewers,
    TimeProvider time)
{
    /// <summary>The window of the recent runs and rates.</summary>
    public const int WindowDays = 90;

    /// <summary>The most recent runs listed.</summary>
    public const int MaxRecentRuns = 20;

    private const int MaxRows = 500;

    public async Task<ReviewCheckDetailDto> GetAsync(string id, Guid? runId, CancellationToken ct)
    {
        id = (id ?? "").Trim();
        if (id.Length == 0 || id.Length > 200)
            throw reads.NotFound("Review check", id);
        var scope = reads.ScopeFor(viewer);
        var since = time.GetUtcNow().UtcDateTime.AddDays(-WindowDays);
        // GitHub #366: live runs and eval or dry runs are read apart; only live runs make the recent runs and rates.
        var live = await ReadAsync(scope, id, since, ReviewCheckRunKinds.Live, ct);
        var evalOrDry = await ReadAsync(scope, id, since, ReviewCheckRunKinds.EvalOrDry, ct);

        ReviewCheckDetailDto? detail = null;
        if (runId is { } requested)
            detail = await FromRunAsync(id, requested, ct) ?? throw reads.NotFound("Review check", id);
        else if (catalogue.LoadLocal().Checks.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)) is { } local)
            detail = ReviewCheckDetails.Instance(local, ReviewModelRouting.Resolve(local, reviewers.Value));
        else
        {
            // A check only a layer bundle or a repo defines: as the newest live run in the viewer's scope that used it resolved it, and
            // as the newest eval or dry run only when no live run did (an eval variant may force a status the instance does not use).
            detail = await NewestDefinitionAsync(id, live, ct) ?? await NewestDefinitionAsync(id, evalOrDry, ct)
                ?? throw reads.NotFound("Review check", id);
        }

        var runIds = ReviewCheckDetails.RunsNewestFirst(detail.Id, live.Outputs, live.Findings).Take(MaxRecentRuns).ToList();
        if (detail.ConfigRunId is { } configRun && !runIds.Contains(configRun))
            runIds.Add(configRun);
        var listed = runIds.Count == 0 ? [] : await runs.RunsAsync(scope, runIds, ct);
        var (recent, stats) = ReviewCheckDetails.History(detail.Id, live.Outputs, live.Findings, listed, WindowDays);
        stats = stats with { EvalRuns = ReviewCheckDetails.RunsNewestFirst(detail.Id, evalOrDry.Outputs, evalOrDry.Findings).Count() };
        var configKind = detail.ConfigRunId is { } config ? listed.FirstOrDefault(r => r.Id == config) is { } configured
            ? ReviewCheckDetails.RunKind(configured) : null : null;
        ReviewCheckRunContext? context = null;
        if (runId is { } contextRun && await runs.FindRunAsync(scope, contextRun, ReviewRunGraph.Walk, tracked: false, ct) is { } run)
        {
            context = ReviewCheckDetails.RunContext(detail.Id, run, await runs.FindingsAsync(scope, run.Id, null, ct));
            configKind = ReviewCheckDetails.RunKind(run);
        }
        return new ReviewCheckDetailDto
        {
            Id = detail.Id, Title = detail.Title, Category = detail.Category, Severity = detail.Severity, Status = detail.Status,
            RequiresHuman = detail.RequiresHuman, Flags = detail.Flags, Triggers = detail.Triggers, RelatedFiles = detail.RelatedFiles,
            Model = detail.Model, Route = detail.Route, Purpose = detail.Purpose, Layer = detail.Layer, LayerKind = detail.LayerKind,
            Action = detail.Action, Source = detail.Source, File = detail.File, Link = detail.Link, Commit = detail.Commit,
            CommitLink = detail.CommitLink, PromptHash = detail.PromptHash, DerivedFrom = detail.DerivedFrom, Replaced = detail.Replaced,
            PatchedBy = detail.PatchedBy, Fields = detail.Fields, Lock = detail.Lock, Guard = detail.Guard, Layers = detail.Layers,
            Sections = detail.Sections, Text = detail.Text, From = detail.From, ConfigRunId = detail.ConfigRunId, ConfigRunKind = configKind,
            Problems = detail.Problems,
            Run = context, RecentRuns = recent, Stats = stats,
        };
    }

    /// <summary>The check's select outputs (and, for live runs, its collate shadow rows) and findings in the window, from runs of <paramref name="kinds"/>.</summary>
    private async Task<RunRows> ReadAsync(ReviewRunScope scope, string id, DateTime since, ReviewCheckRunKinds kinds, CancellationToken ct)
    {
        var selectOutputs = await store.OutputsContainingAsync(scope, ReviewCheckDetails.CandidateSelection(id), since, MaxRows, kinds, ct);
        // The select query is capped at 500. A collate row for the same check can sit outside that list, so it is a second read at the same bound.
        // Eval and dry runs are only counted, and a shadow check is a select candidate too, so they need no collate read.
        var shadowOutputs = kinds == ReviewCheckRunKinds.Live
            ? await store.OutputsContainingAsync(scope, ReviewCheckDetails.ShadowCheckSelection(id), since, MaxRows, kinds, ct)
            : [];
        var findings = await store.FindingsAsync(scope, id, since, MaxRows, kinds, ct);
        return new(selectOutputs.Concat(shadowOutputs).ToList(), findings);
    }

    /// <summary>The check as the newest of the three newest runs in <paramref name="rows"/> whose configuration holds it resolved it.</summary>
    private async Task<ReviewCheckDetailDto?> NewestDefinitionAsync(string id, RunRows rows, CancellationToken ct)
    {
        foreach (var candidate in ReviewCheckDetails.RunsNewestFirst(id, rows.Outputs, rows.Findings).Take(3))
        {
            if (await FromRunAsync(id, candidate, ct) is { } detail)
                return detail;
        }

        return null;
    }

    private sealed record RunRows(List<ReviewCheckOutputRow> Outputs, List<ReviewCheckFindingRow> Findings);

    /// <summary>The check as <paramref name="runId"/>'s stamped configuration resolved it; null when the run's checks do not hold it.</summary>
    private async Task<ReviewCheckDetailDto?> FromRunAsync(string id, Guid runId, CancellationToken ct)
    {
        var view = await config.GetRunAsync(runId, ct);
        var check = view.PromptInputs?.Checks.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        var row = view.Checks.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        return check is null || row is null ? null : ReviewCheckDetails.FromRun(check, row, view);
    }
}

/// <summary>GitHub #202: the pure parts of a check's detail: its definition and source, its recent runs and rates, and a run's context.</summary>
public static class ReviewCheckDetails
{
    private static readonly string[] StatusOrder = ["finding", "unverified", "pass", "n/a"];

    /// <summary>
    /// The JSON document a select step's stored output contains when the check is one of its candidates
    /// (<c>{"candidates":[{"id":"DATA_CHECK"}]}</c>, named as the walk stores it), for a jsonb containment match (GitHub #213).
    /// </summary>
    public static string CandidateSelection(string id) =>
        JsonSerializer.Serialize(new { candidates = new[] { new { id } } }, ReviewWalk.Json);

    /// <summary>
    /// The JSON document a collate step's stored output contains when a shadow check has a row
    /// (<c>{"shadowChecks":[{"check":"DATA_CHECK"}]}</c>), for a jsonb containment match (GitHub #210).
    /// </summary>
    public static string ShadowCheckSelection(string id) =>
        JsonSerializer.Serialize(new { shadowChecks = new[] { new { check = id } } }, ReviewWalk.Json);

    /// <summary>The check from the instance catalogue (built-in, instance, pinned sources), with the route the instance gives it.</summary>
    public static ReviewCheckDetailDto Instance(ReviewCheck check, ReviewModelRoute? route)
    {
        var row = ReviewEffectiveConfig.Checks([check], _ => [], [], c => c.Layer, c => (c.Source, null), [])[0];
        var system = ReviewEffectiveConfig.KindOf(row.Layer) == ReviewEffectiveConfig.SystemLayer;
        return Describe(check, row, route?.Describe() ?? "tier by severity (no check, folder or category route)", null,
            system ? AntiphonVersion.Sha : null, null, [], "instance", null);
    }

    /// <summary>The check as a run's configuration view resolved it, with its layer's commit and its model routing row.</summary>
    internal static ReviewCheckDetailDto FromRun(ReviewCheck check, ReviewEffectiveCheck row, ReviewEffectiveConfigDto view)
    {
        var layer = view.Layers.FirstOrDefault(l => l.Label == row.Layer);
        var route = view.Models.Checks.FirstOrDefault(m => string.Equals(m.CheckId, row.Id, StringComparison.OrdinalIgnoreCase));
        var model = route is null ? null : $"{route.Kind} {route.Name} from {route.Rule}" + (route.RuleKey is { } key ? $" {key}" : "")
            + (route.Fallback is { } fallback ? $", fallback tier {fallback}" : "");
        var system = ReviewEffectiveConfig.KindOf(row.Layer) == ReviewEffectiveConfig.SystemLayer;
        return Describe(check, row, model, route, layer?.Sha ?? (system ? AntiphonVersion.Sha : null), layer?.Link, view.Layers, "run", view.RunId);
    }

    private static ReviewCheckDetailDto Describe(ReviewCheck check, ReviewEffectiveCheck row, string? model, ReviewEffectiveModelRow? route,
        string? commit, string? commitLink, IReadOnlyList<ReviewEffectiveLayer> layers, string from, Guid? configRun) => new()
    {
        Id = check.Id,
        Title = check.Title,
        Category = check.Category,
        Severity = row.Severity,
        Status = row.Status,
        RequiresHuman = row.RequiresHuman,
        Flags = check.Flags,
        Triggers = check.Triggers,
        RelatedFiles = check.RelatedFiles,
        Model = model,
        Route = route,
        Purpose = Purpose(check),
        Layer = row.Layer,
        LayerKind = ReviewEffectiveConfig.KindOf(row.Layer),
        Action = row.Action,
        Source = row.Source,
        File = row.File,
        Link = row.Link,
        Commit = commit,
        CommitLink = commitLink,
        PromptHash = check.PromptHash,
        DerivedFrom = check.DerivedFrom,
        Replaced = row.Replaced,
        PatchedBy = row.PatchedBy,
        Fields = row.Fields,
        Lock = row.Lock,
        Guard = row.Guard,
        Layers = layers,
        Sections = check.Sections.Select(s => new ReviewCheckDetailSection(s.Audience, s.Name, s.Body)).ToList(),
        Text = check.Text ?? string.Join("\n\n", check.Sections.Select(s => $"# @{s.Audience}: {s.Name}\n{s.Body}")),
        From = from,
        ConfigRunId = configRun,
        Stats = new ReviewCheckStats(0, 0, 0, null, 0, 0, 0, null),
    };

    /// <summary>One line on what the check is for: the first line of its <c>@humans</c> text, else of its selector, else its title.</summary>
    public static string Purpose(ReviewCheck check)
    {
        foreach (var text in new[] { check.HumansWhy, check.Section(ReviewCheck.ModelAudience, "Selector")?.Body, check.Title })
        {
            var line = (text ?? "").Split('\n').Select(l => l.Trim().TrimStart('#', '-', '*', ' ')).FirstOrDefault(l => l.Length > 0);
            if (line is not null)
                return line.Length <= 200 ? line : line[..199] + "…";
        }

        return check.Id;
    }

    /// <summary>GitHub #366: <c>eval</c> (an eval case run), <c>dry-run</c> or <c>live</c>, as the run list names a run's kind.</summary>
    public static string RunKind(ReviewRun run) => run.EvalId is not null ? "eval" : run.DryRun ? "dry-run" : "live";

    /// <summary>The runs a check was a candidate in or raised findings in, newest first.</summary>
    public static IEnumerable<Guid> RunsNewestFirst(string id, IReadOnlyList<ReviewCheckOutputRow> outputs, IReadOnlyList<ReviewCheckFindingRow> findings) =>
        Selections(id, outputs).Select(s => (s.Row.RunId, At: s.Row.At ?? DateTime.MinValue))
            .Concat(findings.Select(f => (f.RunId, At: f.CreatedAt)))
            .GroupBy(r => r.RunId).OrderByDescending(g => g.Max(r => r.At)).Select(g => g.Key);

    /// <summary>The recent runs (newest first, those in <paramref name="runs"/>) and the check's rates over the window.</summary>
    public static (IReadOnlyList<ReviewCheckRecentRun> Recent, ReviewCheckStats Stats) History(string id, IReadOnlyList<ReviewCheckOutputRow> outputs,
        IReadOnlyList<ReviewCheckFindingRow> findings, IReadOnlyList<ReviewRun> runs, int windowDays)
    {
        // The latest selection of the check in each run decides whether it was selected there.
        var latest = Selections(id, outputs).GroupBy(s => s.Row.RunId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.Row.Iteration).ThenByDescending(s => s.Row.Sequence).First());
        var selectedAnywhere = Selections(id, outputs).Where(s => s.Candidate.Selected).Select(s => s.Row.RunId).ToHashSet();
        var byRun = findings.GroupBy(f => f.RunId).ToDictionary(g => g.Key, g => g.ToList());
        var known = runs.ToDictionary(r => r.Id);
        // CheckSelection.Shadow deserializes false when the property was absent, so the stored property is the shadow record.
        var storedShadow = latest.ToDictionary(pair => pair.Key, pair => ReadStoredShadow(pair.Value.Row.OutputJson, id));
        var recent = RunsNewestFirst(id, outputs, findings).Where(known.ContainsKey).Select(runId =>
        {
            var run = known[runId];
            var picked = latest.TryGetValue(runId, out var selection);
            var raised = byRun.GetValueOrDefault(runId) ?? [];
            DateTime? at = picked ? selection.Row.At : null;
            if (raised.Count > 0 && (at is null || raised.Max(f => f.CreatedAt) > at))
                at = raised.Max(f => f.CreatedAt);
            bool? shadowSelected = null;
            if (storedShadow.TryGetValue(runId, out var stored) && stored is { Shadow: true } flag)
                shadowSelected = flag.ShadowSelected;
            return new ReviewCheckRecentRun(runId, run.Subject.Repo, run.Subject.PrNumber, run.Subject.Title, run.Status.ToString(), at ?? run.UpdatedAt,
                picked ? selectedAnywhere.Contains(runId) : null, picked ? selection.Candidate.Reason : null, raised.Count,
                raised.Count(f => f.Status == ReviewFindingStatus.Dismissed), shadowSelected, run.Subject.Url);
        }).ToList();

        var runsSelected = selectedAnywhere.Count;
        var runsWithFindings = byRun.Count;
        var dismissed = findings.Count(f => f.Status == ReviewFindingStatus.Dismissed);
        var disputed = findings.Count(f => f.Status == ReviewFindingStatus.Disputed);
        var shadowPopulation = storedShadow.Values.Count(s => s is not null);
        int? shadowRuns = shadowPopulation == 0 ? null : shadowPopulation;
        var shadowCandidates = 0;
        var shadowSelectedRuns = 0;
        if (shadowRuns is not null)
        {
            foreach (var (runId, selection) in latest)
            {
                if (storedShadow[runId] is not { } shadow || !IsShadowCandidate(shadow, selection.Candidate.Reason))
                    continue;
                shadowCandidates++;
                if (shadow.ShadowSelected)
                    shadowSelectedRuns++;
            }
        }

        var outcomes = CountedShadowStatuses(id, outputs, latest);
        var counted = shadowRuns is not null || outcomes.Count > 0;
        var stats = new ReviewCheckStats(windowDays, runsSelected, runsWithFindings,
            runsSelected == 0 ? null : Math.Min(1.0, (double)selectedAnywhere.Count(byRun.ContainsKey) / runsSelected),
            findings.Count, dismissed, disputed, findings.Count == 0 ? null : (double)dismissed / findings.Count,
            shadowRuns, shadowRuns is null ? null : shadowCandidates,
            shadowRuns is null ? null : (double)shadowCandidates / shadowPopulation,
            shadowRuns is null ? null : shadowSelectedRuns,
            shadowRuns is null || shadowCandidates == 0 ? null : (double)shadowSelectedRuns / shadowCandidates,
            counted ? outcomes.Values.Count(status => status == "pass") : null,
            counted ? outcomes.Values.Count(status => status == "finding") : null,
            counted ? outcomes.Values.Count(status => status == "unverified") : null,
            counted ? outcomes.Values.Count(status => status == "n/a") : null);
        var (positive, negative) = ReviewReactions.Count(findings.Select(f => f.ReactionsJson));
        stats = stats with { ReactionsPositive = positive, ReactionsNegative = negative, ReactionPrecision = ReviewReactions.Precision(positive, negative) };
        return (recent, stats);
    }

    /// <summary>The check on <paramref name="run"/>: why the select step picked it (or not) and what its reviewers reported.</summary>
    public static ReviewCheckRunContext RunContext(string id, ReviewRun run, IReadOnlyList<ReviewFinding> findings)
    {
        var rows = run.Nodes.Where(n => n.ItemKey == null && n.OutputJson is { } json && json.Contains("\"candidates\":", StringComparison.Ordinal))
            .Select(n => new ReviewCheckOutputRow(run.Id, n.Iteration, n.Sequence, n.StartedAt, n.OutputJson!)).ToList();
        var selections = Selections(id, rows).OrderByDescending(s => s.Row.Iteration).ThenByDescending(s => s.Row.Sequence).ToList();
        CheckSelection? candidate = selections.Count > 0 ? selections[0].Candidate : null;
        var iteration = selections.Count > 0 ? selections[0].Row.Iteration : run.Nodes.Select(n => (int?)n.Iteration).Max();

        // The reviewers' statuses for the check in that iteration; the more telling one wins when two reviewers reported it.
        string? status = null, detail = null;
        foreach (var child in run.Nodes.Where(n => n.ItemKey != null && n.Kind == ReviewNodeKind.Agent && n.Iteration == iteration
                     && n.Status == ReviewNodeStatus.Succeeded))
        {
            foreach (var row in Read<ReviewerOutput>(child.OutputJson)?.Checks ?? [])
            {
                if (!string.Equals(row.CheckId, id, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (status is null || Rank(row.Status) < Rank(status))
                    (status, detail) = (row.Status, row.Detail);
            }
        }

        var raised = findings.Where(f => string.Equals(f.CheckId, id, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.CreatedAt)
            .Select(f => new ReviewCheckDetailFinding(f.RunId, f.Key, f.Title, f.Severity.ToString(), f.Status.ToString())).ToList();
        if (status is null && raised.Count > 0)
            status = "finding";
        if (status is null && candidate is { Selected: false })
            status = "not selected";
        var reason = candidate?.Reason;
        var trigger = reason?.Split("; ")[0];
        return new ReviewCheckRunContext(run.Id, iteration, candidate?.Selected, trigger, candidate?.Probability, reason, status, detail, raised);

        static int Rank(string s) => Array.IndexOf(StatusOrder, s) is var i and >= 0 ? i : StatusOrder.Length;
    }

    /// <summary>The latest collate status for this check, counted only when that node's iteration is the run's latest select iteration.</summary>
    private static Dictionary<Guid, string?> CountedShadowStatuses(string id, IReadOnlyList<ReviewCheckOutputRow> outputs,
        IReadOnlyDictionary<Guid, (ReviewCheckOutputRow Row, CheckSelection Candidate)> latest)
    {
        var best = new Dictionary<Guid, (int Iteration, int Sequence, string? Status)>();
        foreach (var row in outputs)
        {
            // A missing result means this document is not a collate row for the check. A null status means the row matched and every status was unknown.
            if (ReadCollateStatus(row.OutputJson, id) is not { } read)
                continue;
            if (!best.TryGetValue(row.RunId, out var current)
                || row.Iteration > current.Iteration
                || (row.Iteration == current.Iteration && row.Sequence > current.Sequence))
                best[row.RunId] = (row.Iteration, row.Sequence, read.Status);
        }

        var counted = new Dictionary<Guid, string?>();
        foreach (var (runId, node) in best)
        {
            // An older collate iteration is not a fallback when the latest one belongs to a different select iteration.
            if (latest.TryGetValue(runId, out var select) && node.Iteration == select.Row.Iteration)
                counted[runId] = node.Status;
        }

        return counted;
    }

    private readonly record struct StoredShadow(bool Shadow, bool ShadowSelected);

    private readonly record struct CollateStatus(string? Status);

    /// <summary>The stored <c>shadow</c> bool on this check's candidate, or null when that property is absent or not a bool.</summary>
    private static StoredShadow? ReadStoredShadow(string? json, string id)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var candidate in candidates.EnumerateArray())
            {
                if (candidate.ValueKind != JsonValueKind.Object
                    || !candidate.TryGetProperty("id", out var candidateId)
                    || candidateId.ValueKind != JsonValueKind.String
                    || !string.Equals(candidateId.GetString(), id, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!candidate.TryGetProperty("shadow", out var shadow) || shadow.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return null;
                var selected = candidate.TryGetProperty("shadowSelected", out var flag) && flag.ValueKind == JsonValueKind.True;
                return new StoredShadow(shadow.ValueKind == JsonValueKind.True, selected);
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    /// <summary>A shadow run is a candidate unless it was not selected and the reason is the trigger miss or a severity bar.</summary>
    private static bool IsShadowCandidate(StoredShadow shadow, string? reason)
    {
        if (!shadow.Shadow)
            return false;
        if (shadow.ShadowSelected)
            return true;
        return reason != "no trigger matched" && reason?.StartsWith("severity ", StringComparison.Ordinal) != true;
    }

    /// <summary>The check's collapsed shadow status on this collate document, or null when the document has no row for it.</summary>
    private static CollateStatus? ReadCollateStatus(string? json, string id)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("shadowChecks", out var checks) || checks.ValueKind != JsonValueKind.Array)
                return null;
            string? best = null;
            var bestRank = StatusOrder.Length;
            var seen = false;
            foreach (var row in checks.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object
                    || !row.TryGetProperty("check", out var check)
                    || check.ValueKind != JsonValueKind.String
                    || !string.Equals(check.GetString(), id, StringComparison.OrdinalIgnoreCase))
                    continue;
                seen = true;
                if (!row.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
                    continue;
                var text = status.GetString();
                for (var i = 0; i < StatusOrder.Length; i++)
                {
                    if (!string.Equals(StatusOrder[i], text, StringComparison.OrdinalIgnoreCase) || i >= bestRank)
                        continue;
                    bestRank = i;
                    best = StatusOrder[i];
                }
            }

            return seen ? new CollateStatus(best) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<(ReviewCheckOutputRow Row, CheckSelection Candidate)> Selections(string id, IReadOnlyList<ReviewCheckOutputRow> outputs)
    {
        foreach (var row in outputs)
        {
            if (Read<SelectOutput>(row.OutputJson)?.Candidates?.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)) is { } candidate)
                yield return (row, candidate);
        }
    }

    private static T? Read<T>(string? json) where T : class
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, ReviewWalk.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
