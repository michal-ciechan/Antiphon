using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #181: the final prompt of every node, down to the text sent, each piece labelled with its source. A run's prompts are read from
/// its stored calls (#171: each call's exact request; else the stored prompt a transport kept; else rebuilt from the stored pack as the
/// transport builds it) and labelled with the run's effective configuration (#178: the layer, file and commit of each brief section, check
/// and reviewer instructions segment). A preview renders what a run would send now, from #178's preview, with the run's generated text
/// (the PR, the diff, the context plan) as a placeholder. A diff compares two of either.
/// </summary>
public sealed class ReviewFinalPromptService(
    AppDbContext db,
    IReviewStore runs,
    ReviewReadScope reads,
    ReviewViewer viewer,
    ReviewEffectiveConfigService config,
    IOptions<ReviewAgentSettings> agents,
    IOptions<ReviewPolicySettings>? policy = null,
    IReviewArtifactStore? artifacts = null)
{
    /// <summary>At most this many node executions of a run are read for their calls.</summary>
    public const int MaxExecutions = 400;

    /// <summary><c>GET /api/review-runs/{id}/prompts</c>.</summary>
    public async Task<ReviewFinalPromptsDto> GetRunAsync(Guid runId, CancellationToken ct)
    {
        var view = await config.GetRunAsync(runId, ct);
        var run = await runs.FindRunAsync(reads.ScopeFor(viewer), runId, ReviewRunGraph.Walk, tracked: false, ct) ?? throw reads.RunNotFound(runId);
        var problems = new List<string>(view.Problems);
        var packs = await db.ReviewContextPacks.AsNoTracking().Where(p => p.RunId == runId).ToListAsync(ct);
        var overrides = ReviewRunOverrides.Read(run.RunOverrides);
        var groupNodes = view.Workflow.Nodes.Where(n => n.Run == ReviewWorkflowSteps.GroupChecks).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var packNodes = view.Workflow.Nodes.Where(n => n.Run == ReviewWorkflowSteps.BuildPacks).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        T? Latest<T>(ISet<string> ids, int iteration) where T : class => ReviewWalk.Output<T>(run.Nodes
            .Where(n => ids.Contains(n.NodeId) && n.Iteration == iteration && n.OutputJson is not null)
            .OrderByDescending(n => n.Sequence).FirstOrDefault());

        var prompts = new List<ReviewFinalPrompt>();
        foreach (var node in run.Nodes.OrderBy(n => n.Iteration).ThenBy(n => n.Sequence).Take(MaxExecutions))
        {
            var group = node.ItemKey is { } item ? Latest<GroupOutput>(groupNodes, node.Iteration)?.Groups.FirstOrDefault(g => g.Key == item) : null;
            ReviewAgentRequest? identity = null;
            if (group is not null)
            {
                var iteration = run.Iterations.FirstOrDefault(i => i.Iteration == node.Iteration);
                var packsOutput = Latest<PacksOutput>(packNodes, node.Iteration);
                var pack = packs.FirstOrDefault(p => p.Iteration == node.Iteration && p.GroupKey == group.Key);
                identity = new ReviewAgentRequest(run.Id, node.Iteration, iteration?.Round ?? run.Round, group.Key, pack?.Content ?? "", pack?.Hash ?? "",
                    group.CheckIds, run.Subject.Repo, run.Subject.PrNumber, iteration?.HeadSha ?? "", ReviewWalk.Output<ReviewerOutput>(node)?.Attempts ?? 1,
                    Tier: group.Tier, Host: run.Subject.Host, PackSpans: packsOutput?.Packs.FirstOrDefault(r => r.Group == group.Key && r.Hash == pack?.Hash)?.Spans,
                    Chain: group.Chain, ModelProfile: group.Profile, ChainFallbackTier: group.ChainFallback, Transport: overrides?.ReviewerTransport,
                    BriefPatches: packsOutput?.BriefPatches);
            }

            var prompt = await ExecutionPromptAsync(view, run, node, group, identity, ct);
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
                ModelProfile: group.Profile, ChainFallbackTier: group.ChainFallback, BriefPatches: briefPatches);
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
    /// One node execution's final prompt: its first stored call (its request, with the stored prompt spans), else a reviewer's stored prompt,
    /// else a reviewer's prompt rebuilt from its pack; null for a node that made no model call.
    /// </summary>
    private async Task<ReviewFinalPrompt?> ExecutionPromptAsync(ReviewEffectiveConfigDto view, ReviewRun run, ReviewNodeExecution node, ReviewGroup? group,
        ReviewAgentRequest? identity, CancellationToken ct)
    {
        var key = $"{node.NodeId}{(node.ItemKey is { } item ? "/" + item : "")}{(node.Iteration > 1 ? $"#{node.Iteration}" : "")}";
        var sources = identity is not null && group is not null ? ReviewFinalPrompts.ReviewerSources(view, identity, group.CheckIds) : [];
        var location = ReviewArtifactLocation.For(run, node);
        var stored = artifacts is { Enabled: true } store ? await store.ListAsync(location, ct) : [];
        var records = new List<ReviewModelCallRecord>();
        foreach (var part in stored)
        {
            if (ReviewArtifactParts.TryParseCall(part.Part, out _, out var piece) && piece == "record"
                && ReviewModelCallRecord.Parse(await artifacts!.ReadAsync(location, part.Attempt, part.Part, ct)) is { } record)
                records.Add(record);
        }

        records = records.OrderByDescending(r => r.Attempt).ThenBy(r => r.CallSequence).ToList();
        string Url(int attempt, string part) => $"/api/review-runs/{run.Id}/executions/{node.Id}/artifacts/{part}?attempt={attempt}";
        var first = records.FirstOrDefault(r => r.RequestPart is not null);
        if (first is not null && await artifacts!.ReadAsync(location, first.Attempt, first.RequestPart!, ct) is { } body)
        {
            var parsed = ReviewFinalPrompts.Parse(body);
            var user = parsed.User.Select(u => (u.Text, u.Breakpoint, (string?)u.Path)).ToList();
            var spans = await SpansAsync(location, first.Attempt, string.Concat(user.Select(u => u.Text)), identity, ct);
            var parts = ReviewFinalPrompts.Parts(parsed.System, parsed.SystemPath, ReviewFinalPrompts.SystemLabel(parsed.System), user, sources, spans, parsed.Turns);
            return Finish(new ReviewFinalPrompt(key, node.NodeId, "call-request", parts)
            {
                Group = group?.Key, ExecutionId = node.Id, Iteration = node.Iteration, Attempt = first.Attempt, CallId = first.CallId, CallKind = first.Kind,
                Transport = first.Transport, Dialect = parsed.Dialect, Model = first.ResolvedModel ?? first.Model, CheckIds = group?.CheckIds ?? [],
                MatchesRequest = ReviewFinalPrompts.Matches(body, parts), RequestUrl = Url(first.Attempt, first.RequestPart!), Usage = first.Usage,
                OtherCalls = records.Where(r => r != first).Select(r => new ReviewFinalPromptCall(r.CallId, r.CallSequence, r.Kind, r.ResolvedModel ?? r.Model,
                    r.RequestPart is null ? null : Url(r.Attempt, r.RequestPart))).ToList(),
                Problems = records.Count > 1 ? [$"{records.Count - 1} more call(s) of this execution (later turns or fallbacks) are listed under otherCalls."] : [],
            });
        }

        if (identity is null || group is null)
            return null;

        // A transport that keeps no call record (a delegated seat): its stored prompt; else the prompt rebuilt from the stored pack.
        var input = stored.Where(p => p.Part == "input").OrderByDescending(p => p.Attempt).FirstOrDefault();
        if (input.Part is not null && await artifacts!.ReadAsync(location, input.Attempt, "input", ct) is { } text)
        {
            var user = ApiReviewAgentRunner.Cut(identity, text, ReviewFinalPrompts.PackStart(text)).Select(s => (s.Text, false, (string?)null)).ToList();
            var spans = await SpansAsync(location, input.Attempt, text, identity, ct);
            var parts = ReviewFinalPrompts.Parts(null, null, ReviewFinalPrompts.SystemLabel(null), user, sources, spans);
            return Finish(new ReviewFinalPrompt(key, node.NodeId, "input", parts)
            {
                Group = group.Key, ExecutionId = node.Id, Iteration = node.Iteration, Attempt = input.Attempt, CheckIds = group.CheckIds,
                Transport = node.Transport?.ToString(), Model = node.Model, RequestUrl = Url(input.Attempt, "input"),
                Problems = ["No call record was stored for this reviewer (its transport keeps none); this is the prompt it was given."],
            });
        }

        if (identity.Pack.Length == 0)
            return null;
        var (system, rendered, transport, renderedSpans) = ReviewFinalPrompts.RenderReviewer(identity, agents.Value);
        var rebuilt = ReviewFinalPrompts.Parts(system, null, ReviewFinalPrompts.SystemLabel(system), rendered, sources, renderedSpans);
        return Finish(new ReviewFinalPrompt(key, node.NodeId, "reconstructed", rebuilt)
        {
            Group = group.Key, ExecutionId = node.Id, Iteration = node.Iteration, CheckIds = group.CheckIds, Transport = transport, Model = node.Model,
            Problems = ["No call or prompt was stored for this reviewer; this is its prompt rebuilt from the stored pack as its transport builds it now."],
        });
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
        var query = db.ReviewPromptChangeRequests.AsNoTracking();
        query = runId is { } id ? query.Where(r => r.RunId == id) : query.Where(r => r.Repo == repo);
        return (await query.OrderByDescending(r => r.CreatedAt).Take(50).ToListAsync(ct)).Select(ReviewPromptChangeDto.From).ToList();
    }
}
