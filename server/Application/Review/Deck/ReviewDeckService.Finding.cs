using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;

namespace Antiphon.Server.Application.Review.Deck;

public sealed partial class ReviewDeckService
{
    /// <summary>
    /// GitHub #317: opens the deck for one finding of the run (<paramref name="finding"/> is its key, <c>F3</c>, or its id). A deck stored
    /// for this run, head SHA, prompt version and the finding's key and lines is served with no model call; otherwise one call writes it
    /// whole. A new push or a moved finding misses the cache, so the next open writes a new deck. The setting is <c>deck.kinds.finding</c>
    /// over <c>deck.generation</c> (lazy by default: written when first opened).
    /// </summary>
    public async Task<ReviewDeckOpenDto> OpenFindingAsync(Guid runId, string? finding, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(finding))
            throw new BadRequestException("A finding deck names its finding: finding=F3 (the finding's key) or the finding's id.");
        var run = await ReadableRunAsync(runId, ReviewRunGraph.Walk, ct);
        RequireEnabled(await SettingAsync(run, ct, ReviewDeckKinds.Finding));
        var found = ReviewDeckFinding.Find(await store.FindingsAsync(reads.ScopeFor(viewer), runId, null, ct), finding)
            ?? throw new NotFoundException("Review finding", finding.Trim());
        var walk = await ReadyWalkAsync(run, ct);
        var head = walk.WholeRange.HeadSha;
        var promptVersion = await PromptVersionAsync(run, ReviewDeckKinds.Finding, walk.Workflow, ct);
        var findingKey = ReviewDeckFinding.KeyOf(found);
        var gate = Generating.GetOrAdd($"{run.Id:N}|{head}|{ReviewDeckKinds.Finding}|{findingKey}|{promptVersion}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // A finding's key belongs to its run (F3 of another run is another finding), so only this run's decks are reused.
            var cached = (await decks.FindCachedAsync(run.Id, run.Subject.Repo, run.Subject.PrNumber, head, ReviewDeckKinds.Finding, promptVersion, ct,
                findingKey)).FirstOrDefault(h => h.RunId == run.Id);
            if (cached is not null && await ReviewDeckReadiness.CompatibleAsync(decks, cached,
                    (await ReviewDeckSteps.EvidenceAsync(walk, ct)).Key, ct) is not null)
                return new ReviewDeckOpenDto(Summary(cached, runId, head, currentPrompt: promptVersion), true, 0);

            var chain = ChainOf(walk, walk.Workflow);
            ReviewDeckGenerated made;
            try
            {
                made = await ReviewDeckFinding.GenerateAsync(walk, chain, found, ReviewDeckSteps.LazySource, viewer.Login, ct);
            }
            catch (DecisionChainException ex)
            {
                throw new ServiceUnavailableException($"The deck chain '{chain}' gave no usable answer: {DecisionChainException.SummarizeCalls(ex.Calls)}",
                    "review_deck_model_failed");
            }
            catch (FormatException ex)
            {
                throw new ServiceUnavailableException($"The deck chain '{chain}' gave no usable answer: {ex.Message}", "review_deck_model_failed");
            }

            return new ReviewDeckOpenDto(Summary(Header(made.Deck), runId, head, currentPrompt: made.Deck.PromptVersion), false, made.Usage.Calls.Count);
        }
        finally
        {
            gate.Release();
        }
    }
}
