using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #160: one stored policy layer (or one of its revisions).</summary>
public sealed record ReviewPolicyLayerDto(string Scope, string Key, int Revision, JsonObject? Policy, string UpdatedBy, DateTime UpdatedAt,
    string? Reason, bool Deleted)
{
    /// <summary>
    /// GitHub #160 follow-up: with <c>Review:Layers:PolicyEdits</c> <c>pull-request</c>, the bundle that owns this org or team layer: runs
    /// read its <c>policy.yaml</c>, and this stored copy is the policy editor's. Null when the stored layer is a layer of its own.
    /// </summary>
    public ReviewPolicyBundleEdit? Bundle { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewActivationHold? Activation { get; init; }
}

/// <summary>
/// GitHub #160 follow-up: the bundle file a stored org or team layer is written to (<see cref="Repo"/>, <see cref="Path"/> on
/// <see cref="BaseRef"/>, the default branch when null; <see cref="BundleSha"/> the commit the edit was made against), and the pull
/// request a write opened there (null fields before any write, or when the file already held the policy).
/// </summary>
public sealed record ReviewPolicyBundleEdit(string Repo, string Path, string? BaseRef, string? BundleSha = null, int? PullRequestNumber = null,
    string? PullRequestUrl = null, string? Branch = null, string? Note = null);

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
/// GitHub #160 follow-up: with <c>Review:Layers:PolicyEdits</c> <c>pull-request</c>, an org or team layer whose bundle is configured lives
/// in the bundle repo: a write is checked the same way, then opens a pull request on the bundle writing its <c>policy.yaml</c>
/// <c>policy:</c> section, and the stored revision (who, when, why and the pull request) is the editor's copy, which runs do not read.
/// </summary>
public sealed class ReviewPolicyService(
    ReviewPolicyResolver resolver,
    IReviewPolicyStore store,
    IReviewStore runs,
    ReviewReadScope reads,
    ReviewViewer viewer,
    TimeProvider time,
    ReviewTriggerSnapshot? triggers = null,
    Layers.ReviewLayerResolver? layerResolver = null,
    CodeHostRouter? router = null,
    IOptions<ReviewSettings>? settings = null,
    ReviewActivationEvalGate? activation = null)
{
    public static bool IsPolicyAdmin(ReviewReadScope reads, ReviewViewer viewer) => ReviewService.IsCredentialAdmin(reads, viewer);

    public async Task<IReadOnlyList<ReviewPolicyLayerDto>> ListLayersAsync(CancellationToken ct) =>
        (await store.ListAsync(ct)).Select(l => ToDto(l) with { Bundle = BundleOf(l.Scope, l.Key) }).ToList();

    public async Task<ReviewPolicyLayerDto> GetLayerAsync(string scope, string key, CancellationToken ct)
    {
        (scope, key) = Normalize(scope, key);
        return await store.FindAsync(scope, key, ct) is { } layer
            ? ToDto(layer) with { Bundle = BundleOf(scope, key) }
            : throw new NotFoundException("Review policy layer", $"{scope}/{key}");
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
        if (settings?.Value.Layers?.PolicyBundle(scope, key) is { } bundle)
            return await ProposeAsync(scope, key, policy, request.Reason?.Trim(), bundle, ct);
        var policyJson = policy.ToJsonString();
        if (activation is { Enabled: true }
            && await activation.HoldPolicyAsync(scope, key, policyJson, request.Reason?.Trim(), viewer.Login, ct) is { } hold)
        {
            return new ReviewPolicyLayerDto(scope, key, 0, policy, viewer.Login, hold.At, request.Reason?.Trim(), false)
            {
                Activation = hold,
            };
        }
        var written = await store.WriteAsync(scope, key, policyJson, viewer.Login, request.Reason?.Trim(), time.GetUtcNow().UtcDateTime, ct);
        return ToDto(written!);
    }

    /// <summary>
    /// GitHub #160 follow-up: the org or team layer as a pull request on its bundle: the bundle's <c>policy.yaml</c> (read at the tip of the
    /// bundle's ref, else at its pinned commit) with its <c>policy:</c> section set to <paramref name="policy"/> and its other sections kept,
    /// on a new branch from the bundle's ref. The stored revision keeps who, when and why, with the pull request's link; a file that already
    /// holds the policy opens nothing. A pinned bundle reads the change once its pin is moved to the merged commit.
    /// </summary>
    private async Task<ReviewPolicyLayerDto> ProposeAsync(string scope, string key, JsonObject policy, string? reason,
        ReviewBundleSourceSettings bundle, CancellationToken ct)
    {
        if (router is null || string.IsNullOrWhiteSpace(bundle.Repo))
            throw new BadRequestException($"The {scope} layer {key} lives in its bundle, which names no repo the code host can open a pull request on.",
                "review_policy_edit_no_host");
        var edit = BundleOf(scope, key)!;
        CodeHostBinding binding;
        try
        {
            binding = router.Resolve(bundle.Host, edit.Repo, null, null, null);
        }
        catch (CodeHostException ex)
        {
            throw new BadRequestException($"No code host serves {edit.Repo}: {ex.Message}", "review_policy_edit_no_host");
        }

        if (!binding.Host.Capabilities.CanOpenPullRequests)
            throw new BadRequestException($"The code host of {edit.Repo} cannot open pull requests; edit {edit.Path} in the bundle repo.",
                "review_policy_edit_no_host");

        // The file as it stands where the pull request starts: the ref's tip (a floating or pinned bundle with a ref), else the pin.
        string? sha = null;
        string? current = null;
        if (binding.Host.Capabilities.CanReadFiles)
        {
            try
            {
                // GitHub #177 follow-up: the ref's commit, never the branch name a host may echo back.
                sha = edit.BaseRef is { } baseRef ? await Checks.ReviewSources.CommitAtAsync(binding, baseRef, ct) ?? baseRef : bundle.Sha?.Trim();
            }
            catch (CodeHostException ex)
            {
                throw new BadRequestException($"The bundle's ref {edit.BaseRef} on {edit.Repo} could not be read: {ex.Message}", "review_policy_edit_failed");
            }

            if (sha is { Length: > 0 })
            {
                try
                {
                    current = await binding.Host.ReadFileAsync(binding.Target, sha, edit.Path, ct);
                }
                catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Unsupported or CodeHostFailureKind.TooLarge)
                {
                    current = null;
                }
            }
        }

        string text;
        try
        {
            text = ReviewPolicyBundleFile.WithPolicy(current, policy,
                $"Review policy of the {scope} layer {key} (GitHub #160). The policy: section is written by Antiphon's policy editor; review it here.");
        }
        catch (FormatException ex)
        {
            throw new BadRequestException(ex.Message, "review_policy_edit_failed");
        }

        var now = time.GetUtcNow().UtcDateTime;
        if (current is not null && text.ReplaceLineEndings("\n") == current.ReplaceLineEndings("\n"))
        {
            var same = await store.WriteAsync(scope, key, policy.ToJsonString(), viewer.Login, reason, now, ct);
            return ToDto(same!) with { Bundle = edit with { BundleSha = sha, Note = $"{edit.Path} already holds this policy; no pull request was opened." } };
        }

        var before = ReviewTriggerRepoFile.ParsePolicy(current).Policy ?? new JsonObject();
        var changes = ReviewPolicyLayering.Diff(before, policy);
        var slug = Regex.Replace(key.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        var branch = $"antiphon/policy-{scope}-{(slug.Length > 40 ? slug[..40] : slug)}-{Guid.NewGuid().ToString("N")[..8]}";
        var body = new StringBuilder()
            .AppendLine($"A review policy change of the {scope} layer `{key}`, made in Antiphon's policy editor (GitHub #160) by {viewer.Login}.").AppendLine()
            .AppendLine($"**Why:** {(string.IsNullOrWhiteSpace(reason) ? "(no reason given)" : reason)}").AppendLine()
            .AppendLine($"**File:** `{edit.Path}` (only its `policy:` section changes).").AppendLine()
            .AppendLine("| Path | Before | After |").AppendLine("|---|---|---|");
        foreach (var change in changes.Take(200))
            body.AppendLine($"| `{change.Path}` | {Cell(change.Before)} | {Cell(change.After)} |");
        if (changes.Count > 200)
            body.AppendLine($"| ... | {changes.Count - 200} more | |");
        body.AppendLine().AppendLine(bundle.Sha is { Length: > 0 }
            ? $"The bundle is pinned (`Review:Layers` `Sha` {Layers.ReviewBundle.Short(bundle.Sha.Trim())}): runs read this change once the pin moves to the merged commit."
            : $"The bundle floats on `{edit.BaseRef}`: runs read this change once it is merged.");
        CodeHostOpenedPullRequest opened;
        try
        {
            opened = await binding.Host.OpenPullRequestAsync(binding.Target, new CodeHostPullRequestDraft(branch, edit.BaseRef,
                $"Review policy: {scope} {key}", body.ToString().ReplaceLineEndings("\n"),
                new Dictionary<string, string>(StringComparer.Ordinal) { [edit.Path] = text },
                $"review policy: {scope} {key}{(string.IsNullOrWhiteSpace(reason) ? "" : $" ({(reason.Length > 60 ? reason[..60] : reason)})")}"), ct);
        }
        catch (CodeHostException ex)
        {
            throw new BadRequestException($"Opening the pull request on {edit.Repo} failed: {ex.Message}", "review_policy_edit_failed");
        }

        // The revision keeps who, when and why, with the pull request: the history is the bundle's, this is the editor's record of it.
        var link = $" (pull request {opened.Url ?? $"{edit.Repo}#{opened.Number}"})";
        var recorded = (reason ?? "").Length + link.Length > 1000 ? reason![..(1000 - link.Length)] + link : (reason ?? "proposed") + link;
        var written = await store.WriteAsync(scope, key, policy.ToJsonString(), viewer.Login, recorded, now, ct);
        return ToDto(written!) with
        {
            Bundle = edit with { BundleSha = sha, PullRequestNumber = opened.Number, PullRequestUrl = opened.Url, Branch = opened.Branch },
        };

        static string Cell(JsonNode? value) => value is null ? "(unset)" : $"`{value.ToJsonString().Replace("|", "\\|", StringComparison.Ordinal)}`";
    }

    /// <summary>GitHub #160 follow-up: the bundle file that owns a stored org or team layer (pull-request policy edits), or null.</summary>
    private ReviewPolicyBundleEdit? BundleOf(string scope, string key)
    {
        if (settings?.Value.Layers?.PolicyBundle(scope, key) is not { } bundle || string.IsNullOrWhiteSpace(bundle.Repo))
            return null;
        var root = scope == ReviewPolicyLayering.OrgLayer ? Layers.ReviewBundleLayout.Root(bundle.Path) : Layers.ReviewLayerResolver.Template(bundle.Path, team: key);
        var path = root.Length == 0 ? Layers.ReviewBundleLayout.PolicyFile : $"{root}/{Layers.ReviewBundleLayout.PolicyFile}";
        return new ReviewPolicyBundleEdit(bundle.Repo.Trim(), path, string.IsNullOrWhiteSpace(bundle.Ref) ? null : bundle.Ref.Trim(),
            Note: $"Runs read the {scope} bundle's {path} on {bundle.Repo.Trim()}; this stored copy is the policy editor's.");
    }

    public async Task<ReviewActivationHold?> DeleteLayerAsync(string scope, string key, string? reason, CancellationToken ct)
    {
        (scope, key) = Normalize(scope, key);
        // Removing a layer only falls back to the layers below it, never below the instance guards.
        await RequireWriteAsync(scope, key, ct);
        if (activation is { Enabled: true } && BundleOf(scope, key) is null)
        {
            if (reason is { Length: > 1000 })
                throw new BadRequestException("The reason is at most 1,000 characters.");
            return await activation.HoldPolicyAsync(scope, key, null, reason?.Trim(), viewer.Login, ct);
        }
        if (await store.WriteAsync(scope, key, null, viewer.Login, reason?.Trim(), time.GetUtcNow().UtcDateTime, ct) is null)
            throw new NotFoundException("Review policy layer", $"{scope}/{key}");
        return null;
    }

    public async Task<ReviewResolvedPolicy> PreviewAsync(ReviewPolicyPreviewRequest request, CancellationToken ct) =>
        // GitHub #218: the preview always shows the effective deck generation and the layer that set it.
        Deck.ReviewDeckGeneration.WithDefault(await ResolvePreviewAsync(request, ct));

    /// <summary>
    /// GitHub #260: the preview resolves the layers a run would: default, instance, the org, team and facet bundles (with their
    /// guards), the repo file and the overrides, as <c>POST /api/review-config/preview</c> does, so the two previews agree on every
    /// policy key. Reading the bundles needs the config preview's access (instance-wide, or the repository); without it the preview
    /// says it shows the default and instance layers only.
    /// </summary>
    private async Task<ReviewResolvedPolicy> ResolvePreviewAsync(ReviewPolicyPreviewRequest request, CancellationToken ct)
    {
        if (request.Repo?.Trim().Split('/') is not [{ Length: > 0 }, { Length: > 0 }])
            throw new BadRequestException("Repo must be owner/name.");
        if (request.BaseSha is not null && !reads.HasInstanceScope(viewer))
            throw new ForbiddenException("Reading the repo policy file needs instance-wide review access; send repoPolicyYaml instead.",
                "review_instance_scope_required");
        var repo = request.Repo.Trim();
        var baseSha = string.IsNullOrWhiteSpace(request.BaseSha) ? null : request.BaseSha.Trim();
        var changed = (request.ChangedPaths ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
        var team = string.IsNullOrWhiteSpace(request.Team) ? null : request.Team.Trim();
        var layers = Layers.ReviewResolvedLayers.None;
        string? unread = null;
        if (layerResolver is not null)
        {
            string? granted = null;
            if (reads.HasInstanceScope(viewer) || (granted = await reads.GrantedRepositoryKeyAsync(viewer, request.Host, repo, ct)) is not null)
                layers = await layerResolver.ResolveAsync(new Layers.ReviewLayerResolver.Context(request.Host, repo, granted, null, null, null,
                    baseSha, changed, Selection: team is null ? null : new Layers.ReviewLayerSelection { Team = team }), ct);
            else
                unread = "The org, team and facet layer bundles were not read: that needs access to the repository, as the config preview "
                    + "(POST /api/review-config/preview) does. This preview shows the default and instance layers only.";
        }

        var resolved = await resolver.ResolveAsync(new ReviewPolicyResolver.Context(request.Host, repo, BaseSha: baseSha,
            ChangedPaths: changed, WorkflowName: request.WorkflowName, WorkflowRevisionId: request.WorkflowRevisionId,
            RunOverrides: request.PolicyOverrides, MayLowerGates: IsPolicyAdmin(reads, viewer), Team: layers.Stamp?.Team ?? team,
            RepoFileContent: request.RepoPolicyYaml, Bundles: layers.Bundles.Count == 0 ? null : layers.Bundles), ct);
        var notes = (layers.Stamp?.Problems ?? []).Append(unread).OfType<string>().ToList();
        return notes.Count == 0 ? resolved : resolved with { Warnings = [.. resolved.Warnings, .. notes] };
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
