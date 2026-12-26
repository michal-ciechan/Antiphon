namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// What a call cost, where the figure came from (GitHub #152: <c>cli</c>, <c>price-table</c>, <c>mixed</c>, <c>unpriced</c>) and,
/// GitHub #152 follow-up, which table priced it: the configured <c>Review:Providers:&lt;id&gt;</c> table's name, or the CLI's own
/// built-in table named by the CLI and its version (<c>claude-code 2.1.261</c>), or both for a mixed call; null when unpriced.
/// </summary>
public sealed record ReviewPricedCost(decimal CostUsd, string Source, string? Table = null)
{
    /// <summary>
    /// GitHub #392: a model the configured table has no row for, priced by the CLI's own figure instead. Carried to the node so the
    /// fallback is visible in the run warnings and the eval pricing block, rather than silently agreeing (or disagreeing) with the
    /// gateway. Null when every model resolved to a row, and when the table wanted nothing to do with the call at all.
    /// </summary>
    public string? UnpricedModel { get; init; }
}

/// <summary>
/// GitHub #152 follow-up: prices a one-shot CLI call from <c>Review:Providers:&lt;provider&gt;:Prices</c> over its per-model token
/// split (uncached input, cache read, cache write, output), else keeps the CLI's own figure scaled by <paramref name="multiplier"/>.
/// The decision and completion <c>claude-cli</c> dialects use it so they are priced the same way as the reviewers.
/// </summary>
public interface IReviewCallPricer
{
    ReviewPricedCost Price(ReviewCliProfile profile, string? requestedModel, ClaudeCliResult answer, double? multiplier);
}
