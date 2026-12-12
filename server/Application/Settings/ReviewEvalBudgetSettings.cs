namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #94: how many cases of one eval an executor pass claims, and the optional spend ceiling for that eval.
/// Section <c>Review:Evals</c>. Null <see cref="MaxSuiteUsd"/> means no ceiling.
/// </summary>
public sealed class ReviewEvalBudgetSettings
{
    public const string SectionName = "Review:Evals";

    /// <summary>Cases of one eval claimed before they are walked. Default 1. Allowed 1 through 8.</summary>
    public int MaxConcurrent { get; set; } = 1;

    /// <summary>Per-eval spend ceiling in USD. Null (the default) means no ceiling. Zero or negative is refused.</summary>
    public decimal? MaxSuiteUsd { get; set; }

    /// <summary>The red stub reports nothing. Startup validation names <c>Review:Evals:MaxConcurrent</c> and <c>Review:Evals:MaxSuiteUsd</c>.</summary>
    public IReadOnlyList<string> Problems() => [];
}
