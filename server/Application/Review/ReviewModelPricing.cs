using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>What a call cost and where the figure came from (GitHub #152).</summary>
public sealed record ReviewPricedCost(decimal CostUsd, string Source);

/// <summary>
/// GitHub #152: the cost of a one-shot CLI call. The CLI's own figure is wrong for a model it does not know (Claude Code prices an
/// unknown gateway model at its default rate) and absent for Codex, so a configured price row
/// (<c>Review:Providers:&lt;provider&gt;:Prices:&lt;model&gt;</c>) prices the recorded tokens instead. Each model of the call is
/// priced by its own row, else by the requested model's row (the main model only), else by the provider's <c>*</c> row; a model
/// with no row keeps the CLI's figure. With no row at all the result is exactly the CLI figure (scaled by
/// <c>PriceMultiplier</c>), as before. The price table is never scaled.
/// </summary>
public static class ReviewModelPricing
{
    /// <summary>The CLI's own figure.</summary>
    public const string Cli = "cli";

    /// <summary>Every model of the call was priced from the price table.</summary>
    public const string PriceTable = "price-table";

    /// <summary>Some models were priced from the table, the rest kept the CLI's figure (or none).</summary>
    public const string Mixed = "mixed";

    /// <summary>The CLI reports no cost and no price row matched: the recorded cost is 0, not a real figure.</summary>
    public const string Unpriced = "unpriced";

    public static ReviewPricedCost Price(IReadOnlyDictionary<string, ReviewProviderPriceSettings>? providers, ReviewCliProfile profile,
        string? requestedModel, ClaudeCliResult answer, double? multiplier)
    {
        var fallback = profile.ReportsCost
            ? new ReviewPricedCost(ClaudeCliCostBasis.Price(answer.CostUsd, multiplier), Cli)
            : new ReviewPricedCost(0m, Unpriced);
        if (providers is null || !providers.TryGetValue(profile.Provider, out var table) || table is null || table.Prices.Count == 0
            || answer.Models is not { Count: > 0 } models)
            return fallback;

        var total = 0m;
        var priced = 0;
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
            }
        }

        return priced == 0 ? fallback : new ReviewPricedCost(total, priced == models.Count ? PriceTable : Mixed);
    }

    /// <summary>The source of two figures added together: either alone, the same one, or <see cref="Mixed"/>.</summary>
    public static string? Combine(string? first, string? second) =>
        first is null ? second
        : second is null || string.Equals(first, second, StringComparison.Ordinal) ? first
        : Mixed;
}
