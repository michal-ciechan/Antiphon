using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #358: <c>Review:Stats:Checks</c>, when the per-check cost and value report flags a check. Read per request, so a database
/// override applies at once. A threshold of 0 turns its flag off.
/// </summary>
public sealed class ReviewStatsCheckSettings
{
    public const string SectionName = "Review:Stats:Checks";

    /// <summary>Flag a check whose cost per useful finding (fixed, will fix or agreed) is over this many dollars. Default 20.</summary>
    public decimal CostPerUsefulFindingAbove { get; set; } = 20m;

    /// <summary>Flag a check selected on more than this share (0 to 1) of the PRs whose selection considered it. Default 0.8.</summary>
    public double SelectedShareAbove { get; set; } = 0.8;

    /// <summary>The share flag needs at least this many PRs that considered the check. Default 5.</summary>
    public int SelectedShareMinPrs { get; set; } = 5;

    /// <summary>Flag a check whose strict precision (useful over settled findings) is under this. Default 0.25.</summary>
    public double PrecisionBelow { get; set; } = 0.25;

    /// <summary>The precision flag needs at least this many settled findings. Default 8.</summary>
    public int PrecisionMinSettled { get; set; } = 8;

    /// <summary>Flag a shadow check (it never posts) that spent more than this many dollars. Default 10.</summary>
    public decimal ShadowSpendAbove { get; set; } = 10m;
}

public sealed class ReviewStatsCheckSettingsValidator : IValidateOptions<ReviewStatsCheckSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewStatsCheckSettings options)
    {
        var problems = new List<string>();
        if (options.CostPerUsefulFindingAbove < 0)
            problems.Add("CostPerUsefulFindingAbove must be 0 or more.");
        if (options.SelectedShareAbove is < 0 or > 1)
            problems.Add("SelectedShareAbove must be between 0 and 1.");
        if (options.SelectedShareMinPrs < 0)
            problems.Add("SelectedShareMinPrs must be 0 or more.");
        if (options.PrecisionBelow is < 0 or > 1)
            problems.Add("PrecisionBelow must be between 0 and 1.");
        if (options.PrecisionMinSettled < 0)
            problems.Add("PrecisionMinSettled must be 0 or more.");
        if (options.ShadowSpendAbove < 0)
            problems.Add("ShadowSpendAbove must be 0 or more.");
        return problems.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(problems.Select(p => $"{ReviewStatsCheckSettings.SectionName}:{p}"));
    }
}
