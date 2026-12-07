using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #160: one stored policy layer (or one of its revisions).</summary>
public sealed record ReviewPolicyLayerDto(string Scope, string Key, int Revision, JsonObject? Policy, string UpdatedBy, DateTime UpdatedAt,
    string? Reason, bool Deleted);

/// <summary>GitHub #160: <c>PUT /api/review-policy/layers/{scope}/{key}</c>: the layer's whole policy and why it changed.</summary>
public sealed record ReviewPolicyLayerWriteRequest(JsonObject? Policy, string? Reason = null);

/// <summary>
/// GitHub #160: <c>POST /api/review-policy/preview</c>: the policy a run of <see cref="Repo"/> would get with this team and
/// workflow graph, the repo file at <see cref="BaseSha"/> (or <see cref="RepoPolicyYaml"/> inline) and these overrides.
/// </summary>
public sealed record ReviewPolicyPreviewRequest(string Repo, ReviewHost Host = ReviewHost.GitHub, string? Team = null, string? WorkflowName = null,
    Guid? WorkflowRevisionId = null, string? BaseSha = null, string? RepoPolicyYaml = null, IReadOnlyList<string>? ChangedPaths = null,
    JsonObject? PolicyOverrides = null);

/// <summary>
/// GitHub #160: <c>GET /api/review-runs/{id}/policy</c>: the run's effective policy; <see cref="Stamped"/> false for an older run. GitHub
/// #196: <see cref="RiskTier"/> is the risk tier stamped on the run, null when none was declared.
/// </summary>
public sealed record ReviewRunPolicyDto(Guid RunId, bool Stamped, string Hash, string Source, JsonObject Policy, IReadOnlyList<ReviewPolicyValue> Values,
    IReadOnlyList<ReviewPolicyAppliedLayer> Layers, IReadOnlyList<string> Warnings, ReviewRiskTierOutcome? RiskTier = null);

/// <summary>
/// GitHub #160: the review policy layers API: stored org, team and graph layers with revisions (who, when, why) and diffs,
/// the effective policy of a run, and a preview for a repo, team and graph. Org and graph layers, and lowering a gate in a
/// team layer or a run's overrides, need a policy administrator (instance-wide access, on <c>Review:WorkflowEditors</c> when
/// set, not a BYOA key); a team's members may write its layer within the instance guards.
/// </summary>
public sealed class ReviewPolicyService(
    ReviewPolicyResolver resolver,
    IReviewPolicyStore store,
    IReviewStore runs,
    ReviewReadScope reads,
    ReviewViewer viewer,
    TimeProvider time,
    ReviewTriggerSnapshot? triggers = null,
    Layers.ReviewLayerResolver? layerResolver = null)
{
    public static bool IsPolicyAdmin(ReviewReadScope reads, ReviewViewer viewer) => ReviewService.IsCredentialAdmin(reads, viewer);

    public async Task<IReadOnlyList<ReviewPolicyLayerDto>> ListLayersAsync(CancellationToken ct) =>
        (await store.ListAsync(ct)).Select(ToDto).ToList();

    public async Task<ReviewPolicyLayerDto> GetLayerAsync(string scope, string key, CancellationToken ct)
    {
        (scope, key) = Normalize(scope, key);
        return await store.FindAsync(scope, key, ct) is { } layer ? ToDto(layer) : throw new NotFoundException("Review policy layer", $"{scope}/{key}");
    }

    public async Task<IReadOnlyList<ReviewPolicyLayerDto>> RevisionsAsync(string scope, string key, CancellationToken ct)
    {
        (scope, key) = Normalize(scope, key);
        return (await store.RevisionsAsync(scope, key, ct))
            .Select(r => new ReviewPolicyLayerDto(scope, key, r.Revision, Parse(r.PolicyJson), r.UpdatedBy, r.UpdatedAt, r.Reason, r.Deleted)).ToList();
    }

    /// <summary>What changed from revision <paramref name="from"/> (default: the one before <paramref name="to"/>) to <paramref name="to"/> (default: the latest).</summary>
    public async Task<IReadOnlyList<ReviewPolicyDiffEntry>> DiffAsync(string scope, string key, int? from, int? to, CancellationToken ct)
    {
        (scope, key) = Normalize(scope, key);
        var revisions = await store.RevisionsAsync(scope, key, ct);
        if (revisions.Count == 0)
            throw new NotFoundException("Review policy layer", $"{scope}/{key}");
        var after = to is { } t ? revisions.FirstOrDefault(r => r.Revision == t) : revisions[0];
        if (after is null)
            throw new NotFoundException("Review policy layer revision", $"{scope}/{key}@{to}");
        var before = revisions.FirstOrDefault(r => r.Revision == (from ?? after.Revision - 1));
        if (from is not null && before is null)
            throw new NotFoundException("Review policy layer revision", $"{scope}/{key}@{from}");
        return ReviewPolicyLayering.Diff(before is null || before.Deleted ? new JsonObject() : Parse(before.PolicyJson),
            after.Deleted ? new JsonObject() : Parse(after.PolicyJson));
    }

    public async Task<ReviewPolicyLayerDto> WriteLayerAsync(string scope, string key, ReviewPolicyLayerWriteRequest request, CancellationToken ct)
    {
        (scope, key) = Normalize(scope, key);
        if (request.Policy is not { } policy)
            throw new BadRequestException("A policy object is required (send {} for an empty layer, or DELETE to remove it).");
        if (request.Reason is { Length: > 1000 })
            throw new BadRequestException("The reason is at most 1,000 characters.");
        var admin = await RequireWriteAsync(scope, key, ct);
        // The candidate must hold over the instance policy: schema, value checks, the instance guards, and (for a team member who
        // is not an administrator) no lowered gate. Each run checks the layer again against its repo.
        // GitHub #179: a team or graph layer sits below the org bundle, so the org bundle's policy and its layer.yaml guards apply too; a
        // value a guard refuses is a 400 naming the guard and the layer that set it.
        var above = new List<ReviewPolicyLayerInput>();
        if (scope != ReviewPolicyLayering.OrgLayer && layerResolver is not null && await layerResolver.OrgBundleAsync([], ct) is { } org)
            above.AddRange(ReviewPolicyResolver.BundleLayers(org, ReviewPolicyLayering.OrgLayer, [], []));
        ReviewPolicyLayering.Resolve(resolver.Instance, null,
            [.. above, new ReviewPolicyLayerInput(scope, key, policy, Strict: true, MayLowerGates: admin, Detail: $"{scope} {key}")]);
        var written = await store.WriteAsync(scope, key, policy.ToJsonString(), viewer.Login, request.Reason?.Trim(), time.GetUtcNow().UtcDateTime, ct);
        return ToDto(written!);
    }

    public async Task DeleteLayerAsync(string scope, string key, string? reason, CancellationToken ct)
    {
        (scope, key) = Normalize(scope, key);
        // Removing a layer only falls back to the layers below it, never below the instance guards.
        await RequireWriteAsync(scope, key, ct);
        if (await store.WriteAsync(scope, key, null, viewer.Login, reason?.Trim(), time.GetUtcNow().UtcDateTime, ct) is null)
            throw new NotFoundException("Review policy layer", $"{scope}/{key}");
    }

    public Task<ReviewResolvedPolicy> PreviewAsync(ReviewPolicyPreviewRequest request, CancellationToken ct)
    {
        if (request.Repo?.Trim().Split('/') is not [{ Length: > 0 }, { Length: > 0 }])
            throw new BadRequestException("Repo must be owner/name.");
        if (request.BaseSha is not null && !reads.HasInstanceScope(viewer))
            throw new ForbiddenException("Reading the repo policy file needs instance-wide review access; send repoPolicyYaml instead.",
                "review_instance_scope_required");
        return resolver.ResolveAsync(new ReviewPolicyResolver.Context(request.Host, request.Repo.Trim(), BaseSha: request.BaseSha?.Trim(),
            ChangedPaths: request.ChangedPaths, WorkflowName: request.WorkflowName, WorkflowRevisionId: request.WorkflowRevisionId,
            RunOverrides: request.PolicyOverrides, MayLowerGates: IsPolicyAdmin(reads, viewer), Team: request.Team,
            RepoFileContent: request.RepoPolicyYaml), ct);
    }

    public async Task<ReviewRunPolicyDto> GetRunPolicyAsync(Guid runId, CancellationToken ct)
    {
        var run = await runs.FindRunAsync(reads.ScopeFor(viewer), runId, ReviewRunGraph.Subject, tracked: false, ct)
            ?? throw reads.RunNotFound(runId);
        if (ReviewPolicyLayering.ReadStamp(run.EffectivePolicy) is { } stamp)
            return new(run.Id, true, run.PolicyHash ?? stamp.Hash, stamp.Source, stamp.Policy, stamp.Values, stamp.Layers, stamp.Warnings, stamp.RiskTier);
        // A run from before GitHub #160 has no stamp: show the instance policy it reads (default and instance layers).
        var current = ReviewPolicyLayering.Resolve(resolver.Instance, run.Subject.Repo, []);
        return new(run.Id, false, current.Hash, current.Source, current.Policy, current.Values, current.Layers,
            ["This run has no policy stamp (created before GitHub #160); this is the instance policy it reads now."]);
    }


    /// <summary>Whether the viewer may write this layer, and whether they are a policy administrator (who may lower gates).</summary>
    private async Task<bool> RequireWriteAsync(string scope, string key, CancellationToken ct)
    {
        if (IsPolicyAdmin(reads, viewer))
            return true;
        if (scope == ReviewPolicyLayering.TeamLayer && viewer.ByoaKeyId is null && triggers is not null
            && await triggers.IsTeamMemberAsync(new Settings.ReviewPollingRepo { Repo = key }, key, viewer.Login, ct))
            return false;
        throw new ForbiddenException(scope == ReviewPolicyLayering.TeamLayer
            ? "A team policy layer needs a member of the team or a review policy administrator."
            : "Org and graph policy layers need a review policy administrator (instance-wide access, on Review:WorkflowEditors).",
            "review_policy_admin_required");
    }

    private static (string Scope, string Key) Normalize(string scope, string key)
    {
        scope = (scope ?? "").Trim().ToLowerInvariant();
        key = Uri.UnescapeDataString(key ?? "").Trim();
        if (!ReviewPolicyLayering.StoredScopes.Contains(scope))
            throw new BadRequestException("Scope must be org, team or graph.");
        key = scope switch
        {
            ReviewPolicyLayering.TeamLayer => ReviewTriggerSnapshot.NormalizeTeam(key) ?? throw new BadRequestException("A team key is org/team."),
            ReviewPolicyLayering.OrgLayer when key.Length > 0 && !key.Contains('/') => key.ToLowerInvariant(),
            ReviewPolicyLayering.GraphLayer when key.Length is > 0 and <= 200 => Guid.TryParse(key, out var id) ? id.ToString() : key,
            _ => throw new BadRequestException(scope == ReviewPolicyLayering.OrgLayer
                ? "An org key is the repository owner."
                : "A graph key is a workflow name or a workflow revision id."),
        };
        return (scope, key);
    }

    private static ReviewPolicyLayerDto ToDto(ReviewPolicyLayer layer) =>
        new(layer.Scope, layer.Key, layer.Revision, layer.Deleted ? null : Parse(layer.PolicyJson), layer.UpdatedBy, layer.UpdatedAt, layer.Reason,
            layer.Deleted);

    private static JsonObject? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
