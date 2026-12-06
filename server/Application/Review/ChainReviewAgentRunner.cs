using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #143: a reviewer group whose checks chose a completion chain (<c>model: { chain: completions-cheap }</c>, or a
/// <c>Review:Reviewers</c> row) is answered by that chain instead of an agent: one completion over the reviewer brief with
/// the pack inline and no checkout, finished at once. An answer that is not a <c>review-findings/1</c> document for the
/// group's checks is a schema failure, so the chain tries its next entry. Every other request goes to the inner runner.
/// </summary>
public sealed class ChainReviewAgentRunner(IReviewAgentRunner inner, CompletionChain? chains, ReviewAgentSettings settings) : IReviewAgentRunner
{
    public async Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Chain))
            return await inner.RunAsync(request, ct);

        var chain = request.Chain.Trim();
        if (chains is null || !chains.IsConfigured(chain))
            throw new ReviewAgentRunnerException(
                $"Reviewer {request.GroupKey} was not started: its checks chose completion chain '{chain}', which is not configured " +
                "(Review:Completions:Chains).");

        var brief = DelegationReviewAgentRunner.FormatBrief(request, settings, inlineLimit: int.MaxValue, hasCheckout: false).Text;
        CompletionChainResult answer;
        try
        {
            answer = await chains.CompleteAsync(chain, new CompletionRequest(brief, [], "text"),
                text => AbfParser.ParseReviewFindings(text, AbfMode.Tolerant, request.AssignedChecks) is { HasErrors: false, Value: not null },
                ct);
        }
        catch (DecisionChainException ex)
        {
            throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey}: completion chain '{chain}' gave no answer: {ex.Message}");
        }

        return ReviewAgentResult.Completed(answer.Text, Usage(answer));
    }

    /// <summary>The answering call's provider, model and transport; the tokens and cost of every call the chain made.</summary>
    internal static ReviewAgentUsage Usage(CompletionChainResult answer)
    {
        var answered = answer.Calls.LastOrDefault(c => c.Outcome == "ok");
        var transport = answered is not null && Enum.TryParse<ReviewTransport>(answered.Transport, ignoreCase: true, out var parsed)
            ? parsed
            : ReviewTransport.Http;
        var spend = answer.Spend;
        return new ReviewAgentUsage(answer.ServedBy.Provider, answer.ServedBy.ResolvedModel, transport,
            answer.Calls.Sum(c => c.InputTokens), answer.Calls.Sum(c => c.OutputTokens), spend.Amount, answered?.CostBasis ?? "actual")
        {
            CostRejected = spend.Rejected,
            CostCapped = spend.Capped,
        };
    }
}
