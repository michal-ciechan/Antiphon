using System.Collections.Concurrent;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>One source's upstream state (GitHub #68): its pin, the tip of the ref it follows, and what changed under its path.</summary>
/// <remarks>
/// GitHub #119: <see cref="Outputs"/> are the check ids and instruction files the source declares as converted from it;
/// <see cref="Flagged"/> repeats them while the source has moved (empty otherwise), so a move flags exactly those; and
/// <see cref="Draft"/> is the conversion an agent drafted for the upstream commit, when one was made.
/// </remarks>
public sealed record ReviewSourceStatusDto(
    string Name,
    string Repo,
    string? Path,
    string Mode,
    string? PinnedSha,
    string? Ref,
    string State,
    string? UpstreamSha,
    int AheadBy,
    IReadOnlyList<string> ChangedPaths,
    string? Diff,
    string? Detail,
    DateTime CheckedAt,
    ReviewSourceOutputsDto? Outputs = null,
    ReviewSourceOutputsDto? Flagged = null,
    ReviewSourceDraftDto? Draft = null)
{
    /// <summary>
    /// GitHub #177: for a watched layer upstream, the overrides the last layers check found drifted under a touched part or in
    /// conflict against it (<c>GET /api/review-layers</c> has every item); null when none is.
    /// </summary>
    public IReadOnlyList<string>? LayerDrift { get; init; }

    /// <summary>GitHub #177: why a run or the layers check asked for this upstream's re-merge, while the request is open; null for none.</summary>
    public string? ReMergeRequest { get; init; }
}

/// <summary>GitHub #119: the check ids and reviewer instruction files derived from a source.</summary>
public sealed record ReviewSourceOutputsDto(IReadOnlyList<string> Checks, IReadOnlyList<string> Instructions)
{
    public static readonly ReviewSourceOutputsDto None = new([], []);

    public bool IsEmpty => Checks.Count == 0 && Instructions.Count == 0;

    public static ReviewSourceOutputsDto Of(ReviewSourceSettings source) =>
        new(source.Outputs.Checks.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList(),
            source.Outputs.Instructions.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).ToList());

    /// <summary>One line per output (<c>check:ID</c>, <c>instructions:path</c>), as the decision audit records them.</summary>
    public IReadOnlyList<string> Lines() => Checks.Select(c => "check:" + c).Concat(Instructions.Select(i => "instructions:" + i)).ToList();
}

/// <summary>
/// GitHub #119: a drafted conversion of an upstream move into the instance's checks and reviewer instructions. GitHub #174: for a
/// watched layer upstream, the agent re-merge proposal: <see cref="Method"/> <c>agent-remerge</c>, its confidence and conflicts, the
/// gate (<c>auto-approved</c> or <c>human</c>) and the proposed files for the layer's bundle repo (with Antiphon's <c>sources.lock</c>).
/// </summary>
public sealed record ReviewSourceDraftDto(string UpstreamSha, string Text, string Chain, string? Model, decimal CostUsd, DateTime At,
    string? Method = null, double? Confidence = null, IReadOnlyList<string>? Conflicts = null, string? Gate = null,
    IReadOnlyDictionary<string, string>? Files = null)
{
    /// <summary>The structured proposal for each plain source output.</summary>
    public IReadOnlyList<ReviewSourceDraftOutputDto>? Outputs { get; init; }

    /// <summary>GitHub #68: how the layer was merged: <c>agent</c>, or <c>lock-refresh</c> when every override is current or drifted-clean.</summary>
    public string? MergeMethod { get; init; }

    /// <summary>GitHub #68: every override of the layer with its drift state against the new upstream, the changed parts and the agent's rationale.</summary>
    public IReadOnlyList<ReviewLayerMergeItemDto>? Items { get; init; }

    /// <summary>GitHub #68: the guarded parts (locked anchors, checks, nodes; model tier and policy guards) the proposal touches.</summary>
    public IReadOnlyList<string>? GuardHits { get; init; }

    /// <summary>GitHub #68: the lines the proposal adds and removes over the layer's files (without <c>sources.lock</c>).</summary>
    public int? DiffLines { get; init; }

    /// <summary>GitHub #68: why the gate stays with a person (empty when it was approved without one).</summary>
    public IReadOnlyList<string>? Reasons { get; init; }

    /// <summary>GitHub #68: the upstream commit messages of the range the agent was given.</summary>
    public IReadOnlyList<string>? Commits { get; init; }

    /// <summary>GitHub #68: the hash of the layer's files before the merge and after it (with the new lock).</summary>
    public string? OldHash { get; init; }

    public string? NewHash { get; init; }

    /// <summary>GitHub #68: the pull request the proposal was delivered as (<c>Review:Layers:MergeDelivery</c> <c>pull-request</c>).</summary>
    public int? PullRequestNumber { get; init; }

    public string? PullRequestUrl { get; init; }

    public string? Branch { get; init; }

    /// <summary>GitHub #68: Antiphon's review run of the pull request (with the merge check set), when one was started.</summary>
    public Guid? ReviewRunId { get; init; }

    /// <summary>GitHub #68: what happened delivering it (the pull request not opened, not merged, the review not started); null when all went well.</summary>
    public string? Delivery { get; init; }

    /// <summary>
    /// GitHub #165 follow-up: the eval evidence of the re-merge pull request (<c>Review:Layers:MergeEvidence</c>): the layer at the pull
    /// request's head against the current pin on the golden set; null when none was started.
    /// </summary>
    public ReviewLayerMergeEvidenceDto? Evidence { get; init; }

    /// <summary>GitHub #68 (owner steer 2026-12-08): the upstream commit the layer was written against (the merge's base).</summary>
    public string? FromSha { get; init; }

    /// <summary>GitHub #68 (owner steer 2026-12-08): the gate's effective confidence bar and changed-line limit, and which layer set each.</summary>
    public ReviewLayerMergeGateDto? MergeGate { get; init; }

    /// <summary>
    /// GitHub #68 (owner steer 2026-12-08): the rule that approved the re-merge without a person (<c>lock-refresh</c> or <c>confident-merge</c>);
    /// null when the gate is with a person.
    /// </summary>
    public string? ApprovalRule { get; init; }

    /// <summary>GitHub #68 (owner steer 2026-12-08): the merge prompt's version (null: no model was called).</summary>
    public string? PromptVersion { get; init; }

    /// <summary>
    /// GitHub #68 (owner steer 2026-12-08): the justification as Markdown (a summary line first, then the upstream commits and messages, the
    /// items with their drift state and rationale, model, chain, prompt version, confidence and bar, changed lines and limit, guards checked
    /// and touched, conflicts and the approval), enough to justify the change later without Antiphon. In the draft, the pull request body and
    /// the merge commit message.
    /// </summary>
    public string? Justification { get; init; }
}

public sealed record ReviewSourceDraftOutputDto(string Kind, string Name, string? Rationale, double? Confidence, bool Unchanged, string? Text);

/// <summary>
/// GitHub #68 (owner steer 2026-12-08): the effective re-merge gate of one layer: the confidence bar and the changed-line limit (0: no limit), each
/// with the setting or <c>layer.yaml</c> that set it (the narrowest layer that sets it wins).
/// </summary>
public sealed record ReviewLayerMergeGateDto(double MinConfidence, string MinConfidenceFrom, int MaxDiffLines, string MaxDiffLinesFrom)
{
    public string LimitText => MaxDiffLines == 0 ? "no limit" : MaxDiffLines.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// GitHub #165 follow-up: a re-merge pull request's eval evidence: <see cref="State"/> (<c>running</c> while either eval has a case run
/// pending, <c>attached</c> once the comparison is decided and posted, <c>failed</c> when it could not start or be read), the suite, the
/// variant pointing the layer at the pull request's head, the two evals, the decision (<c>no-regression</c>, <c>regressed</c>) with its
/// reasons and summary, whether the table was posted on the pull request, and whether an approved re-merge waits for it to merge.
/// </summary>
public sealed record ReviewLayerMergeEvidenceDto(string State, string Suite, string? Variant, string? BaselineEvalId, string? CandidateEvalId)
{
    public const string Running = "running";
    public const string Attached = "attached";
    public const string Failed = "failed";

    public string? Decision { get; init; }

    public string? Summary { get; init; }

    public IReadOnlyList<string>? Reasons { get; init; }

    public bool Posted { get; init; }

    public bool HoldsMerge { get; init; }

    public string? Problem { get; init; }
}

/// <summary>GitHub #68: one override in a re-merge proposal: its file, kind, drift state, prompt, changed parts and the agent's rationale.</summary>
public sealed record ReviewLayerMergeItemDto(string File, string Kind, string State, string? Target, IReadOnlyList<string> Parts, string? Rationale,
    double? Confidence);

/// <summary>
/// GitHub #68, first slice: watches pinned sources (<c>Review:Sources</c> entries with both a <c>Sha</c> and a <c>Ref</c>)
/// for upstream changes. Every <c>Review:SourceWatchMinutes</c> (0: only on request) it compares the pin with the tip of the
/// ref and keeps, per source, the changed files under its path and their diff, logging once per new upstream commit.
/// A moved source is an open gate for a person (<see cref="ReviewSourcePinService"/>) or an opted-in conversion.
/// GitHub #119: with <c>Review:SourceDraftChain</c> set, each periodic pass also drafts, once per upstream commit, the
/// conversion for every moved source that declares its outputs (<see cref="ReviewSourceDrafts"/>).
/// </summary>
public sealed class ReviewSourceWatcher(
    IServiceScopeFactory scopes,
    IOptions<ReviewSettings> settings,
    TimeProvider time,
    ILogger<ReviewSourceWatcher> logger) : BackgroundService
{
    public const int MaxDiffChars = 20_000;

    private readonly ConcurrentDictionary<string, ReviewSourceStatusDto> _status = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _reported = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ReviewSourceDraftDto> _drafts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _draftPass = new(1, 1);

    public IReadOnlyList<ReviewSourceStatusDto> Status => _status.Values.OrderBy(s => s.Name, StringComparer.Ordinal).Select(WithDrift).ToList();

    /// <summary>GitHub #177: a watched layer upstream with the drift the last layers check found against it and any open re-merge request.</summary>
    private ReviewSourceStatusDto WithDrift(ReviewSourceStatusDto status)
    {
        if (status.Mode != Layers.ReviewLayerWatch.LayerMode)
            return status;
        var drift = _layerReport?.Bundles.SelectMany(b => b.Items).Where(i => i.ReMerge == status.Name).Select(i => i.Describe()).ToList();
        var request = _reMergeRequests.TryGetValue(status.Name, out var reason) ? reason : null;
        return drift is { Count: > 0 } || request is not null ? status with { LayerDrift = drift is { Count: > 0 } ? drift : null, ReMergeRequest = request } : status;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var minutes = settings.Value.SourceWatchMinutes;
            if (minutes <= 0)
            {
                await Task.Delay(TimeSpan.FromMinutes(5), time, stoppingToken);
                continue;
            }

            try
            {
                await CheckAsync(stoppingToken);
                // GitHub #177 point 3: on the same schedule, every bundle's overrides are checked against their locks (hashes only).
                if (settings.Value.Layers is { IsConfigured: true })
                    await CheckLayersAsync(stoppingToken);
                await DraftMovedAsync(stoppingToken);
                // GitHub #174: a moved layer upstream gets its agent re-merge once per upstream commit.
                await ReMergeMovedAsync(stoppingToken);
                // GitHub #165 follow-up: re-merge pull requests whose eval evidence is scored get it posted (and a held merge decided).
                await AdvanceEvidenceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Review source watch failed; the next pass tries again");
            }

            await Task.Delay(TimeSpan.FromMinutes(minutes), time, stoppingToken);
        }
    }

    /// <summary>Checks every configured source now and returns the new status.</summary>
    public async Task<IReadOnlyList<ReviewSourceStatusDto>> CheckAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();
        // GitHub #174: the upstreams the configured layer bundles track are watched like sources (mode layer).
        if (settings.Value.Layers is { IsConfigured: true } layers)
        {
            var problems = new List<string>();
            _layerSources = await Layers.ReviewLayerWatch.SourcesAsync(router, layers, problems, ct);
            foreach (var problem in problems.Where(p => _reported.TryAdd("layers|" + p, 0)))
                logger.LogWarning("Review layer upstream watch: {Problem}", problem);
        }
        else
        {
            _layerSources = [];
        }

        // GitHub #182: upstreams registered from code (the vendored grill-with-ui skill) are watched like configured sources.
        _providedSources = scope.ServiceProvider.GetServices<Interfaces.IReviewWatchedSourceProvider>().SelectMany(p => p.Sources())
            .Where(p => settings.Value.Sources.All(s => s.Name != p.Name)).ToList();
        var configured = settings.Value.Sources.Concat(_layerSources.Select(l => l.Source)).Concat(_providedSources).ToList();
        // GitHub #68: accepted and rejected upstream commits.
        var names = configured.Select(s => s.Name).ToList();
        var events = scope.ServiceProvider.GetService<Interfaces.IReviewSourcePinStore>() is { } pins && names.Count > 0
            ? await pins.EventsForAsync(names, ct)
            : [];
        foreach (var gone in _status.Keys.Where(k => configured.All(s => s.Name != k)).ToList())
            _status.TryRemove(gone, out _);
        foreach (var source in configured.Where(s => !string.IsNullOrWhiteSpace(s.Name)))
            _status[source.Name] = await CheckOneAsync(router, source, events, ct);
        // GitHub #177: a requested re-merge is done once its upstream reads as current again (accepted or pinned).
        foreach (var (name, _) in _reMergeRequests.Where(r => _status.TryGetValue(r.Key, out var s) && s.State == "current").ToList())
            _reMergeRequests.TryRemove(name, out _);
        return Status;
    }

    private readonly ConcurrentDictionary<string, string> _reMergeRequests = new(StringComparer.Ordinal);

    /// <summary>
    /// GitHub #177: a run (or the layers report) found an override drifted under a touched part or in conflict: the watched layer upstream
    /// <paramref name="name"/> is asked for its re-merge (GitHub #174), done on the next pass while it reads as moved. Repeats are one request.
    /// </summary>
    public void RequestReMerge(string name, string reason)
    {
        if (_reMergeRequests.TryAdd(name, reason))
            logger.LogInformation("Review layer drift asks for a re-merge of {Source}: {Reason}", name, reason);
    }

    /// <summary>GitHub #177: the re-merges requested and not yet done, by watched upstream, with the first reason.</summary>
    public IReadOnlyDictionary<string, string> ReMergeRequests => _reMergeRequests.ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);

    private Layers.ReviewLayerReport? _layerReport;

    /// <summary>GitHub #177: the last layers report (bundles, pins, items and drift states); null before the first check.</summary>
    public Layers.ReviewLayerReport? LayerReport => _layerReport;

    /// <summary>
    /// GitHub #177 point 3: checks every configured bundle's overrides against their locks now (hash comparison only, see
    /// <see cref="Layers.ReviewLayerReportService"/>), keeps the report, logs each newly flagged item once and asks for its re-merge.
    /// </summary>
    public async Task<Layers.ReviewLayerReport> CheckLayersAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var report = await Layers.ReviewLayerReportService.Of(scope.ServiceProvider, settings.Value, this).ReportAsync(ct);
        foreach (var item in report.Bundles.SelectMany(b => b.Items).Where(i => Layers.ReviewDriftStates.Flags(i.State)))
        {
            if (_reported.TryAdd($"layer-drift|{item.Key}|{item.State}|{item.Hash}", 0))
                logger.LogWarning("Review layer drift: {Item}", item.Describe());
            if (item.ReMerge is { } source)
                RequestReMerge(source, item.Describe());
        }

        return _layerReport = report;
    }

    private IReadOnlyList<Layers.ReviewLayerWatch.ParentSource> _layerSources = [];

    /// <summary>GitHub #174: the layer upstreams the last check watched.</summary>
    public IReadOnlyList<Layers.ReviewLayerWatch.ParentSource> LayerSources => _layerSources;

    private IReadOnlyList<ReviewSourceSettings> _providedSources = [];

    /// <summary>
    /// A configured source, or (GitHub #174) a watched layer upstream, or (GitHub #182) an upstream registered from code, by name;
    /// null for none.
    /// </summary>
    public ReviewSourceSettings? Find(string name) =>
        settings.Value.Sources.FirstOrDefault(s => s.Name == name) ?? _layerSources.FirstOrDefault(l => l.Source.Name == name)?.Source
        ?? _providedSources.FirstOrDefault(s => s.Name == name);

    /// <summary>
    /// GitHub #174: re-merges, once per upstream commit, every moved layer upstream that has no proposal yet (see
    /// <see cref="ReMergeAsync"/>). A failed re-merge is logged; the gate works without it.
    /// </summary>
    public async Task<int> ReMergeMovedAsync(CancellationToken ct)
    {
        var merged = 0;
        foreach (var status in Status.Where(s => s is { State: "moved", Draft: null, UpstreamSha: not null, Mode: Layers.ReviewLayerWatch.LayerMode }))
        {
            try
            {
                await ReMergeAsync(status.Name, ct);
                merged++;
            }
            catch (Exception ex) when (ex is DecisionChainException or CodeHostException or InvalidOperationException)
            {
                logger.LogWarning("Re-merging review layer upstream {Source} at {Upstream} failed: {Message}", status.Name, status.UpstreamSha, ex.Message);
            }
        }

        return merged;
    }

    /// <summary>
    /// GitHub #174 point 5: the agent three-way re-merge of a moved layer upstream (<see cref="Layers.ReviewLayerReMerge"/>), kept as
    /// the source's draft. A proposal with no conflict and enough confidence is approved without a person: an accepted pin event by
    /// <see cref="Layers.ReviewLayerReMerge.Actor"/> records it with the proposal, and the upstream reads as current again.
    /// </summary>
    public async Task<ReviewSourceDraftDto> ReMergeAsync(string name, CancellationToken ct)
    {
        var layer = _layerSources.FirstOrDefault(l => l.Source.Name == name)
            ?? throw new InvalidOperationException($"{name} is not a watched layer upstream.");
        var status = _status.GetValueOrDefault(name);
        if (status is not { State: "moved" or "rejected", UpstreamSha: not null })
            throw new InvalidOperationException($"{name} has not moved upstream.");
        await using var scope = scopes.CreateAsyncScope();
        var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();
        var agent = scope.ServiceProvider.GetService<Interfaces.IReviewLayerMergeAgent>()
            ?? throw new InvalidOperationException("No review layer merge agent is registered.");
        // GitHub #177: the proposal's sources.lock records every override against the new parent over Antiphon's own defaults.
        var draft = await Layers.ReviewLayerReMerge.DraftAsync(router, agent, layer, status, settings.Value.Layers, time, ct,
            Layers.ReviewLayerSystem.From(scope.ServiceProvider));
        // GitHub #68: delivered as one labelled pull request per bundle per upstream move; an approved re-merge merges it.
        if (settings.Value.Layers.DeliversPullRequests)
            draft = await DeliverAsync(scope.ServiceProvider, router, layer, draft, ct);
        KeepDraft(name, draft);
        // GitHub #165 follow-up: an approved re-merge whose eval evidence is still running is accepted once it is in (AdvanceEvidenceAsync).
        if (draft.Gate == Layers.ReviewLayerReMerge.AutoApproved && status.State == "moved" && draft.Evidence is not { HoldsMerge: true })
            await AcceptReMergeAsync(scope.ServiceProvider, name, layer, status, draft, ct);

        return draft;
    }

    /// <summary>
    /// GitHub #174: records an approved re-merge as an accepted pin event by <see cref="Layers.ReviewLayerReMerge.Actor"/> carrying the
    /// proposal, so the upstream reads as current again.
    /// </summary>
    private async Task AcceptReMergeAsync(IServiceProvider services, string name, Layers.ReviewLayerWatch.ParentSource layer, ReviewSourceStatusDto status,
        ReviewSourceDraftDto draft, CancellationToken ct)
    {
        if (services.GetService<Interfaces.IReviewSourcePinStore>() is not { } pins)
            return;
        await pins.AddAsync(new Domain.Entities.ReviewSourcePinEvent
        {
            Id = Guid.NewGuid(),
            SourceName = name,
            ConfigSha = layer.Source.Sha!.Trim(),
            FromSha = status.PinnedSha ?? layer.Source.Sha.Trim(),
            ToSha = status.UpstreamSha!,
            Action = ReviewSourcePins.Accepted,
            Actor = Layers.ReviewLayerReMerge.Actor,
            Note = Cap(AcceptNote(draft), 2000),
            ChangedPaths = status.ChangedPaths.ToList(),
            At = time.GetUtcNow().UtcDateTime,
            FlaggedOutputs = draft.Files?.Keys.ToList(),
            Draft = draft.Text,
            DraftOrigin = Layers.ReviewLayerReMerge.DraftOrigin,
        }.WithMerge(draft), ct);
        await CheckAsync(ct);
    }

    /// <summary>
    /// GitHub #68 (owner steer 2026-12-08): the audit note of a re-merge approved without a person: the rule, the confidence and its bar, the
    /// changed lines and the limit (each with the layer that set it), the guards, the chain, model and prompt version, the upstream range,
    /// the eval evidence and the pull request. The full justification is the event's draft.
    /// </summary>
    internal static string AcceptNote(ReviewSourceDraftDto draft)
    {
        var gate = draft.MergeGate;
        var range = $"upstream {draft.FromSha ?? "?"} -> {draft.UpstreamSha}";
        var note = draft.MergeMethod == Layers.ReviewLayerReMerge.LockRefresh
            ? $"Every override is current or drifted-clean: the lock moved without a merge or a person (rule {Layers.ReviewLayerReMerge.RuleLockRefresh}; {range})."
            : $"Agent re-merge approved without a person (rule {draft.ApprovalRule ?? Layers.ReviewLayerReMerge.RuleConfidentMerge}): "
              + $"confidence {draft.Confidence:0.00} >= bar {gate?.MinConfidence:0.00} ({gate?.MinConfidenceFrom}), "
              + $"{draft.DiffLines} changed line(s), limit {gate?.LimitText ?? "no limit"} ({gate?.MaxDiffLinesFrom}), no conflicts, "
              + $"{draft.GuardHits?.Count ?? 0} guarded part(s) touched; chain {draft.Chain}, model {draft.Model ?? "unknown"}, "
              + $"prompt {draft.PromptVersion ?? "unknown"}; {range}"
              + (draft.Evidence is { Decision: { } decision } evidence ? $"; eval evidence on suite {evidence.Suite}: {decision}" : "")
              + (draft.PullRequestUrl is { } url ? $"; merged {url}." : "; the proposal is for the bundle repo.");
        return note;
    }

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..max];

    /// <summary>
    /// GitHub #165 follow-up: for every re-merge pull request whose eval evidence is running and now scored, posts the comparison of the layer
    /// at the pull request's head with the current pin on the pull request, and records it on the draft. An approved re-merge that waited for
    /// it is then merged and accepted when nothing regressed, and goes to a person (the pull request stays open) when something did or the
    /// evidence could not be read. Returns how many drafts changed.
    /// </summary>
    public async Task<int> AdvanceEvidenceAsync(CancellationToken ct)
    {
        var changed = 0;
        foreach (var (key, draft) in _drafts.Where(d => d.Value.Evidence is { State: ReviewLayerMergeEvidenceDto.Running }).ToList())
        {
            var name = key[..key.LastIndexOf('|')];
            if (_layerSources.FirstOrDefault(l => l.Source.Name == name) is not { } layer)
                continue;
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<Interfaces.IReviewLayerEvidenceEvals>() is not { } evals)
                continue;
            var evidence = draft.Evidence!;
            Interfaces.ReviewLayerEvidenceResult result;
            try
            {
                result = await evals.ResultAsync(evidence.BaselineEvalId!, evidence.CandidateEvalId!,
                    $"Eval evidence: {layer.LayerKind} {layer.LayerName} re-merged onto {layer.Parent} {Layers.ReviewBundle.Short(draft.UpstreamSha)} (GitHub #165)", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("The eval evidence of re-merge {Source} could not be read: {Message}", name, ex.Message);
                var failed = draft with { Evidence = evidence with { State = ReviewLayerMergeEvidenceDto.Failed, Problem = ex.Message, HoldsMerge = false } };
                KeepDraft(name, evidence.HoldsMerge ? ToPerson(failed, $"the eval evidence could not be read: {ex.Message}") : failed);
                changed++;
                continue;
            }

            if (result.Pending > 0)
                continue;
            var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();
            var posted = await PostEvidenceAsync(router, layer, draft.PullRequestNumber, result.Markdown, ct);
            var updated = draft with
            {
                Evidence = evidence with
                {
                    State = ReviewLayerMergeEvidenceDto.Attached, Decision = result.Decision, Summary = result.Summary, Reasons = result.Reasons,
                    Posted = posted, HoldsMerge = false,
                },
            };
            if (evidence.HoldsMerge)
            {
                updated = result.Decision == Layers.ReviewLayerCandidateEvals.NoRegression
                    ? await MergeHeldAsync(scope.ServiceProvider, router, name, layer, updated, ct)
                    : ToPerson(updated, "the eval evidence regresses: " + (result.Reasons.FirstOrDefault() ?? result.Summary ?? "see the comparison"));
            }

            KeepDraft(name, updated);
            changed++;
        }

        return changed;
    }

    /// <summary>
    /// GitHub #165 follow-up: merges an approved re-merge pull request that waited for its eval evidence and accepts the upstream commit; a
    /// source a person already decided is left as it is, and a pull request the host does not merge goes to a person.
    /// </summary>
    private async Task<ReviewSourceDraftDto> MergeHeldAsync(IServiceProvider services, CodeHostRouter router, string name,
        Layers.ReviewLayerWatch.ParentSource layer, ReviewSourceDraftDto draft, CancellationToken ct)
    {
        if (_status.GetValueOrDefault(name) is not { State: "moved" } status
            || !string.Equals(status.UpstreamSha, draft.UpstreamSha, StringComparison.OrdinalIgnoreCase))
            return draft;
        if (draft.PullRequestNumber is { } number)
        {
            try
            {
                var binding = router.Resolve(layer.LayerSource.Host, layer.LayerSource.Repo.Trim(), number, null, null);
                if (!binding.Host.Capabilities.CanMerge)
                    return ToPerson(draft, $"the code host of {layer.LayerSource.Repo.Trim()} cannot merge pull requests; merge #{number} by hand");
                var target = binding.Target with { PrNumber = number };
                var head = (await binding.Host.GetPullRequestAsync(target, ct)).HeadSha;
                // GitHub #68 (owner steer 2026-12-08): the merge commit carries the justification, the eval evidence and the approval.
                var merge = await binding.Host.MergeAsync(target, head, "squash",
                    Layers.ReviewLayerMergePullRequests.MergeCommit(layer, draft, Layers.ReviewLayerReMerge.Actor), ct);
                if (!merge.Merged)
                    return ToPerson(draft, $"#{number} was not merged: {merge.Message}");
            }
            catch (CodeHostException ex)
            {
                return ToPerson(draft, $"#{number} was not merged: {ex.Message}");
            }
        }

        await AcceptReMergeAsync(services, name, layer, status, draft, ct);
        return draft;
    }

    /// <summary>GitHub #165 follow-up: the comparison as a comment on the re-merge pull request (best effort); whether it was posted.</summary>
    private async Task<bool> PostEvidenceAsync(CodeHostRouter router, Layers.ReviewLayerWatch.ParentSource layer, int? number, string? markdown,
        CancellationToken ct)
    {
        if (number is not { } n || string.IsNullOrWhiteSpace(markdown))
            return false;
        try
        {
            var binding = router.Resolve(layer.LayerSource.Host, layer.LayerSource.Repo.Trim(), n, null, null);
            if (!binding.Host.Capabilities.CanPostConversation)
                return false;
            await binding.Host.PostConversationCommentAsync(binding.Target with { PrNumber = n }, markdown, ct);
            return true;
        }
        catch (CodeHostException ex)
        {
            logger.LogWarning("The eval evidence was not posted on {Repo}#{Number}: {Message}", layer.LayerSource.Repo, n, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// GitHub #165 follow-up: starts the comparison of the layer at the re-merge pull request's head (its branch and commit) with the current pin
    /// on <c>Review:Layers:EvidenceSuite</c>; a start that fails is recorded as failed evidence with the reason.
    /// </summary>
    private async Task<ReviewLayerMergeEvidenceDto> StartEvidenceAsync(IServiceProvider services, Layers.ReviewLayerWatch.ParentSource layer,
        CodeHostOpenedPullRequest opened, ReviewSourceDraftDto draft, CancellationToken ct)
    {
        var suite = settings.Value.Layers.EffectiveEvidenceSuite;
        if (services.GetService<Interfaces.IReviewLayerEvidenceEvals>() is not { } evals)
            return new ReviewLayerMergeEvidenceDto(ReviewLayerMergeEvidenceDto.Failed, suite, null, null, null) { Problem = "no layer evidence evals are registered" };
        try
        {
            var started = await evals.StartAsync(new Interfaces.ReviewLayerEvidenceRequest(layer.LayerKind,
                layer.LayerKind == Layers.ReviewLayerKinds.Org ? null : layer.LayerName,
                draft.Branch ?? Layers.ReviewLayerMergePullRequests.Branch(layer, draft.UpstreamSha), opened.HeadSha, suite,
                $"Re-merge evidence (GitHub #68): {layer.LayerKind} {layer.LayerName} at pull request #{opened.Number} on {layer.LayerSource.Repo.Trim()}"), ct);
            return new ReviewLayerMergeEvidenceDto(ReviewLayerMergeEvidenceDto.Running, started.Suite, started.Variant, started.BaselineEvalId, started.CandidateEvalId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("The eval evidence of re-merge pull request {Repo}#{Number} did not start: {Message}", layer.LayerSource.Repo, opened.Number, ex.Message);
            return new ReviewLayerMergeEvidenceDto(ReviewLayerMergeEvidenceDto.Failed, suite, null, null, null) { Problem = ex.Message };
        }
    }

    private static ReviewSourceDraftDto ToPerson(ReviewSourceDraftDto draft, string why) => draft with
    {
        Gate = Layers.ReviewLayerReMerge.HumanGate, Delivery = why, Reasons = [.. draft.Reasons ?? [], why],
    };

    /// <summary>
    /// GitHub #68: opens (or finds, by its title among the open pull requests) the bundle repo's pull request for this upstream move, with the
    /// proposed files under the bundle's folder and the merge labels. An auto-approved proposal then merges it; one left for a person is reviewed
    /// by Antiphon with the merge check set (<c>Review:Layers:MergeReviewChecksFolder</c>, <c>MergeReviewCheckIds</c>). A pull request that cannot
    /// be opened or merged leaves the gate with a person, saying why.
    /// </summary>
    private async Task<ReviewSourceDraftDto> DeliverAsync(IServiceProvider services, CodeHostRouter router, Layers.ReviewLayerWatch.ParentSource layer,
        ReviewSourceDraftDto draft, CancellationToken ct)
    {
        var layers = settings.Value.Layers;
        var repo = layer.LayerSource.Repo.Trim();
        var title = Layers.ReviewLayerMergePullRequests.Title(layer, draft.UpstreamSha);
        CodeHostBinding binding;
        CodeHostOpenedPullRequest opened;
        var reused = false;
        try
        {
            binding = router.Resolve(layer.LayerSource.Host, repo, null, null, null);
            if (!binding.Host.Capabilities.CanOpenPullRequests)
                return ToPerson(draft, $"the code host of {repo} cannot open pull requests; take the proposed files from the draft");
            var existing = binding.Host.Capabilities.CanListPullRequests
                ? (await binding.Host.ListOpenPullRequestsAsync(binding.Target, ct)).FirstOrDefault(p => p.Title == title)
                : null;
            if (existing is not null)
            {
                reused = true;
                opened = new CodeHostOpenedPullRequest(existing.Number, null, "", existing.BaseRef, existing.HeadSha);
            }
            else
            {
                opened = await binding.Host.OpenPullRequestAsync(binding.Target,
                    Layers.ReviewLayerMergePullRequests.Draft(layer, draft, title, layers.EffectiveMergeLabels,
                        layers.MergeEvidence ? layers.EffectiveEvidenceSuite : null), ct);
            }
        }
        catch (CodeHostException ex)
        {
            logger.LogWarning("The re-merge pull request for {Source} was not opened on {Repo}: {Message}", layer.Source.Name, repo, ex.Message);
            return ToPerson(draft, $"the pull request was not opened on {repo}: {ex.Message}");
        }

        draft = draft with
        {
            PullRequestNumber = opened.Number, PullRequestUrl = opened.Url, Branch = opened.Branch.Length == 0 ? null : opened.Branch,
        };
        var target = binding.Target with { PrNumber = opened.Number };
        // An open pull request for this move holds an earlier proposal: Antiphon does not merge content it did not just gate.
        if (reused)
            return ToPerson(draft, $"pull request #{opened.Number} for this upstream move is already open with an earlier proposal; a person merges or closes it");
        // GitHub #165 follow-up: the layer at the pull request's head against the current pin on the golden set, posted on it as evidence once
        // scored (AdvanceEvidenceAsync). An approved re-merge waits for it; one that cannot start it goes to a person.
        if (layers.MergeEvidence)
        {
            var evidence = await StartEvidenceAsync(services, layer, opened, draft, ct);
            draft = draft with { Evidence = evidence };
            if (draft.Gate == Layers.ReviewLayerReMerge.AutoApproved)
                return evidence.State == ReviewLayerMergeEvidenceDto.Failed
                    ? ToPerson(draft, $"the eval evidence did not start: {evidence.Problem}")
                    : draft with { Evidence = evidence with { HoldsMerge = true } };
        }

        if (draft.Gate == Layers.ReviewLayerReMerge.AutoApproved)
        {
            if (!binding.Host.Capabilities.CanMerge)
                return ToPerson(draft, $"the code host of {repo} cannot merge pull requests; merge #{opened.Number} by hand");
            try
            {
                var head = opened.HeadSha ?? (await binding.Host.GetPullRequestAsync(target, ct)).HeadSha;
                // GitHub #68 (owner steer 2026-12-08): the merge commit carries the justification and the approval.
                var merge = await binding.Host.MergeAsync(target, head, "squash",
                    Layers.ReviewLayerMergePullRequests.MergeCommit(layer, draft, Layers.ReviewLayerReMerge.Actor), ct);
                return merge.Merged ? draft : ToPerson(draft, $"#{opened.Number} was not merged: {merge.Message}");
            }
            catch (CodeHostException ex)
            {
                return ToPerson(draft, $"#{opened.Number} was not merged: {ex.Message}");
            }
        }

        if (!layers.ReviewsMergePullRequests || services.GetService<Interfaces.IReviewLayerMergeReviewer>() is not { } reviewer)
            return draft;
        try
        {
            var runId = await reviewer.ReviewAsync(new Interfaces.ReviewLayerMergeReviewRequest(layer.LayerSource.Host, repo, opened.Number,
                string.IsNullOrWhiteSpace(layers.MergeReviewChecksFolder) ? null : layers.MergeReviewChecksFolder.Trim(),
                layers.MergeReviewCheckIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).ToList() is { Count: > 0 } ids ? ids : null), ct);
            return draft with { ReviewRunId = runId };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Antiphon's review of re-merge pull request {Repo}#{Number} did not start: {Message}", repo, opened.Number, ex.Message);
            return draft with { Delivery = $"the review of #{opened.Number} did not start: {ex.Message}" };
        }
    }

    /// <summary>GitHub #119: the conversion drafted for a source's upstream commit, if any.</summary>
    public ReviewSourceDraftDto? DraftFor(string name, string? upstreamSha) =>
        upstreamSha is not null && _drafts.TryGetValue(Key(name, upstreamSha), out var draft) ? draft : null;

    /// <summary>GitHub #119: keeps a drafted conversion for its upstream commit and shows it in the source's status.</summary>
    public void KeepDraft(string name, ReviewSourceDraftDto draft)
    {
        _drafts[Key(name, draft.UpstreamSha)] = draft;
        if (_status.TryGetValue(name, out var status) && string.Equals(status.UpstreamSha, draft.UpstreamSha, StringComparison.OrdinalIgnoreCase))
            _status[name] = status with { Draft = draft };
    }

    /// <summary>
    /// GitHub #119: drafts, once per upstream commit, the conversion of every moved source that declares outputs, when
    /// <c>Review:SourceDraftChain</c> names a configured completion chain. A failed draft is logged; the gate works without it.
    /// </summary>
    public async Task<int> DraftMovedAsync(CancellationToken ct)
    {
        var chainName = settings.Value.SourceDraftChain;
        if (string.IsNullOrWhiteSpace(chainName))
            return 0;
        await _draftPass.WaitAsync(ct);
        try
        {
            return await DraftMovedCoreAsync(chainName, ct);
        }
        finally
        {
            _draftPass.Release();
        }
    }

    private async Task<int> DraftMovedCoreAsync(string chainName, CancellationToken ct)
    {
        var drafted = 0;
        var accepted = false;
        foreach (var status in Status.Where(s => s is { State: "moved", Draft: null, UpstreamSha: not null } && s.Outputs is { IsEmpty: false }))
        {
            if (settings.Value.Sources.FirstOrDefault(s => s.Name == status.Name) is not { } source)
                continue;
            await using var scope = scopes.CreateAsyncScope();
            var chain = scope.ServiceProvider.GetRequiredService<CompletionChain>();
            if (!chain.IsConfigured(chainName))
            {
                logger.LogWarning("Review:SourceDraftChain {Chain} is not a configured completion chain; no conversion is drafted", chainName);
                return drafted;
            }

            try
            {
                var draft = await ReviewSourceDrafts.DraftAsync(chain, chainName, source, status, settings.Value, time, ct);
                KeepDraft(source.Name, draft);
                drafted++;
                if (draft.Method == ReviewSourceDraftAccept.Method && draft.Gate == Layers.ReviewLayerReMerge.AutoApproved)
                {
                    var result = await ReviewSourceDraftAccept.TryAcceptAsync(scope.ServiceProvider.GetService<IReviewSourcePinStore>(), source,
                        status, draft, settings.Value, time, logger, ct);
                    if (result is null)
                    {
                        _drafts.TryRemove(KeyValuePair.Create(Key(source.Name, draft.UpstreamSha), draft));
                        if (_status.TryGetValue(source.Name, out var current) && ReferenceEquals(current.Draft, draft))
                            _status.TryUpdate(source.Name, current with { Draft = null }, current);
                    }
                    else if (result.Gate == Layers.ReviewLayerReMerge.AutoApproved)
                        accepted = true;
                    else
                        KeepDraft(source.Name, result);
                }
            }
            catch (DecisionChainException ex)
            {
                logger.LogWarning("Drafting the conversion of review source {Source} at {Upstream} failed: {Message}", source.Name, status.UpstreamSha, ex.Message);
            }
        }

        if (accepted)
            await CheckAsync(ct);
        return drafted;
    }

    private static string Key(string name, string upstreamSha) => $"{name}|{upstreamSha.ToLowerInvariant()}";

    private async Task<ReviewSourceStatusDto> CheckOneAsync(CodeHostRouter router, ReviewSourceSettings source,
        IReadOnlyList<Domain.Entities.ReviewSourcePinEvent> events, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var outputs = ReviewSourceOutputsDto.Of(source);
        ReviewSourceStatusDto Status(string state, string? upstream = null, int ahead = 0, IReadOnlyList<string>? paths = null, string? diff = null,
            string? detail = null) =>
            new(source.Name, source.Repo, source.Path, source.Mode, ReviewSourcePins.Effective(source, events), source.Ref, state, upstream, ahead, paths ?? [], diff,
                detail, now, outputs,
                // GitHub #119: a move flags exactly the outputs this source declares.
                state == "moved" ? outputs : ReviewSourceOutputsDto.None,
                state is "moved" or "rejected" ? DraftFor(source.Name, upstream) : null);

        if (string.IsNullOrWhiteSpace(source.Sha) || string.IsNullOrWhiteSpace(source.Ref))
            return Status("not-watched", detail: "set both Sha (the pin) and Ref (what to follow) to watch a source");

        try
        {
            var binding = router.Resolve(source.Host, source.Repo.Trim(), null, null, null);
            var pin = ReviewSourcePins.Effective(source, events)!;
            var comparison = await binding.Host.CompareAsync(binding.Target, pin, source.Ref.Trim(), ct);
            if (comparison.AheadBy == 0 || string.Equals(comparison.ToSha, pin, StringComparison.OrdinalIgnoreCase))
                return Status("current", comparison.ToSha);

            var root = (source.Path ?? "").Trim().Trim('/');
            var paths = comparison.Files.Select(f => f.Path)
                .Where(p => root.Length == 0 || p == root || p.StartsWith(root + "/", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal).ToList();
            if (paths.Count == 0)
                return Status("current", comparison.ToSha, comparison.AheadBy,
                    detail: $"{comparison.AheadBy} upstream commits, none under {(root.Length == 0 ? "the repo" : root)}");

            string? diff = null;
            try
            {
                var full = await binding.Host.GetDiffAsync(binding.Target, new CodeHostRange(pin, comparison.ToSha), ct);
                var kept = string.Concat(ReviewDiffAnchors.Sections(full).Where(s => paths.Contains(s.Key)).Select(s => s.Value));
                diff = ReviewSourceDrafts.CapDiff(kept);
            }
            catch (CodeHostException ex)
            {
                diff = $"(diff unavailable: {ex.Message})";
            }

            if (ReviewSourcePins.IsRejected(source, pin, comparison.ToSha, events))
                return Status("rejected", comparison.ToSha, comparison.AheadBy, paths, diff,
                    $"{comparison.ToSha} was rejected (GET /api/review-sources/{source.Name}/history); a newer upstream commit is reported again");

            if (_reported.TryAdd($"{source.Name}|{comparison.ToSha}", 0))
                logger.LogWarning(
                    "Review source {Source} ({Repo}:{Path}) moved upstream: {Ref} is {Upstream}, {Ahead} commits after the pin {Pin}; {Count} files changed. Accept it with POST /api/review-sources/{Source}/accept, or pin it in Review:Sources",
                    source.Name, source.Repo, root, source.Ref, comparison.ToSha, comparison.AheadBy, pin, paths.Count, source.Name);
            var flagged = outputs.IsEmpty ? "" : $"; converted outputs to update: {string.Join(", ", outputs.Lines())}";
            return Status("moved", comparison.ToSha, comparison.AheadBy, paths, diff,
                $"{paths.Count} files changed under {(root.Length == 0 ? "the repo" : root)}; accept {comparison.ToSha} (POST /api/review-sources/{source.Name}/accept) or set Sha to it{flagged}");
        }
        catch (CodeHostException ex)
        {
            return Status("error", detail: ex.Message);
        }
    }
}
