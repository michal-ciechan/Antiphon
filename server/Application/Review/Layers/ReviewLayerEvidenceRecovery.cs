using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using static Antiphon.Server.Domain.Entities.ReviewLayerEvidenceState;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>Drives the persisted, head-bound comparison and its external effects.</summary>
internal sealed class ReviewLayerEvidenceRecovery(IReviewLayerEvidenceStore store, IReviewLayerEvidenceEvals? evals,
    CodeHostRouter router, ReviewLayerSettings settings, TimeProvider time)
{
    private sealed record Payload(ReviewSourceDraftDto Draft, IReadOnlyList<string> ChangedPaths);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    internal static ReviewSourceDraftDto Draft(ReviewLayerEvidenceRecord row) => Read(row).Draft;

    internal Task<ReviewLayerEvidenceRecord?> FindAsync(ReviewLayerWatch.ParentSource layer, ReviewSourceStatusDto status, CancellationToken ct) =>
        store.FindAsync(Key(layer, status, Identity(layer)), ct);

    internal ReviewLayerEvidenceRecord? Prepare(ReviewLayerWatch.ParentSource layer, ReviewSourceStatusDto status, ReviewSourceDraftDto draft)
    {
        var source = layer.Source;
        var configSha = source.Sha?.Trim();
        var fromSha = status.PinnedSha ?? configSha;
        var suite = settings.EffectiveEvidenceSuite;
        if (status.State != "moved" || source.Name.Length > 200 || !FullSha(configSha) || !FullSha(fromSha)
            || !FullSha(draft.UpstreamSha) || suite.Length > 200)
            return null;
        var identity = Identity(layer);
        var draftJson = JsonSerializer.Serialize(new Payload(draft, status.ChangedPaths));
        if (Encoding.UTF8.GetByteCount(draftJson) > ReviewLayerEvidenceRecord.MaxDraftBytes - 65_536)
            return null;
        var now = Now;
        return new ReviewLayerEvidenceRecord
        {
            Id = Guid.NewGuid(), ProposalKey = Key(layer, status, identity), SourceIdentity = identity, SourceName = source.Name,
            ConfigSha = configSha!, FromSha = fromSha!, ToSha = draft.UpstreamSha, OriginalGate = draft.Gate ?? ReviewLayerReMerge.HumanGate,
            Suite = suite, Draft = draftJson, State = Starting, CreatedAt = now, LastPolledAt = now,
        };
    }

    internal async Task<ReviewSourceDraftDto> StartAsync(ReviewLayerEvidenceRecord row, ReviewLayerWatch.ParentSource layer,
        CodeHostBinding binding, CodeHostOpenedPullRequest opened, ReviewSourceDraftDto draft, CancellationToken ct)
    {
        row = await SaveAsync(row, WithDraft(row, draft) with { PullRequestNumber = opened.Number }, ct);
        if (!FullSha(opened.HeadSha) || evals is null)
            return Draft(await HoldAsync(row, "the eval evidence needs a registered evaluator and the exact head of the opened pull request", ct));

        var target = binding.Target with { PrNumber = opened.Number };
        CodeHostPullRequest pr;
        try
        {
            pr = await binding.Host.GetPullRequestAsync(target, ct);
        }
        catch (CodeHostException)
        {
            return Draft(await HoldAsync(row, "the opened pull request could not be verified for evaluation", ct));
        }
        if (!MatchesPr(pr, opened.Number, opened.HeadSha!) || pr.Repository?.Key.Length > 512)
            return Draft(await HoldAsync(row, "the opened pull request changed before evaluation", ct));

        row = await SaveAsync(row, row with { RepositoryKey = pr.Repository?.Key, HeadSha = opened.HeadSha }, ct);
        ReviewLayerEvidenceStarted started;
        try
        {
            started = await evals.StartAsync(EvalRequest(row, layer), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Draft(await HoldAsync(row, "the eval evidence did not start as a complete pair; check for a partial start", ct));
        }
        if (started.Suite != row.Suite || !ValidEvalId(started.BaselineEvalId) || !ValidEvalId(started.CandidateEvalId)
            || started.BaselineEvalId == started.CandidateEvalId || started.Variant.Length > 200)
            return Draft(await HoldAsync(row, "the eval evidence did not return a complete pair for the requested suite", ct));
        var running = draft with
        {
            Evidence = new ReviewLayerMergeEvidenceDto(ReviewLayerMergeEvidenceDto.Running, row.Suite,
                started.Variant, started.BaselineEvalId, started.CandidateEvalId)
            {
                HoldsMerge = row.OriginalGate == ReviewLayerReMerge.AutoApproved,
            },
        };
        return Draft(await SaveAsync(row, WithDraft(row, running) with
        {
            State = Running, BaselineEvalId = started.BaselineEvalId, CandidateEvalId = started.CandidateEvalId,
        }, ct));
    }

    internal async Task RecordReviewAsync(Guid id, ReviewSourceDraftDto draft, CancellationToken ct)
    {
        if (await store.FindAsync(id, ct) is { } row)
            await SaveAsync(row, WithDraft(row, draft), ct);
    }

    internal async Task<ReviewLayerEvidenceRecord?> AdvanceAsync(ReviewLayerEvidenceRecord selected,
        ReviewLayerWatch.ParentSource? layer, ReviewSourceStatusDto? status, CancellationToken ct)
    {
        await using var ownership = await store.TryLockSourceAsync(selected.SourceName, ct);
        if (ownership is null || await store.FindAsync(selected.Id, ct) is not { } row || row.State >= Held)
            return null;

        // A positive merge receipt is durable proof even if the bundle ref or the opt-in changes after the merge.
        if (row.State == MergeConfirmed)
            return await CompleteAsync(row, ct);
        if (row.State == Starting)
            return await HoldAsync(row, "the earlier delivery or eval start was interrupted; no recorded pair can be resumed", ct);
        if (row.State == Merging)
            return await HoldAsync(row, "the earlier merge has no confirmed receipt; verify it with the code host", ct);
        if (layer is null || !settings.MergeEvidence || !settings.DeliversPullRequests
            || status is not { State: "moved" } || !Same(status.PinnedSha, row.FromSha) || !Same(status.UpstreamSha, row.ToSha)
            || !Same(layer.Source.Sha?.Trim(), row.ConfigSha) || !await store.IsCurrentPinAsync(row, ct))
            return await HoldAsync(row, "the watched source, pin, upstream or evidence settings changed or the move was decided", ct);

        CodeHostBinding binding;
        try
        {
            binding = router.Resolve(layer.LayerSource.Host, layer.LayerSource.Repo.Trim(), row.PullRequestNumber, null, null);
            if (row.SourceIdentity != Identity(layer) || row.PullRequestNumber is not { } number || !FullSha(row.HeadSha))
                return await HoldAsync(row, "the original bundle or evaluated pull request identity is unavailable", ct);
            var target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(row.RepositoryKey) };
            binding = binding with { Target = target };
            var pr = await binding.Host.GetPullRequestAsync(target, ct);
            if (!MatchesPr(pr, number, row.HeadSha!) || pr.Repository?.Key != row.RepositoryKey)
                return await HoldAsync(row, "the evaluated pull request is closed, moved to another head, or changed identity", ct);
        }
        catch (CodeHostException)
        {
            return await HoldAsync(row, "the evaluated pull request could not be verified", ct);
        }

        if (row.State == Running)
        {
            var scored = await ScoreAsync(row, layer, ct);
            if (scored.State != Scored)
                return scored;
            row = scored;
        }
        if (row.State is Scored or Commenting)
        {
            var commented = await CommentAsync(row, binding, ct);
            if (commented.State != Commented)
                return commented;
            row = commented;
        }

        var draft = Draft(row);
        if (row.OriginalGate != ReviewLayerReMerge.AutoApproved)
            return await SaveAsync(row, row with { State = Held }, ct);
        if (row.Outcome != ReviewLayerCandidateEvals.NoRegression)
            return await HoldAsync(row, "the eval evidence regresses: "
                + (draft.Evidence?.Reasons?.FirstOrDefault() ?? draft.Evidence?.Summary ?? "see the comparison"), ct);
        if (!binding.Host.Capabilities.CanMerge)
            return await HoldAsync(row, "the code host cannot merge the evaluated pull request", ct);

        // Commit the intent before making the conditional host write. Recovery only completes a confirmed receipt.
        row = await SaveAsync(row, row with { State = Merging }, ct);
        CodeHostMerge merged;
        try
        {
            merged = await binding.Host.MergeAsync(binding.Target, row.HeadSha!, "squash",
                ReviewLayerMergePullRequests.MergeCommit(layer, draft, ReviewLayerReMerge.Actor), ct);
        }
        catch (CodeHostException)
        {
            return await HoldAsync(row, "the evaluated head did not yield a confirmed merge; verify it with the code host", ct);
        }
        if (!merged.Merged || !FullSha(merged.MergeSha))
            return await HoldAsync(row, "the evaluated head did not yield a confirmed merge; verify it with the code host", ct);

        row = await SaveAsync(row, row with { State = MergeConfirmed, MergeSha = merged.MergeSha }, ct);
        return await CompleteAsync(row, ct);
    }

    private async Task<ReviewLayerEvidenceRecord> ScoreAsync(ReviewLayerEvidenceRecord row, ReviewLayerWatch.ParentSource layer, CancellationToken ct)
    {
        if (evals is null || row.BaselineEvalId is not { } baseline || row.CandidateEvalId is not { } candidate)
            return await HoldAsync(row, "the stored eval pair could not be read", ct);
        ReviewLayerEvidenceResult result;
        try
        {
            result = await evals.ResultAsync(baseline, candidate, "Eval evidence for the watched-layer re-merge", EvalRequest(row, layer), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await HoldAsync(row, "the original eval pair could not be scored", ct);
        }
        if (result.Pending > 0)
            return await SaveAsync(row, row, ct);
        if (result.Decision is not (ReviewLayerCandidateEvals.NoRegression or ReviewLayerCandidateEvals.Regressed)
            || string.IsNullOrWhiteSpace(result.Markdown))
            return await HoldAsync(row, "the original eval pair returned no complete comparison", ct);

        var draft = Draft(row);
        var updated = draft with
        {
            Evidence = draft.Evidence! with
            {
                State = ReviewLayerMergeEvidenceDto.Attached, Decision = result.Decision,
                Summary = Cap(result.Summary, 2000), Reasons = result.Reasons.Take(10).Select(reason => Cap(reason, 500)!).ToArray(),
            },
        };
        var body = Cap(result.Markdown.ReplaceLineEndings("\n"), ReviewLayerEvidenceRecord.MaxCommentChars - 100)!.TrimEnd()
            + $"\n\n<!-- antiphon-layer-evidence:{row.Id:N} -->";
        return await SaveAsync(row, WithDraft(row, updated) with { State = Scored, Outcome = result.Decision, CommentBody = body }, ct);
    }

    private async Task<ReviewLayerEvidenceRecord> CommentAsync(ReviewLayerEvidenceRecord row, CodeHostBinding binding, CancellationToken ct)
    {
        if (!binding.Host.Capabilities.CanPostConversation || row.CommentBody is not { } body)
            return await HoldAsync(row, "the comparison could not be attached to the evaluated pull request", ct);
        var posting = row.State == Scored;
        string? id;
        if (posting)
            row = await SaveAsync(row, row with { State = Commenting }, ct);
        try
        {
            if (posting)
            {
                id = (await binding.Host.PostConversationCommentAsync(binding.Target, body, ct)).CommentId;
            }
            else
            {
                var comments = await binding.Host.ListPrConversationCommentsAsync(binding.Target, row.CreatedAt, ct);
                id = comments.FirstOrDefault(c => c.PrNumber == row.PullRequestNumber && c.Body == body)?.Id;
            }
        }
        catch (CodeHostException)
        {
            // A transport failure may be a lost acknowledgement. Try only a positive read on the next pass.
            return posting ? row : await HoldAsync(row, "the comparison comment could not be verified", ct);
        }
        if (string.IsNullOrWhiteSpace(id) || id.Length > 200)
            return await HoldAsync(row, "the comparison comment has no confirmed receipt", ct);
        var draft = Draft(row);
        var updated = draft with { Evidence = draft.Evidence! with { Posted = true } };
        return await SaveAsync(row, WithDraft(row, updated) with { State = Commented, CommentId = id }, ct);
    }

    private async Task<ReviewLayerEvidenceRecord?> CompleteAsync(ReviewLayerEvidenceRecord row, CancellationToken ct)
    {
        if (!FullSha(row.MergeSha) || !FullSha(row.HeadSha) || row.OriginalGate != ReviewLayerReMerge.AutoApproved
            || row.Outcome != ReviewLayerCandidateEvals.NoRegression || row.PullRequestNumber is null)
            return await HoldAsync(row, "the earlier merge has incomplete receipt evidence", ct);
        var payload = Read(row);
        var draft = payload.Draft with { Evidence = payload.Draft.Evidence! with { HoldsMerge = false } };
        var audit = new ReviewSourcePinEvent
        {
            Id = row.Id, SourceName = row.SourceName, ConfigSha = row.ConfigSha, FromSha = row.FromSha, ToSha = row.ToSha,
            Action = ReviewSourcePins.Accepted, Actor = ReviewLayerReMerge.Actor, Note = Cap(ReviewSourceWatcher.AcceptNote(draft), 2000),
            ChangedPaths = payload.ChangedPaths.ToList(), At = Now, FlaggedOutputs = draft.Files?.Keys.ToList(),
            Draft = draft.Text, DraftOrigin = ReviewLayerReMerge.DraftOrigin,
        }.WithMerge(draft);
        var next = WithDraft(row, draft) with { State = Completed, LastPolledAt = Now, Version = row.Version + 1 };
        return await store.TryCompleteAsync(row, next, audit, ct) ? next : null;
    }

    internal Task<ReviewLayerEvidenceRecord> HoldAsync(ReviewLayerEvidenceRecord row, string reason, CancellationToken ct,
        ReviewSourceDraftDto? proposal = null)
    {
        var draft = proposal ?? Draft(row);
        var evidence = draft.Evidence
            ?? new ReviewLayerMergeEvidenceDto(ReviewLayerMergeEvidenceDto.Failed, row.Suite, null, row.BaselineEvalId, row.CandidateEvalId);
        var updated = ReviewSourceWatcher.ToPerson(draft with
        {
            Evidence = evidence with
            {
                HoldsMerge = false,
                State = evidence.Decision is null ? ReviewLayerMergeEvidenceDto.Failed : evidence.State,
                Problem = evidence.Decision is null ? reason : evidence.Problem,
            },
        }, reason);
        return SaveAsync(row, WithDraft(row, updated) with { State = Held, PullRequestNumber = draft.PullRequestNumber }, ct);
    }

    private async Task<ReviewLayerEvidenceRecord> SaveAsync(ReviewLayerEvidenceRecord row, ReviewLayerEvidenceRecord next, CancellationToken ct)
    {
        next = next with { Version = row.Version + 1, LastPolledAt = Now };
        if (!await store.TryUpdateAsync(row, next, ct))
            throw new InvalidOperationException("The watched-layer evidence changed before the transition committed.");
        return next;
    }

    private string Identity(ReviewLayerWatch.ParentSource layer) =>
        Digest(new
        {
            layer.LayerKind, layer.LayerName, layer.Parent, layer.LayerRoot,
            BundleHost = router.Resolve(layer.LayerSource.Host, layer.LayerSource.Repo.Trim(), null, null, null).Target.HostId,
            BundleRepo = layer.LayerSource.Repo.Trim().ToLowerInvariant(),
            BundleRef = layer.LayerSource.Ref?.Trim(),
            BundlePin = layer.LayerSource.Sha?.Trim().ToLowerInvariant(),
            UpstreamHost = router.Resolve(layer.Source.Host, layer.Source.Repo.Trim(), null, null, null).Target.HostId,
            UpstreamRepo = layer.Source.Repo.Trim().ToLowerInvariant(),
            UpstreamRef = layer.Source.Ref?.Trim(),
            UpstreamPath = layer.Source.Path,
        });

    private static string Key(ReviewLayerWatch.ParentSource layer, ReviewSourceStatusDto status, string identity) =>
        Digest(new { layer.Source.Name, identity, Config = layer.Source.Sha?.Trim().ToLowerInvariant(),
            From = status.PinnedSha?.ToLowerInvariant(), To = status.UpstreamSha?.ToLowerInvariant() });

    private static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static ReviewLayerEvidenceRequest EvalRequest(ReviewLayerEvidenceRecord row, ReviewLayerWatch.ParentSource layer) =>
        new(layer.LayerKind, layer.LayerKind == ReviewLayerKinds.Org ? null : layer.LayerName,
            ReviewLayerMergePullRequests.Branch(layer, row.ToSha), row.HeadSha, row.Suite,
            $"Re-merge evidence (GitHub #68) for pull request #{row.PullRequestNumber}",
            layer.LayerSource.Repo.Trim(), layer.LayerRoot);

    private static Payload Read(ReviewLayerEvidenceRecord row) => JsonSerializer.Deserialize<Payload>(row.Draft)
        ?? throw new InvalidOperationException("The watched-layer evidence draft is unavailable.");

    private static ReviewLayerEvidenceRecord WithDraft(ReviewLayerEvidenceRecord row, ReviewSourceDraftDto draft) =>
        row with { Draft = JsonSerializer.Serialize(Read(row) with { Draft = draft }) };

    private static bool MatchesPr(CodeHostPullRequest pr, int number, string head) =>
        pr.Number == number && pr.State == CodeHostPullRequestState.Open && Same(pr.HeadSha, head);

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool FullSha(string? value) => value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit);

    private static bool ValidEvalId(string? value) =>
        value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string? Cap(string? value, int limit) => value is { Length: > 0 } && value.Length > limit
        ? value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)]
        : value;
}
