using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #217: a deck as the Deck tab and the standalone page list it. <see cref="StandalonePath"/> is the stable web page of this deck
/// (add <c>#/3</c> for slide 3); <see cref="DownloadPath"/> is the single-file HTML; <see cref="CurrentRun"/> is false for a deck of
/// another run of the same PR.
/// </summary>
public sealed record ReviewDeckSummaryDto(Guid Id, Guid RunId, string Repo, int? PrNumber, string HeadSha, int Iteration, string Kind, string Title,
    string? FocusFile, string Source, string? CreatedBy, int Slides, string? Model, decimal CostUsd, DateTime CreatedAt, bool CurrentRun,
    string StandalonePath, string DownloadPath);

/// <summary>
/// GitHub #217: a run's decks and every readable deck of its PR. <see cref="DeckNode"/> is the run's workflow deck node, or null when its
/// graph has none (the default): then decks come only from "Generate deck".
/// </summary>
public sealed record ReviewDeckListDto(Guid RunId, IReadOnlyList<ReviewDeckSummaryDto> Decks, string? DeckNode);

/// <summary>GitHub #217: one deck with its story and hunks JSON and the engine's notes.</summary>
public sealed record ReviewDeckDto(ReviewDeckSummaryDto Deck, JsonElement Story, JsonElement Hunks, IReadOnlyList<string> Problems);

/// <summary>GitHub #217: an on-demand deck request; <see cref="Focus"/> is a changed path or a diff anchor from the request URL.</summary>
public sealed record ReviewDeckGenerateRequest(string? Focus);

/// <summary>
/// GitHub #217: the deck routes behind the run's read scope. A viewer who cannot read the run gets 403 (the run exists, but not for
/// them) and an unknown run is 404; any user who can read the run can list, open, download and generate its decks.
/// </summary>
public sealed class ReviewDeckService(IReviewStore store, IReviewDeckStore decks, ReviewReadScope reads, ReviewViewer viewer,
    IServiceProvider services, IReviewWalkStore walkStore, IUnitOfWork work, ReviewWorkflowService workflows, TimeProvider time)
{
    public async Task<ReviewDeckListDto> ListAsync(Guid runId, CancellationToken ct)
    {
        var run = await ReadableRunAsync(runId, ReviewRunGraph.Subject, ct);
        var scope = reads.ScopeFor(viewer);
        var visible = new Dictionary<Guid, bool> { [runId] = true };
        var rows = new List<ReviewDeckSummaryDto>();
        foreach (var header in await decks.ListAsync(runId, run.Subject.Repo, run.Subject.PrNumber, ct))
        {
            if (!visible.TryGetValue(header.RunId, out var ok))
                visible[header.RunId] = ok = await store.RunVisibleAsync(scope, header.RunId, ct);
            if (ok)
                rows.Add(Summary(header, runId));
        }

        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        var node = workflow.Nodes.FirstOrDefault(n => n.Run == ReviewDeckSteps.Step)?.Id;
        return new ReviewDeckListDto(runId, rows, node);
    }

    public async Task<ReviewDeckDto> GetAsync(Guid runId, Guid deckId, CancellationToken ct)
    {
        var deck = await DeckAsync(runId, deckId, ct);
        using var story = JsonDocument.Parse(deck.StoryJson);
        using var hunks = JsonDocument.Parse(deck.HunksJson);
        return new ReviewDeckDto(Summary(Header(deck), runId), story.RootElement.Clone(), hunks.RootElement.Clone(),
            JsonSerializer.Deserialize<List<string>>(deck.ProblemsJson) ?? []);
    }

    /// <summary>The single-file HTML and its download name.</summary>
    public async Task<(string Html, string FileName)> DownloadAsync(Guid runId, Guid deckId, CancellationToken ct)
    {
        var deck = await DeckAsync(runId, deckId, ct);
        var name = $"{deck.Repo.Replace('/', '-')}{(deck.PrNumber is { } n ? $"-pr{n}" : "")}-{deck.HeadSha[..Math.Min(7, deck.HeadSha.Length)]}-deck.html";
        return (ReviewDeckHtml.Render(deck), name);
    }

    /// <summary>
    /// Generates a deck now, from what the run holds, at its latest iteration's pinned head: one model call on the run's deck node chain
    /// (else the default completion chain). Always available, whether or not the workflow has the deck node.
    /// </summary>
    public async Task<ReviewDeckSummaryDto> GenerateAsync(Guid runId, ReviewDeckGenerateRequest? request, CancellationToken ct)
    {
        var run = await ReadableRunAsync(runId, ReviewRunGraph.Walk, ct);
        var iteration = run.Iterations.MaxBy(i => i.Iteration)
            ?? throw new ConflictException("The run has no iteration to explain yet.", "review_deck_no_iteration");
        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        var walk = new ReviewWalk(services, walkStore, work, run, iteration, workflow, time);
        var chain = workflow.Nodes.FirstOrDefault(n => n.Run == ReviewDeckSteps.Step) is { } node
            ? walk.ChainName(node)
            : ReviewCompletionSettings.DefaultChain;
        var focus = request?.Focus is { Length: > 0 and <= 1024 } asked ? asked : null;
        try
        {
            var made = await ReviewDeckSteps.GenerateAsync(walk, chain, focus, ReviewDeckSteps.OnDemandSource, null, viewer.Login, ct);
            return Summary(Header(made.Deck), runId);
        }
        catch (DecisionChainException ex)
        {
            throw new ServiceUnavailableException($"The deck chain '{chain}' gave no usable answer: {DecisionChainException.SummarizeCalls(ex.Calls)}",
                "review_deck_model_failed");
        }
    }

    private async Task<ReviewDeck> DeckAsync(Guid runId, Guid deckId, CancellationToken ct)
    {
        await ReadableRunAsync(runId, ReviewRunGraph.Run, ct);
        var deck = await decks.FindAsync(deckId, ct);
        return deck is not null && deck.RunId == runId ? deck : throw new NotFoundException("Review deck", deckId);
    }

    private async Task<ReviewRun> ReadableRunAsync(Guid runId, ReviewRunGraph graph, CancellationToken ct)
    {
        if (await store.FindRunAsync(reads.ScopeFor(viewer), runId, graph, tracked: false, ct) is { } run)
            return run;
        if (await store.RunVisibleAsync(ReviewRunScope.Instance, runId, ct))
            throw new ForbiddenException("You cannot read this review run, so you cannot open its decks.", "review_deck_forbidden");
        throw reads.RunNotFound(runId);
    }

    private static ReviewDeckHeader Header(ReviewDeck d) => new(d.Id, d.RunId, d.Repo, d.PrNumber, d.HeadSha, d.Iteration, d.Kind, d.Title,
        d.FocusFile, d.Source, d.CreatedBy, d.Slides, d.Model, d.CostUsd, d.CreatedAt);

    private static ReviewDeckSummaryDto Summary(ReviewDeckHeader h, Guid runId) => new(h.Id, h.RunId, h.Repo, h.PrNumber, h.HeadSha, h.Iteration,
        h.Kind, h.Title, h.FocusFile, h.Source, h.CreatedBy, h.Slides, h.Model, h.CostUsd, h.CreatedAt, h.RunId == runId,
        $"/reviews/{h.RunId:D}/decks/{h.Id:D}", $"/api/review-runs/{h.RunId:D}/decks/{h.Id:D}/download");
}
