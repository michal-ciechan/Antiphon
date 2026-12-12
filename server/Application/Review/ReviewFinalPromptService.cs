using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #181: the final prompt of every node, down to the text sent, each piece labelled with its source. A run's prompts are read from
/// its stored calls (#171: each call's exact request; else the stored prompt a transport kept; else rebuilt from the stored pack as the
/// transport builds it) and labelled with the run's effective configuration (#178: the layer, file and commit of each brief section, check
/// and reviewer instructions segment). A preview renders what a run would send now, from #178's preview, with the run's generated text
/// (the PR, the diff, the context plan) as a placeholder. A diff compares two of either. GitHub #181 follow-up: an execution answered
/// from the model cache (#118) shows the prompt of the call that first made the answer (its origin run and call), and is listed as a
/// cache hit even when that prompt cannot be read; a decision call's prompt is labelled by its state template and each question's
/// source, and a System One body (litellm and Jev dialects) is decoded field by field.
/// </summary>
public sealed class ReviewFinalPromptService(
    IReviewFinalPromptStore store,
    IReviewStore runs,
    ReviewReadScope reads,
    ReviewViewer viewer,
    ReviewEffectiveConfigService config,
    IOptions<ReviewAgentSettings> agents,
    IOptions<ReviewPolicySettings>? policy = null,
    IReviewArtifactStore? artifacts = null,
    IReviewModelCacheReadStore? caches = null,
    IOptions<ReviewDecisionSettings>? decisions = null)
{
    /// <summary>At most this many node executions of a run are read for their calls.</summary>
    public const int MaxExecutions = 400;

    /// <summary>At most this many other runs are read for the original calls of a run's model-cache hits.</summary>
    public const int MaxOriginRuns = 10;

    /// <summary>
    /// A run read for its prompts: its stored packs and overrides, and the workflow's group and pack nodes, so a reviewer execution's
    /// request can be rebuilt as the review step built it.
    /// </summary>
    private sealed class RunPrompts(ReviewRun run, IReadOnlyList<ReviewContextPack> packs, ISet<string> groupNodes, ISet<string> packNodes)
    {
        public ReviewRun Run => run;

        private T? Latest<T>(ISet<string> ids, int iteration) where T : class => ReviewWalk.Output<T>(run.Nodes
            .Where(n => ids.Contains(n.NodeId) && n.Iteration == iteration && n.OutputJson is not null)
            .OrderByDescending(n => n.Sequence).FirstOrDefault());

        /// <summary>A reviewer execution's group and request (null for any other node).</summary>
        public (ReviewGroup? Group, ReviewAgentRequest? Identity) Identity(ReviewNodeExecution node)
        {
            var group = node.ItemKey is { } item ? Latest<GroupOutput>(groupNodes, node.Iteration)?.Groups.FirstOrDefault(g => g.Key == item) : null;
            if (group is null)
                return (null, null);
            var overrides = ReviewRunOverrides.Read(run.RunOverrides);
            var iteration = run.Iterations.FirstOrDefault(i => i.Iteration == node.Iteration);
            var packsOutput = Latest<PacksOutput>(packNodes, node.Iteration);
            var pack = packs.FirstOrDefault(p => p.Iteration == node.Iteration && p.GroupKey == group.Key);
            return (group, new ReviewAgentRequest(run.Id, node.Iteration, iteration?.Round ?? run.Round, group.Key, pack?.Content ?? "", pack?.Hash ?? "",
                group.CheckIds, run.Subject.Repo, run.Subject.PrNumber, iteration?.HeadSha ?? "", ReviewWalk.Output<ReviewerOutput>(node)?.Attempts ?? 1,
                Tier: group.Tier, Host: run.Subject.Host, PackSpans: packsOutput?.Packs.FirstOrDefault(r => r.Group == group.Key && r.Hash == pack?.Hash)?.Spans,
                Chain: group.Chain, ModelProfile: group.Profile, ChainFallbackTier: group.ChainFallback, Transport: overrides?.ReviewerTransport,
                BriefPatches: packsOutput?.BriefPatches, PackCoverage: packsOutput?.Coverage, ToolLoop: overrides?.ReviewerToolLoop)
                { OriginalGroupKey = group.OriginalGroupKey });
        }
    }

    /// <summary>The call records an execution stored (#171), newest attempt first, then in call order.</summary>
    private sealed record ExecutionCalls(ReviewArtifactLocation Location, IReadOnlyList<ReviewArtifactPart> Stored, IReadOnlyList<ReviewModelCallRecord> Records);

    /// <summary><c>GET /api/review-runs/{id}/prompts</c>.</summary>
    public async Task<ReviewFinalPromptsDto> GetRunAsync(Guid runId, CancellationToken ct)
    {
        var view = await config.GetRunAsync(runId, ct);
        var run = await runs.FindRunAsync(reads.ScopeFor(viewer), runId, ReviewRunGraph.Walk, tracked: false, ct) ?? throw reads.RunNotFound(runId);
        return await RunPromptsAsync(view, run, ct);
    }

    /// <summary>The final prompts of <paramref name="run"/>, labelled with its effective configuration <paramref name="view"/> (#178).</summary>
    internal async Task<ReviewFinalPromptsDto> RunPromptsAsync(ReviewEffectiveConfigDto view, ReviewRun run, CancellationToken ct)
    {
        var problems = new List<string>(view.Problems);
        var context = await ReadRunAsync(view, run, ct);
        var origins = new Dictionary<Guid, RunPrompts?> { [run.Id] = context };
        var prompts = new List<ReviewFinalPrompt>();
        foreach (var node in run.Nodes.OrderBy(n => n.Iteration).ThenBy(n => n.Sequence).Take(MaxExecutions))
        {
            var (group, identity) = context.Identity(node);
            var prompt = await ExecutionPromptAsync(view, context, node, group, identity, origins, ct);
            if (prompt is not null)
                prompts.Add(prompt);
        }

        if (run.Nodes.Count > MaxExecutions)
            problems.Add($"Only the first {MaxExecutions} node executions were read.");
        if (artifacts is not { Enabled: true })
            problems.Add("Review artifacts are off (Review:Artifacts): no call was stored, so the reviewer prompts are rebuilt from the stored packs.");
        return new ReviewFinalPromptsDto
        {
            Mode = ReviewFinalPrompts.RunMode, RunId = run.Id, Host = view.Host, Repo = view.Repo, BaseSha = view.BaseSha,
            ConfigHash = view.Hashes.ConfigHash, Layers = view.Layers, Prompts = prompts, Problems = problems.Distinct(StringComparer.Ordinal).ToList(),
            ChangeRequests = await ChangesAsync(run.Id, null, ct),
        };
    }

    private async Task<RunPrompts> ReadRunAsync(ReviewEffectiveConfigDto view, ReviewRun run, CancellationToken ct) =>
        new(run, await store.ContextPacksAsync(run.Id, ct),
            view.Workflow.Nodes.Where(n => n.Run == ReviewWorkflowSteps.GroupChecks).Select(n => n.Id).ToHashSet(StringComparer.Ordinal),
            view.Workflow.Nodes.Where(n => n.Run == ReviewWorkflowSteps.BuildPacks).Select(n => n.Id).ToHashSet(StringComparer.Ordinal));

    /// <summary><c>POST /api/review-config/prompts</c>: the final prompts a run would send now; nothing runs and nothing is stored.</summary>
    public async Task<ReviewFinalPromptsDto> PreviewAsync(ReviewFinalPromptPreviewRequest request, CancellationToken ct) =>
        (await PreviewViewAsync(request.Preview, Groups(request.Groups), request.RunId, ct, null)).Dto;

    /// <summary>The reviewer groups a request names (on the severity rule, at their tier, standard by default).</summary>
    internal static IReadOnlyList<ReviewGroup>? Groups(IReadOnlyList<ReviewFinalPromptGroup>? groups)
    {
        if (groups is { Count: > 50 })
            throw new BadRequestException("A preview takes at most 50 reviewer groups.");
        return groups?.Where(g => !string.IsNullOrWhiteSpace(g.Key))
            .Select(g => new ReviewGroup(g.Key.Trim(), g.CheckIds ?? [], false, g.Tier ?? ReviewGrouping.StandardTier, 0)).ToList();
    }

    /// <summary><c>POST /api/review-config/prompts/diff</c>: two runs, two previews (one may be a candidate), or one of each.</summary>
    public async Task<ReviewFinalPromptDiffDto> DiffAsync(ReviewFinalPromptDiffRequest request, CancellationToken ct)
    {
        var left = await SideAsync(request.Left, "left", ct);
        var right = await SideAsync(request.Right, "right", ct);
        return ReviewFinalPrompts.Diff(left, right);
    }

    private async Task<ReviewFinalPromptsDto> SideAsync(ReviewFinalPromptSide? side, string name, CancellationToken ct) => side switch
    {
        { RunId: { } id, Preview: null } => await GetRunAsync(id, ct),
        { RunId: null, Preview: { } preview } => (await PreviewViewAsync(preview, Groups(side.Groups), side.GroupsFromRun, ct, null)).Dto,
        _ => throw new BadRequestException($"The {name} side needs either runId or preview."),
    };

    /// <summary>
    /// The preview's final prompts and the #178 view they were rendered from. <paramref name="candidate"/> changes the resolved bundles first
    /// (a change request's patch file in its layer). The reviewer groups are <paramref name="groups"/>, else the latest of
    /// <paramref name="groupsFromRun"/>, else every active check grouped as the group step groups them.
    /// </summary>
    internal async Task<(ReviewFinalPromptsDto Dto, ReviewEffectiveConfigDto View)> PreviewViewAsync(ReviewConfigPreviewRequest? preview,
        IReadOnlyList<ReviewGroup>? groups, Guid? groupsFromRun, CancellationToken ct,
        Func<IReadOnlyList<ReviewBundle>, IReadOnlyList<ReviewBundle>>? candidate)
    {
        if (preview is null)
            throw new BadRequestException("A preview is required ({ preview: { repo, baseSha?, prNumber?, ... } }).");
        var view = await config.PreviewAsync(preview, ct, candidate);
        var inputs = view.PromptInputs ?? throw new InvalidOperationException("The preview did not resolve its prompt inputs.");
        var problems = new List<string>(view.Problems);
        var chosen = groups?.ToList() ?? (groupsFromRun is { } runId ? await RunGroupsAsync(runId, ct) : null);
        if (chosen is null)
        {
            var active = inputs.Checks.Where(c => string.Equals(c.Status, "active", StringComparison.OrdinalIgnoreCase)).ToList();
            var settings = policy?.Value ?? new ReviewPolicySettings();
            chosen = ReviewGrouping.Group(active, [], settings.GroupTokenBudget).ToList();
            problems.Add("The reviewer groups are every active check grouped as the group step groups them; a run groups only the checks it selects.");
        }

        var checks = inputs.Checks.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var (briefPatches, _) = ReviewSelectionSteps.AppliedBriefPatches(inputs.PatchSet);
        var prompts = new List<ReviewFinalPrompt>();
        foreach (var group in chosen)
        {
            var missing = group.CheckIds.Where(id => !checks.ContainsKey(id)).ToList();
            var suffix = ReviewSelectionSteps.Suffix(group, checks);
            var pack = ReviewFinalPrompts.GeneratedPlaceholder + suffix + inputs.Instructions.Section;
            var spans = new List<ReviewPromptSpan>
            {
                new("generated-at-run-time", 0, ReviewFinalPrompts.GeneratedPlaceholder.Length),
                new("checks", ReviewFinalPrompts.GeneratedPlaceholder.Length, suffix.Length),
                new("policy", ReviewFinalPrompts.GeneratedPlaceholder.Length + suffix.Length, inputs.Instructions.Section.Length),
            };
            var identity = new ReviewAgentRequest(Guid.Empty, 1, 1, group.Key, pack, ReviewFinalPrompts.Sha(pack), group.CheckIds, view.Repo,
                preview.PrNumber, "(head at run time)", 1, Tier: group.Tier, Host: view.Host, PackSpans: spans, Chain: group.Chain,
                ModelProfile: group.Profile, ChainFallbackTier: group.ChainFallback, BriefPatches: briefPatches)
                { OriginalGroupKey = group.OriginalGroupKey };
            var (system, user, transport, promptSpans) = ReviewFinalPrompts.RenderReviewer(identity, agents.Value);
            var parts = ReviewFinalPrompts.Parts(system, null, ReviewFinalPrompts.SystemLabel(system), user,
                ReviewFinalPrompts.ReviewerSources(view, identity, group.CheckIds), promptSpans);
            prompts.Add(Finish(new ReviewFinalPrompt($"reviewer/{group.Key}", "reviewer", ReviewFinalPrompts.PreviewMode, parts)
            {
                Group = group.Key, CheckIds = group.CheckIds, Transport = transport,
                Problems = missing.Count == 0 ? [] : [$"Checks not in the preview's catalogue: {string.Join(", ", missing)}."],
            }));
        }

        var dto = new ReviewFinalPromptsDto
        {
            Mode = ReviewFinalPrompts.PreviewMode, Host = view.Host, Repo = view.Repo, BaseSha = view.BaseSha, ConfigHash = view.Hashes.ConfigHash,
            Layers = view.Layers, Prompts = prompts, Problems = problems.Distinct(StringComparer.Ordinal).ToList(),
            ChangeRequests = candidate is null ? await ChangesAsync(groupsFromRun, view.Repo, ct) : [],
        };
        return (dto, view);
    }

    /// <summary>The latest reviewer groups of a run the viewer may read.</summary>
    internal async Task<List<ReviewGroup>?> RunGroupsAsync(Guid runId, CancellationToken ct)
    {
        var run = await runs.FindRunAsync(reads.ScopeFor(viewer), runId, ReviewRunGraph.Walk, tracked: false, ct) ?? throw reads.RunNotFound(runId);
        var latest = run.Nodes.Where(n => n.ItemKey is null && n.OutputJson is { } json && json.Contains("\"groups\"", StringComparison.Ordinal))
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence)
            .Select(Groups).FirstOrDefault(o => o is { Groups.Count: > 0 });
        return latest?.Groups.ToList();

        static GroupOutput? Groups(ReviewNodeExecution node)
        {
            try
            {
                return ReviewWalk.Output<GroupOutput>(node);
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// One node execution's final prompt: its first stored call (its request, with the stored prompt spans); for an execution answered
    /// from the model cache (#118), the prompt of the call that first made the answer; else a reviewer's stored prompt, else a reviewer's
    /// prompt rebuilt from its pack; null for a node that made no model call.
    /// </summary>
    private async Task<ReviewFinalPrompt?> ExecutionPromptAsync(ReviewEffectiveConfigDto view, RunPrompts context, ReviewNodeExecution node, ReviewGroup? group,
        ReviewAgentRequest? identity, Dictionary<Guid, RunPrompts?> origins, CancellationToken ct)
    {
        var run = context.Run;
        var key = $"{node.NodeId}{(node.ItemKey is { } item ? "/" + item : "")}{(node.Iteration > 1 ? $"#{node.Iteration}" : "")}";
        var calls = await CallsAsync(run, node, ct);
        if (calls.Records.FirstOrDefault(r => r.RequestPart is not null) is { } first
            && await CallPromptAsync(view, run, node, calls, first, key, group, identity, ct) is { } fromCall)
            return fromCall;

        // GitHub #181 follow-up: an execution answered from the model cache made no call; its prompt is the cache entry's original call's.
        if (node.CacheStatus == ReviewModelCacheOutcome.Hit)
            return await CacheHitPromptAsync(view, context, node, key, group, identity, origins, ct);

        if (identity is null || group is null)
            return null;

        // A transport that keeps no call record (a delegated seat): its stored prompt; else the prompt rebuilt from the stored pack.
        var sources = ReviewFinalPrompts.ReviewerSources(view, identity, group.CheckIds);
        var input = calls.Stored.Where(p => p.Part == "input").OrderByDescending(p => p.Attempt).FirstOrDefault();
        if (input.Part is not null && await artifacts!.ReadAsync(calls.Location, input.Attempt, "input", ct) is { } text)
        {
            var user = ApiReviewAgentRunner.Cut(identity, text, ReviewFinalPrompts.PackStart(text)).Select(s => (s.Text, false, (string?)null)).ToList();
            var spans = await SpansAsync(calls.Location, input.Attempt, text, identity, ct);
            var parts = ReviewFinalPrompts.Parts(null, null, ReviewFinalPrompts.SystemLabel(null), user, sources, spans);
            return Finish(new ReviewFinalPrompt(key, node.NodeId, "input", parts)
            {
                Group = group.Key, ExecutionId = node.Id, Iteration = node.Iteration, Attempt = input.Attempt, CheckIds = group.CheckIds,
                Transport = node.Transport?.ToString(), Model = node.Model, RequestUrl = Url(run.Id, node.Id, input.Attempt, "input"),
                Problems = ["No call record was stored for this reviewer (its transport keeps none); this is the prompt it was given."],
            });
        }

        return Rebuilt(view, node, key, group, identity) is { } rebuilt
            ? rebuilt with
            {
                Problems = ["No call or prompt was stored for this reviewer; this is its prompt rebuilt from the stored pack as its transport builds it now."],
            }
            : null;
    }

    /// <summary>A reviewer's prompt rebuilt from its stored pack as its transport builds it now; null without a pack.</summary>
    private ReviewFinalPrompt? Rebuilt(ReviewEffectiveConfigDto view, ReviewNodeExecution node, string key, ReviewGroup? group, ReviewAgentRequest? identity)
    {
        if (identity is null || group is null || identity.Pack.Length == 0)
            return null;
        var (system, rendered, transport, renderedSpans) = ReviewFinalPrompts.RenderReviewer(identity, agents.Value);
        var rebuilt = ReviewFinalPrompts.Parts(system, null, ReviewFinalPrompts.SystemLabel(system), rendered,
            ReviewFinalPrompts.ReviewerSources(view, identity, group.CheckIds), renderedSpans);
        return Finish(new ReviewFinalPrompt(key, node.NodeId, "reconstructed", rebuilt)
        {
            Group = group.Key, ExecutionId = node.Id, Iteration = node.Iteration, CheckIds = group.CheckIds, Transport = transport, Model = node.Model,
        });
    }

    private static string Url(Guid runId, Guid executionId, int attempt, string part) =>
        $"/api/review-runs/{runId}/executions/{executionId}/artifacts/{part}?attempt={attempt}";

    /// <summary>The call records an execution stored (#171), newest attempt first, then in call order.</summary>
    private async Task<ExecutionCalls> CallsAsync(ReviewRun run, ReviewNodeExecution node, CancellationToken ct)
    {
        var location = ReviewArtifactLocation.For(run, node);
        var stored = artifacts is { Enabled: true } store ? await store.ListAsync(location, ct) : [];
        var records = new List<ReviewModelCallRecord>();
        foreach (var part in stored)
        {
            if (ReviewArtifactParts.TryParseCall(part.Part, out _, out var piece) && piece == "record"
                && ReviewModelCallRecord.Parse(await artifacts!.ReadAsync(location, part.Attempt, part.Part, ct)) is { } record)
                records.Add(record);
        }

        return new ExecutionCalls(location, stored, records.OrderByDescending(r => r.Attempt).ThenBy(r => r.CallSequence).ToList());
    }

    /// <summary>
    /// The final prompt of one stored call of <paramref name="node"/> (its request read into parts): a reviewer's labelled with the layers'
    /// pieces and its prompt spans; a decision's with its state template and each question's source (a System One body decoded field by
    /// field); null when the request is not stored.
    /// </summary>
    private async Task<ReviewFinalPrompt?> CallPromptAsync(ReviewEffectiveConfigDto view, ReviewRun run, ReviewNodeExecution node, ExecutionCalls calls,
        ReviewModelCallRecord call, string key, ReviewGroup? group, ReviewAgentRequest? identity, CancellationToken ct)
    {
        if (call.RequestPart is null || await artifacts!.ReadAsync(calls.Location, call.Attempt, call.RequestPart, ct) is not { } body)
            return null;
        var parsed = ReviewFinalPrompts.Parse(body);
        var labels = call.Kind == "decision" ? await DecisionLabelsAsync(view, node, calls.Location, ct) : null;
        IReadOnlyList<ReviewFinalPromptPart> parts;
        if (parsed.Fields is { } fields)
            parts = ReviewFinalPrompts.DecisionParts(fields, labels ?? await DecisionLabelsAsync(view, node, calls.Location, ct));
        else
        {
            var sources = identity is not null && group is not null ? ReviewFinalPrompts.ReviewerSources(view, identity, group.CheckIds) : [];
            var user = parsed.User.Select(u => (u.Text, u.Breakpoint, (string?)u.Path)).ToList();
            var spans = await SpansAsync(calls.Location, call.Attempt, string.Concat(user.Select(u => u.Text)), identity, ct);
            parts = ReviewFinalPrompts.Parts(parsed.System, parsed.SystemPath, ReviewFinalPrompts.SystemLabel(parsed.System), user, sources, spans, parsed.Turns);
            if (labels is not null)
                parts = ReviewFinalPrompts.LabelDecisionPrompt(parts, labels);
        }

        var records = calls.Records;
        return Finish(new ReviewFinalPrompt(key, node.NodeId, "call-request", parts)
        {
            Group = group?.Key, ExecutionId = node.Id, Iteration = node.Iteration, Attempt = call.Attempt, CallId = call.CallId, CallKind = call.Kind,
            Transport = call.Transport, Dialect = parsed.Dialect, Model = call.ResolvedModel ?? call.Model, CheckIds = group?.CheckIds ?? [],
            MatchesRequest = ReviewFinalPrompts.Matches(body, parts), RequestUrl = Url(run.Id, node.Id, call.Attempt, call.RequestPart), Usage = call.Usage,
            OtherCalls = records.Where(r => r != call).Select(r => new ReviewFinalPromptCall(r.CallId, r.CallSequence, r.Kind, r.ResolvedModel ?? r.Model,
                r.RequestPart is null ? null : Url(run.Id, node.Id, r.Attempt, r.RequestPart))).ToList(),
            Problems = records.Count > 1 ? [$"{records.Count - 1} more call(s) of this execution (later turns or fallbacks) are listed under otherCalls."] : [],
        });
    }

    /// <summary>A decision execution's labels: the state template it rendered (its <c>template-render</c> artifact) and its questions' sources.</summary>
    private async Task<ReviewDecisionLabels> DecisionLabelsAsync(ReviewEffectiveConfigDto view, ReviewNodeExecution node, ReviewArtifactLocation location,
        CancellationToken ct)
    {
        var render = artifacts is { Enabled: true } store ? await store.ReadAsync(location, 1, ReviewArtifactParts.TemplateRender, ct) : null;
        return ReviewFinalPrompts.DecisionLabels(view, node.NodeId, render, decisions?.Value.Categorise);
    }

    /// <summary>
    /// GitHub #181 follow-up: an execution answered from the model cache (#118). Its cache entry names the run, execution and (for a
    /// decision or completion) the call that first made the answer; that call's stored request is the prompt shown, labelled as that
    /// execution's prompt is. When it cannot be read (the entry is gone, the run is out of the viewer's scope, or it kept no call record),
    /// the execution is still listed as a cache hit with what is known; a reviewer's prompt is then rebuilt from this execution's pack.
    /// </summary>
    private async Task<ReviewFinalPrompt> CacheHitPromptAsync(ReviewEffectiveConfigDto view, RunPrompts context, ReviewNodeExecution node, string key,
        ReviewGroup? group, ReviewAgentRequest? identity, Dictionary<Guid, RunPrompts?> origins, CancellationToken ct)
    {
        var cacheKey = node.CacheKey ?? ReviewModelCacheRecord.Read(node.OutputJson)?.Key;
        var entry = cacheKey is not null && caches is not null ? await caches.EntryAsync(cacheKey, ct) : null;
        var (_, made) = ReviewModelCacheRecord.ReadEntry(entry?.Response);
        var origin = made is null ? null : await OriginRunAsync(view, made.RunId, origins, ct);
        var originNode = origin is null || made is null ? null
            : made.ExecutionId is { } id ? origin.Run.Nodes.FirstOrDefault(n => n.Id == id)
            : origin.Run.Nodes.FirstOrDefault(n => n.NodeId == made.NodeId && n.ItemKey == made.ItemKey && n.Iteration == made.Iteration);
        var short12 = cacheKey is { Length: > 12 } ? cacheKey[..12] : cacheKey ?? "(none)";
        var cached = new ReviewFinalPromptCacheOrigin(cacheKey, ReviewFinalPromptCacheOrigin.None)
        {
            CachedAt = entry?.CreatedAt, RunId = origin is null ? null : made!.RunId, ExecutionId = originNode?.Id,
            CallId = origin is null ? null : made!.CallId, NodeId = originNode?.NodeId ?? (origin is null ? null : made!.NodeId),
            ItemKey = originNode?.ItemKey ?? (origin is null ? null : made!.ItemKey), Iteration = originNode?.Iteration ?? (origin is null ? null : made!.Iteration),
        };
        string Where() => $"{cached.NodeId ?? "?"}{(cached.ItemKey is { } i ? "/" + i : "")}#{cached.Iteration?.ToString() ?? "?"}";

        if (origin is not null && originNode is not null)
        {
            var calls = await CallsAsync(origin.Run, originNode, ct);
            var call = made!.CallId is { } callId
                ? calls.Records.FirstOrDefault(r => r.CallId == callId && r.RequestPart is not null)
                : calls.Records.FirstOrDefault(r => r.RequestPart is not null);
            var (originGroup, originIdentity) = origin.Identity(originNode);
            if (call is not null && await CallPromptAsync(view, origin.Run, originNode, calls, call, key, originGroup ?? group, originIdentity ?? identity, ct)
                    is { } prompt)
            {
                return prompt with
                {
                    Source = ReviewFinalPrompt.CacheHitSource, NodeId = node.NodeId, ExecutionId = node.Id, Iteration = node.Iteration,
                    Group = group?.Key ?? prompt.Group, CheckIds = group?.CheckIds ?? prompt.CheckIds, Usage = null, OtherCalls = [],
                    CacheOrigin = cached with { PromptFrom = ReviewFinalPromptCacheOrigin.OriginCall, CallId = call.CallId },
                    Problems =
                    [
                        $"Cache hit (#118, key {short12}): no call was made; this is the prompt of the call that first made the answer, in run {made.RunId}"
                        + $" ({Where()}, call {call.CallId}{(made.CallId is null ? "; the entry names no call, so this is that execution's first call" : "")})"
                        + $"{(entry is null ? "" : $", cached {entry.CreatedAt:u}")}.",
                    ],
                };
            }
        }

        var reason = entry is null
            ? $"Cache hit (#118, key {short12}): no call was made, and the cache entry is no longer stored, so the run that made the answer is unknown."
            : made is null
                ? $"Cache hit (#118, key {short12}): no call was made, and the cache entry does not name the run that made the answer (stored before #136)."
                : origin is null
                    ? $"Cache hit (#118, key {short12}): no call was made; the prompt is from a run that is gone or that you cannot read."
                    : $"Cache hit (#118, key {short12}): no call was made; prompt from run {made.RunId} ({Where()}), which kept no call record for it"
                      + " (Review:Artifacts off, pull request text excluded, or its artifacts pruned).";
        if (Rebuilt(view, node, key, group, identity) is { } rebuilt)
            return rebuilt with
            {
                Source = ReviewFinalPrompt.CacheHitSource, CacheOrigin = cached with { PromptFrom = ReviewFinalPromptCacheOrigin.Reconstructed },
                Problems = [reason, "This is the reviewer's prompt rebuilt from this execution's stored pack as its transport builds it now."],
            };
        return Finish(new ReviewFinalPrompt(key, node.NodeId, ReviewFinalPrompt.CacheHitSource, [])
        {
            Group = group?.Key, ExecutionId = node.Id, Iteration = node.Iteration, CheckIds = group?.CheckIds ?? [], Transport = node.Transport?.ToString(),
            Model = node.Model, CacheOrigin = cached, Problems = [reason],
        });
    }

    /// <summary>The run a cache entry was made in, read for its prompts; null when it is gone, out of the viewer's scope, or past the limit.</summary>
    private async Task<RunPrompts?> OriginRunAsync(ReviewEffectiveConfigDto view, Guid runId, Dictionary<Guid, RunPrompts?> origins, CancellationToken ct)
    {
        if (origins.TryGetValue(runId, out var known))
            return known;
        if (origins.Count > MaxOriginRuns)
            return null;
        var run = await runs.FindRunAsync(reads.ScopeFor(viewer), runId, ReviewRunGraph.Walk, tracked: false, ct);
        return origins[runId] = run is null ? null : await ReadRunAsync(view, run, ct);
    }

    /// <summary>The prompt spans stored with a call's prompt (when the stored prompt is the request's text), else computed from the pack.</summary>
    private async Task<IReadOnlyList<ReviewPromptSpan>?> SpansAsync(ReviewArtifactLocation location, int attempt, string text, ReviewAgentRequest? identity,
        CancellationToken ct)
    {
        if (artifacts is { Enabled: true } store && await store.ReadAsync(location, attempt, "input", ct) == text
            && await store.ReadAsync(location, attempt, ReviewArtifactParts.PromptSpans, ct) is { } map)
        {
            try
            {
                if (JsonNode.Parse(map)?["spans"] is JsonArray list)
                    return list.OfType<JsonObject>().Select(s => new ReviewPromptSpan(s["source"]?.GetValue<string>() ?? "",
                        s["start"]?.GetValue<int>() ?? 0, s["length"]?.GetValue<int>() ?? 0)).ToList();
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
            {
            }
        }

        return identity is { Pack.Length: > 0 } ? CliReviewAgentRunner.PromptSpans(identity, text, ReviewFinalPrompts.PackStart(text)) : null;
    }

    private static ReviewFinalPrompt Finish(ReviewFinalPrompt prompt) => prompt with
    {
        Tokens = prompt.Parts.Sum(p => p.Tokens), Hash = ReviewFinalPrompts.Sha(prompt.Text),
    };

    /// <summary>The change requests recorded for a run, or for a repo (newest first).</summary>
    internal async Task<IReadOnlyList<ReviewPromptChangeDto>> ChangesAsync(Guid? runId, string? repo, CancellationToken ct)
    {
        if (runId is null && repo is null)
            return [];
        return (await store.ChangeRequestsAsync(runId, repo, ct)).Select(ReviewPromptChangeDto.From).ToList();
    }
}
