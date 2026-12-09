using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #172: <c>Off</c> (the default: reviewer packs carry the diff only, as before), <c>Rules</c> (the context plan's rules
/// decide what each pack holds besides the diff) or <c>Model</c> (the rules, then one cheap decision-model call adjusts the
/// files no hard rule settled).
/// </summary>
public enum ReviewContextPlanMode
{
    Off,
    Rules,
    Model,
}

/// <summary>
/// GitHub #172: <c>Review:ContextPlan</c>, the <c>context-plan</c> node before the reviewers. Per file it decides what the shared
/// reviewer pack holds (the whole file, snippets, a one-line summary, or nothing) from the file's class, its references to the
/// changed code, the selected checks' declared files and the files reviewers opened in earlier runs, and records why.
/// </summary>
public sealed class ReviewContextPlanSettings
{
    public const string SectionName = "Review:ContextPlan";

    /// <summary>Off by default so packs and their prompt cache stay as they were; an eval variant can turn it on per run.</summary>
    public ReviewContextPlanMode Mode { get; set; } = ReviewContextPlanMode.Off;

    /// <summary>
    /// The most tokens the shared section's full files and snippets may take, filled in priority order; the rest are summarised.
    /// With <see cref="RunTokenBudget"/> set the plan's budget is lower when the run has several reviewer groups.
    /// </summary>
    public int SharedTokenBudget { get; set; } = 40_000;

    /// <summary>
    /// GitHub #172 follow-up: the most prompt tokens the shared section may add to one run across its reviewer groups. Every group
    /// whose first request does not read the shared prefix from the provider's prompt cache pays a full cache write for it, so the
    /// plan's budget is this divided by the groups expected to write it (every group, unless earlier runs of the repo recorded
    /// reviewers after the first reading the shared prefix from the cache, GitHub #162), at most <see cref="SharedTokenBudget"/>:
    /// 80k over 4 groups is 20k. 0 sizes by <see cref="SharedTokenBudget"/> alone, whatever the number of groups.
    /// </summary>
    public int RunTokenBudget { get; set; } = 80_000;

    /// <summary>A changed production or test file larger than this (characters) is not held in full by the rules; its changed units are.</summary>
    public int FullFileMaxChars { get; set; } = 60_000;

    /// <summary>The most units one snippet holds.</summary>
    public int SnippetMaxUnits { get; set; } = 4;

    /// <summary>The most related files (callers, consumers, tests of the changed files) the plan considers.</summary>
    public int MaxRelatedFiles { get; set; } = 24;

    /// <summary>The most files from earlier runs' reads (opened by reviewers, not in their pack) the plan considers.</summary>
    public int HistoryMaxFiles { get; set; } = 20;

    /// <summary>
    /// GitHub #211: the most "producers of parsed data" the plan considers: files at the head that write a key (a serializer write,
    /// <c>WriteNull("key")</c>, a JSON name) that a changed reader's parse call reads. The verifier gets the same producer units for
    /// a finding about a parsed value. 0 turns the search off.
    /// </summary>
    public int ProducerMaxFiles { get; set; } = 4;

    /// <summary>GitHub #211: the most source files at the head the producer search reads, nearest to the readers first.</summary>
    public int ProducerScanFiles { get; set; } = 200;

    /// <summary>The decision chain the <c>Model</c> mode asks; null uses the node's chain (the decisions default).</summary>
    public string? Chain { get; set; }

    public static bool TryParseMode(string? value, out ReviewContextPlanMode mode)
    {
        mode = ReviewContextPlanMode.Off;
        var trimmed = (value ?? "").Trim();
        return trimmed.Length > 0 && !char.IsDigit(trimmed[0]) && Enum.TryParse(trimmed, ignoreCase: true, out mode) && Enum.IsDefined(mode);
    }
}

/// <summary>GitHub #172: a bad <c>Review:ContextPlan</c> value stops startup with its key.</summary>
public sealed class ReviewContextPlanSettingsValidator : IValidateOptions<ReviewContextPlanSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewContextPlanSettings options)
    {
        var problems = new List<string>();
        var section = ReviewContextPlanSettings.SectionName;
        if (!Enum.IsDefined(options.Mode))
            problems.Add($"{section}:Mode must be Off, Rules or Model.");
        if (options.SharedTokenBudget is < 1_000 or > 500_000)
            problems.Add($"{section}:SharedTokenBudget must be between 1000 and 500000.");
        if (options.RunTokenBudget != 0 && options.RunTokenBudget is < 1_000 or > 5_000_000)
            problems.Add($"{section}:RunTokenBudget must be 0 (off) or between 1000 and 5000000.");
        if (options.FullFileMaxChars is < 1_000 or > 2_000_000)
            problems.Add($"{section}:FullFileMaxChars must be between 1000 and 2000000.");
        if (options.SnippetMaxUnits is < 1 or > 50)
            problems.Add($"{section}:SnippetMaxUnits must be between 1 and 50.");
        if (options.MaxRelatedFiles is < 0 or > 100)
            problems.Add($"{section}:MaxRelatedFiles must be between 0 and 100.");
        if (options.HistoryMaxFiles is < 0 or > 200)
            problems.Add($"{section}:HistoryMaxFiles must be between 0 and 200.");
        if (options.ProducerMaxFiles is < 0 or > 20)
            problems.Add($"{section}:ProducerMaxFiles must be between 0 and 20.");
        if (options.ProducerScanFiles is < 0 or > 5_000)
            problems.Add($"{section}:ProducerScanFiles must be between 0 and 5000.");
        if (options.Chain is { } chain && string.IsNullOrWhiteSpace(chain))
            problems.Add($"{section}:Chain must name a decision chain when set.");
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
