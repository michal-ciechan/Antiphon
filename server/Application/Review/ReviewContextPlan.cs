using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #172: what the shared reviewer pack holds of one file besides the diff.</summary>
public enum ReviewContextPlanDecision
{
    /// <summary>The whole file at the head.</summary>
    Full,

    /// <summary>The listed units (members, functions, sections) only.</summary>
    Snippet,

    /// <summary>One line: the file, its class and why it matters.</summary>
    Summary,

    /// <summary>Nothing: considered and left out.</summary>
    Skip,
}

/// <summary>GitHub #172: why a file is a context-plan candidate.</summary>
public static class ReviewContextPlanRoles
{
    /// <summary>Changed in the reviewed scope.</summary>
    public const string Changed = "changed";

    /// <summary>A test of a changed file (by name, or it names a changed symbol).</summary>
    public const string Test = "test";

    /// <summary>A caller or consumer: it names a changed symbol.</summary>
    public const string Consumer = "consumer";

    /// <summary>A selected check's <c>relatedFiles</c>.</summary>
    public const string Declared = "declared";

    /// <summary>Opened by reviewers of this repo in earlier runs while their pack did not hold it.</summary>
    public const string History = "history";

    /// <summary>In a changed file's folder or imports, naming no changed symbol.</summary>
    public const string Related = "related";

    /// <summary>GitHub #211: writes serialized data (a key or JSON name) that a changed reader's parse call reads.</summary>
    public const string Producer = "producer";

    /// <summary>GitHub #211: holds a throw site that can reach a failure handler a delta round changed.</summary>
    public const string ThrowSite = "throw-site";

    /// <summary>GitHub #275: prefetched for a reviewer group from the repository's context map (or by the decision model).</summary>
    public const string Prefetch = "prefetch";
}

/// <summary>GitHub #172: one unit a snippet holds (its id is the unit id the splitters give: <c>path:start-end</c>).</summary>
public sealed record ReviewContextPlanUnit(string Id, string Name, int StartLine, int EndLine, int Tokens);

/// <summary>GitHub #172: one file the plan considers, with what the rules and the model need to decide on it.</summary>
public sealed record ReviewContextPlanCandidate(string Path, ReviewFileClass Class, string Role, int Chars)
{
    public bool Changed => Role == ReviewContextPlanRoles.Changed;
    public bool Deleted { get; init; }
    public int Added { get; init; }
    public int Removed { get; init; }

    /// <summary>The units a snippet would hold, best first: a changed file's changed units, another file's units naming changed symbols.</summary>
    public IReadOnlyList<ReviewContextPlanUnit> Units { get; init; } = [];

    /// <summary>The file's unit headers, for the model (signatures, not code).</summary>
    public IReadOnlyList<string> Signatures { get; init; } = [];

    /// <summary>The changed symbols the file names.</summary>
    public IReadOnlyList<string> Symbols { get; init; } = [];

    /// <summary>The selected checks that declared the file (<c>relatedFiles</c>).</summary>
    public IReadOnlyList<string> Checks { get; init; } = [];

    /// <summary>How many earlier runs' reviewers opened the file (GitHub #274: held by their pack or not).</summary>
    public int HistoryRuns { get; init; }

    /// <summary>GitHub #274: of <see cref="HistoryRuns"/>, the runs whose pack held the file when a reviewer opened it.</summary>
    public int HistoryHeldRuns { get; init; }

    /// <summary>GitHub #274: pinned in the repository's context map.</summary>
    public bool HistoryPinned { get; init; }

    /// <summary>GitHub #274: the file came from the history (opened in earlier runs, or pinned).</summary>
    [JsonIgnore]
    public bool FromHistory => HistoryRuns > 0 || HistoryPinned;

    /// <summary>GitHub #211: the keys a producer writes that a changed reader parses.</summary>
    public IReadOnlyList<string> Keys { get; init; } = [];

    /// <summary>
    /// GitHub #211: the throw sites in this file that can reach a failure handler a delta round changed (unit names); in a changed
    /// file they are the last units of <see cref="Units"/>, after its changed units.
    /// </summary>
    public IReadOnlyList<string> ThrowSites { get; init; } = [];
}

/// <summary>
/// GitHub #172: one row of the plan ledger: the file, what the pack holds of it, why, the tokens that costs, and which rule (or
/// the model) chose it.
/// </summary>
public sealed record ReviewContextPlanEntry(string Path, ReviewFileClass Class, string Role, ReviewContextPlanDecision Decision, string Reason,
    int Tokens, string By)
{
    public bool Changed { get; init; }

    /// <summary>A snippet's units; null for any other decision.</summary>
    public IReadOnlyList<ReviewContextPlanUnit>? Units { get; init; }

    /// <summary>The checks that declared the file; a file only one group's checks declared goes in that group's tail, not the shared section.</summary>
    public IReadOnlyList<string>? Checks { get; init; }

    /// <summary>GitHub #211: a producer's keys that a changed reader parses; null for any other role.</summary>
    public IReadOnlyList<string>? Keys { get; init; }

    /// <summary>Lower-case decision, as the transcript reads and the eval store it.</summary>
    [JsonIgnore]
    public string DecisionName => Decision.ToString().ToLowerInvariant();
}

/// <summary>GitHub #172: the context-plan node's output: the mode, the shared budget and what was used, and the plan ledger.</summary>
public sealed record ReviewContextPlanOutput(string Mode, int BudgetTokens, int SharedTokens, IReadOnlyList<ReviewContextPlanEntry> PlanLedger)
{
    /// <summary>The decision chain the model mode asked; null in rules mode.</summary>
    public string? Chain { get; init; }

    /// <summary>Why the model did not adjust the plan (unavailable, nothing left to decide); null when it did or was not asked.</summary>
    public string? ModelNote { get; init; }

    /// <summary>How many files the model's answers changed.</summary>
    public int ModelAdjusted { get; init; }

    /// <summary>How many candidates came from earlier runs' reads.</summary>
    public int HistoryCandidates { get; init; }

    /// <summary>How many full files or snippets did not fit the shared budget and were summarised.</summary>
    public int OverBudget { get; init; }

    /// <summary>
    /// GitHub #172 follow-up: how <see cref="BudgetTokens"/> was sized (the reviewer groups, the run budget, earlier runs' prefix
    /// hit) and the extra tokens per run it implies; null in outputs stored before it.
    /// </summary>
    public ReviewContextPlanBudget? Budget { get; init; }

    /// <summary>
    /// GitHub #173 follow-up: how the search for the callers and consumers of the changed code ended (whether the plan saw them all);
    /// null in outputs stored before it.
    /// </summary>
    public ReviewContextPlanSearch? Search { get; init; }

    /// <summary>
    /// GitHub #211: the changed readers' parse calls, the keys they read, and the files at the head that write those keys; null when
    /// no changed unit parses a key (or in outputs stored before it).
    /// </summary>
    public ReviewContextPlanProducers? Producers { get; init; }

    /// <summary>
    /// GitHub #211: in a delta round that changes failure classification, the changed handlers and the throw sites that can reach
    /// them (held even where unchanged); null otherwise.
    /// </summary>
    public ReviewContextPlanFailurePaths? FailurePaths { get; init; }

    /// <summary>
    /// GitHub #275: the per-group prefetch (<c>Review:ContextPlan:Prefetch</c>); null when it is off (or in outputs stored before it). With
    /// <see cref="Mode"/> <c>off</c> the plan holds only the prefetch: no shared section.
    /// </summary>
    public Execution.ReviewContextPrefetchOutput? Prefetch { get; init; }

    /// <summary>GitHub #275: the plan holds only the prefetch (<c>Review:ContextPlan:Mode</c> off).</summary>
    [JsonIgnore]
    public bool PrefetchOnly => Mode == "off";

    public int Count(ReviewContextPlanDecision decision) => PlanLedger.Count(e => e.Decision == decision);

    /// <summary>
    /// The node summary: "Context plan (rules): 4 full, 2 snippet, 218 summary, 3 skip; shared 12.3k of 20.0k tokens", how the budget
    /// was sized and the expected extra tokens per run ("+12.3k tokens x 4 groups"), then notes.
    /// </summary>
    public string Describe()
    {
        if (PrefetchOnly)
            return "Context plan off (Review:ContextPlan:Mode): no shared section\n" + (Prefetch?.Describe() ?? "Prefetch off");
        var text = new StringBuilder().Append("Context plan (").Append(Mode).Append("): ")
            .Append(Count(ReviewContextPlanDecision.Full)).Append(" full, ").Append(Count(ReviewContextPlanDecision.Snippet)).Append(" snippet, ")
            .Append(Count(ReviewContextPlanDecision.Summary)).Append(" summary, ").Append(Count(ReviewContextPlanDecision.Skip)).Append(" skip; shared ")
            .Append(Tokens(SharedTokens)).Append(" of ").Append(Tokens(BudgetTokens)).Append(" tokens");
        if (Budget is { } budget)
            text.Append("\nBudget: ").Append(budget.Describe()).Append("\nExpected extra per run: ").Append(budget.ExtraCost(SharedTokens));
        if (OverBudget > 0)
            text.Append("\n").Append(OverBudget).Append(" over the shared budget, summarised");
        if (HistoryCandidates > 0)
            text.Append("\n").Append(HistoryCandidates).Append(" candidates from files reviewers opened in earlier runs");
        if (Search is { Complete: false } search)
            text.Append("\nCallers and consumers: ").Append(search.Note);
        if (Producers is { } producers)
            text.Append("\nProducers of parsed data: ").Append(producers.Describe());
        if (FailurePaths is { } failure)
            text.Append("\nFailure classification changed: ").Append(failure.Describe());
        if (Chain is not null)
            text.Append("\nModel (chain ").Append(Chain).Append("): ").Append(ModelNote ?? $"adjusted {ModelAdjusted} files");
        if (Prefetch is { } prefetch)
            text.Append('\n').Append(prefetch.Describe());
        foreach (var entry in PlanLedger.Where(e => e.Decision is ReviewContextPlanDecision.Full or ReviewContextPlanDecision.Snippet).Take(12))
            text.Append("\n- ").Append(entry.DecisionName).Append(' ').Append(entry.Path).Append(": ").Append(entry.Reason);
        return text.ToString();
    }

    internal static string Tokens(long tokens) => tokens >= 1_000
        ? (tokens / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "k"
        : tokens.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// GitHub #173 follow-up: how the context plan's search for callers and consumers of the changed code ended. <see cref="Status"/> is
/// <c>searched</c> (every related file found was considered), <c>no-source</c> (no changed production source file, so nothing to look
/// for), <c>capped</c> (more related files than <c>Review:ContextPlan:MaxRelatedFiles</c>; the rest were not looked at), <c>off</c>
/// (<c>MaxRelatedFiles</c> 0) or <c>unlisted</c> (the code host listed no files at the head). Only the first two saw every caller.
/// </summary>
public sealed record ReviewContextPlanSearch(string Status, string Note)
{
    public const string Searched = "searched";
    public const string NoSource = "no-source";
    public const string Capped = "capped";
    public const string Off = "off";
    public const string Unlisted = "unlisted";

    /// <summary>Whether the plan saw every caller and consumer it could find.</summary>
    [JsonIgnore]
    public bool Complete => Status is Searched or NoSource;
}

/// <summary>GitHub #211: a changed reader unit and the keys its parse calls read.</summary>
public sealed record ReviewContextPlanReader(string Path, string Unit, int StartLine, int EndLine, IReadOnlyList<string> Keys);

/// <summary>GitHub #211: a file at the head that writes keys a changed reader parses, and its writing units.</summary>
public sealed record ReviewContextPlanProducer(string Path, IReadOnlyList<string> Keys, IReadOnlyList<ReviewContextPlanUnit> Units);

/// <summary>
/// GitHub #211: the context plan's "producers of parsed data" search. <see cref="Status"/> is <c>searched</c> (every source file at
/// the head was read), <c>capped</c> (more source files than <c>Review:ContextPlan:ProducerScanFiles</c>; the farthest from the
/// readers were not read), <c>off</c> (<c>ProducerMaxFiles</c> 0) or <c>unlisted</c> (the code host listed no files at the head).
/// </summary>
public sealed record ReviewContextPlanProducers(string Status, int Scanned, int Sources, IReadOnlyList<ReviewContextPlanReader> Readers,
    IReadOnlyList<ReviewContextPlanProducer> Producers)
{
    public const string Searched = "searched";
    public const string Capped = "capped";
    public const string Off = "off";
    public const string Unlisted = "unlisted";

    /// <summary>Whether the search read every source file it could have found a producer in.</summary>
    [JsonIgnore]
    public bool Complete => Status == Searched;

    /// <summary>"2 readers parse 3 keys (a, b, c); 1 producer (src/Writer.cs writes a, b); searched 40 source files".</summary>
    public string Describe()
    {
        var keys = Readers.SelectMany(r => r.Keys).Distinct(StringComparer.Ordinal).ToList();
        var text = new StringBuilder().Append(Readers.Count).Append(Readers.Count == 1 ? " reader parses " : " readers parse ").Append(keys.Count)
            .Append(keys.Count == 1 ? " key (" : " keys (").Append(string.Join(", ", keys.Take(6))).Append(keys.Count > 6 ? ", ..." : "").Append("); ")
            .Append(Producers.Count).Append(Producers.Count == 1 ? " producer" : " producers");
        if (Producers.Count > 0)
            text.Append(" (").Append(string.Join("; ", Producers.Take(4).Select(p => $"{p.Path} writes {string.Join(", ", p.Keys.Take(4))}"))).Append(')');
        return text.Append(Status switch
        {
            Capped => $"; scanned {Scanned} of {Sources} source files (Review:ContextPlan:ProducerScanFiles), the rest not searched",
            Off => "; not searched (Review:ContextPlan:ProducerMaxFiles 0)",
            Unlisted => "; not searched (the code host listed no files at the head)",
            _ => $"; searched {Scanned} source files",
        }).ToString();
    }
}

/// <summary>GitHub #211: a delta round's changed failure handlers (<c>path: unit</c>) and the throw sites that reach them.</summary>
public sealed record ReviewContextPlanFailurePaths(IReadOnlyList<string> Handlers, IReadOnlyList<string> ThrowSites)
{
    public string Describe() =>
        $"{Handlers.Count} {(Handlers.Count == 1 ? "handler" : "handlers")} ({string.Join(", ", Handlers.Take(4))}); "
        + $"{ThrowSites.Count} throw {(ThrowSites.Count == 1 ? "site" : "sites")} reaching {(Handlers.Count == 1 ? "it" : "them")} held"
        + (ThrowSites.Count == 0 ? "" : $" ({string.Join(", ", ThrowSites.Take(6))}{(ThrowSites.Count > 6 ? ", ..." : "")})");
}

/// <summary>
/// GitHub #173 follow-up: whether the packs hold what the change needs, from the context plan (#172): every changed production file
/// and every caller or consumer of the changed code held in full or as a snippet (and readable at the head), after a caller search
/// that saw them all. The <c>api</c> reviewer transport runs single shot on a sufficient pack and its tool loop otherwise
/// (<c>Review:Agents:Api:ToolLoop</c> <c>plan</c>).
/// </summary>
public static class ReviewContextPlanCoverage
{
    /// <summary>The coverage of the packs built from <paramref name="plan"/>, where <paramref name="held"/> are the paths the packs hold.</summary>
    public static ReviewPackCoverage Of(ReviewContextPlanOutput plan, IReadOnlySet<string> held)
    {
        bool Held(ReviewContextPlanEntry e) => e.Decision is ReviewContextPlanDecision.Full or ReviewContextPlanDecision.Snippet && held.Contains(e.Path);
        var changed = plan.PlanLedger.Where(e => e.Role == ReviewContextPlanRoles.Changed && e.Class == ReviewFileClass.Production
            && e.By != ReviewContextPlanner.RuleDeleted).ToList();
        var consumers = plan.PlanLedger.Where(e => e.Role == ReviewContextPlanRoles.Consumer).ToList();
        var changedOut = changed.Where(e => !Held(e)).ToList();
        var consumersOut = consumers.Where(e => !Held(e)).ToList();
        // GitHub #211: the writers of the data a changed reader parses, and the throw sites reaching a changed failure handler.
        var producers = plan.PlanLedger.Where(e => e.Role == ReviewContextPlanRoles.Producer).ToList();
        var producersOut = producers.Where(e => !Held(e)).ToList();
        var throwSitesOut = plan.PlanLedger.Where(e => e.Role == ReviewContextPlanRoles.ThrowSite && !Held(e)).ToList();
        var outside = changedOut.Concat(consumersOut).Concat(producersOut).Concat(throwSitesOut).Select(e => e.Path).Distinct(StringComparer.Ordinal).ToList();
        string Names(IReadOnlyList<ReviewContextPlanEntry> entries) => string.Join(", ", entries.Take(3)
                .Select(e => $"{e.Path} {(e.Decision is ReviewContextPlanDecision.Full or ReviewContextPlanDecision.Snippet ? "unreadable" : e.DecisionName)}"))
            + (entries.Count > 3 ? $", +{entries.Count - 3} more" : "");
        var parts = new List<string>();
        if (consumersOut.Count > 0)
            parts.Add($"{consumersOut.Count} of {consumers.Count} callers or consumers outside the pack ({Names(consumersOut)})");
        if (changedOut.Count > 0)
            parts.Add($"{changedOut.Count} of {changed.Count} changed production files outside the pack ({Names(changedOut)})");
        if (plan.Search is { Complete: false } search)
            parts.Add($"the caller search was cut short: {search.Note}");
        if (producersOut.Count > 0)
            parts.Add($"{producersOut.Count} of {producers.Count} producers of parsed data outside the pack ({Names(producersOut)})");
        if (throwSitesOut.Count > 0)
            parts.Add($"{throwSitesOut.Count} files with throw sites reaching a changed failure handler outside the pack ({Names(throwSitesOut)})");
        if (plan.Producers is { Complete: false, Readers.Count: > 0 } producerSearch)
            parts.Add($"the producer search was cut short: {producerSearch.Describe()}");
        if (parts.Count > 0)
            return new ReviewPackCoverage(false, string.Join("; ", parts))
            {
                Outside = outside.Take(ReviewPackCoverage.MaxOutside).ToList(),
                OutsideCount = outside.Count,
            };
        return new ReviewPackCoverage(true, $"the pack holds the {changed.Count} changed production {(changed.Count == 1 ? "file" : "files")} "
            + $"and the {consumers.Count} {(consumers.Count == 1 ? "caller or consumer" : "callers or consumers")} the plan found"
            + (producers.Count > 0 ? $", and the {producers.Count} {(producers.Count == 1 ? "producer" : "producers")} of the data the changed readers parse" : ""));
    }
}

/// <summary>
/// GitHub #172 follow-up: how a run's shared-section budget was sized. The shared section is the same bytes for every reviewer group,
/// but each group whose first request does not read it from the provider's prompt cache pays a full cache write for it (and every
/// later turn reads it again), so its cost grows with the groups. With <c>Review:ContextPlan:RunTokenBudget</c> set the budget is
/// that divided by the groups expected to write it, at most <c>SharedTokenBudget</c>. The groups expected to write it are all of them,
/// unless earlier runs of the repo recorded at least <see cref="MinPrefixHitSamples"/> reviewer calls after an iteration's first
/// with their shared-prefix hit (GitHub #162 follow-up): then one group plus the others' observed miss share. Without such a record
/// the cross-group cache is not assumed to hit.
/// </summary>
/// <param name="SharedTokenBudget"><c>Review:ContextPlan:SharedTokenBudget</c>: the cap per run whatever the groups.</param>
/// <param name="RunTokenBudget"><c>Review:ContextPlan:RunTokenBudget</c>; 0: not sized by groups.</param>
/// <param name="Groups">The reviewer groups the group node is expected to form for the selected checks.</param>
public sealed record ReviewContextPlanBudget(int SharedTokenBudget, int RunTokenBudget, int Groups)
{
    /// <summary>The fewest later reviewer calls with a recorded prefix hit before their hit rate sizes the budget.</summary>
    public const int MinPrefixHitSamples = 3;

    /// <summary>
    /// The share of the shared prefix that reviewer calls after an iteration's first read from the prompt cache in earlier runs of the
    /// repo (and earlier iterations of this run); null when none recorded it.
    /// </summary>
    public double? PrefixHitRate { get; init; }

    /// <summary>How many such later reviewer calls <see cref="PrefixHitRate"/> is over.</summary>
    public int PrefixHitSamples { get; init; }

    /// <summary>The hit rate the sizing uses: <see cref="PrefixHitRate"/> with enough samples, else 0 (every group writes the section).</summary>
    [JsonIgnore]
    public double TrustedHitRate => PrefixHitSamples >= MinPrefixHitSamples && PrefixHitRate is { } rate ? Math.Clamp(rate, 0, 1) : 0;

    /// <summary>The groups expected to write the shared section to the cache: one, plus the other groups' miss share; at least 1.</summary>
    public double ExpectedWrites => Math.Round(1 + Math.Max(0, Groups - 1) * (1 - TrustedHitRate), 2);

    /// <summary>The budget the plan fills: <c>RunTokenBudget</c> over <see cref="ExpectedWrites"/>, at most <c>SharedTokenBudget</c>.</summary>
    public int Tokens => RunTokenBudget <= 0
        ? SharedTokenBudget
        : Math.Min(SharedTokenBudget, (int)Math.Floor(RunTokenBudget / Math.Max(1, ExpectedWrites)));

    /// <summary>Whether the run budget lowered the budget below <c>SharedTokenBudget</c>.</summary>
    [JsonIgnore]
    public bool SizedByGroups => Tokens < SharedTokenBudget;

    /// <summary>The setting that set the budget, for the reason of a file the budget summarised.</summary>
    public string Basis() => SizedByGroups
        ? $"{Tokens.ToString(CultureInfo.InvariantCulture)} tokens: Review:ContextPlan:RunTokenBudget {RunTokenBudget.ToString(CultureInfo.InvariantCulture)} "
            + $"over {Writes()} expected cache writes of {GroupCount()}"
        : $"Review:ContextPlan:SharedTokenBudget {SharedTokenBudget.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// "20.0k = RunTokenBudget 80.0k / 4 expected cache writes (4 groups; at most SharedTokenBudget 40.0k)" or "SharedTokenBudget 40.0k
    /// (2 groups; RunTokenBudget 80.0k)", then what the sizing knew of the cross-group prefix hit.
    /// </summary>
    public string Describe()
    {
        var text = new StringBuilder();
        if (SizedByGroups)
            text.Append(ReviewContextPlanOutput.Tokens(Tokens)).Append(" = RunTokenBudget ").Append(ReviewContextPlanOutput.Tokens(RunTokenBudget))
                .Append(" / ").Append(Writes()).Append(" expected cache writes (").Append(GroupCount()).Append("; at most SharedTokenBudget ")
                .Append(ReviewContextPlanOutput.Tokens(SharedTokenBudget)).Append(')');
        else
            text.Append("SharedTokenBudget ").Append(ReviewContextPlanOutput.Tokens(SharedTokenBudget)).Append(" (").Append(GroupCount())
                .Append(RunTokenBudget > 0 ? $"; RunTokenBudget {ReviewContextPlanOutput.Tokens(RunTokenBudget)}" : "; RunTokenBudget off").Append(')');
        text.Append("; ").Append(HitNote());
        return text.ToString();
    }

    /// <summary>
    /// The expected extra prompt tokens per run of a shared section of <paramref name="sharedTokens"/>: "+19.8k tokens x 4 groups = 79.2k
    /// written to the prompt cache if the shared prefix misses across groups; 19.8k written and 59.4k read if it hits", with the expected
    /// split at the observed hit rate when the sizing used one. Every later turn of each reviewer reads it again from the cache.
    /// </summary>
    public string ExtraCost(int sharedTokens)
    {
        if (Groups <= 0)
            return $"+{ReviewContextPlanOutput.Tokens(sharedTokens)} tokens, no reviewer group expected";
        var shared = (long)sharedTokens;
        var text = new StringBuilder().Append('+').Append(ReviewContextPlanOutput.Tokens(shared)).Append(" tokens x ").Append(GroupCount())
            .Append(" = ").Append(ReviewContextPlanOutput.Tokens(shared * Groups));
        if (Groups == 1)
            return text.Append(" written to the prompt cache (one group: no cross-group sharing)").ToString();
        text.Append(" written to the prompt cache if the shared prefix misses across groups; ").Append(ReviewContextPlanOutput.Tokens(shared))
            .Append(" written and ").Append(ReviewContextPlanOutput.Tokens(shared * (Groups - 1))).Append(" read if it hits");
        if (TrustedHitRate > 0)
        {
            var written = (long)Math.Round(shared * ExpectedWrites);
            text.Append("; expected at the observed hit rate: ").Append(ReviewContextPlanOutput.Tokens(written)).Append(" written and ")
                .Append(ReviewContextPlanOutput.Tokens(Math.Max(0, shared * Groups - written))).Append(" read");
        }

        return text.ToString();
    }

    /// <summary>
    /// The cross-group prefix hit of reviewer calls after an iteration's first (each call's <see cref="ReviewPrefixCacheUse"/>, from
    /// stored reviewer outputs): the hit tokens over the prefix tokens, and how many calls; (null, 0) when none recorded a prefix.
    /// </summary>
    public static (double? Rate, int Samples) HitRateOf(IEnumerable<(Guid RunId, int Iteration, int Sequence, ReviewPrefixCacheUse Use)> calls)
    {
        long hit = 0;
        long prefix = 0;
        var samples = 0;
        foreach (var iteration in calls.GroupBy(c => (c.RunId, c.Iteration)))
        {
            foreach (var call in iteration.OrderBy(c => c.Sequence).Skip(1).Where(c => c.Use.PrefixTokens > 0))
            {
                hit += Math.Clamp(call.Use.PrefixHitTokens, 0, call.Use.PrefixTokens);
                prefix += call.Use.PrefixTokens;
                samples++;
            }
        }

        return samples == 0 ? (null, 0) : (Math.Round((double)hit / prefix, 4), samples);
    }

    private string HitNote()
    {
        if (PrefixHitRate is not { } rate)
            return "no cross-group prefix hit recorded in earlier runs, so every group is expected to write the shared section";
        var note = $"earlier runs: reviewers after the first read {Percent(rate)} of the shared prefix from the cache "
            + $"({PrefixHitSamples} {(PrefixHitSamples == 1 ? "call" : "calls")})";
        return PrefixHitSamples < MinPrefixHitSamples
            ? $"{note}; fewer than {MinPrefixHitSamples} calls, so every group is expected to write it"
            : note;
    }

    private string Writes() => ExpectedWrites.ToString("0.##", CultureInfo.InvariantCulture);

    private string GroupCount() => Groups == 1 ? "1 group" : $"{Groups.ToString(CultureInfo.InvariantCulture)} groups";

    private static string Percent(double rate) => (rate * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
}

/// <summary>
/// GitHub #172: the context plan's decisions, pure. Rules first: a deleted file is skipped (its diff is in the pack); snapshots,
/// fixtures and generated files are summarised; a changed production file under <c>FullFileMaxChars</c> is held in full, and so
/// is a changed test; larger ones hold their changed units. Tests of the changed files are full; callers and consumers hold the
/// units that name a changed symbol; a check's declared file is full; a file reviewers opened in earlier runs holds its units
/// naming a changed symbol, else it is full when small; a file related only by folder or import is skipped. The model mode then
/// lets one decision call change any decision no hard rule made. Last, the full files and snippets fill the shared budget in
/// priority order (changed production, tests, callers and consumers, declared, history, the rest); what does not fit is
/// summarised and says so.
/// </summary>
public static class ReviewContextPlanner
{
    public const string RuleDeleted = "rule:deleted";
    public const string RuleSummarisedClass = "rule:summarised-class";
    public const string RuleChangedProduction = "rule:changed-production";
    public const string RuleChangedTest = "rule:changed-test";
    public const string RuleChangedOther = "rule:changed-other";
    public const string RuleTest = "rule:test-of-changed";
    public const string RuleConsumer = "rule:consumer";
    public const string RuleDeclared = "rule:declared";
    public const string RuleHistory = "rule:history";
    public const string RuleRelated = "rule:related";
    public const string RuleProducer = "rule:producer";
    public const string RuleThrowSite = "rule:throw-site";
    public const string ByModel = "model";
    public const string ByBudget = "budget";

    /// <summary>The characters a file's heading and fence add in the shared section.</summary>
    private const int FileOverheadChars = 48;

    /// <summary>A summary line's tokens.</summary>
    private const int SummaryTokens = 24;

    /// <summary>Rules that the model may not change: what the issue fixes (snapshots summarised, changed code and tests in full).</summary>
    public static bool IsHard(ReviewContextPlanEntry entry) => entry.By is RuleDeleted or RuleSummarisedClass
        || (entry.By is RuleChangedProduction or RuleChangedTest && entry.Decision == ReviewContextPlanDecision.Full);

    /// <summary>The rules' decision for every candidate.</summary>
    public static List<ReviewContextPlanEntry> Rules(IReadOnlyList<ReviewContextPlanCandidate> candidates, ReviewFileClassifier classifier,
        ReviewContextPlanSettings settings) => candidates.Select(c => Rule(c, classifier, settings)).ToList();

    internal static ReviewContextPlanEntry Rule(ReviewContextPlanCandidate c, ReviewFileClassifier classifier, ReviewContextPlanSettings settings)
    {
        var label = ReviewFileClassifier.Label(c.Class) + " file";
        var cap = settings.FullFileMaxChars;
        if (c.Deleted)
            return Entry(c, ReviewContextPlanDecision.Skip, $"{label}, deleted in this change; its diff is in the pack", RuleDeleted);
        if (c.Changed && classifier.IsSummarised(c.Class))
            return Entry(c, ReviewContextPlanDecision.Summary, $"{label}, changed (+{c.Added} -{c.Removed}); summarised", RuleSummarisedClass);
        if (c.Changed && c.Class is ReviewFileClass.Production or ReviewFileClass.Test)
        {
            var rule = c.Class == ReviewFileClass.Production ? RuleChangedProduction : RuleChangedTest;
            var what = c.Class == ReviewFileClass.Production ? "production file, changed in this scope" : "test file, changed in this scope";
            // GitHub #211: a delta round that changes failure classification holds the throw sites reaching the changed handler.
            var reach = c.ThrowSites.Count == 0 ? ""
                : $"; the delta changes failure classification, and holds the throw sites reaching the changed handler ({string.Join(", ", c.ThrowSites.Take(6))})";
            if (c.Chars > 0 && c.Chars <= cap)
                return Entry(c, ReviewContextPlanDecision.Full, what + reach, rule);
            if (c.Units.Count > 0)
                return Snippet(c, $"{what}; over FullFileMaxChars ({c.Chars} characters), its changed units only{reach}", rule, settings, c.ThrowSites.Count);
            return Entry(c, ReviewContextPlanDecision.Summary,
                c.Chars == 0 ? $"{what}; not readable at the head" : $"{what}; over FullFileMaxChars ({c.Chars} characters) with no changed unit found", rule);
        }

        if (c.Changed)
            return Entry(c, ReviewContextPlanDecision.Summary, $"{label}, changed (+{c.Added} -{c.Removed}); its diff is in the pack", RuleChangedOther);

        var names = c.Symbols.Count == 0 ? "" : $"; names {string.Join(", ", c.Symbols.Take(6))}";
        var history = c.FromHistory ? "; " + Opened(c) : "";
        switch (c.Role)
        {
            case ReviewContextPlanRoles.Test:
                if (c.Chars > 0 && c.Chars <= cap)
                    return Entry(c, ReviewContextPlanDecision.Full, $"test of a changed file{names}{history}", RuleTest);
                return c.Units.Count > 0
                    ? Snippet(c, $"test of a changed file, over FullFileMaxChars; the units naming changed symbols{names}{history}", RuleTest, settings)
                    : Entry(c, ReviewContextPlanDecision.Summary, $"test of a changed file, over FullFileMaxChars{history}", RuleTest);
            case ReviewContextPlanRoles.Consumer:
                return c.Units.Count > 0
                    ? Snippet(c, $"caller or consumer of the change{names}{history}", RuleConsumer, settings)
                    : Entry(c, ReviewContextPlanDecision.Summary, $"caller or consumer of the change{names}{history}", RuleConsumer);
            case ReviewContextPlanRoles.Producer:
                var writes = $"producer of parsed data: writes {string.Join(", ", c.Keys.Take(6))}, which a changed reader parses{history}";
                if (c.Units.Count > 0)
                    return Snippet(c, writes, RuleProducer, settings);
                return c.Chars > 0 && c.Chars <= cap / 4
                    ? Entry(c, ReviewContextPlanDecision.Full, writes, RuleProducer)
                    : Entry(c, ReviewContextPlanDecision.Summary, $"{writes}; no writing unit found", RuleProducer);
            case ReviewContextPlanRoles.ThrowSite:
                var throws = $"holds throw sites reaching a failure handler the delta changed ({string.Join(", ", c.ThrowSites.Take(6))}){history}";
                return c.Units.Count > 0
                    ? Snippet(c, throws, RuleThrowSite, settings)
                    : Entry(c, ReviewContextPlanDecision.Summary, throws, RuleThrowSite);
            case ReviewContextPlanRoles.Declared:
                var declared = $"declared by check {string.Join(", ", c.Checks)} (relatedFiles){history}";
                if (c.Chars > 0 && c.Chars <= cap)
                    return Entry(c, ReviewContextPlanDecision.Full, declared, RuleDeclared);
                return c.Units.Count > 0
                    ? Snippet(c, $"{declared}; over FullFileMaxChars, the units naming changed symbols", RuleDeclared, settings)
                    : Entry(c, ReviewContextPlanDecision.Summary, $"{declared}; over FullFileMaxChars", RuleDeclared);
            case ReviewContextPlanRoles.History:
                var opened = Opened(c) + names;
                if (c.Units.Count > 0)
                    return Snippet(c, opened, RuleHistory, settings);
                return c.Chars > 0 && c.Chars <= cap / 4
                    ? Entry(c, ReviewContextPlanDecision.Full, opened, RuleHistory)
                    : Entry(c, ReviewContextPlanDecision.Summary, $"{opened}; large and names no changed symbol", RuleHistory);
            default:
                return Entry(c, ReviewContextPlanDecision.Skip, $"in a changed file's folder or imports; names no changed symbol{history}", RuleRelated);
        }
    }

    /// <summary>
    /// The history's reason for a file: the earlier runs that opened it, how many of them had it in their pack (GitHub #274: a held file a
    /// reviewer still opened stays in the history), and a pin in the repository's context map.
    /// </summary>
    private static string Opened(ReviewContextPlanCandidate c)
    {
        var runs = $"{c.HistoryRuns} earlier {(c.HistoryRuns == 1 ? "run" : "runs")}";
        var opened = c.HistoryHeldRuns <= 0 ? $"opened by reviewers in {runs} while not in their pack"
            : c.HistoryHeldRuns >= c.HistoryRuns ? $"opened by reviewers in {runs}, held by their pack each time"
            : $"opened by reviewers in {runs}, {c.HistoryRuns - c.HistoryHeldRuns} of them while not in their pack";
        if (!c.HistoryPinned)
            return opened;
        return c.HistoryRuns == 0 ? "pinned in the repository's context map" : $"pinned in the repository's context map; {opened}";
    }

    /// <summary>
    /// The model's answers (value per path) over the rules: any file no hard rule decided takes the model's choice, with the rule's
    /// reason kept; a snippet asked of a file with no units is a summary. Returns the entries and how many changed.
    /// </summary>
    public static (List<ReviewContextPlanEntry> Entries, int Adjusted) Adjust(IReadOnlyList<ReviewContextPlanEntry> entries,
        IReadOnlyList<ReviewContextPlanCandidate> candidates, IReadOnlyDictionary<string, string> answers, ReviewContextPlanSettings settings)
    {
        var byPath = candidates.ToDictionary(c => c.Path, StringComparer.Ordinal);
        var adjusted = 0;
        var result = new List<ReviewContextPlanEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (IsHard(entry) || !answers.TryGetValue(entry.Path, out var value) || !TryParse(value, out var decision)
                || !byPath.TryGetValue(entry.Path, out var c))
            {
                result.Add(entry);
                continue;
            }

            if (decision == ReviewContextPlanDecision.Snippet && c.Units.Count == 0)
                decision = ReviewContextPlanDecision.Summary;
            if (decision == ReviewContextPlanDecision.Full && c.Chars == 0)
                decision = ReviewContextPlanDecision.Summary;
            if (decision == entry.Decision)
            {
                result.Add(entry with { Reason = $"{entry.Reason}; the model agreed" });
                continue;
            }

            adjusted++;
            var reason = $"model chose {decision.ToString().ToLowerInvariant()} (the rules said {entry.DecisionName}: {entry.Reason})";
            result.Add(decision == ReviewContextPlanDecision.Snippet
                ? Snippet(c, reason, ByModel, settings) with { Checks = entry.Checks }
                : Entry(c, decision, reason, ByModel) with { Checks = entry.Checks });
        }

        return (result, adjusted);
    }

    public static bool TryParse(string? value, out ReviewContextPlanDecision decision)
    {
        decision = ReviewContextPlanDecision.Summary;
        var trimmed = (value ?? "").Trim();
        return trimmed.Length > 0 && !char.IsDigit(trimmed[0]) && Enum.TryParse(trimmed, ignoreCase: true, out decision) && Enum.IsDefined(decision);
    }

    /// <summary>The fill order: changed production, tests (changed or not), callers and consumers, declared, history, the rest.</summary>
    public static int Priority(ReviewContextPlanEntry entry) => entry.Role switch
    {
        ReviewContextPlanRoles.Changed when entry.Class == ReviewFileClass.Production => 0,
        ReviewContextPlanRoles.Changed when entry.Class == ReviewFileClass.Test => 1,
        ReviewContextPlanRoles.Test => 1,
        ReviewContextPlanRoles.Consumer or ReviewContextPlanRoles.Producer or ReviewContextPlanRoles.ThrowSite => 2,
        ReviewContextPlanRoles.Declared => 3,
        ReviewContextPlanRoles.History => 4,
        ReviewContextPlanRoles.Changed => 5,
        _ => 6,
    };

    /// <summary>
    /// Fills <paramref name="budget"/> tokens with the full files and snippets in priority order (then path); one that does not
    /// fit is summarised and its reason says so (naming <paramref name="basis"/>, the setting that set the budget; by default
    /// <c>SharedTokenBudget</c>). The ledger comes back in the shared section's order: class, then path.
    /// </summary>
    public static (List<ReviewContextPlanEntry> Entries, int Used, int Over) Fill(IReadOnlyList<ReviewContextPlanEntry> entries, int budget,
        string? basis = null)
    {
        basis ??= $"Review:ContextPlan:SharedTokenBudget {budget}";
        var result = entries.ToArray();
        var used = 0;
        var over = 0;
        foreach (var index in Enumerable.Range(0, result.Length).OrderBy(i => Priority(result[i])).ThenBy(i => result[i].Path, StringComparer.Ordinal))
        {
            var entry = result[index];
            if (entry.Decision is not (ReviewContextPlanDecision.Full or ReviewContextPlanDecision.Snippet))
                continue;
            if (used + entry.Tokens <= budget)
            {
                used += entry.Tokens;
                continue;
            }

            over++;
            result[index] = entry with
            {
                Decision = ReviewContextPlanDecision.Summary,
                Units = null,
                Tokens = SummaryTokens,
                By = $"{entry.By}+{ByBudget}",
                Reason = $"{entry.Reason}; {entry.DecisionName} ({entry.Tokens} tokens) is over the shared budget "
                    + $"({basis}, {used} used), summarised",
            };
        }

        return (Ordered(result).ToList(), used, over);
    }

    /// <summary>The shared section's stable order: class rank, then path.</summary>
    public static IEnumerable<ReviewContextPlanEntry> Ordered(IEnumerable<ReviewContextPlanEntry> entries) =>
        entries.OrderBy(e => ReviewFileClassifier.Rank(e.Class)).ThenBy(e => e.Class).ThenBy(e => e.Path, StringComparer.Ordinal);

    private static ReviewContextPlanEntry Entry(ReviewContextPlanCandidate c, ReviewContextPlanDecision decision, string reason, string by) =>
        new(c.Path, c.Class, c.Role, decision, reason, decision switch
        {
            ReviewContextPlanDecision.Full => (c.Chars + c.Path.Length + FileOverheadChars + 3) / 4,
            ReviewContextPlanDecision.Summary => SummaryTokens,
            _ => 0,
        }, by)
        {
            Changed = c.Changed,
            Checks = c.Checks.Count > 0 ? c.Checks : null,
            Keys = c.Keys.Count > 0 ? c.Keys : null,
        };

    private static ReviewContextPlanEntry Snippet(ReviewContextPlanCandidate c, string reason, string by, ReviewContextPlanSettings settings, int extra = 0)
    {
        // GitHub #211: a changed file's throw sites come after its changed units and do not count against SnippetMaxUnits.
        var units = extra <= 0 ? c.Units.Take(settings.SnippetMaxUnits).ToList()
            : c.Units.Take(c.Units.Count - extra).Take(settings.SnippetMaxUnits).Concat(c.Units.Skip(c.Units.Count - extra)).ToList();
        return new ReviewContextPlanEntry(c.Path, c.Class, c.Role, ReviewContextPlanDecision.Snippet,
            $"{reason}; units {string.Join(", ", units.Select(u => $"{u.Name} ({u.StartLine}-{u.EndLine})"))}",
            units.Sum(u => u.Tokens) + (c.Path.Length + FileOverheadChars + 3) / 4, by)
        {
            Changed = c.Changed,
            Units = units,
            Checks = c.Checks.Count > 0 ? c.Checks : null,
            Keys = c.Keys.Count > 0 ? c.Keys : null,
        };
    }
}

/// <summary>
/// GitHub #172: the context plan's text in the packs. The shared section holds every full file and snippet no single group owns,
/// in the ledger's stable order (class, then path), then the summaries, so it is the same bytes for every group of a run (#162);
/// a file only one group's checks declared goes in that group's tail instead.
/// </summary>
public static class ReviewContextPlanText
{
    /// <summary>The most single summary lines the shared section lists; the rest are counted.</summary>
    public const int MaxSummaryLines = 40;

    /// <summary>
    /// The shared section. <paramref name="content"/> gives a held entry's text (the whole file, or its units with headers), or null
    /// when it could not be read at the head (it is then listed as unreadable). <paramref name="shared"/> says whether an entry is in
    /// the shared section (not one group's).
    /// </summary>
    public static string Shared(ReviewContextPlanOutput plan, Func<ReviewContextPlanEntry, string?> content, Func<ReviewContextPlanEntry, bool> shared)
    {
        var held = plan.PlanLedger.Where(e => e.Decision is ReviewContextPlanDecision.Full or ReviewContextPlanDecision.Snippet && shared(e)).ToList();
        var summaries = plan.PlanLedger.Where(e => e.Decision == ReviewContextPlanDecision.Summary).ToList();
        var text = new StringBuilder().Append("\n## Context plan\n")
            .Append("Besides the diff, the context plan (Review:ContextPlan, ").Append(plan.Mode).Append(") holds ")
            .Append(held.Count(e => e.Decision == ReviewContextPlanDecision.Full)).Append(" files in full and ")
            .Append(held.Count(e => e.Decision == ReviewContextPlanDecision.Snippet)).Append(" as snippets below, at the head, so you need not open them; ")
            .Append(summaries.Count).Append(" are summarised and ").Append(plan.Count(ReviewContextPlanDecision.Skip))
            .Append(" were considered and left out. Open any other file you need.\n");
        foreach (var entry in held)
            AppendFile(text, entry, content(entry));

        if (summaries.Count > 0)
        {
            text.Append("\n### Summarised\n");
            foreach (var group in summaries.Where(e => e.By == ReviewContextPlanner.RuleSummarisedClass).GroupBy(e => e.Class).OrderBy(g => g.Key))
                text.Append("- ").Append(group.Count().ToString(CultureInfo.InvariantCulture)).Append(' ').Append(ReviewFileClassifier.Label(group.Key))
                    .Append(' ').Append(DiffWindowClass.Noun(group.Count())).Append(" changed: summarised (see the changed files list)\n");
            var lines = summaries.Where(e => e.By != ReviewContextPlanner.RuleSummarisedClass).ToList();
            foreach (var entry in lines.Take(MaxSummaryLines))
                text.Append("- ").Append(entry.Path).Append(" (").Append(ReviewFileClassifier.Label(entry.Class)).Append(", ").Append(entry.Role)
                    .Append("): ").Append(entry.Reason).Append('\n');
            if (lines.Count > MaxSummaryLines)
                text.Append("- ... ").Append((lines.Count - MaxSummaryLines).ToString(CultureInfo.InvariantCulture))
                    .Append(" more summarised files (the plan ledger on the context-plan node lists them)\n");
        }

        return text.ToString();
    }

    /// <summary>One group's tail: the held files only its checks declared; empty when it has none.</summary>
    public static string GroupTail(IReadOnlyList<ReviewContextPlanEntry> entries, Func<ReviewContextPlanEntry, string?> content)
    {
        if (entries.Count == 0)
            return "";
        var text = new StringBuilder().Append("\n## Context for these checks (context plan)\n");
        foreach (var entry in entries)
            AppendFile(text, entry, content(entry));
        return text.ToString();
    }

    /// <summary>
    /// GitHub #275: the prefetched files picked for most reviewer groups, after the shared section (the same bytes for every group);
    /// empty when there are none.
    /// </summary>
    public static string PrefetchShared(IReadOnlyList<Execution.ReviewContextPrefetchItem> items, Func<Execution.ReviewContextPrefetchItem, string?> content)
    {
        if (items.Count == 0)
            return "";
        var text = new StringBuilder().Append("\n## Prefetched for most reviewer groups (context plan)\n")
            .Append("Unchanged files reviewers of this repository keep opening, at the head, so you need not open them.\n");
        foreach (var item in items)
            AppendFile(text, item.Entry(), content(item));
        return text.ToString();
    }

    /// <summary>
    /// GitHub #275: one group's prefetched files (in its tail, after its declared files), and the files it opened before that are only
    /// listed (over its budget, or summarised); empty when it has none.
    /// </summary>
    public static string PrefetchTail(Execution.ReviewContextPrefetchGroup group, Func<Execution.ReviewContextPrefetchItem, string?> content)
    {
        if (group.Items.Count == 0 && group.Listed.Count == 0)
            return "";
        var text = new StringBuilder();
        if (group.Items.Count > 0)
        {
            text.Append("\n## Prefetched for these checks (context plan)\n")
                .Append("Unchanged files reviewers of these checks opened in earlier pull requests or rounds, at the head, so you need not open them.\n");
            foreach (var item in group.Items)
                AppendFile(text, item.Entry(), content(item));
        }

        if (group.Listed.Count > 0)
        {
            text.Append("\n### Also opened by reviewers of these checks before (not held; open them if you need them)\n");
            foreach (var item in group.Listed.Take(MaxSummaryLines))
                text.Append("- ").Append(item.Path).Append(": ").Append(item.Reason).Append('\n');
        }

        return text.ToString();
    }

    private static void AppendFile(StringBuilder text, ReviewContextPlanEntry entry, string? body)
    {
        text.Append("\n### ").Append(entry.Path).Append(" (").Append(ReviewFileClassifier.Label(entry.Class)).Append(", ").Append(entry.Role)
            .Append("; ").Append(entry.DecisionName).Append(")\n");
        if (body is null)
        {
            text.Append("(not readable at the head; open it if you need it)\n");
            return;
        }

        var fence = Fence(body);
        text.Append(fence).Append('\n').Append(body.TrimEnd()).Append('\n').Append(fence).Append('\n');
    }

    /// <summary>A code fence longer than any backtick run in <paramref name="body"/>.</summary>
    private static string Fence(string body)
    {
        var longest = 0;
        var run = 0;
        foreach (var ch in body)
        {
            run = ch == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return new string('`', Math.Max(3, longest + 1));
    }
}
