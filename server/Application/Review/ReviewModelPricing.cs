using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #152: the cost of a one-shot CLI call. The CLI's own figure is wrong for a model it does not know (Claude Code prices an
/// unknown gateway model at its default rate), wrong for a Claude model it does know whenever its built-in table differs from the
/// gateway's (a CLI version's Opus rates against the gateway's), and absent for Codex, so a configured price row
/// (<c>Review:Providers:&lt;provider&gt;:Prices:&lt;model&gt;</c>) prices the recorded tokens instead: each model of the CLI's
/// <c>modelUsage</c> (uncached input, cache read, cache write, output) by its own row, else by the requested model's row (the main
/// model only), else by the provider's <c>*</c> row; a model with no row keeps the CLI's figure. With no row at all, or with
/// <c>TrustCliCost</c> set on the provider, the result is exactly the CLI figure (scaled by <c>PriceMultiplier</c>), as before. The
/// price table is never scaled. Every result names the table that priced it (<see cref="ReviewPricedCost.Table"/>).
/// </summary>
public static class ReviewModelPricing
{
    /// <summary>The CLI's own figure.</summary>
    public const string Cli = "cli";

    /// <summary>Every model of the call was priced from the price table.</summary>
    public const string PriceTable = "price-table";

    /// <summary>Some models were priced from the table, the rest kept the CLI's figure (or none).</summary>
    public const string Mixed = ReviewCostSources.Mixed;

    /// <summary>The CLI reports no cost and no price row matched: the recorded cost is 0, not a real figure.</summary>
    public const string Unpriced = ReviewCostSources.Unpriced;

    /// <summary>
    /// GitHub #279: estimated, not measured: a reviewer call stopped when a push superseded its round, before its stream reported the
    /// tokens (estimated from the prompt's length) or with no price for them (priced at the rate of a recent call of the same model).
    /// </summary>
    public const string Estimate = ReviewCostSources.Estimate;

    /// <summary>GitHub #214: the call cost something but recorded no source (an eval's pricing block lists it so its rows sum to the cost).</summary>
    public const string Unrecorded = ReviewEvalPricingRow.Unrecorded;

    /// <summary>The longest table label a node execution stores (<c>ReviewNodeExecutions.CostTable</c>).</summary>
    public const int MaxTableLength = 64;

    public static ReviewPricedCost Price(IReadOnlyDictionary<string, ReviewProviderPriceSettings>? providers, ReviewCliProfile profile,
        string? requestedModel, ClaudeCliResult answer, double? multiplier)
    {
        var cliTable = CliTable(answer.CliName ?? profile.Name, answer.CliVersion);
        var fallback = profile.ReportsCost
            ? new ReviewPricedCost(ClaudeCliCostBasis.Price(answer.CostUsd, multiplier), Cli, cliTable)
            : new ReviewPricedCost(0m, Unpriced);
        if (providers is null || !providers.TryGetValue(profile.Provider, out var table) || table is null || table.Prices.Count == 0
            || answer.Models is not { Count: > 0 } models)
            return fallback;
        // GitHub #152 follow-up: an instance without a gateway table can trust the CLI's own figure wherever it reports one.
        if (table.TrustCliCost && profile.ReportsCost)
            return fallback;

        var total = 0m;
        var priced = 0;
        // GitHub #392: models the table has no row for, priced by the CLI's figure (a new model behind an alias, say): named on the call.
        var unpriced = new List<string>();
        foreach (var usage in models)
        {
            var row = table.Find(usage.Model)
                ?? (string.Equals(usage.Model, answer.Model, StringComparison.OrdinalIgnoreCase) ? table.Find(requestedModel) : null)
                ?? table.Find(ReviewProviderPriceSettings.AnyModel);
            if (row is not null)
            {
                total += row.Cost(usage);
                priced++;
            }
            else if (profile.ReportsCost)
            {
                total += ClaudeCliCostBasis.Price(usage.CostUsd ?? 0m, multiplier);
                unpriced.Add(usage.Model);
            }
        }

        var names = unpriced.Count == 0 ? null : string.Join(" ", unpriced.Distinct(StringComparer.OrdinalIgnoreCase));
        if (priced == 0)
            return fallback with { Table = UnpricedTable(fallback.Table, names), Unpriced = names };
        var label = Bound(table.Label(profile.Provider));
        return priced == models.Count
            ? new ReviewPricedCost(total, PriceTable, label)
            : new ReviewPricedCost(total, Mixed, profile.ReportsCost ? UnpricedTable(CombineTable(label, cliTable), names) : label) { Unpriced = names };
    }

    /// <summary>
    /// GitHub #392: the warning a call priced by the CLI's figure for <paramref name="model"/> carries while a price table exists
    /// (<c>unpriced-model: claude-opus-5-6, priced by the CLI's figure</c>).
    /// </summary>
    public static string UnpricedWarning(string model) => $"{UnpricedPrefix}{model}, priced by the CLI's figure (no row in the price table)";

    /// <summary>The start of <see cref="UnpricedWarning"/>.</summary>
    public const string UnpricedPrefix = "unpriced-model: ";

    /// <summary>
    /// GitHub #392: the table label with the unpriced models named (<c>claude-code 2.1.354 + unpriced claude-opus-5-6</c>), so an eval's
    /// pricing block, which groups calls by source and table, lists them.
    /// </summary>
    private static string? UnpricedTable(string? table, string? unpriced) =>
        unpriced is null ? table : CombineTable(table, "unpriced " + unpriced);

    /// <summary>
    /// GitHub #279: what <paramref name="usage"/> costs at the rate <paramref name="sample"/> paid, both weighed the way Claude prices
    /// its tokens (fresh input 1, cache write 1.25, cache read 0.1, output 5). An estimate; 0 when the sample weighs nothing.
    /// </summary>
    public static decimal EstimateCost(ReviewPricedCallSample sample, ReviewAgentUsage usage)
    {
        var rate = Weight(sample.InputTokens, sample.OutputTokens, sample.CacheReadTokens, sample.CacheWriteTokens, sample.UncachedInputTokens);
        if (rate <= 0m)
            return 0m;
        var weight = Weight(usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens, usage.CacheWriteTokens, usage.UncachedInputTokens);
        return Math.Round(sample.CostUsd * weight / rate, 6, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// GitHub #279: what <paramref name="usage"/> costs at <paramref name="perMillionUsd"/> per million fresh input tokens, weighed as in
    /// <see cref="EstimateCost(ReviewPricedCallSample, ReviewAgentUsage)"/>: the fallback when no priced call gives a rate. An estimate.
    /// </summary>
    public static decimal EstimateCost(decimal perMillionUsd, ReviewAgentUsage usage) =>
        perMillionUsd <= 0m
            ? 0m
            : Math.Round(perMillionUsd * Weight(usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens, usage.CacheWriteTokens,
                usage.UncachedInputTokens) / 1_000_000m, 6, MidpointRounding.AwayFromZero);

    private static decimal Weight(long input, long output, long? read, long? write, long? uncached)
    {
        var fresh = uncached ?? Math.Max(0, input - (read ?? 0) - (write ?? 0));
        return fresh + 1.25m * (write ?? 0) + 0.1m * (read ?? 0) + 5m * output;
    }

    /// <summary>The source of two figures added together: either alone, the same one, or <see cref="Mixed"/>.</summary>
    public static string? Combine(string? first, string? second) =>
        first is null ? second
        : second is null || string.Equals(first, second, StringComparison.Ordinal) ? first
        : Mixed;

    /// <summary>
    /// GitHub #152 follow-up: the tables behind two figures added together: either alone, the same one, or both joined by
    /// <c> + </c> (each named once), bounded to <see cref="MaxTableLength"/>.
    /// </summary>
    public static string? CombineTable(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first))
            return string.IsNullOrWhiteSpace(second) ? null : Bound(second);
        if (string.IsNullOrWhiteSpace(second))
            return Bound(first);
        var parts = first.Split(" + ").Concat(second.Split(" + ")).Distinct(StringComparer.Ordinal);
        return Bound(string.Join(" + ", parts));
    }

    /// <summary>GitHub #152 follow-up: the CLI's own built-in table, named by the CLI and its version (<c>claude-code 2.1.261</c>).</summary>
    public static string? CliTable(string? cliName, string? cliVersion) =>
        string.IsNullOrWhiteSpace(cliName) ? null
        : Bound(string.IsNullOrWhiteSpace(cliVersion) ? cliName.Trim() : $"{cliName.Trim()} {cliVersion.Trim()}");

    private static string Bound(string text) => text.Length <= MaxTableLength ? text : text[..MaxTableLength];

    private static readonly IReadOnlyList<(string Source, string Label)> SourceLabels =
    [
        (PriceTable, "price table"),
        (Mixed, "mixed"),
        (Cli, "CLI"),
        (Unpriced, "unpriced"),
        (Estimate, "estimated"),
        (Unrecorded, "no recorded source"),
    ];

    /// <summary>
    /// GitHub #152 follow-up: <c>3 price table (gateway 2026-12), 1 CLI (claude-code 2.1.261), 1 unpriced</c>: how many calls each
    /// source and table priced, sources in a fixed order (price table, mixed, CLI, unpriced, no recorded source, then any other), tables by name.
    /// <paramref name="literal"/> renders a source or table name for the destination (markdown escaping for a PR comment).
    /// Null when there are none.
    /// </summary>
    public static string? Describe(IEnumerable<ReviewPricedCalls> calls, Func<int, string> count, Func<string, string>? literal = null)
    {
        literal ??= text => text;
        var rows = calls.Where(c => c.Calls > 0).ToList();
        if (rows.Count == 0)
            return null;
        int Rank(string source)
        {
            for (var i = 0; i < SourceLabels.Count; i++)
            {
                if (SourceLabels[i].Source == source)
                    return i;
            }

            return SourceLabels.Count;
        }

        string Label(string source) => Rank(source) is var rank && rank < SourceLabels.Count ? SourceLabels[rank].Label : literal(source);
        return string.Join(", ", rows
            .GroupBy(c => (c.Source, c.Table))
            .Select(g => (g.Key.Source, g.Key.Table, Calls: g.Sum(c => c.Calls)))
            .OrderBy(r => Rank(r.Source)).ThenBy(r => r.Source, StringComparer.Ordinal).ThenBy(r => r.Table ?? "", StringComparer.Ordinal)
            .Select(r => $"{count(r.Calls)} {Label(r.Source)}" + (string.IsNullOrWhiteSpace(r.Table) ? "" : $" ({literal(r.Table)})")));
    }
}

/// <summary>GitHub #152 follow-up: how many calls one cost source and table priced, and what they cost.</summary>
public sealed record ReviewPricedCalls(string Source, string? Table, int Calls, decimal CostUsd);

/// <summary>
/// GitHub #152 follow-up: <see cref="IReviewCallPricer"/> over the live <c>Review:Providers</c> tables, for the <c>claude-cli</c>
/// decision and completion dialects.
/// </summary>
public sealed class ReviewCallPricer(IOptions<ReviewSettings> review) : IReviewCallPricer
{
    public ReviewPricedCost Price(ReviewCliProfile profile, string? requestedModel, ClaudeCliResult answer, double? multiplier) =>
        ReviewModelPricing.Price(review.Value.Providers, profile, requestedModel, answer, multiplier);
}
