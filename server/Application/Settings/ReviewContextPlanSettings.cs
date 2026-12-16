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

    /// <summary>GitHub #275: <c>Review:ContextPlan:Prefetch</c>, the files each reviewer group gets in its own tail before it starts.</summary>
    public ReviewContextPrefetchSettings Prefetch { get; set; } = new();

    public static bool TryParseMode(string? value, out ReviewContextPlanMode mode)
    {
        mode = ReviewContextPlanMode.Off;
        var trimmed = (value ?? "").Trim();
        return trimmed.Length > 0 && !char.IsDigit(trimmed[0]) && Enum.TryParse(trimmed, ignoreCase: true, out mode) && Enum.IsDefined(mode);
    }
}

/// <summary>
/// GitHub #275: <c>Off</c> (the default), <c>Rules</c> (each reviewer group gets the files the repository's context map says it keeps
/// opening) or <c>Model</c> (the rules, then one cheap decision-model call picks among the weaker candidates per group).
/// </summary>
public enum ReviewContextPrefetchMode
{
    Off,
    Rules,
    Model,
}

/// <summary>
/// GitHub #275: where a prefetched file goes. <c>Auto</c>: in the shared section when it is picked for most groups
/// (<see cref="ReviewContextPrefetchSettings.SharedGroupShare"/>), else in each picking group's tail; <c>Group</c>: always the tails;
/// <c>Shared</c>: always the shared section (the A/B arm that measures per-group placement).
/// </summary>
public enum ReviewContextPrefetchPlacement
{
    Auto,
    Group,
    Shared,
}

/// <summary>
/// GitHub #275 follow-up (the A/B): what the rules count as a group's evidence for a file. <c>Opened</c>: the distinct pull requests in
/// which the group opened it. <c>Used</c>: a file the group opened and then cited in a finding (in any pull request), or opened in at
/// least <see cref="ReviewContextPrefetchSettings.MinPullRequests"/> numbered pull requests (eval replays without a number count only
/// through their citations).
/// </summary>
public enum ReviewContextPrefetchEvidence
{
    Opened,
    Used,
}

/// <summary>
/// GitHub #275: <c>Review:ContextPlan:Prefetch</c>. Before the reviewers start, each group gets the unchanged files it is likely to
/// open: those its group opened in an earlier iteration of the run, or in at least <see cref="MinPullRequests"/> pull requests of the
/// repository (the context map, #274), unless they were prefetched for it before and never opened; in <c>Model</c> mode one decision
/// call picks among the weaker candidates (map files with less evidence, callers and tests the shared section left out). Each group
/// has its own budget, so changed files and tests do not crowd these out. Runs with the context plan on or off.
/// </summary>
public sealed class ReviewContextPrefetchSettings
{
    public ReviewContextPrefetchMode Mode { get; set; } = ReviewContextPrefetchMode.Off;

    /// <summary>The most tokens a group's prefetched files take (its tail, plus its share of the shared ones); the rest are listed.</summary>
    public int GroupTokenBudget { get; set; } = 12_000;

    /// <summary>The distinct pull requests in which a group opened a file before it is prefetched for that group by rule.</summary>
    public int MinPullRequests { get; set; } = 2;

    public ReviewContextPrefetchPlacement Placement { get; set; } = ReviewContextPrefetchPlacement.Auto;

    /// <summary>GitHub #275 follow-up: what the rules count as evidence (<see cref="ReviewContextPrefetchEvidence"/>).</summary>
    public ReviewContextPrefetchEvidence Evidence { get; set; } = ReviewContextPrefetchEvidence.Opened;

    /// <summary><c>Auto</c> placement: the share of the run's groups a file must be picked for to go in the shared section.</summary>
    public double SharedGroupShare { get; set; } = 0.6;

    /// <summary>The most files prefetched for one group.</summary>
    public int MaxItemsPerGroup { get; set; } = 8;

    /// <summary>
    /// <c>Model</c> mode: the most weaker candidates the decision call sees (each is two questions: what to hold, and for which group);
    /// 0 asks nothing.
    /// </summary>
    public int ModelCandidates { get; set; } = 30;

    /// <summary>The decision chain the <c>Model</c> mode asks; null uses <c>Review:ContextPlan:Chain</c>, then the node's chain.</summary>
    public string? Chain { get; set; }

    public static bool TryParseMode(string? value, out ReviewContextPrefetchMode mode)
    {
        mode = ReviewContextPrefetchMode.Off;
        var trimmed = (value ?? "").Trim();
        return trimmed.Length > 0 && !char.IsDigit(trimmed[0]) && Enum.TryParse(trimmed, ignoreCase: true, out mode) && Enum.IsDefined(mode);
    }

    public static bool TryParsePlacement(string? value, out ReviewContextPrefetchPlacement placement)
    {
        placement = ReviewContextPrefetchPlacement.Auto;
        var trimmed = (value ?? "").Trim();
        return trimmed.Length > 0 && !char.IsDigit(trimmed[0]) && Enum.TryParse(trimmed, ignoreCase: true, out placement)
            && Enum.IsDefined(placement);
    }

    public static bool TryParseEvidence(string? value, out ReviewContextPrefetchEvidence evidence)
    {
        evidence = ReviewContextPrefetchEvidence.Opened;
        var trimmed = (value ?? "").Trim();
        return trimmed.Length > 0 && !char.IsDigit(trimmed[0]) && Enum.TryParse(trimmed, ignoreCase: true, out evidence)
            && Enum.IsDefined(evidence);
    }

    /// <summary>The problems with these values, each naming its key under <paramref name="section"/>.</summary>
    public List<string> Problems(string section)
    {
        var problems = new List<string>();
        if (!Enum.IsDefined(Mode))
            problems.Add($"{section}:Mode must be Off, Rules or Model.");
        if (!Enum.IsDefined(Evidence))
            problems.Add($"{section}:Evidence must be Opened or Used.");
        if (GroupTokenBudget is < 1_000 or > 200_000)
            problems.Add($"{section}:GroupTokenBudget must be between 1000 and 200000.");
        if (MinPullRequests is < 1 or > 100)
            problems.Add($"{section}:MinPullRequests must be between 1 and 100.");
        if (!Enum.IsDefined(Placement))
            problems.Add($"{section}:Placement must be Auto, Group or Shared.");
        if (double.IsNaN(SharedGroupShare) || SharedGroupShare is <= 0 or > 1)
            problems.Add($"{section}:SharedGroupShare must be more than 0 and at most 1.");
        if (MaxItemsPerGroup is < 1 or > 50)
            problems.Add($"{section}:MaxItemsPerGroup must be between 1 and 50.");
        if (ModelCandidates is < 0 or > 60)
            problems.Add($"{section}:ModelCandidates must be between 0 and 60.");
        if (Chain is { } chain && string.IsNullOrWhiteSpace(chain))
            problems.Add($"{section}:Chain must name a decision chain when set.");
        return problems;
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
        // GitHub #275: the per-group prefetch.
        if (options.Prefetch is null)
            problems.Add($"{section}:Prefetch must be an object when set.");
        else
            problems.AddRange(options.Prefetch.Problems($"{section}:Prefetch"));
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
