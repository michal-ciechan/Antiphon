using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// A decision on a source's upstream commit (GitHub #68). GitHub #119: <see cref="Draft"/> is the conversion accepted with
/// it, the agent's draft edited by the person or written by them; absent on accept, the agent's draft is taken as proposed.
/// </summary>
public sealed record ReviewSourceDecisionRequest(string ToSha, string? Note = null, string? Draft = null);

public sealed record ReviewSourcePinEventDto(string SourceName, string Action, string FromSha, string ToSha, string ConfigSha, string Actor, string? Note,
    IReadOnlyList<string> ChangedPaths, DateTime At, IReadOnlyList<string>? FlaggedOutputs = null, string? Draft = null, string? DraftOrigin = null)
{
    /// <summary>GitHub #68: a layer re-merge's method, model, confidence, the layer's hash before and after, and its pull request; null otherwise.</summary>
    public string? MergeMethod { get; init; }

    public string? MergeModel { get; init; }

    public double? MergeConfidence { get; init; }

    public string? OldHash { get; init; }

    public string? NewHash { get; init; }

    public string? PullRequestUrl { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewActivationHold? Activation { get; init; }
}

/// <summary>
/// GitHub #68: a watched source's effective pin and the decisions on its upstream commits. Accepting a moved source's
/// upstream commit (from <c>GET /api/review-sources</c>) moves its effective pin there while the configured <c>Sha</c> is
/// unchanged; editing the configured pin starts afresh. Rejecting records the commit so the watcher reports it as rejected
/// instead of moved. Every decision is kept as the audit trail.
/// </summary>
public static class ReviewSourcePins
{
    public const string Accepted = "Accepted";
    public const string Rejected = "Rejected";

    /// <summary>GitHub #119: <see cref="ReviewSourcePinEvent.DraftOrigin"/> values.</summary>
    public const string DraftProposed = "proposed";
    public const string DraftEdited = "edited";
    public const string DraftManual = "manual";

    /// <summary>The commit a source is read at: the newest accepted pin for its configured SHA, else the configured SHA.</summary>
    public static string? Effective(ReviewSourceSettings source, IEnumerable<ReviewSourcePinEvent> events) =>
        string.IsNullOrWhiteSpace(source.Sha)
            ? null
            : events.Where(e => e.SourceName == source.Name && e.Action == Accepted && e.ConfigSha == source.Sha.Trim())
                .OrderByDescending(e => e.At).Select(e => e.ToSha).FirstOrDefault() ?? source.Sha.Trim();

    public static bool IsRejected(ReviewSourceSettings source, string fromSha, string upstreamSha, IEnumerable<ReviewSourcePinEvent> events) =>
        events.Any(e => e.SourceName == source.Name && e.Action == Rejected && e.FromSha == fromSha
            && string.Equals(e.ToSha, upstreamSha, StringComparison.OrdinalIgnoreCase));

    public static async Task<Dictionary<string, string>> EffectiveAsync(IReviewSourcePinStore pins, IEnumerable<ReviewSourceSettings> sources, CancellationToken ct)
    {
        var list = sources.Where(s => !string.IsNullOrWhiteSpace(s.Name)).ToList();
        var names = list.Select(s => s.Name).ToList();
        var events = names.Count == 0 ? [] : await pins.EventsForAsync(names, ct);
        var effective = list.Select(s => (s.Name, Sha: Effective(s, events))).Where(p => p.Sha is not null)
            .ToDictionary(p => p.Name, p => p.Sha!, StringComparer.Ordinal);
        return pins is ReviewActivationPinStore { Input: { } candidate }
            ? new ReviewActivationPinMap(effective, candidate.Name) : effective;
    }

    /// <summary>
    /// GitHub #119: the draft an accept records and where it came from: the person's text (edited when it differs from the
    /// agent's proposal, manual without one), else the agent's proposal as it was.
    /// </summary>
    public static (string? Draft, string? Origin) AcceptedDraft(string? submitted, ReviewSourceDraftDto? proposed)
    {
        if (!string.IsNullOrWhiteSpace(submitted))
        {
            var origin = proposed is null ? DraftManual
                : string.Equals(submitted.Trim(), proposed.Text.Trim(), StringComparison.Ordinal) ? DraftProposed
                : DraftEdited;
            return (submitted, origin);
        }

        return proposed is null ? (null, null) : (proposed.Text, DraftProposed);
    }

    /// <summary>
    /// GitHub #68 (audit): records the model, confidence and hashes of the draft included with the decision.
    /// </summary>
    public static ReviewSourcePinEvent WithMerge(this ReviewSourcePinEvent row, ReviewSourceDraftDto? draft)
    {
        if (draft is null || draft.Method is not (Layers.ReviewLayerReMerge.Method or ReviewSourceDraftAccept.Method))
            return row;
        row.MergeMethod = draft.MergeMethod ?? Layers.ReviewLayerReMerge.AgentMethod;
        row.MergeModel = draft.Model is { Length: > 200 } model ? model[..200] : draft.Model;
        row.MergeConfidence = draft.Confidence;
        row.OldHash = draft.OldHash;
        row.NewHash = draft.NewHash;
        row.PullRequestUrl = draft.PullRequestUrl is { Length: > 500 } url ? url[..500] : draft.PullRequestUrl;
        return row;
    }
}

/// <summary>
/// GitHub #68: accept or reject a watched source's upstream commit, and read the decisions. Instance-wide access.
/// GitHub #119: a moved source is the open gate; <see cref="DraftAsync"/> has an agent draft the conversion of the move into
/// the source's declared outputs, and the accept records the draft (as proposed or edited) and the flagged outputs.
/// </summary>
public sealed class ReviewSourcePinService(
    IReviewSourcePinStore pins,
    ReviewSourceWatcher watcher,
    IOptions<ReviewSettings> settings,
    ReviewViewer viewer,
    ReviewReadScope reads,
    TimeProvider time,
    CompletionChain completions,
    CodeHostRouter? router = null,
    IReviewLayerEvidenceStore? evidenceStore = null,
    ReviewActivationEvalGate? activation = null)
{
    public Task<ReviewSourcePinEventDto> AcceptAsync(string name, ReviewSourceDecisionRequest request, CancellationToken ct) =>
        DecideAsync(name, request, ReviewSourcePins.Accepted, ct);

    public Task<ReviewSourcePinEventDto> RejectAsync(string name, ReviewSourceDecisionRequest request, CancellationToken ct) =>
        DecideAsync(name, request, ReviewSourcePins.Rejected, ct);

    public async Task<IReadOnlyList<ReviewSourcePinEventDto>> HistoryAsync(string name, CancellationToken ct)
    {
        Require();
        return (await pins.HistoryAsync(name, ct)).Select(ToDto).ToList();
    }

    /// <summary>
    /// GitHub #119: drafts, through <c>Review:SourceDraftChain</c>, the conversion of a moved source's upstream diff into its
    /// declared outputs, and keeps it on the source's status for the gate. 409 <c>review_source_draft_disabled</c> when no
    /// chain is configured.
    /// </summary>
    public async Task<ReviewSourceDraftDto> DraftAsync(string name, CancellationToken ct)
    {
        Require();
        var (source, status) = await MovedAsync(name, null, ct);
        // GitHub #174: a moved layer upstream is drafted by the agent re-merge, not the conversion draft.
        if (source.Mode == Layers.ReviewLayerWatch.LayerMode)
        {
            try
            {
                return await watcher.ReMergeAsync(name, ct);
            }
            catch (Exception ex) when (ex is DecisionChainException or InvalidOperationException or CodeHostException)
            {
                throw new ConflictException($"Re-merging {name} failed: {ex.Message}", "review_source_draft_failed");
            }
        }

        var chain = settings.Value.SourceDraftChain;
        if (string.IsNullOrWhiteSpace(chain) || !completions.IsConfigured(chain))
            throw new ConflictException(
                string.IsNullOrWhiteSpace(chain)
                    ? "Conversion drafts are off: set Review:SourceDraftChain to a completion chain to draft them."
                    : $"Review:SourceDraftChain '{chain}' is not a configured completion chain (Review:Completions:Chains).",
                "review_source_draft_disabled");
        try
        {
            var draft = await ReviewSourceDrafts.DraftAsync(completions, chain, source, status, settings.Value, time, ct);
            watcher.KeepDraft(name, draft);
            return draft;
        }
        catch (DecisionChainException ex)
        {
            throw new ConflictException($"Drafting the conversion of {name} failed: {ex.Message}", "review_source_draft_failed");
        }
    }

    private async Task<ReviewSourcePinEventDto> DecideAsync(string name, ReviewSourceDecisionRequest request, string action, CancellationToken ct)
    {
        Require();
        var isLayer = name.StartsWith(Layers.ReviewLayerWatch.NamePrefix, StringComparison.Ordinal);
        await using var ownership = isLayer && evidenceStore is not null ? await evidenceStore.TryLockSourceAsync(name, ct) : null;
        if (isLayer && evidenceStore is not null && (ownership is null || await evidenceStore.HasUnresolvedMergeAsync(name, ct)))
            throw new ConflictException("This watched source has a delivery or pin decision in progress.", "review_source_decision_in_progress");
        // A decision always names the upstream commit it is on; a missing toSha matches none.
        var (source, status) = await MovedAsync(name, request.ToSha ?? "", ct);
        var proposed = watcher.DraftFor(name, status.UpstreamSha);
        var stored = isLayer && router is not null && evidenceStore is not null
            && watcher.LayerSources.FirstOrDefault(layer => layer.Source.Name == name) is { } watched
            ? await watcher.StoredEvidenceAsync(evidenceStore, router, watched, status, ct) : null;
        if (stored is not null)
            proposed = Layers.ReviewLayerEvidenceRecovery.Draft(stored);
        else if (isLayer && proposed?.Evidence is not null)
            proposed = null;
        var (draft, origin) = action == ReviewSourcePins.Accepted
            ? ReviewSourcePins.AcceptedDraft(request.Draft, proposed)
            : (null, null);
        var flagged = ReviewSourceOutputsDto.Of(source).Lines();
        var held = activation is { Enabled: true } && action == ReviewSourcePins.Accepted && source.Mode != Layers.ReviewLayerWatch.LayerMode
            && flagged.Any(output => output.StartsWith("check:", StringComparison.Ordinal));
        // GitHub #68: a person accepting a layer re-merge delivered as a pull request approves the pull request: Antiphon merges it.
        var merged = action == ReviewSourcePins.Accepted && !held
            ? await MergePullRequestAsync(name, proposed, stored, ct)
            : null;
        var note = string.Join(" ", new[] { request.Note, merged }.Where(n => !string.IsNullOrWhiteSpace(n)));

        var row = new ReviewSourcePinEvent
        {
            Id = Guid.NewGuid(),
            SourceName = name,
            ConfigSha = source.Sha!.Trim(),
            FromSha = status.PinnedSha ?? source.Sha.Trim(),
            ToSha = status.UpstreamSha!,
            Action = action,
            Actor = viewer.Login,
            Note = note.Length == 0 ? null : note.Length > 2000 ? note[..2000] : note,
            ChangedPaths = status.ChangedPaths.ToList(),
            At = time.GetUtcNow().UtcDateTime,
            FlaggedOutputs = flagged.Count == 0 ? null : flagged.ToList(),
            Draft = draft is { Length: > ReviewSourceDrafts.MaxDraftChars } ? draft[..ReviewSourceDrafts.MaxDraftChars] : draft,
            DraftOrigin = origin,
        }.WithMerge(proposed);
        if (held && await activation!.HoldChecksAsync(source, row, ct) is { } hold)
            return ToDto(row) with { Action = "Pending", Activation = hold };
        await pins.AddAsync(row, ct);
        await watcher.CheckAsync(ct);
        return ToDto(row);
    }

    /// <summary>
    /// GitHub #68: merges the re-merge pull request of a watched layer upstream's proposal (best effort); returns what happened, or null when the
    /// proposal has no pull request.
    /// </summary>
    private async Task<string?> MergePullRequestAsync(string name, ReviewSourceDraftDto? proposed, ReviewLayerEvidenceRecord? stored, CancellationToken ct)
    {
        if (proposed?.PullRequestNumber is not { } number || router is null
            || watcher.LayerSources.FirstOrDefault(l => l.Source.Name == name) is not { } layer)
            return null;
        try
        {
            var binding = router.Resolve(layer.LayerSource.Host, layer.LayerSource.Repo.Trim(), number, null, null);
            var target = binding.Target with { PrNumber = number, Repository = CodeHostRepositoryIdentity.Parse(stored?.RepositoryKey) };
            if (!binding.Host.Capabilities.CanMerge)
                return $"(The code host cannot merge pull request #{number}; merge it by hand.)";
            var pr = await binding.Host.GetPullRequestAsync(target, ct);
            if (pr.State != CodeHostPullRequestState.Open)
                return $"(Pull request #{number} is {pr.State.ToString().ToLowerInvariant()}.)";
            if (stored?.HeadSha is { } evaluatedHead && (!string.Equals(pr.HeadSha, evaluatedHead, StringComparison.OrdinalIgnoreCase)
                || pr.Repository?.Key != stored.RepositoryKey))
                return $"(Pull request #{number} has changed since the evaluated proposal.)";
            // GitHub #68 (owner steer 2026-12-08): the merge commit carries the justification and the person who accepted it.
            var merge = await binding.Host.MergeAsync(target, stored?.HeadSha ?? pr.HeadSha, "squash",
                Layers.ReviewLayerMergePullRequests.MergeCommit(layer, proposed, viewer.Login), ct);
            return merge.Merged ? $"(Merged pull request #{number}.)" : $"(Pull request #{number} was not merged: {merge.Message})";
        }
        catch (CodeHostException ex)
        {
            return $"(Pull request #{number} was not merged: {ex.Message})";
        }
    }

    /// <summary>The source and its status, which must be moved (or rejected) and, with <paramref name="toSha"/>, at that upstream commit.</summary>
    private async Task<(ReviewSourceSettings Source, ReviewSourceStatusDto Status)> MovedAsync(string name, string? toSha, CancellationToken ct)
    {
        // GitHub #174: a watched layer upstream is a source too, found by the watcher's last check.
        var source = watcher.Find(name);
        if (source is null && name.StartsWith(Layers.ReviewLayerWatch.NamePrefix, StringComparison.Ordinal))
        {
            await watcher.CheckAsync(ct);
            source = watcher.Find(name);
        }

        if (source is null)
            throw new NotFoundException("Review source", name);
        if (string.IsNullOrWhiteSpace(source.Sha) || string.IsNullOrWhiteSpace(source.Ref))
            throw new ConflictException($"Source {name} is not watched: it needs both Sha and Ref.", "review_source_not_watched");
        // The decision is on what the watcher last saw, so a person approves the diff they could read.
        var status = (await watcher.CheckAsync(ct)).FirstOrDefault(s => s.Name == name);
        if (status is not { State: "moved" or "rejected" }
            || (toSha is not null && !string.Equals(status.UpstreamSha, toSha.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new ConflictException($"Source {name} has not moved{(toSha is null ? "" : " to " + toSha)}; check GET /api/review-sources for its upstream commit.",
                "review_source_not_moved");
        return (source, status);
    }

    private void Require()
    {
        if (!reads.HasInstanceScope(viewer))
            throw new ForbiddenException("Review sources need instance-wide review access.", "review_instance_scope_required");
    }

    private static ReviewSourcePinEventDto ToDto(ReviewSourcePinEvent e) =>
        new(e.SourceName, e.Action, e.FromSha, e.ToSha, e.ConfigSha, e.Actor, e.Note, e.ChangedPaths, e.At, e.FlaggedOutputs, e.Draft, e.DraftOrigin)
        {
            MergeMethod = e.MergeMethod, MergeModel = e.MergeModel, MergeConfidence = e.MergeConfidence, OldHash = e.OldHash, NewHash = e.NewHash,
            PullRequestUrl = e.PullRequestUrl,
        };
}
