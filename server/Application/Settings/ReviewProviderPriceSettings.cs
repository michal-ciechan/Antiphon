using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #152: one provider's price table, section <c>Review:Providers:&lt;id&gt;</c>. <see cref="Prices"/> is keyed by model id
/// (case-insensitive) as the call recorded it, or as it was requested; the row <c>*</c> prices any other model of the provider.
/// </summary>
public sealed class ReviewProviderPriceSettings
{
    public const string AnyModel = "*";

    public Dictionary<string, ReviewModelPrice> Prices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #152 follow-up: the table's name, recorded on every call it priced and shown in the ShowCost footer, the node panel and
    /// eval reports (for example <c>gateway 2026-12</c>). Unset: the provider id (<c>claude-cli</c>).
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// GitHub #152 follow-up: keep the CLI's own <c>total_cost_usd</c> for this provider even where a row matches, for an instance
    /// without a gateway table (a CLI billed at Anthropic's list price, which its built-in table already knows). A CLI that reports
    /// no cost (Codex) is still priced from the rows. Default false: a matching row prices every model, Claude models included.
    /// </summary>
    public bool TrustCliCost { get; set; }

    /// <summary>
    /// The row for <paramref name="model"/>, or null when there is none. The model is matched as given, then (GitHub #152
    /// follow-up) as the base id the CLI's <c>modelUsage</c> extends: without a bracketed variant (<c>claude-opus-4-6[1m]</c>), a
    /// version after <c>@</c> (<c>claude-opus-4-6@20251101</c>) or a date suffix (<c>claude-haiku-4-5-20251001</c>), so one row
    /// prices a Claude model however the CLI names it.
    /// </summary>
    public ReviewModelPrice? Find(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return null;
        foreach (var candidate in BaseIds(model.Trim()))
        {
            if (Prices.TryGetValue(candidate, out var row))
                return row;
        }

        return null;
    }

    /// <summary>The label of this table on a call it priced: <see cref="Name"/>, else <paramref name="provider"/>.</summary>
    public string Label(string provider) => string.IsNullOrWhiteSpace(Name) ? provider : Name.Trim();

    private static IEnumerable<string> BaseIds(string model)
    {
        yield return model;
        var id = model;
        if (id.IndexOf('[') is > 0 and var bracket && id.EndsWith(']'))
            yield return id = id[..bracket].TrimEnd();
        if (id.IndexOf('@') is > 0 and var at)
            yield return id = id[..at].TrimEnd();
        if (id.Length > 9 && id[^9] == '-' && id[^8..].All(char.IsAsciiDigit))
            yield return id[..^9];
    }
}

/// <summary>
/// GitHub #152: a model's price in USD per million tokens: fresh input, output, cache read and cache write. A cache rate left
/// unset is priced at <see cref="Input"/>.
/// </summary>
public sealed class ReviewModelPrice
{
    public decimal Input { get; set; }
    public decimal Output { get; set; }
    public decimal? CacheRead { get; set; }
    public decimal? CacheWrite { get; set; }

    /// <summary>What <paramref name="usage"/>'s tokens cost at this row's rates.</summary>
    public decimal Cost(ClaudeCliModelUsage usage) =>
        (usage.InputTokens * Input + usage.OutputTokens * Output
            + usage.CacheReadTokens * (CacheRead ?? Input) + usage.CacheWriteTokens * (CacheWrite ?? Input)) / 1_000_000m;

    internal IEnumerable<(string Name, decimal? Value)> Rates() =>
        [("Input", Input), ("Output", Output), ("CacheRead", CacheRead), ("CacheWrite", CacheWrite)];
}

/// <summary>
/// GitHub #152: startup refusal of a negative <c>Review:Providers:&lt;id&gt;:Prices:&lt;model&gt;</c> rate. Registered with
/// <c>ValidateOnStart</c> (the <see cref="ReviewSettings"/> options are); each problem names its configuration key.
/// </summary>
public sealed class ReviewProviderPriceSettingsValidator : IValidateOptions<ReviewSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewSettings options) =>
        Problems(options) is { Count: > 0 } problems ? ValidateOptionsResult.Fail(problems) : ValidateOptionsResult.Success;

    public static IReadOnlyList<string> Problems(ReviewSettings options) =>
        (from provider in options.Providers
         from price in provider.Value.Prices
         from rate in price.Value?.Rates() ?? []
         where rate.Value < 0
         select $"{ReviewSettings.SectionName}:Providers:{provider.Key}:Prices:{price.Key}:{rate.Name} is {rate.Value}; a price per million tokens cannot be negative.")
        .ToList();
}
