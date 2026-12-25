using Microsoft.Extensions.Options;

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

    /// <summary>
    /// CARD-2524: reviewer slots eval case calls may hold at once on a one-shot transport (<c>Review:Agents:Cli:MaxParallel</c>,
    /// <c>Review:Agents:Api:MaxParallel</c>), counted inside that limit, so an eval batch never takes every slot. Default 1; a value
    /// above the transport limit is the limit. Live reviews always take a free slot before eval and other dry runs.
    /// </summary>
    public int MaxParallel { get; set; } = 1;

    /// <summary>Per-eval spend ceiling in USD. Null (the default) means no ceiling. Zero or negative is refused.</summary>
    public decimal? MaxSuiteUsd { get; set; }

    /// <summary>
    /// GitHub #387: the reply outcomes that close a finding, for a reply-intent eval's "closes a finding wrongly" count: a reply read as one
    /// of these whose expected outcomes hold none of them. Null (the default) is <c>fixed</c> alone.
    /// </summary>
    public List<string>? ReplyIntentCloses { get; set; }

    /// <summary>Startup validation names <c>Review:Evals:MaxConcurrent</c>, <c>Review:Evals:MaxParallel</c> and <c>Review:Evals:MaxSuiteUsd</c>.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (MaxConcurrent < 1)
            problems.Add($"{SectionName}:MaxConcurrent is {MaxConcurrent}; use a value from 1 to 8.");
        if (MaxConcurrent > 8)
            problems.Add($"{SectionName}:MaxConcurrent is {MaxConcurrent}; use a value from 1 to 8.");
        if (MaxParallel < 1)
            problems.Add($"{SectionName}:MaxParallel is {MaxParallel}; use 1 or more.");
        if (MaxSuiteUsd is <= 0)
            problems.Add($"{SectionName}:MaxSuiteUsd is {MaxSuiteUsd}; use a positive amount, or leave it unset.");
        return problems;
    }
}

/// <summary>GitHub #94: a concurrent count outside 1..8, or a zero or negative ceiling, stops startup with its key.</summary>
public sealed class ReviewEvalBudgetSettingsValidator : IValidateOptions<ReviewEvalBudgetSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewEvalBudgetSettings options)
    {
        var problems = options.Problems();
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
