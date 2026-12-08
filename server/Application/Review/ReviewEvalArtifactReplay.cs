using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

public sealed record ReviewEvalArtifactCase(string Case, ReviewEvalRunState State);
public sealed record ReviewEvalArtifactBundle(int Version, string EvalId, string Suite, IReadOnlyList<ReviewEvalArtifactCase> Cases);

internal static class ReviewEvalArtifactReplay
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int Version = 1;
    private const int MaxChunks = 1024;
    private sealed record Manifest(int Version, Guid Generation, int Chunks, bool Excluded);

    internal static ReviewArtifactLocation? Location(ReviewRun run) =>
        run.Nodes.Where(n => n.Iteration == 1 && n.ItemKey is null).MinBy(n => n.Sequence) is { } entry
            ? ReviewArtifactLocation.For(run, entry)
            : null;

    /// <summary>
    /// The run's scored state. GitHub #214: <paramref name="costUsd"/> is the run's cost over all its executions (reviewer fan-out
    /// items included), not the stored run row's figure, which before #214 left the reviewers out.
    /// </summary>
    internal static ReviewEvalRunState Project(ReviewRun run, IEnumerable<ReviewFinding> findings,
        IReadOnlyList<string> selected, IEnumerable<VerifyDecision> decisions, decimal saved, decimal costUsd, ReviewPackContextMode? packMode = null) =>
        new(run.Id, run.Status, run.Categories, selected,
            findings.Select(f => new ReviewEvalFinding(f.Key, f.FilePath, f.LineStart ?? 0, f.Severity, f.Title, f.Body ?? "", f.Posted)
            {
                // GitHub #155: the placement decision and the scores behind it, for placement expectations.
                Placement = f.Placement, PlacedBy = f.PlacedBy, Confidence = f.Confidence, Facts = f.VerifierFacts,
                // GitHub #192: the suggestion, for mustNotSuggest and a must-find's direction.
                Suggestion = f.Suggestion,
            }).ToList(),
            costUsd, saved)
        {
            VerifyDecisions = decisions.ToList(), PackMode = packMode?.ToString(),
            // GitHub #206: a dry run, or a host that takes no reviews (a Local commit pair), posts nothing: score its placement decisions.
            PostedFromPlacement = CouldNotPost(run),
            // GitHub #212: the head the run reviewed, and the PR's own head when its intake was pinned to the case's headSha.
            ReviewedHeadSha = run.Subject?.HeadSha is { Length: > 0 } head ? head : null,
            PullRequestHeadSha = ReviewIntake.Pin(run.Nodes)?.PullRequestHeadSha,
        };

    /// <summary>GitHub #212: <paramref name="state"/> with the PR's own head from the run's pinned intake among <paramref name="executions"/>.</summary>
    internal static ReviewEvalRunState WithPin(ReviewEvalRunState state, IEnumerable<ReviewNodeExecution> executions) =>
        ReviewIntake.Pin(executions) is { } pin ? state with { PullRequestHeadSha = pin.PullRequestHeadSha } : state;

    /// <summary>GitHub #206: whether the run could not post its findings: a dry run, or a code host that takes no reviews (Local).</summary>
    internal static bool CouldNotPost(ReviewRun run) => run.DryRun || run.Subject?.Host == ReviewHost.Local;

    /// <summary>
    /// GitHub #207: the gate, outcome and categorise facts the case format's <c>needsHuman</c>, <c>humanReasonsInclude</c>,
    /// <c>botApproves</c>, <c>changeKindIn</c>, score bounds and <c>candidatesInclude</c> read: the run's sticky human-approval answer and
    /// blast-radius scores, and from <paramref name="executions"/> (the run's node executions; <paramref name="stepOf"/> names each node's
    /// step) the latest human-approval reasons, whether bot-approve succeeded, categorise's change kind and select's candidates.
    /// </summary>
    internal static ReviewEvalRunState WithOutcome(ReviewEvalRunState state, ReviewRun run, IEnumerable<ReviewNodeExecution> executions,
        Func<string, string?> stepOf)
    {
        var latest = executions.Where(n => n.ItemKey == null && n.Status == ReviewNodeStatus.Succeeded && n.OutputJson != null)
            .GroupBy(n => stepOf(n.NodeId) ?? "")
            .ToDictionary(g => g.Key, g => g.OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).First(), StringComparer.Ordinal);
        T? Output<T>(string step) where T : class
        {
            try
            {
                return latest.TryGetValue(step, out var node) ? ReviewWalk.Output<T>(node) : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return state with
        {
            NeedsHuman = run.NeedsHumanApproval,
            HumanReasons = Output<ApprovalVerdict>("NeedsHumanApproval")?.Reasons ?? [],
            BotApproved = latest.ContainsKey("BotApprove"),
            ChangeKind = Output<CategorisationOutcome>("Categorise")?.ChangeKind,
            Blast = new ReviewEvalBlast(run.BlastReach, run.BlastExternalContract, run.BlastData, run.BlastRollbackAtRelease,
                run.BlastReversalAfterMonths, run.BlastExposure),
            Candidates = Output<SelectOutput>(Workflows.ReviewWorkflowSteps.SelectChecks)?.Candidates.Select(c => c.Id).ToList() ?? [],
        };
    }

    /// <summary>GitHub #207: the steps whose latest output <see cref="WithOutcome"/> reads beside categorise and select (code nodes).</summary>
    internal static readonly IReadOnlyList<string> OutcomeSteps = ["NeedsHumanApproval", "BotApprove"];

    internal static ReviewPackContextMode? PackMode(IEnumerable<ReviewNodeExecution> executions) =>
        ReviewWalk.Output<PacksOutput>(executions.Where(n => n.ItemKey == null
            && n.Status == ReviewNodeStatus.Succeeded && n.OutputJson != null)
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).FirstOrDefault())?.Mode;

    internal static ReviewEvalRunState WithPackEvidence(ReviewEvalRunState state, ReviewRun run,
        IEnumerable<ReviewNodeExecution> executions)
    {
        var outputs = executions.Where(n => n.ItemKey == null && n.Status == ReviewNodeStatus.Succeeded && n.OutputJson != null)
            .GroupBy(n => (n.Iteration, n.NodeId))
            .Select(g => g.MaxBy(n => n.Sequence)!)
            .OrderBy(n => n.Iteration).ThenBy(n => n.Sequence)
            .Select(n => (Node: n, Output: ReviewWalk.Output<PacksOutput>(n)))
            .Where(e => e.Output is not null).ToArray();
        var modes = outputs.Select(e => e.Output!.Mode).Distinct().ToArray();
        if (modes.Length != 1)
            return state;

        var first = run.Iterations.FirstOrDefault(i => i.Iteration == 1);
        var input = new ReviewEvalPackInput(run.Subject.Host, run.Subject.Repo, run.Subject.PrNumber,
            first?.BaseSha ?? run.Subject.BaseSha, first?.HeadSha ?? run.Subject.HeadSha, run.WorkflowHash);
        return state with
        {
            PackMode = modes[0].ToString(),
            PackEvidence = new(input, run.Nodes.Sum(n => n.InputTokens), run.Nodes.Sum(n => n.OutputTokens),
                outputs.SelectMany(e => e.Output!.Packs.Select(p =>
                    new ReviewEvalPackSize(e.Node.Iteration, e.Node.NodeId, p.Group, p.Tokens))).ToArray()),
        };
    }

    internal static IReadOnlyList<VerifyDecision> Decisions(IEnumerable<ReviewNodeExecution> executions) =>
        executions.Where(n => n.ItemKey == null && n.Status == ReviewNodeStatus.Succeeded && n.OutputJson != null)
            .GroupBy(n => (n.NodeId, n.Iteration))
            .SelectMany(g => ReviewWalk.Output<VerifyOutput>(g.MaxBy(n => n.Sequence))?.Decisions ?? []).ToList();

    internal static async Task SaveAsync(IReviewArtifactStore store, ReviewArtifactLocation location,
        ReviewEvalRunState state, bool exclude, CancellationToken ct)
    {
        state = state with
        {
            Findings = state.Findings.Select(f => f with
            {
                Title = exclude ? "" : ReviewPromptArtifacts.Redact(f.Title),
                Body = exclude ? "" : ReviewPromptArtifacts.Redact(f.Body),
            }).ToList(),
            VerifyDecisions = state.VerifyDecisions.Select(d => d with
            {
                Title = exclude ? "" : ReviewPromptArtifacts.Redact(d.Title),
            }).ToList(),
        };
        var serialized = JsonSerializer.Serialize(state, Json);
        // The JSON encoder escapes non-ASCII, so its character count is also its UTF-8 byte count.
        var count = (serialized.Length - 1) / store.MaxBytes + 1;
        if (count > MaxChunks)
            throw new InvalidOperationException("The review eval state exceeds the retained artifact limit.");
        var generation = Guid.NewGuid();
        for (var index = 0; index < count; index++)
        {
            var start = index * store.MaxBytes;
            var chunk = serialized.Substring(start, Math.Min(store.MaxBytes, serialized.Length - start));
            await store.WriteAsync(location, index + 1, ReviewArtifactParts.EvalChunk(generation), chunk, ct);
        }
        await store.WriteAsync(location, 1, ReviewArtifactParts.EvalState,
            JsonSerializer.Serialize(new Manifest(Version, generation, count, exclude), Json), ct);
    }

    internal static async Task<ReviewEvalRunState?> LoadAsync(IReviewArtifactStore store, ReviewArtifactLocation location,
        bool exclude, CancellationToken ct)
    {
        var manifest = await store.ReadAsync(location, 1, ReviewArtifactParts.EvalState, ct);
        if (manifest is null) return null;
        try
        {
            var parts = JsonSerializer.Deserialize<Manifest>(manifest, Json);
            if (parts is not { Version: Version, Chunks: > 0 and <= MaxChunks } || exclude && !parts.Excluded)
                return null;
            var state = new StringBuilder();
            for (var index = 1; index <= parts.Chunks; index++)
            {
                var chunk = await store.ReadAsync(location, index, ReviewArtifactParts.EvalChunk(parts.Generation), ct);
                if (chunk is null) return null;
                state.Append(chunk);
            }
            return JsonSerializer.Deserialize<ReviewEvalRunState>(state.ToString(), Json) is { } result
                && result.RunId == location.RunId ? result : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A bundle must be version 1 with one artifact per case.</summary>
    internal static void Check(ReviewEvalArtifactBundle bundle)
    {
        if (bundle.Version != Version || bundle.Cases.Select(c => c.Case).Distinct(StringComparer.Ordinal).Count() != bundle.Cases.Count)
            throw new ValidationException("artifacts", "The replay bundle must be version 1 with one artifact per case.");
    }

    internal static ReviewEvalScore Grade(ReviewEvalArtifactBundle bundle, IReadOnlyList<ReviewEvalCase> cases)
    {
        Check(bundle);
        var states = bundle.Cases.ToDictionary(entry => entry.Case, entry => entry.State, StringComparer.Ordinal);
        return ReviewEvals.Summarise(bundle.EvalId, bundle.Suite,
            cases.Select(c => ReviewEvals.Score(c, states.GetValueOrDefault(c.Name))).ToList());
    }
}
