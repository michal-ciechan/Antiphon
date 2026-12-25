using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Deck;

internal enum DeckEvidenceCompatibility { Unknown, Incompatible, DecisionsChanged, FindingsChanged, Compatible }

// Include the execution even for an empty publication. Before Publish, bind the deck
// to the actual pending evidence. The live set also changes when a finding is closed.
internal sealed record ReviewDeckEvidence(Guid? PublicationId, IReadOnlyList<FindingCandidate> Findings,
    CategorisationOutcome? Categorisation, SelectOutput? Selection)
{
    // A Questions write can reconcile live findings only within one publication and decision set.
    // A whole-deck update across heads can recompute decisions, but needs matching finding evidence.
    // Older writers emitted one opaque digest and cannot prove either condition.
    internal string Key { get; } = "4:" + Hash(new
    {
        PublicationId, Categorisation,
        Checks = (Selection?.Candidates ?? []).Select(c => new { c.Id, c.Title, c.Severity, c.Probability }),
    }) + ":" + Hash(new { PublicationId, Findings = Findings.OrderBy(f => f.Cid, StringComparer.Ordinal) });

    internal static string MemberKey(IEnumerable<(string Repo, int Number, Guid? RunId, string? Evidence)> members) =>
        Hash(members.Select(m => new { Repo = m.Repo.ToLowerInvariant(), m.Number, m.RunId, m.Evidence })
            .OrderBy(m => m.Repo, StringComparer.Ordinal).ThenBy(m => m.Number));

    private static string Hash(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, ReviewWalk.Json)));

    // The only authority for reusing a stored story or displaying its findings as verified.
    internal static DeckEvidenceCompatibility Compatibility(DeckStory? story, string? currentKey)
    {
        if (story?.FindingEvidence is not { Length: > 0 } recorded || string.IsNullOrEmpty(currentKey))
            return DeckEvidenceCompatibility.Unknown;
        if (recorded == currentKey)
            return DeckEvidenceCompatibility.Compatible;
        if (recorded.Split(':') is ["4", var decisions, var findings] && IsDigest(decisions) && IsDigest(findings)
            && currentKey.Split(':') is ["4", var currentDecisions, var currentFindings])
        {
            if (decisions == currentDecisions)
                return DeckEvidenceCompatibility.FindingsChanged;
            if (findings == currentFindings)
                return DeckEvidenceCompatibility.DecisionsChanged;
        }
        return DeckEvidenceCompatibility.Incompatible;

        static bool IsDigest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitUpper);
    }
}

/// <summary>Decisions needed to use a per-PR deck in this iteration of the pinned workflow.</summary>
internal static class ReviewDeckReadiness
{
    internal static async Task<ReviewDeck?> CompatibleAsync(IReviewDeckStore decks, ReviewDeckHeader header, string? currentKey, CancellationToken ct)
    {
        if (currentKey is null || await decks.FindAsync(header.Id, ct) is not { } deck)
            return null;
        return ReviewDeckEvidence.Compatibility(DeckStory.Read(deck.StoryJson), currentKey) == DeckEvidenceCompatibility.Compatible ? deck : null;
    }

    // Callers have already checked the owner's current decisions. A same-head hit can
    // still be unusable if the slide writer cannot recover its original graph.
    internal static async Task<ReviewDeck?> ReusableAsync(ReviewWalk current, IReviewDeckStore decks, ReviewDeckHeader header,
        ReviewDeckEvidence evidence, CancellationToken ct)
    {
        if (await CompatibleAsync(decks, header, evidence.Key, ct) is not { } deck)
            return null;
        if (header.Iteration == current.Iteration.Iteration)
            return deck;
        if (current.Run.Iterations.FirstOrDefault(i => i.Iteration == header.Iteration) is not { } iteration ||
            await OriginalWorkflowAsync(current.Services.GetRequiredService<IReviewStore>(), deck, ct) is not { } workflow)
            return null;
        var original = new ReviewWalk(current.Services, current.Store, current.Work, current.Run, iteration,
            workflow, current.Services.GetRequiredService<TimeProvider>());
        return MissingInputs(original).Count == 0 ? deck : null;
    }

    internal static async Task<WorkflowDefinition?> OriginalWorkflowAsync(IReviewStore store, ReviewDeck deck, CancellationToken ct)
    {
        // A legacy story has no pin. Never substitute the latest graph or the embedded default.
        using var story = JsonDocument.Parse(deck.StoryJson);
        if (!story.RootElement.TryGetProperty("workflowRevisionId", out var pin) || pin.ValueKind != JsonValueKind.String ||
            !pin.TryGetGuid(out var id) || await store.PinnedGraphJsonAsync(id, ct) is not { } json)
            return null;
        return ReviewWorkflowService.FromStoredGraph(json);
    }

    internal static IReadOnlyList<string> MissingInputs(ReviewWalk walk)
    {
        var categorise = walk.LatestOf("Categorise");
        var select = walk.LatestOf(ReviewWorkflowSteps.SelectChecks);
        var route = SimpleRoute(walk);
        bool Requires(string step) => walk.Workflow.Nodes.Any(n => n.Run == step && (route is null || route.Contains(n.Id)));

        var missing = new List<string>();
        if ((categorise is not null || Requires("Categorise")) &&
            ReviewInputResolver.Read<CategorisationOutcome>(categorise) is not { ChangeKind.Length: > 0, Categories: not null })
            missing.Add("categorise");
        if ((select is not null || Requires(ReviewWorkflowSteps.SelectChecks)) &&
            ReviewInputResolver.Read<SelectOutput>(select) is not { Candidates: not null })
            missing.Add("select");
        return missing;
    }

    // Follow the recorded walk up to its first unresolved choice. The executor saves an
    // outcome before creating the successor, so the last outcome matters even in that gap.
    private static HashSet<string>? SimpleRoute(ReviewWalk walk)
    {
        // GitHub #365: a lane's route skips categorise as a simple one does.
        if (walk.LatestOf("SimpleChange") is not { Status: ReviewNodeStatus.Succeeded, Outcome: "simple" or ReviewIntakeSteps.LaneOutcome } simple)
            return null;
        var edges = walk.Workflow.Edges.ToLookup(e => e.From);
        if (ReviewWorkflowRouting.NextEdge(edges[simple.NodeId], simple.Outcome) is not { } selected)
            return null;

        var entry = walk.EntryNodeId;
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        var successors = walk.Run.Nodes
            .Where(n => n.Iteration == simple.Iteration && n.ItemKey is null && n.Sequence > simple.Sequence)
            .OrderBy(n => n.Sequence);
        foreach (var next in successors)
        {
            // A persisted successor also resolves a limited edge's overflow.
            if (next.NodeId != selected.To && next.NodeId != selected.Overflow)
                break;
            if (next.NodeId == entry)
                return reachable;
            if (next.Status is not (ReviewNodeStatus.Succeeded or ReviewNodeStatus.Skipped or ReviewNodeStatus.FailedContinued))
            {
                pending.Push(next.NodeId);
                break;
            }
            reachable.Add(next.NodeId);
            // Dry-run stops and superseded waits end this route without a merge or close edge.
            if (ReviewWorkflowRouting.NextEdge(edges[next.NodeId], next.Outcome) is not { } chosen)
                return reachable;
            selected = chosen;
        }
        if (pending.Count == 0)
            Enqueue(selected);

        // A future visit to a node (including a loop) can take a different branch.
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryPop(out var id))
        {
            if (id == entry || !visited.Add(id))
                continue;
            reachable.Add(id);
            foreach (var edge in edges[id])
                Enqueue(edge);
        }
        return reachable;

        void Enqueue(WorkflowEdge edge)
        {
            pending.Push(edge.To);
            if (edge.Overflow is { } overflow)
                pending.Push(overflow);
        }
    }
}
