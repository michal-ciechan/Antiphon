using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static Antiphon.Server.Application.Settings.ReviewActivationEvalSettings;

namespace Antiphon.Server.Application.Review;

public sealed record ReviewActivationHold(Guid Id, string Source, string Suite, string BaselineEvalId, string CandidateEvalId,
    string State, string? Reason, string LiveHash, string CandidateHash, DateTime At);

/// <summary>Queues an immutable proposal and advances the two dry-run evals before applying it.</summary>
public sealed class ReviewActivationEvalGate(IServiceScopeFactory scopes, IOptions<ReviewActivationEvalSettings> settings,
    IOptions<ReviewSettings> review, TimeProvider time, ReviewExecutorSignal signal, ILogger<ReviewActivationEvalGate> logger)
{
    private const string Pending = "Pending";
    private const string Queued = "The activation comparison is queued.";
    private const string Running = "The activation comparison is running.";
    private const string Actor = "antiphon:activation-eval";
    internal const string StagedAuthor = "antiphon:activation-eval-staging";
    private static readonly string[] Sources = [PolicySource, ChecksSource, OverlaySource];

    internal sealed record OverlayDraft(string Name, string GraphJson, string DefaultHash, string InputHash, string? Text);
    internal sealed record Draft(string Suite, ReviewActivationPolicyLayer? Policy = null, string? Reason = null,
        ReviewSourcePinEvent? Pin = null, string? SourceFingerprint = null, OverlayDraft? Overlay = null)
    {
        public string Target => Policy is { } p ? $"{PolicySource}:{p.Scope}:{p.Key}" : Pin is { } pin ? $"{ChecksSource}:{pin.SourceName}" : OverlaySource;
        public string CandidateHash() => Overlay is { } overlay ? ReviewWorkflowService.FromStoredGraph(overlay.GraphJson).Hash()
            : Policy is { } policy ? Hash(JsonSerializer.Serialize(policy))
            : Hash(JsonSerializer.Serialize(new { Pin!.SourceName, Pin.ConfigSha, Pin.ToSha, Pin.Draft, Pin.DraftOrigin, SourceFingerprint }));
    }

    public bool Enabled => settings.Value.Enabled;

    private string Suite => settings.Value.Suite ?? (review.Value.Layers ?? new ReviewLayerSettings()).EffectiveEvidenceSuite;
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    internal Task<ReviewActivationHold?> HoldPolicyAsync(string scope, string key, string? json, string? reason, string actor, CancellationToken ct) =>
        SubmitAsync(PolicySource, new Draft(Suite, Policy: new(scope, key, json), Reason: reason), actor, automatic: false, ct);

    internal Task<ReviewActivationHold?> HoldChecksAsync(ReviewSourceSettings source, ReviewSourcePinEvent pin, CancellationToken ct) =>
        SubmitAsync(ChecksSource, new Draft(Suite, Pin: pin, SourceFingerprint: Fingerprint(source)), pin.Actor, automatic: false, ct);

    internal Task<ReviewActivationHold?> HoldOverlayAsync(WorkflowDefinition graph, string name, string defaultHash, string inputHash,
        string? text, string actor, bool automatic, CancellationToken ct) =>
        SubmitAsync(OverlaySource, new Draft(Suite, Overlay: new(name, GraphJson(graph), defaultHash, inputHash, text)), actor, automatic, ct);

    public async Task<IReadOnlyList<ReviewActivationHold>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var rows = await Store(scope.ServiceProvider).HoldsAsync(Sources, null, null, ct);
        return rows.Select(row => ToHold(row, Read(row)?.Suite ?? "")).ToList();
    }

    internal async Task<bool> OverlayAttemptedAsync(string inputHash, string defaultHash, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var rows = await Store(sp).OverlayAttemptsAsync(OverlaySource, inputHash, ct);
        if (rows.Count == 0)
            return false;
        var live = (await LiveOverlayAsync(sp, ct))?.Hash ?? sp.GetRequiredService<ReviewWorkflowService>().DefaultHash;
        return rows.Any(row => Read(row)?.Overlay?.DefaultHash == defaultHash && (row.Action == ReviewSourcePins.Accepted
            ? row.ConfigSha == live : row.FromSha == live));
    }

    internal async Task<bool> OverlayAcceptedAsync(string inputHash, string defaultHash, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var current = await Store(scope.ServiceProvider).LatestAcceptedAsync(OverlaySource, ct);
        return current is not null && Read(current)?.Overlay is { } overlay && overlay.InputHash == inputHash && overlay.DefaultHash == defaultHash;
    }

    internal async Task<ReviewWorkflowRevision?> FindLiveOverlayAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await LiveOverlayAsync(scope.ServiceProvider, ct);
    }

    private async Task<ReviewActivationHold?> SubmitAsync(string source, Draft draft, string actor, bool automatic, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var work = sp.GetRequiredService<IUnitOfWork>();
        await using var transaction = await work.BeginAsync(ct);
        await sp.GetRequiredService<IAdvisoryLocks>().AcquireAsync("review-activation:" + draft.Target, ct);
        var store = Store(sp);
        var liveHash = await CurrentHashAsync(sp, draft, ct);
        if (liveHash is null)
        {
            if (draft.Policy is { PolicyJson: null } policy)
                throw new NotFoundException("Review policy layer", $"{policy.Scope}/{policy.Key}");
            throw new ConflictException("The live configuration changed before the activation hold could be recorded.", "review_activation_changed");
        }

        if (draft.Pin is { } pin && liveHash != Hash(draft.SourceFingerprint + ":" + pin.FromSha))
            throw new ConflictException("The pinned source moved before the activation hold could be recorded.", "review_activation_changed");

        var candidateHash = draft.CandidateHash();
        if (draft.Overlay is not null && liveHash == candidateHash)
            return null;

        var existing = (await store.HoldsAsync([source], null, candidateHash, ct)).FirstOrDefault(row =>
            Read(row)?.Target == draft.Target && (row.Action == Pending
                || (automatic && row.Action == ReviewSourcePins.Rejected && row.FromSha == liveHash
                    && Read(row)?.Overlay is { } prior && prior.InputHash == draft.Overlay?.InputHash && prior.DefaultHash == draft.Overlay?.DefaultHash)));
        if (existing is not null)
            return ToHold(existing, Read(existing)!.Suite);

        var row = new ReviewSourcePinEvent
        {
            Id = Guid.NewGuid(),
            SourceName = source,
            FromSha = liveHash,
            ConfigSha = candidateHash,
            ToSha = EvalId() + ":" + EvalId(),
            Action = Pending,
            Actor = actor.Length <= 200 ? actor : actor[..200],
            Note = Queued,
            Draft = JsonSerializer.Serialize(draft),
            DraftOrigin = ReviewSourcePins.DraftProposed,
            OldHash = draft.Overlay?.InputHash,
            At = Now,
        };
        store.AddHold(row);
        await work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        signal.Wake();
        return ToHold(row, draft.Suite);
    }

    public async Task AdvanceAsync(CancellationToken ct)
    {
        if (!Enabled)
            return;

        await using var scope = scopes.CreateAsyncScope();
        var pending = await Store(scope.ServiceProvider).HoldsAsync(Sources, Pending, null, ct);
        foreach (var hold in pending.OrderBy(row => row.At))
        {
            try
            {
                await AdvanceOneAsync(hold.Id, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                // An apply or hold-store failure rolls back both writes. The next pass rechecks the live hash.
                logger.LogWarning("Activation hold {HoldId} remains pending after {ErrorType}", hold.Id, ex.GetType().Name);
            }
        }
    }

    private async Task AdvanceOneAsync(Guid id, CancellationToken ct)
    {
        await using var scope = ReviewSystemViewer.CreateScope(scopes, Actor);
        var sp = scope.ServiceProvider;
        var work = sp.GetRequiredService<IUnitOfWork>();
        await using var transaction = await work.BeginAsync(ct, IsolationLevel.ReadCommitted);
        var locks = sp.GetRequiredService<IAdvisoryLocks>();
        if (!await locks.TryAcquireAsync($"review-activation-hold:{id:N}", ct))
            return;
        var store = Store(sp);
        var hold = await store.FindHoldAsync(id, Sources, ct);
        if (hold is not { Action: Pending })
            return;

        var draft = Read(hold);
        if (draft is null || !Pair(hold.ToSha, out var baseline, out var candidate))
        {
            Reject(hold, "The stored activation proposal or eval IDs could not be read.");
        }
        else if (hold.Note == Queued)
        {
            try
            {
                await locks.AcquireAsync("review-activation:" + draft.Target, ct);
                var live = await CurrentHashAsync(sp, draft, ct);
                if (live != hold.FromSha || draft.CandidateHash() != hold.ConfigSha)
                    Reject(hold, "The live configuration or candidate changed before the eval started.");
                else
                {
                    await StartAsync(sp, draft, hold.FromSha, baseline, candidate, ct);
                    hold.Note = Running;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                await transaction.RollbackAsync(ct);
                await RejectStartAsync(id, ct);
                return;
            }
        }
        else
        {
            var evidence = await EvidenceAsync(sp, draft, baseline, candidate, ct);
            if (evidence.Pending > 0)
                return;

            await locks.AcquireAsync("review-activation:" + draft.Target, ct);
            var liveHash = await CurrentHashAsync(sp, draft, ct);
            await CompleteAsync(hold, evidence, liveHash, draft.CandidateHash(), () => ApplyAsync(sp, hold, draft, ct));
        }

        if (hold.Action != Pending)
            hold.At = Now;
        await work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task RejectStartAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var work = sp.GetRequiredService<IUnitOfWork>();
        await using var transaction = await work.BeginAsync(ct);
        await sp.GetRequiredService<IAdvisoryLocks>().AcquireAsync($"review-activation-hold:{id:N}", ct);
        if (await Store(sp).FindHoldAsync(id, Sources, ct) is { Action: Pending, Note: Queued } hold)
        {
            Reject(hold, "The activation evals could not start. The draft is still stored.");
            await work.SaveAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    internal sealed record Evidence(string? Decision, int Pending = 0, int Skipped = 0, string? Reason = null);

    internal static async Task CompleteAsync(ReviewSourcePinEvent hold, Evidence evidence, string? liveHash, string candidateHash, Func<Task> apply)
    {
        if (hold.Action != Pending || evidence.Pending > 0)
            return;
        if (ReviewActivationEval.Allows(true, evidence.Decision, evidence.Pending, evidence.Skipped,
            liveHash ?? "", candidateHash, hold.FromSha, hold.ConfigSha))
        {
            await apply();
            hold.Action = ReviewSourcePins.Accepted;
            hold.Note = "The eval completed without regression and the matching draft was applied.";
        }
        else
            Reject(hold, liveHash != hold.FromSha ? "The live configuration changed while the eval was running."
                : candidateHash != hold.ConfigSha ? "The stored candidate no longer matches the eval."
                : evidence.Reason ?? "The activation eval did not supply passing evidence.");
    }

    private async Task StartAsync(IServiceProvider sp, Draft draft, string liveHash, string baseline, string candidate, CancellationToken ct)
    {
        var evals = sp.GetRequiredService<ReviewEvalService>();
        var inputs = sp.GetRequiredService<ReviewActivationEvalContext>();
        inputs.Starting = true;
        inputs.LiveOverlay = await LiveOverlayAsync(sp, ct) ?? await DefaultAsync(sp, ct);

        Guid? oldRevision = null;
        Guid? newRevision = null;
        if (draft.Overlay is { } overlay)
        {
            if (inputs.LiveOverlay.Hash != liveHash)
                throw new InvalidOperationException("The live workflow changed before eval intake.");
            oldRevision = inputs.LiveOverlay.Id;
            var store = Store(sp);
            var hash = draft.CandidateHash();
            var existing = await store.UnscopedRevisionAsync(hash, ct);
            if (existing is null)
            {
                existing = Revision(overlay.Name, hash, overlay.GraphJson);
                existing.Scope = ReviewWorkflowScope.NextRound;
                existing.AuthorLogin = StagedAuthor;
                store.AddRevision(existing);
                await sp.GetRequiredService<IUnitOfWork>().SaveAsync(ct);
            }
            newRevision = existing.Id;
        }

        ReviewActivationSourcePin? before = null;
        ReviewActivationSourcePin? after = null;
        if (draft.Pin is { } pin)
        {
            before = new(pin.SourceName, pin.ConfigSha, pin.FromSha, draft.SourceFingerprint);
            after = before with { Sha = pin.ToSha };
        }

        if (draft.Policy is { } policy)
        {
            var current = await sp.GetRequiredService<IReviewPolicyStore>().FindAsync(policy.Scope, policy.Key, ct);
            var json = current is { Deleted: false } ? current.PolicyJson : null;
            if (Hash(json ?? "absent") != liveHash)
                throw new InvalidOperationException("The stored policy changed before eval intake.");
            inputs.Policy = policy with { PolicyJson = json };
        }

        await evals.StartActivationAsync(draft.Suite, baseline, oldRevision, before, candidate: false, ct);
        inputs.Policy = draft.Policy;
        await evals.StartActivationAsync(draft.Suite, candidate, newRevision, after, candidate: true, ct);
    }

    private static async Task<Evidence> EvidenceAsync(IServiceProvider sp, Draft draft, string baseline, string candidate, CancellationToken ct)
    {
        try
        {
            var evalStore = sp.GetRequiredService<IReviewEvalStore>();
            var before = await evalStore.EvalRunsAsync(baseline, ct);
            var after = await evalStore.EvalRunsAsync(candidate, ct);
            if (!SameCases(before, after, draft.Suite))
                return new(null, Reason: "The activation evals do not contain the same complete suite cases.");
            var rows = before.Concat(after).ToList();
            var pending = rows.Count(run => run.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running);
            if (pending > 0)
                return new(null, Pending: pending);
            var skipped = rows.Count(run => run.Status == ReviewRunStatus.SkippedBudget);
            if (skipped > 0)
                return new(null, Skipped: skipped, Reason: "The eval skipped cases at the suite spend ceiling.");
            // GitHub #387: a reply-intent case has no run; it finished when the classifier answered.
            if (rows.Any(row => row.Reply is not null && row.Status != ReviewRunStatus.Closed))
                return new(null, Reason: "A reply-intent case failed: the classifier's chain gave no answer.");
            var baselineRuns = before.Where(row => row.Reply is null).OrderBy(row => row.Case, StringComparer.Ordinal).Select(row => row.RunId).ToArray();
            var candidateRuns = after.Where(row => row.Reply is null).OrderBy(row => row.Case, StringComparer.Ordinal).Select(row => row.RunId).ToArray();
            if (!await Store(sp).CasesFinishedAsync(baselineRuns, candidateRuns, ReviewService.CloseAuditNode, ct))
                return new(null, Reason: "An eval case failed, was closed, did not finish, or reviewed a different revision.");
            var evals = sp.GetRequiredService<ReviewEvalService>();
            var result = await evals.LayerCandidateAsync(candidate, baseline, "Activation eval", ct);
            if (result.Cases.Count == 0 || result.Cases.Count != before.Count)
                return new(null, Reason: "The activation comparison did not score every suite case.");
            if (result.Cases.Any(row => row.BaselineState != "scored" || row.CandidateState != "scored"))
                return new(null, Reason: "An eval case was missing or could not be scored.");
            return new(result.Decision, result.Pending, Reason: result.Reasons.FirstOrDefault());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            return new(null, Reason: "The activation eval evidence could not be read.");
        }
    }

    private static bool SameCases(IReadOnlyList<ReviewEvalRunRow> before, IReadOnlyList<ReviewEvalRunRow> after, string suite)
    {
        if (before.Count == 0 || before.Count != after.Count)
            return false;
        var all = before.Concat(after);
        return all.All(row => row.Suite == suite && row.Repeat == 1 && !string.IsNullOrEmpty(row.CaseHash))
            && before.Select(row => row.Case).Distinct(StringComparer.Ordinal).Count() == before.Count
            && before.Select(row => (row.Case, row.CaseHash)).ToHashSet().SetEquals(after.Select(row => (row.Case, row.CaseHash)));
    }

    private async Task<string?> CurrentHashAsync(IServiceProvider sp, Draft draft, CancellationToken ct)
    {
        if (draft.Policy is { } policy)
        {
            if (review.Value.Layers?.PolicyBundle(policy.Scope, policy.Key) is not null)
                return null;
            var old = await sp.GetRequiredService<IReviewPolicyStore>().FindAsync(policy.Scope, policy.Key, ct);
            return old is { Deleted: false } ? Hash(old.PolicyJson) : policy.PolicyJson is not null ? Hash("absent") : null;
        }

        if (draft.Pin is { } pin)
        {
            var configured = review.Value.Sources.FirstOrDefault(source => source.Name == pin.SourceName);
            if (configured is null || Fingerprint(configured) != draft.SourceFingerprint
                || !ReviewSources.IsCommitId(pin.ToSha) || !ReviewSources.IsCommitId(pin.FromSha))
                return null;
            var pins = sp.GetRequiredService<IReviewSourcePinStore>();
            var events = await pins.EventsForAsync([configured.Name], ct);
            return ReviewSourcePins.Effective(configured, events) is { } current ? Hash(draft.SourceFingerprint + ":" + current) : null;
        }

        var workflows = sp.GetRequiredService<ReviewWorkflowService>();
        if (draft.Overlay is not { } overlay || workflows.DefaultHash != overlay.DefaultHash
            || string.IsNullOrWhiteSpace(review.Value.WorkflowOverlayPath))
            return null;
        try
        {
            var text = await File.ReadAllTextAsync(review.Value.WorkflowOverlayPath.Trim(), ct);
            if (ReviewWorkflowOverlay.HashOf(text) != overlay.InputHash)
                return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return (await LiveOverlayAsync(sp, ct))?.Hash ?? workflows.DefaultHash;
    }

    private async Task ApplyAsync(IServiceProvider sp, ReviewSourcePinEvent hold, Draft draft, CancellationToken ct)
    {
        if (draft.Policy is { } policy)
        {
            if (await sp.GetRequiredService<IReviewPolicyStore>().WriteAsync(policy.Scope, policy.Key, policy.PolicyJson,
                hold.Actor, draft.Reason, Now, ct) is null)
                throw new InvalidOperationException("The stored policy layer changed before apply.");
        }
        else if (draft.Pin is { } pin)
        {
            pin.At = Now;
            await sp.GetRequiredService<IReviewSourcePinStore>().AddAsync(pin, ct);
        }
        else if (draft.Overlay is { } overlay)
        {
            var store = Store(sp);
            if (await store.UnscopedRevisionAsync(hold.ConfigSha, ct) is null)
                store.AddRevision(Revision(overlay.Name, hold.ConfigSha, overlay.GraphJson));
            hold.NewHash = hold.ConfigSha;
        }
    }

    private static async Task<ReviewWorkflowRevision?> LiveOverlayAsync(IServiceProvider sp, CancellationToken ct)
    {
        var workflows = sp.GetRequiredService<ReviewWorkflowService>();
        var store = Store(sp);
        var legacy = await store.LiveOverlayAsync(workflows.OverlayRevisionPrefix + " ", ct);
        var accepted = await store.LatestAcceptedAsync(OverlaySource, ct);
        return accepted?.NewHash is { } hash && (legacy is null || accepted.At >= legacy.CreatedAt)
            ? await store.UnscopedRevisionAsync(hash, ct) ?? legacy : legacy;
    }

    private async Task<ReviewWorkflowRevision> DefaultAsync(IServiceProvider sp, CancellationToken ct)
    {
        var workflows = sp.GetRequiredService<ReviewWorkflowService>();
        var store = Store(sp);
        await sp.GetRequiredService<IAdvisoryLocks>().AcquireAsync("review-activation:default-workflow", ct);
        if (await store.UnscopedRevisionAsync(workflows.DefaultHash, ct) is { } revision)
            return revision;
        revision = Revision(workflows.Default.Name, workflows.DefaultHash, GraphJson(workflows.Default));
        store.AddRevision(revision);
        await sp.GetRequiredService<IUnitOfWork>().SaveAsync(ct);
        return revision;
    }

    private ReviewWorkflowRevision Revision(string name, string hash, string graphJson) => new()
    {
        Id = Guid.NewGuid(),
        Name = name.Length <= 200 ? name : name[..200],
        Hash = hash,
        GraphJson = graphJson,
        CreatedAt = Now,
    };

    private static IReviewActivationEvalStore Store(IServiceProvider sp) => sp.GetRequiredService<IReviewActivationEvalStore>();

    private static void Reject(ReviewSourcePinEvent hold, string reason)
    {
        hold.Action = ReviewSourcePins.Rejected;
        hold.Note = reason.Length <= 2000 ? reason : reason[..2000];
    }

    private static Draft? Read(ReviewSourcePinEvent row)
    {
        if (row.Draft is null)
            return null;
        try
        {
            var draft = JsonSerializer.Deserialize<Draft>(row.Draft);
            return draft is not null && (row.SourceName switch
            {
                PolicySource => draft is { Policy: not null, Pin: null, Overlay: null },
                ChecksSource => draft is { Policy: null, Pin: not null, Overlay: null },
                OverlaySource => draft is { Policy: null, Pin: null, Overlay: not null },
                _ => false,
            }) ? draft : null;
        }
        catch (JsonException) { return null; }
    }

    internal static bool Pair(string value, out string baseline, out string candidate)
    {
        var ids = value.Split(':');
        baseline = ids[0];
        candidate = ids.Length == 2 ? ids[1] : "";
        return baseline.Length == 12 && candidate.Length == 12 && baseline != candidate
            && baseline.All(char.IsAsciiHexDigit) && candidate.All(char.IsAsciiHexDigit);
    }

    private static ReviewActivationHold ToHold(ReviewSourcePinEvent row, string suite)
    {
        Pair(row.ToSha, out var baseline, out var candidate);
        var state = row.Action == Pending ? "running" : row.Action.ToLowerInvariant();
        return new(row.Id, row.SourceName, suite, baseline, candidate, state, row.Note, row.FromSha, row.ConfigSha, row.At);
    }

    private static string EvalId() => Guid.NewGuid().ToString("N")[..12];
    private static string GraphJson(WorkflowDefinition graph) =>
        JsonSerializer.Serialize(ReviewWorkflowService.ToDto(graph, null), ReviewWorkflowService.GraphJsonOptions);
    internal static string Fingerprint(ReviewSourceSettings source) => Hash(JsonSerializer.Serialize(source));
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
