using System.Globalization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #166: the cost passes over a review run trace, so the OTLP/JSON, the JSONL and the Trace tab read the same figures.
/// <list type="bullet">
/// <item><see cref="RollUp"/>: a span with no cost of its own gets <c>antiphon.cost_usd</c>, the sum of its children's costs.
/// A child's cost is its own <c>gen_ai.usage.cost</c> or <c>antiphon.cost_usd</c>, whichever it has, else its own roll-up.
/// A span that has a cost of its own is never summed below: a reviewer's cost already covers its nested sub-agent and
/// transcript turns, so nothing is counted twice and the run root equals the sum of its node executions' costs.</item>
/// <item><see cref="PriceTurns"/>: a <c>chat</c> span with tokens and no cost of its own (a transcript turn) gets an estimate
/// from the price table (<c>Review:Providers:&lt;provider&gt;:Prices:&lt;model&gt;</c>, GitHub #152) as
/// <c>antiphon.turn.cost_usd</c>, or <c>antiphon.turn.cost_source: unpriced</c> when no row prices it. The estimate never
/// uses the <c>gen_ai.usage.cost</c> or <c>antiphon.cost_usd</c> keys, so a backend's sums and the roll-up are unchanged.</item>
/// <item><see cref="WithCacheOrigins"/>: a model-cache hit names the run its answer was made in (GitHub #136).</item>
/// </list>
/// </summary>
public static class ReviewTraceCosts
{
    public const string CostKey = "antiphon.cost_usd";
    public const string LeafCostKey = "gen_ai.usage.cost";
    public const string ModelsKey = "antiphon.models";
    public const string TurnCostKey = "antiphon.turn.cost_usd";
    public const string TurnCostSourceKey = "antiphon.turn.cost_source";
    public const string TurnPriceKey = "antiphon.turn.price";
    public const string CacheStatusKey = "antiphon.cache.status";
    public const string CacheKeyKey = "antiphon.cache.key";
    public const string CacheOriginRunKey = "antiphon.cache.origin.run_id";
    public const string CacheOriginNodeKey = "antiphon.cache.origin.node_id";
    public const string CacheOriginItemKey = "antiphon.cache.origin.item";
    public const string CacheOriginIterationKey = "antiphon.cache.origin.iteration";
    public const string CacheCachedAtKey = "antiphon.cache.cached_at";

    /// <summary>At most this many cache keys are looked up for one export.</summary>
    public const int MaxCacheOrigins = 200;

    /// <summary>A span's own cost: <c>gen_ai.usage.cost</c>, else <c>antiphon.cost_usd</c>; null when it has neither.</summary>
    public static double? OwnCost(ReviewTraceSpan span) => Number(span, LeafCostKey) ?? Number(span, CostKey);

    /// <summary>
    /// Every span without a cost of its own gets <c>antiphon.cost_usd</c> when any span below it has one; the span
    /// <paramref name="rootSpanId"/> always gets one (0 with nothing below). Spans that have a cost keep theirs.
    /// </summary>
    public static List<ReviewTraceSpan> RollUp(IReadOnlyList<ReviewTraceSpan> spans, string? rootSpanId = null)
    {
        var ids = spans.Select(s => s.SpanId).ToHashSet(StringComparer.Ordinal);
        var children = spans.Where(s => s.ParentSpanId is { } parent && parent != s.SpanId && ids.Contains(parent))
            .ToLookup(s => s.ParentSpanId!, StringComparer.Ordinal);
        var rolled = new Dictionary<string, decimal?>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);

        return spans.Select(span =>
        {
            if (OwnCost(span) is not null)
                return span;
            var value = Cost(span) ?? (span.SpanId == rootSpanId ? 0m : null);
            return value is { } total ? span with { Attributes = [.. span.Attributes, new(CostKey, (double)total)] } : span;
        }).ToList();

        decimal? Cost(ReviewTraceSpan span)
        {
            if (rolled.TryGetValue(span.SpanId, out var known))
                return known;
            if (!visiting.Add(span.SpanId))
                return null;
            decimal? value = OwnCost(span) is { } own ? ToDecimal(own) : null;
            if (value is null)
            {
                foreach (var child in children[span.SpanId])
                {
                    if (Cost(child) is { } below)
                        value = (value ?? 0m) + below;
                }
            }
            rolled[span.SpanId] = value;
            return value;
        }
    }

    /// <summary>
    /// Each transcript turn (a <c>chat</c> span with tokens and no cost of its own) priced from <paramref name="prices"/>: the
    /// provider is the span's <c>antiphon.provider.alias</c>, else the nearest ancestor's, else its <c>gen_ai.provider.name</c>;
    /// the row is the span's model's, else the nearest ancestor's requested model's, else the provider's <c>*</c> row.
    /// </summary>
    public static List<ReviewTraceSpan> PriceTurns(IReadOnlyList<ReviewTraceSpan> spans,
        IReadOnlyDictionary<string, ReviewProviderPriceSettings>? prices)
    {
        var byId = spans.GroupBy(s => s.SpanId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        return spans.Select(span =>
        {
            if (Text(span, "gen_ai.operation.name") != "chat" || OwnCost(span) is not null || Has(span, TurnCostSourceKey))
                return span;
            long? input = Long(span, "gen_ai.usage.input_tokens"), output = Long(span, "gen_ai.usage.output_tokens");
            long? read = Long(span, "gen_ai.usage.cache_read.input_tokens"), write = Long(span, "gen_ai.usage.cache_creation.input_tokens");
            if (input is null && output is null && read is null && write is null)
                return span;

            var ancestors = Ancestors(span, byId).ToList();
            List<KeyValuePair<string, object>> added = [];
            if (Find(span, ancestors, prices) is { } found)
            {
                var usage = new ClaudeCliModelUsage(found.Model, input ?? 0, output ?? 0, read ?? 0, write ?? 0);
                added.Add(new(TurnCostKey, (double)found.Row.Cost(usage)));
                added.Add(new(TurnCostSourceKey, ReviewModelPricing.PriceTable));
                added.Add(new(TurnPriceKey, $"{found.Provider}:{found.Model}"));
            }
            else
            {
                added.Add(new(TurnCostSourceKey, ReviewModelPricing.Unpriced));
            }
            return span with { Attributes = [.. span.Attributes, .. added] };
        }).ToList();
    }

    /// <summary>The cache keys of the model-cache hits in <paramref name="spans"/>, distinct, at most <see cref="MaxCacheOrigins"/>.</summary>
    public static IReadOnlyList<string> CacheHitKeys(IReadOnlyList<ReviewTraceSpan> spans) =>
        spans.Where(s => Text(s, CacheStatusKey) == ReviewModelCacheOutcome.Hit)
            .Select(s => Text(s, CacheKeyKey)).OfType<string>()
            .Distinct(StringComparer.Ordinal).Take(MaxCacheOrigins).ToList();

    /// <summary>
    /// Each model-cache hit with a known origin gets the run (and node, item and iteration) its answer was made in and the
    /// entry's date. An origin whose run the viewer cannot read keeps only the date.
    /// </summary>
    public static List<ReviewTraceSpan> WithCacheOrigins(IReadOnlyList<ReviewTraceSpan> spans,
        IReadOnlyDictionary<string, ReviewModelCacheOriginDto> origins)
    {
        if (origins.Count == 0)
            return spans.ToList();
        return spans.Select(span =>
        {
            if (Text(span, CacheStatusKey) != ReviewModelCacheOutcome.Hit || Text(span, CacheKeyKey) is not { } key
                || !origins.TryGetValue(key, out var origin) || Has(span, CacheCachedAtKey))
                return span;
            List<KeyValuePair<string, object>> added =
            [
                new(CacheCachedAtKey, ReviewTraceMapper.Utc(origin.CachedAt).ToString("O", CultureInfo.InvariantCulture)),
            ];
            if (origin.RunId is { } runId)
            {
                added.Add(new(CacheOriginRunKey, runId.ToString()));
                if (origin.NodeId is { Length: > 0 } node)
                    added.Add(new(CacheOriginNodeKey, node));
                if (origin.ItemKey is { Length: > 0 } item)
                    added.Add(new(CacheOriginItemKey, item));
                if (origin.Iteration is { } iteration)
                    added.Add(new(CacheOriginIterationKey, (long)iteration));
            }
            return span with { Attributes = [.. span.Attributes, .. added] };
        }).ToList();
    }

    private sealed record PriceMatch(string Provider, string Model, ReviewModelPrice Row);

    private static PriceMatch? Find(ReviewTraceSpan span, IReadOnlyList<ReviewTraceSpan> ancestors,
        IReadOnlyDictionary<string, ReviewProviderPriceSettings>? prices)
    {
        if (prices is null || prices.Count == 0)
            return null;
        var providers = new List<string?> { Text(span, "antiphon.provider.alias") };
        providers.AddRange(ancestors.Select(a => Text(a, "antiphon.provider.alias")));
        providers.Add(Text(span, "gen_ai.provider.name"));
        var models = new List<string?>
        {
            Text(span, "gen_ai.response.model"), Text(span, "gen_ai.request.model"), Text(span, "llm.model_name"),
            ancestors.Select(a => Text(a, "gen_ai.request.model")).FirstOrDefault(m => m is not null),
            ReviewProviderPriceSettings.AnyModel,
        };
        foreach (var provider in providers.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!prices.TryGetValue(provider, out var table) || table is null)
                continue;
            foreach (var model in models.OfType<string>())
            {
                if (table.Find(model) is { } row)
                    return new PriceMatch(provider, model, row);
            }
        }
        return null;
    }

    private static IEnumerable<ReviewTraceSpan> Ancestors(ReviewTraceSpan span, IReadOnlyDictionary<string, ReviewTraceSpan> byId)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { span.SpanId };
        for (var at = span; at.ParentSpanId is { } parent && seen.Add(parent) && byId.TryGetValue(parent, out var next); at = next)
            yield return next;
    }

    private static bool Has(ReviewTraceSpan span, string key) => span.Attributes.Any(a => a.Key == key);

    private static object? Value(ReviewTraceSpan span, string key)
    {
        foreach (var (name, value) in span.Attributes)
        {
            if (name == key)
                return value;
        }
        return null;
    }

    private static string? Text(ReviewTraceSpan span, string key) => Value(span, key) is string { Length: > 0 } text ? text : null;

    private static long? Long(ReviewTraceSpan span, string key) => Value(span, key) switch
    {
        long number => number,
        double real => (long)real,
        _ => null,
    };

    private static double? Number(ReviewTraceSpan span, string key) => Value(span, key) switch
    {
        double real when double.IsFinite(real) => real,
        long number => number,
        _ => null,
    };

    private static decimal ToDecimal(double value) =>
        value is > (double)decimal.MaxValue or < (double)decimal.MinValue ? 0m : (decimal)value;
}
