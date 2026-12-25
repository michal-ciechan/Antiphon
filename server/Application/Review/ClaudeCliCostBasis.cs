namespace Antiphon.Server.Application.Review;

/// <summary>
/// The cost basis of a <c>claude -p</c> call (GitHub #76, D-20). The CLI inherits the server's environment, so
/// how it authenticates says how it is billed: an API key, an auth token or a custom base URL (a metered gateway)
/// is <c>actual</c>; otherwise it runs on a subscription sign-in, a seat, and its list-price cost is
/// <c>api-equivalent</c>, not billed. A provider's <c>CostBasis</c> setting overrides the guess, for a gateway that
/// bills differently, and its <c>PriceMultiplier</c> scales the CLI's list-price figure.
/// </summary>
public static class ClaudeCliCostBasis
{
    public const string Actual = "actual";
    public const string ApiEquivalent = "api-equivalent";

    /// <summary>Variables that make the CLI call a metered API instead of a subscription seat.</summary>
    public static readonly IReadOnlyList<string> MeteredVariables = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL"];

    /// <summary>The configured basis when it is one, else the one the environment implies.</summary>
    public static string Resolve(string? configured, Func<string, string?>? environment = null)
    {
        if (Normalise(configured) is { } chosen)
            return chosen;
        environment ??= Environment.GetEnvironmentVariable;
        return MeteredVariables.Any(name => !string.IsNullOrWhiteSpace(environment(name))) ? Actual : ApiEquivalent;
    }

    /// <summary><c>actual</c>, <c>api-equivalent</c> (or <c>seat</c>), or null for anything else.</summary>
    public static string? Normalise(string? basis) => basis?.Trim().ToLowerInvariant() switch
    {
        "actual" or "metered" => Actual,
        "api-equivalent" or "seat" => ApiEquivalent,
        _ => null,
    };

    /// <summary>The CLI's list-price cost scaled by a non-negative multiplier, when one is set.</summary>
    public static decimal Price(decimal listCost, double? multiplier) =>
        multiplier is { } m && m >= 0 && !double.IsNaN(m) && !double.IsInfinity(m) ? listCost * (decimal)m : listCost;
}
