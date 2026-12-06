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

    /// <summary>The row for <paramref name="model"/>, or null when there is none.</summary>
    public ReviewModelPrice? Find(string? model) =>
        !string.IsNullOrWhiteSpace(model) && Prices.TryGetValue(model.Trim(), out var row) ? row : null;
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
