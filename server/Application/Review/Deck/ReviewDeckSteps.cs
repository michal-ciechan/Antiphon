using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>GitHub #217: what the deck node stores as its output: the deck it wrote and the engine's notes, never the deck itself.</summary>
public sealed record ReviewDeckNodeOutput(Guid DeckId, string Title, string HeadSha, int Slides, IReadOnlyList<string> Problems);

/// <summary>A generated and stored deck, the engine's notes and the model spend.</summary>
public sealed record ReviewDeckGenerated(ReviewDeck Deck, IReadOnlyList<string> Problems, NodeUsage Usage);

/// <summary>
/// GitHub #217: the <c>ExplainerDeck</c> step (a completion node that sits after <c>verify</c>) and the generation it shares with the run
/// page's on-demand "Generate deck". The deck is stored as a run artifact (<see cref="IReviewDeckStore"/>) keyed by repo, PR and head SHA.
/// The node is not in the default graph: a deck costs a model call per run, so a workflow adds it (or a person asks from the run page).
/// </summary>
public static class ReviewDeckSteps
{
    public const string Step = "ExplainerDeck";
    public const string NodeSource = "node";
    public const string OnDemandSource = "on-demand";

    internal static async Task<NodeResult> DeckAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var chain = walk.ChainName(node);
        try
        {
            var made = await GenerateAsync(walk, chain, node.StringParam("focus"), NodeSource, execution.Id, null, ct);
            return NodeResult.Ok(null, $"Deck written: {made.Deck.Slides} slides at {Short(made.Deck.HeadSha)}"
                    + (made.Problems.Count > 0 ? $"; {made.Problems.Count} model reference(s) dropped or downgraded" : ""),
                new ReviewDeckNodeOutput(made.Deck.Id, made.Deck.Title, made.Deck.HeadSha, made.Deck.Slides, made.Problems), made.Usage);
        }
        catch (DecisionChainException ex)
        {
            return NodeResult.Fail($"Deck chain '{chain}' failed: {DecisionChainException.SummarizeCalls(ex.Calls)}",
                ex.Calls.Count > 0 && ex.Calls.Any(c => c.ResolvedModel is not null) ? NodeUsage.From(ex.Calls, ex.Calls.Sum(c => c.CostUsd)) : null);
        }
    }

    /// <summary>Builds, checks and stores one deck for the walk's iteration; <paramref name="focus"/> is a path or diff anchor, or null.</summary>
    internal static async Task<ReviewDeckGenerated> GenerateAsync(ReviewWalk walk, string chain, string? focus, string source, Guid? executionId,
        string? createdBy, CancellationToken ct)
    {
        var inputs = await InputsAsync(walk, focus, ct);
        var draft = ReviewDeckBuilder.Prepare(inputs, walk.Services.GetRequiredService<ReviewFileClassifier>());
        var completions = walk.Services.GetRequiredService<CompletionChain>();
        var answered = await completions.CompleteAsync(chain, draft.Request with { CorrelationId = $"deck-{walk.Run.Id:N}-{walk.Iteration.Iteration}" },
            ReviewDeckBuilder.RejectAnswer, 0, ct);
        var head = inputs.HeadSha;
        var result = await ReviewDeckBuilder.AssembleAsync(draft, answered.Text, (path, token) => walk.ReadReviewFileAsync(head, path, token), ct);

        var deck = new ReviewDeck
        {
            Id = Guid.NewGuid(), RunId = walk.Run.Id, ExecutionId = executionId, Repo = inputs.Repo, PrNumber = inputs.Number, HeadSha = head,
            BaseSha = inputs.BaseSha, Iteration = walk.Iteration.Iteration, Kind = "reviewer",
            Title = $"{inputs.Repo}{(inputs.Number is { } n ? $"#{n}" : "")} at {Short(head)}", FocusFile = draft.FocusFile, Source = source,
            CreatedBy = createdBy, Slides = result.Story.Slides.Count,
            StoryJson = JsonSerializer.Serialize(result.Story, ReviewWalk.Json), HunksJson = JsonSerializer.Serialize(result.Hunks, ReviewWalk.Json),
            ProblemsJson = JsonSerializer.Serialize(result.Problems, ReviewWalk.Json), Model = answered.ServedBy.ResolvedModel, CostUsd = answered.CostUsd,
            CreatedAt = walk.Now(),
        };

        // A scope of its own: the walk's unit of work is the executor's, and a deck save must not flush the walk's pending rows.
        await using (var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IReviewDeckStore>().AddAsync(deck, ct);

        return new ReviewDeckGenerated(deck, result.Problems, NodeUsage.From(answered.Calls, answered.CostUsd));
    }

    /// <summary>
    /// The deck's inputs from what the run already holds: the PR (title, body, author, pinned SHAs), the changed files and the diff at the
    /// iteration's pinned range, categorise and select, the findings collate kept and verify did not drop, the size, and the check runs
    /// and review states when the host can read them.
    /// </summary>
    internal static async Task<ReviewDeckInputs> InputsAsync(ReviewWalk walk, string? focus, CancellationToken ct)
    {
        var subject = walk.Run.Subject;
        var range = walk.WholeRange;
        var pr = await walk.PullRequestAsync(ct);
        IReadOnlyList<CodeHostChangedFile> files;
        try
        {
            files = await walk.Host.ListChangedFilesAsync(walk.Binding.Target, range, ct);
        }
        catch (CodeHostException)
        {
            files = [];
        }

        string? diff;
        try
        {
            diff = await walk.DiffAsync(range, ct);
        }
        catch (CodeHostException)
        {
            diff = null;
        }

        CodeHostPullRequestSignals? signals;
        try
        {
            signals = await walk.Host.GetPullRequestSignalsAsync(walk.Binding.Target, range.HeadSha, ct);
        }
        catch (CodeHostException)
        {
            signals = null;
        }

        var collate = ReviewWalk.Output<CollateOutput>(walk.LatestOf(ReviewWorkflowSteps.CollateFindings));
        var verify = ReviewWalk.Output<VerifyOutput>(walk.LatestOf("VerifyFindings"));
        var kept = verify?.Kept.ToHashSet(StringComparer.Ordinal);
        var findings = (collate?.Candidates ?? []).Where(c => c is not null && (kept is null || kept.Contains(c.Cid))).ToList();
        return new ReviewDeckInputs(subject.Host.ToString(), subject.Repo, subject.PrNumber, pr?.Title ?? subject.Title, range.BaseSha, range.HeadSha,
            pr?.AuthorLogin ?? subject.AuthorLogin, pr?.Url, pr?.Description, diff, files,
            ReviewWalk.Output<CategorisationOutcome>(walk.LatestOf("Categorise")),
            ReviewWalk.Output<SelectOutput>(walk.LatestOf(ReviewWorkflowSteps.SelectChecks)),
            findings, ReviewWalk.Output<ReviewIntake.IntakeOutput>(walk.LatestOf("Intake"))?.Size?.Bucket, signals, focus);
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
}
