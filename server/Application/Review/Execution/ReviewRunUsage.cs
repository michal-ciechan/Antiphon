using System.Globalization;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #114: <c>Review:Policy:ShowCost</c> and its display settings, read from the effective (per-repo) policy.
/// <c>off</c> (the default) adds nothing anywhere and renders the usage slots empty; <c>summary</c> renders the usage slots
/// in a Publish summary template; <c>footer</c> also adds one fixed line to the default summary and the bot approval body.
/// </summary>
internal sealed record ReviewCostDisplay(string Mode, string CurrencySymbol, string Layout)
{
    public const string Off = "off";
    public const string Summary = "summary";
    public const string Footer = "footer";
    public const string Compact = "compact";
    public const string Table = "table";
    public const string DefaultCurrencySymbol = "$";
    public const int MaxCurrencySymbolLength = 8;

    public static readonly ReviewCostDisplay Hidden = new(Off, DefaultCurrencySymbol, Compact);

    public bool ShowsSlots => Mode is Summary or Footer;
    public bool ShowsFooter => Mode == Footer;

    /// <summary>
    /// GitHub #201: <c>Review:Policy:CostTurnsWarnAt</c>: a reviewer call of this many turns or more is called out under the footer
    /// (and in the <c>reviewers.callouts</c> slot); 0 calls out capped calls only.
    /// </summary>
    public int TurnsWarnAt { get; init; } = ReviewReviewerActivity.DefaultTurnsWarnAt;

    /// <summary>The display for <paramref name="policy"/>, already resolved for the repo. An unknown value is <c>off</c>.</summary>
    public static ReviewCostDisplay For(ReviewPolicySettings policy) => new(
        ParseMode(policy.ShowCost) ?? Off,
        CurrencySymbolProblem(policy.CostCurrencySymbol) is null ? policy.CostCurrencySymbol! : DefaultCurrencySymbol,
        ParseLayout(policy.CostLayout) ?? Compact)
    {
        TurnsWarnAt = TurnsWarnAtOf(policy),
    };

    /// <summary>GitHub #201: the policy's <c>CostTurnsWarnAt</c>, else the default (20); a negative value (refused at startup) is the default.</summary>
    public static int TurnsWarnAtOf(ReviewPolicySettings policy) =>
        policy.CostTurnsWarnAt is >= 0 and var warnAt ? warnAt : ReviewReviewerActivity.DefaultTurnsWarnAt;

    public static string? ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Off => Off,
        Summary => Summary,
        Footer => Footer,
        _ => null,
    };

    public static string? ParseLayout(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Compact => Compact,
        Table => Table,
        _ => null,
    };

    /// <summary>Why <paramref name="symbol"/> cannot be used as the currency symbol, or null when it can.</summary>
    public static string? CurrencySymbolProblem(string? symbol)
    {
        if (symbol is null || symbol.Length == 0)
            return "is empty; leave it unset for $";
        if (symbol.Length > MaxCurrencySymbolLength)
            return $"is longer than {MaxCurrencySymbolLength} characters";
        return symbol.Any(char.IsControl) ? "holds a control character" : null;
    }
}

/// <summary>
/// GitHub #143: one reviewer group's model: <paramref name="UsedModel"/> is what its usage recorded (null before it answered),
/// <paramref name="Model"/> what the fan-out resolved and why.
/// </summary>
internal sealed record ReviewReviewerUsage(string Group, string? UsedModel, ReviewerModel Model);

/// <summary>GitHub #162: input tokens read from the provider's prompt cache, written to it, and sent uncached.</summary>
internal sealed record ReviewPromptCacheUsage(long Read, long Write, long Uncached);

/// <summary>GitHub #162 follow-up: one reviewer call's first turn against the prompt cache (<see cref="ReviewPrefixCacheUse"/>).</summary>
internal sealed record ReviewPrefixHit(string Group, int Iteration, ReviewPrefixCacheUse Use);

/// <summary>One row of the by-stage or by-model view: actual (billed) and estimated (api-equivalent) cost apart.</summary>
internal sealed record ReviewUsageRow(string Name, decimal Actual, decimal Estimated, long InputTokens, long OutputTokens, int Calls,
    IReadOnlyList<string> Models)
{
    public decimal Total => Actual + Estimated;
}

/// <summary>
/// GitHub #132: one decision answer that a later chain entry gave (GitHub #104), read from the <c>decisionAnswers</c> trace stored
/// in the execution's output. <paramref name="From"/> are the providers it was handed off from, in order. What the escalations
/// cost apart from the run totals comes from the executions' stored chain calls (GitHub #128): see
/// <see cref="ReviewRunUsage.EscalationCostUsd"/>.
/// </summary>
internal sealed record ReviewEscalation(string NodeId, string Question, IReadOnlyList<string> From, string? Provider, string? Model)
{
    /// <summary>The model that gave the kept answer, else its provider.</summary>
    public string AnsweredBy => Model ?? Provider ?? "unknown model";
}

/// <summary>
/// GitHub #114: what a run has used so far, from the usage already stored on its node executions (D-20 cost basis). It reads
/// rows only and never calls a model. A call is an execution that recorded usage and was not served from the model-call cache.
/// Figures cover the executions recorded when it is built: at Publish that is "up to publish", since route and decide follow.
/// </summary>
internal sealed record ReviewRunUsage(
    ReviewUsageRow Run,
    decimal RoundCost,
    decimal IterationCost,
    TimeSpan RunDuration,
    TimeSpan IterationDuration,
    IReadOnlyList<ReviewUsageRow> ByStage,
    IReadOnlyList<ReviewUsageRow> ByModel)
{
    /// <summary>GitHub #132: the run's escalated decision answers, in execution order; empty when none escalated.</summary>
    public IReadOnlyList<ReviewEscalation> Escalations { get; init; } = [];

    /// <summary>
    /// GitHub #128: the extra cost of the calls that re-asked escalated questions, from the chain calls stored on every execution
    /// with an escalated answer. Null when there is no escalation, or when any such execution stored no calls (older rows) or
    /// left calls out at the cap, so the line never shows a partial figure.
    /// </summary>
    public decimal? EscalationCostUsd { get; init; }

    /// <summary>
    /// GitHub #143: each reviewer group's model, from the latest reviewer execution per group that stored one, in group order.
    /// The footer lists them only when a check, folder or category chose a model or a tier fell back.
    /// </summary>
    public IReadOnlyList<ReviewReviewerUsage> Reviewers { get; init; } = [];

    /// <summary>
    /// GitHub #152: how many model calls took their cost from each source (<c>cli</c>, <c>price-table</c>, <c>mixed</c>,
    /// <c>unpriced</c>); executions that recorded none are left out.
    /// </summary>
    public IReadOnlyDictionary<string, int> CostSources { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>
    /// GitHub #152 follow-up: the same calls by source and the table that priced them (a <c>Review:Providers</c> table's name, the
    /// CLI and version whose built-in table did); executions that recorded no source are left out.
    /// </summary>
    public IReadOnlyList<ReviewPricedCalls> CostTables { get; init; } = [];

    /// <summary>
    /// GitHub #162: the provider prompt cache's part in the run's calls (input tokens read from the cache, written to it, sent
    /// uncached), over the executions that recorded it; null when none did, so the footer is unchanged.
    /// </summary>
    public ReviewPromptCacheUsage? PromptCache { get; init; }

    /// <summary>
    /// GitHub #164: the reviewer calls stopped at a per-call cap, in execution order: the group and its cap with the call's totals
    /// (null when the output did not keep them). Empty when none was, so the footer is unchanged.
    /// </summary>
    public IReadOnlyList<(string Group, ReviewCallCap? Cap)> Capped { get; init; } = [];

    /// <summary>
    /// GitHub #194: the run's time split into the engine's work (with its model calls), the time it waited and on whom, from
    /// the stored executions. <see cref="RunDuration"/> stays the wall clock since the run started.
    /// </summary>
    public ReviewRunTiming Timing { get; init; } = ReviewRunTiming.None;

    /// <summary>
    /// GitHub #201: the reviewer calls that counted their agent turns and tool calls, with their reads from the context ledger; empty
    /// when none did, so the footer is unchanged.
    /// </summary>
    public ReviewReviewerActivity Activity { get; init; } = ReviewReviewerActivity.None;

    /// <summary>GitHub #201: the run's public page (<c>Review:PublicBaseUrl</c>), for the transcript links of the called-out calls; null without it.</summary>
    public string? RunUrl { get; init; }

    /// <summary>
    /// GitHub #162 follow-up: each reviewer call's first turn against the provider's prompt cache and its prefix hit, in execution order;
    /// empty when no call reported it, so the footer is unchanged.
    /// </summary>
    public IReadOnlyList<ReviewPrefixHit> PrefixHits { get; init; } = [];

    /// <summary>GitHub #172 follow-up: each iteration's context metrics from its collate; empty when none recorded them.</summary>
    public IReadOnlyList<ReviewContextMetrics> ContextMetrics { get; init; } = [];

    /// <summary>
    /// GitHub #201 follow-up: the executions with usage whose answer the model-call cache served (GitHub #118); they are not in
    /// <see cref="ReviewUsageRow.Calls"/>. When every one was, the footer says so (<see cref="CallsText"/>).
    /// </summary>
    public int CachedCalls { get; init; }

    public const string EstimatedBasis = "api-equivalent";
    private const string CacheHit = "hit";
    private const string UnknownModel = "unknown model";

    public static ReviewRunUsage From(ReviewRun run, ReviewIteration iteration, DateTime now, WorkflowDefinition? workflow = null)
    {
        var used = run.Nodes.Where(HasUsage).OrderBy(n => n.Sequence).ToList();
        var roundIterations = run.Iterations.Where(i => i.Round == run.Round).Select(i => i.Iteration).ToHashSet();
        roundIterations.Add(iteration.Iteration);
        return new(
            Row("run", used),
            used.Where(n => roundIterations.Contains(n.Iteration)).Sum(n => n.CostUsd),
            used.Where(n => n.Iteration == iteration.Iteration).Sum(n => n.CostUsd),
            Elapsed(run.StartedAt, now),
            Elapsed(iteration.StartedAt, now),
            used.GroupBy(n => n.NodeId, StringComparer.Ordinal).Select(g => Row(g.Key, g.ToList())).ToList(),
            used.GroupBy(n => n.Model ?? UnknownModel, StringComparer.Ordinal).Select(g => Row(g.Key, g.ToList()))
                .OrderByDescending(r => r.Total).ThenBy(r => r.Name, StringComparer.Ordinal).ToList())
        {
            Escalations = EscalationsOf(run),
            EscalationCostUsd = EscalationCostOf(run),
            Reviewers = ReviewersOf(run),
            CostSources = used.Where(n => n.CacheStatus != CacheHit && n.CostSource is not null)
                .GroupBy(n => n.CostSource!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            CostTables = PricedCalls(used.Where(n => n.CacheStatus != CacheHit)),
            PromptCache = PromptCacheOf(used),
            Capped = run.Nodes.Where(n => n.Outcome == ReviewNodeExecution.CappedOutcome).OrderBy(n => n.Sequence)
                .Select(n => (n.ItemKey ?? n.NodeId, ReviewService.CapOf(n))).ToList(),
            Timing = ReviewRunTiming.From(run, workflow, now),
            Activity = ReviewReviewerActivity.From(run),
            PrefixHits = PrefixHitsOf(run),
            ContextMetrics = ReviewContextMetrics.Of(run),
            CachedCalls = used.Count(n => n.CacheStatus == CacheHit),
        };
    }

    /// <summary>GitHub #162 follow-up: see <see cref="PrefixHits"/>; from the stored reviewer outputs only.</summary>
    private static IReadOnlyList<ReviewPrefixHit> PrefixHitsOf(ReviewRun run)
    {
        var hits = new List<ReviewPrefixHit>();
        foreach (var execution in run.Nodes.Where(n => n.ItemKey is not null && n.OutputJson is { } json
                         && json.Contains("\"prefixCache\"", StringComparison.Ordinal))
                     .OrderBy(n => n.Sequence))
        {
            ReviewPrefixCacheUse? use;
            try
            {
                use = System.Text.Json.JsonSerializer.Deserialize<StoredPrefixCache>(execution.OutputJson!, ReviewWalk.Json)?.PrefixCache;
            }
            catch (System.Text.Json.JsonException)
            {
                use = null;
            }

            if (use is not null)
                hits.Add(new ReviewPrefixHit(execution.ItemKey!, execution.Iteration, use));
        }

        return hits;
    }

    private sealed record StoredPrefixCache(ReviewPrefixCacheUse? PrefixCache);

    /// <summary>
    /// GitHub #162 follow-up: <c>security 0 of 14.5k tokens (first turn 0 read, 36.8k written); data-loss 14.5k of 14.5k tokens (first turn
    /// 19.0k read, 17.7k written)</c>: per reviewer call, the part of the shared prefix its first turn read from the provider's cache, and
    /// that turn's cache read and write. Null when no call reported it. Group names are literal text.
    /// </summary>
    internal string? PrefixHitText()
    {
        if (PrefixHits.Count == 0)
            return null;
        return string.Join("; ", PrefixHits.Select(hit =>
        {
            var name = ReviewSummaryRenderer.Literal(hit.Group);
            if (PrefixHits.Count(h => h.Group == hit.Group) > 1)
                name += $" (iteration {hit.Iteration.ToString(CultureInfo.InvariantCulture)})";
            var use = hit.Use;
            return $"{name} {Kilo(use.PrefixHitTokens)} of {Kilo(use.PrefixTokens)} tokens (first turn {Kilo(use.FirstTurnCacheRead)} read, "
                + $"{Kilo(use.FirstTurnCacheWrite)} written)";
        }));
    }

    /// <summary><c>950</c>, <c>14.5k</c>, <c>1.2M</c>.</summary>
    internal static string Kilo(long tokens) => tokens switch
    {
        < 1_000 => tokens.ToString(CultureInfo.InvariantCulture),
        < 1_000_000 => (tokens / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => (tokens / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M",
    };

    /// <summary>GitHub #164: <c>1 capped call: security MaxTurns 100 reached (101 turns, 2,100,000 input tokens, $1.20, 8.8 min)</c>.</summary>
    internal string? CappedText() =>
        Capped.Count == 0
            ? null
            : $"{Count(Capped.Count)} capped {(Capped.Count == 1 ? "call" : "calls")}: "
              + string.Join("; ", Capped.Select(c => $"{ReviewSummaryRenderer.Literal(c.Group)} {c.Cap?.Describe() ?? "capped"}"));

    /// <summary>GitHub #162: see <see cref="PromptCache"/>.</summary>
    private static ReviewPromptCacheUsage? PromptCacheOf(IReadOnlyList<ReviewNodeExecution> used)
    {
        var recorded = used.Where(n => n.PromptCacheReadTokens is not null || n.PromptCacheWriteTokens is not null || n.UncachedInputTokens is not null)
            .ToList();
        return recorded.Count == 0
            ? null
            : new(recorded.Sum(n => n.PromptCacheReadTokens ?? 0), recorded.Sum(n => n.PromptCacheWriteTokens ?? 0),
                recorded.Sum(n => n.UncachedInputTokens ?? 0));
    }

    /// <summary>GitHub #162: <c>120,000 read, 90,000 written, 3,000 uncached</c>.</summary>
    internal static string PromptCacheText(ReviewPromptCacheUsage cache) =>
        $"{Count(cache.Read)} read, {Count(cache.Write)} written, {Count(cache.Uncached)} uncached";

    /// <summary>
    /// GitHub #152 follow-up: the executions that recorded a cost source, by source and the table that priced them, with their
    /// count and cost (the ShowCost footer and eval reports).
    /// </summary>
    internal static IReadOnlyList<ReviewPricedCalls> PricedCalls(IEnumerable<ReviewNodeExecution> executions) =>
        executions.Where(n => n.CostSource is not null)
            .GroupBy(n => (Source: n.CostSource!, Table: n.CostTable))
            .Select(g => new ReviewPricedCalls(g.Key.Source, g.Key.Table, g.Count(), g.Sum(n => n.CostUsd)))
            .ToList();

    /// <summary>
    /// GitHub #152: <c>2 price table, 1 CLI, 1 unpriced</c>. GitHub #152 follow-up: with the table that priced each
    /// (<c>2 price table (gateway 2026-12), 1 CLI (claude-code 2.1.261), 1 unpriced</c>), whenever any call recorded its source, the
    /// CLI's own figure included (its built-in table differs by CLI version). Null when no call recorded one.
    /// </summary>
    internal string? CostSourceText()
    {
        var rows = CostTables.Count > 0
            ? CostTables
            : CostSources.Select(s => new ReviewPricedCalls(s.Key, null, s.Value, 0m)).ToList();
        return ReviewModelPricing.Describe(rows, calls => Count(calls), ReviewSummaryRenderer.Literal);
    }

    /// <summary>GitHub #143: the latest stored <see cref="ReviewerModel"/> per reviewer group, with the model its usage recorded.</summary>
    private static IReadOnlyList<ReviewReviewerUsage> ReviewersOf(ReviewRun run)
    {
        var rows = new List<ReviewReviewerUsage>();
        foreach (var group in run.Nodes.Where(n => n.ItemKey is not null && n.OutputJson is { Length: > 0 } json && json.Contains("\"model\"", StringComparison.Ordinal))
                     .GroupBy(n => n.ItemKey!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            foreach (var execution in group.OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence))
            {
                ReviewerModel? model;
                try
                {
                    model = System.Text.Json.JsonSerializer.Deserialize<StoredReviewerModel>(execution.OutputJson!, ReviewWalk.Json)?.Model;
                }
                catch (System.Text.Json.JsonException)
                {
                    model = null;
                }

                if (model is null || string.IsNullOrEmpty(model.Kind))
                    continue;
                rows.Add(new ReviewReviewerUsage(group.Key, execution.Model, model));
                break;
            }
        }

        return rows;
    }

    private sealed record StoredReviewerModel(ReviewerModel? Model);

    /// <summary>The escalated answers in the GitHub #104 traces stored on the run's executions, in execution order.</summary>
    private static IReadOnlyList<ReviewEscalation> EscalationsOf(ReviewRun run) =>
        run.Nodes.Where(n => n.OutputJson is { Length: > 0 }).OrderBy(n => n.Sequence)
            .SelectMany(n => (NodeDecisionFields.Read(n)?.Answers ?? []).Where(a => a.Escalated).Select(a => new ReviewEscalation(
                n.NodeId, a.Question, (a.Escalations ?? []).Select(e => e.FromProvider).ToList(), a.Provider, a.Model)))
            .ToList();

    /// <summary>GitHub #128: see <see cref="EscalationCostUsd"/>.</summary>
    private static decimal? EscalationCostOf(ReviewRun run)
    {
        var escalated = run.Nodes.Where(n => n.OutputJson is { Length: > 0 })
            .Where(n => NodeDecisionFields.Read(n)?.Answers?.Any(a => a.Escalated) == true).ToList();
        if (escalated.Count == 0)
            return null;

        var total = 0m;
        foreach (var execution in escalated)
        {
            var (calls, omitted) = NodeDecisionFields.ReadCalls(execution);
            if (calls.Count == 0 || omitted > 0)
                return null;
            total += EscalatedCallCost(calls);
        }
        return total;
    }

    /// <summary>
    /// GitHub #128: the cost of the calls one execution made after a chain run already had an answer, in the order made. A
    /// decision chain asks again only for the questions it escalated, so every call after the first answered ("ok") call of the
    /// same chain run is escalation spend. A chain run starts again when the chain changes, the entry index goes back, or the
    /// same entry is asked again after it answered (a retry follows only a failure).
    /// </summary>
    internal static decimal EscalatedCallCost(IReadOnlyList<DecisionCallTrace> calls)
    {
        var extra = 0m;
        var answered = false;
        DecisionCallTrace? previous = null;
        foreach (var call in calls)
        {
            if (previous is not null && (!string.Equals(call.Chain, previous.Chain, StringComparison.Ordinal) || call.Entry < previous.Entry
                    || (call.Entry == previous.Entry && previous.Outcome == "ok")))
                answered = false;
            if (answered)
                extra += call.CostUsd;
            else if (call.Outcome == "ok")
                answered = true;
            previous = call;
        }
        return extra;
    }

    /// <summary>The usage of the walk's run at the walk's clock, with the run's public page when one is configured.</summary>
    public static ReviewRunUsage From(ReviewWalk walk) => From(walk.Run, walk.Iteration, walk.Now(), walk.Workflow) with
    {
        RunUrl = walk.Services?.GetService<IOptions<ReviewSettings>>()?.Value.PublicBaseUrl is { } baseUrl
            ? ReviewRunUrl.Create(baseUrl, walk.Run.Id)
            : null,
    };

    /// <summary>True for the slots that show cost or usage; they render only when ShowCost is summary or footer.</summary>
    public static bool IsUsageSlot(string name) =>
        name.StartsWith("cost.", StringComparison.Ordinal) || name.StartsWith("tokens.", StringComparison.Ordinal)
        || name.StartsWith("reviewers.", StringComparison.Ordinal)
        || name is "calls" or "models" or "decisions.escalations";

    /// <summary>
    /// The footer (ShowCost footer) for the walk's run, or null when the effective policy does not ask for it: one line, then (GitHub
    /// #201) one list item per reviewer call to look at (<see cref="Callouts"/>), each on its own line joined by
    /// <paramref name="newline"/>. <paramref name="point"/> names where the figures stop: <c>publish</c> or <c>approval</c>.
    /// </summary>
    public static string? FooterFor(ReviewWalk walk, ReviewPolicySettings policy, string point, string newline = "\n")
    {
        var display = ReviewCostDisplay.For(policy);
        if (!display.ShowsFooter)
            return null;
        var usage = From(walk);
        var line = usage.Footer(display, point, walk.Run.Round, usage.RunUrl);
        var callouts = usage.Callouts(display);
        return callouts.Count == 0 ? line : line + newline + string.Join(newline, callouts.Select(c => "- " + c));
    }

    /// <summary>
    /// GitHub #201: one line per reviewer call to look at: capped (GitHub #164), or at or over <see cref="ReviewCostDisplay.TurnsWarnAt"/>
    /// turns, with its tool calls, its file reads and those of files not in the pack (when the context ledger knows them), and a
    /// link to its transcript. Empty when none is.
    /// </summary>
    public IReadOnlyList<string> Callouts(ReviewCostDisplay display) => Activity.Callouts(display.TurnsWarnAt, RunUrl);

    /// <summary>
    /// <c>Cost up to publish: $0.42 actual · $0.10 estimated · 14 model calls · models: a, b · 2 escalated decision answers,
    /// answered by c · round 2 · work 2m12s (models 1m04s) · waited 1h24m on author · 1h27m since start · [run](link)</c>
    /// (the time part is <see cref="TimeText"/>, GitHub #194). GitHub #201: once any reviewer call counted its turns, a
    /// <c>reviewers: 3 calls, 41 turns (max 27: correctness), 38 tool calls (Read 22, Grep 14, Glob 2)</c> part comes before the round
    /// (the GitHub #143 models follow it after <c>; </c>). The escalation part (GitHub #132) is left out when no answer escalated;
    /// it reads <c>2 escalated decision answers (+$0.01), answered by c</c> when the executions stored their calls (GitHub #128).
    /// </summary>
    public string Footer(ReviewCostDisplay display, string point, int round, string? runUrl)
    {
        var text = new StringBuilder()
            .Append("Cost up to ").Append(point).Append(": ")
            .Append(Money(Run.Actual, display)).Append(" actual · ")
            .Append(Money(Run.Estimated, display)).Append(" estimated · ")
            .Append(CallsText()).Append(" · models: ").Append(ModelList(Run.Models));
        // GitHub #152: where the figures came from and (follow-up) which table priced them, once any call recorded it.
        if (CostSourceText() is { } sources)
            text.Append(" · priced: ").Append(sources);
        // GitHub #162: the prompt cache's part in the input tokens, once any call recorded it, so a cache regression shows.
        if (PromptCache is { } promptCache)
            text.Append(" · prompt cache: ").Append(PromptCacheText(promptCache));
        // GitHub #162 follow-up: per reviewer call, how much of the shared prefix its first turn read from the cache, so a deployment sees
        // whether the reviewers after the first read it (and whether its gateway keeps them on one backend).
        if (PrefixHitText() is { } prefixHits)
            text.Append(" · prefix hit: ").Append(prefixHits);
        // GitHub #164: the reviewer calls a per-call cap stopped, with the cap and their totals.
        if (CappedText() is { } capped)
            text.Append(" · ").Append(capped);
        if (Escalations.Count > 0)
        {
            text.Append(" · ").Append(EscalationCount(Escalations.Count));
            // GitHub #128: the extra cost of the escalated calls, when every escalated execution stored its calls.
            if (EscalationCostUsd is { } extra)
                text.Append(" (+").Append(Money(extra, display)).Append(')');
            text.Append(", answered by ").Append(ModelList(EscalationModels()));
        }
        // GitHub #201: the reviewer calls' agent turns and tool calls (total, the largest call, by tool), once any call counted them.
        // GitHub #143: which model each reviewer group used and why, once any group's model was chosen or fell back.
        var activity = Activity.Text();
        var notable = Reviewers.Any(r => r.Model.IsNotable) ? string.Join(", ", Reviewers.Select(ReviewerText)) : null;
        if (activity is not null || notable is not null)
            text.Append(" · reviewers: ").Append(string.Join("; ", new[] { activity, notable }.OfType<string>()));
        text.Append(" · round ").Append(round.ToString(CultureInfo.InvariantCulture))
            .Append(" · ").Append(TimeText());
        if (runUrl is not null)
            text.Append(" · [run](<").Append(runUrl).Append(">)");
        return text.ToString();
    }

    /// <summary>
    /// The footer's call count: <c>14 model calls</c>. GitHub #201 follow-up: <c>served from the model cache (5 calls)</c> when every
    /// execution with usage was a model-cache hit, rather than <c>0 model calls</c>; a run with some calls made keeps the count.
    /// </summary>
    internal string CallsText() => Run.Calls == 0 && CachedCalls > 0
        ? $"served from the model cache ({(CachedCalls == 1 ? "1 call" : $"{Count(CachedCalls)} calls")})"
        : CallCount(Run.Calls);

    /// <summary>A template slot's value; null for a name that is not a usage, duration or escalation slot.</summary>
    public string? Slot(string name, ReviewCostDisplay display) => name switch
    {
        "cost.total" => Money(Run.Total, display),
        "cost.actual" => Money(Run.Actual, display),
        "cost.estimated" => Money(Run.Estimated, display),
        "cost.round" => Money(RoundCost, display),
        "cost.iteration" => Money(IterationCost, display),
        "cost.byStage" => Breakdown("Cost by stage, up to publish", "Stage", ByStage, display, byModel: false),
        "cost.byModel" => Breakdown("Cost by model, up to publish", "Model", ByModel, display, byModel: true),
        "tokens.input" => Count(Run.InputTokens),
        "tokens.output" => Count(Run.OutputTokens),
        "calls" => Count(Run.Calls),
        "models" => ModelList(Run.Models),
        // GitHub #194: duration.run is the alias of duration.sinceStart (the wall clock, waits included).
        "duration.run" or "duration.sinceStart" => Duration(RunDuration),
        "duration.iteration" => Duration(IterationDuration),
        "duration.work" => Duration(Timing.Work),
        "duration.models" => Duration(Timing.Models),
        "duration.waited" => Duration(Timing.WaitedTotal),
        "duration.waited.author" => Duration(Timing.WaitedOn(ReviewRunTiming.Author)),
        "duration.waited.human" => Duration(Timing.WaitedOn(ReviewRunTiming.Human)),
        "duration.waited.ci" => Duration(Timing.WaitedOn(ReviewRunTiming.Ci)),
        "duration.waited.base" => Duration(Timing.WaitedOn(ReviewRunTiming.Base)),
        "decisions.escalations" => EscalationSection(display),
        // GitHub #201: the reviewer calls' turns and tool calls, and the calls to look at.
        "reviewers.calls" => Count(Activity.Calls.Count),
        "reviewers.turns" => Count(Activity.Turns),
        "reviewers.toolCalls" => Count(Activity.ToolCalls),
        "reviewers.activity" => Activity.Text() ?? "none",
        "reviewers.callouts" => CalloutSection(display),
        // GitHub #162 follow-up: each reviewer call's prefix hit and first-turn cache read and write.
        "reviewers.prefixHits" => PrefixHitText() ?? "none",
        // GitHub #172 follow-up: the latest iteration's context metrics (plan, packs, prompt cache, reads).
        "reviewers.context" => ContextMetrics.LastOrDefault()?.Text() ?? "none",
        _ => null,
    };

    /// <summary>GitHub #201: the <c>reviewers.callouts</c> section: one entry per reviewer call to look at, or <b>None</b>.</summary>
    private string CalloutSection(ReviewCostDisplay display)
    {
        const string title = "**Reviewer calls to look at, up to publish**";
        var callouts = Callouts(display);
        return callouts.Count == 0 ? title + " · None" : title + string.Concat(callouts.Select(c => "\n- " + c));
    }

    /// <summary>
    /// GitHub #194: the footer's labelled time, work first: <c>work 2m12s (models 1m04s) · waited 1h24m on author · 1h27m since
    /// start</c>. The models part shows once model calls took a second or more; the waited part only when the run waited a second
    /// or more, with each party's share in brackets when it waited on more than one (<c>waited 1h29m (1h24m on author, 5m00s on a
    /// person)</c>).
    /// </summary>
    internal string TimeText()
    {
        var text = new StringBuilder("work ").Append(Duration(Timing.Work));
        if (Timing.Models >= OneSecond)
            text.Append(" (models ").Append(Duration(Timing.Models)).Append(')');
        if (Timing.WaitedTotal >= OneSecond)
        {
            var parties = ReviewRunTiming.Parties.Where(p => Timing.WaitedOn(p) >= OneSecond).ToList();
            text.Append(" · waited ").Append(Duration(Timing.WaitedTotal));
            if (parties.Count == 1)
                text.Append(" on ").Append(PartyLabel(parties[0]));
            else if (parties.Count > 1)
                text.Append(" (").Append(string.Join(", ", parties.Select(p => $"{Duration(Timing.WaitedOn(p))} on {PartyLabel(p)}"))).Append(')');
        }
        return text.Append(" · ").Append(Duration(RunDuration)).Append(" since start").ToString();
    }

    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    private static string PartyLabel(string party) => party switch
    {
        ReviewRunTiming.Author => "author",
        ReviewRunTiming.Human => "a person",
        ReviewRunTiming.Ci => "CI",
        ReviewRunTiming.Base => "the base",
        _ => party,
    };

    /// <summary>2 decimal places, or 4 under 0.01 so a cheap call never shows as zero; the symbol is escaped literal text.</summary>
    public static string Money(decimal amount, ReviewCostDisplay display)
    {
        var magnitude = Math.Abs(amount);
        var format = magnitude != 0 && magnitude < 0.01m ? "0.0000" : "0.00";
        return ReviewSummaryRenderer.Literal(display.CurrencySymbol) + amount.ToString(format, CultureInfo.InvariantCulture);
    }

    /// <summary><c>45s</c>, <c>3m12s</c> or <c>1h02m</c>.</summary>
    public static string Duration(TimeSpan elapsed)
    {
        var seconds = (long)Math.Max(0, Math.Floor(elapsed.TotalSeconds));
        return seconds switch
        {
            < 60 => FormattableString.Invariant($"{seconds}s"),
            < 3600 => FormattableString.Invariant($"{seconds / 60}m{seconds % 60:00}s"),
            _ => FormattableString.Invariant($"{seconds / 3600}h{seconds / 60 % 60:00}m"),
        };
    }

    private static string Breakdown(string heading, string column, IReadOnlyList<ReviewUsageRow> rows, ReviewCostDisplay display, bool byModel)
    {
        var title = $"**{heading}**";
        if (rows.Count == 0)
            return title + " · None";
        if (display.Layout == ReviewCostDisplay.Table)
        {
            var table = new StringBuilder(title).Append("\n\n");
            table.Append(byModel
                ? $"| {column} | Actual | Estimated | Input tokens | Output tokens | Calls |\n|---|---:|---:|---:|---:|---:|"
                : $"| {column} | Actual | Estimated | Calls | Models |\n|---|---:|---:|---:|---|");
            foreach (var row in rows)
            {
                table.Append("\n| ").Append(ReviewSummaryRenderer.Literal(row.Name))
                    .Append(" | ").Append(Money(row.Actual, display))
                    .Append(" | ").Append(Money(row.Estimated, display)).Append(" | ");
                table.Append(byModel
                    ? $"{Count(row.InputTokens)} | {Count(row.OutputTokens)} | {Count(row.Calls)} |"
                    : $"{Count(row.Calls)} | {ModelList(row.Models)} |");
            }
            return table.ToString();
        }

        var list = new StringBuilder(title);
        foreach (var row in rows)
        {
            list.Append("\n- ").Append(ReviewSummaryRenderer.Literal(row.Name)).Append(": ")
                .Append(Money(row.Actual, display)).Append(" actual, ")
                .Append(Money(row.Estimated, display)).Append(" estimated · ")
                .Append(CallCount(row.Calls)).Append(" · ");
            list.Append(byModel
                ? $"{Count(row.InputTokens)} input and {Count(row.OutputTokens)} output tokens"
                : ModelList(row.Models));
        }
        return list.ToString();
    }

    /// <summary>GitHub #132: one entry per escalated answer, with the providers it left and the model that answered.</summary>
    private string EscalationSection(ReviewCostDisplay display)
    {
        const string title = "**Escalated decision answers, up to publish**";
        if (Escalations.Count == 0)
            return title + " · None";
        if (display.Layout == ReviewCostDisplay.Table)
        {
            var table = new StringBuilder(title).Append("\n\n| Stage | Question | Escalated from | Answered by |\n|---|---|---|---|");
            foreach (var escalation in Escalations)
            {
                table.Append("\n| ").Append(ReviewSummaryRenderer.Literal(escalation.NodeId))
                    .Append(" | ").Append(ReviewSummaryRenderer.Literal(escalation.Question))
                    .Append(" | ").Append(ProviderPath(escalation))
                    .Append(" | ").Append(ReviewSummaryRenderer.Literal(escalation.AnsweredBy)).Append(" |");
            }
            return table.ToString();
        }

        var list = new StringBuilder(title);
        foreach (var escalation in Escalations)
        {
            list.Append("\n- ").Append(ReviewSummaryRenderer.Literal(escalation.NodeId)).Append(" · ")
                .Append(ReviewSummaryRenderer.Literal(escalation.Question)).Append(": from ").Append(ProviderPath(escalation))
                .Append(", answered by ").Append(ReviewSummaryRenderer.Literal(escalation.AnsweredBy));
        }
        return list.ToString();
    }

    /// <summary>
    /// GitHub #143: <c>style@cheap claude-haiku (tier cheap from check)</c>, with <c>, fell back cheap -> standard</c> when a more
    /// capable tier's row stood in; each dynamic part is literal text.
    /// </summary>
    internal static string ReviewerText(ReviewReviewerUsage reviewer)
    {
        var model = reviewer.Model;
        var text = new StringBuilder()
            .Append(ReviewSummaryRenderer.Literal(reviewer.Group)).Append(' ')
            .Append(ReviewSummaryRenderer.Literal(reviewer.UsedModel ?? model.Model ?? UnknownModel))
            .Append(" (").Append(ReviewSummaryRenderer.Literal(model.Kind)).Append(' ').Append(ReviewSummaryRenderer.Literal(model.Name))
            .Append(" from ").Append(ReviewSummaryRenderer.Literal(model.Source));
        if (model.Fallback is not null)
            text.Append(", fell back ").Append(ReviewSummaryRenderer.Literal(model.Fallback));
        // GitHub #153: the categories a route moved into the group, and a chain that fell back to a reviewer tier.
        if (model.RoutedFrom is { Count: > 0 } moved)
            text.Append(", routed from ").Append(ReviewSummaryRenderer.Literal(string.Join('+', moved)));
        if (model.ChainFallback is not null)
            text.Append(", chain fell back to ").Append(ReviewSummaryRenderer.Literal(model.ChainFallback));
        return text.Append(')').ToString();
    }

    private IReadOnlyList<string> EscalationModels() =>
        Escalations.Select(e => e.AnsweredBy).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>The providers handed off from, in order; "an earlier entry" when the trace kept none (an earlier entry was skipped).</summary>
    private static string ProviderPath(ReviewEscalation escalation) => escalation.From.Count == 0
        ? "an earlier entry"
        : string.Join(" → ", escalation.From.Select(ReviewSummaryRenderer.Literal));

    private static string EscalationCount(int count) =>
        count == 1 ? "1 escalated decision answer" : $"{Count(count)} escalated decision answers";

    private static ReviewUsageRow Row(string name, IReadOnlyList<ReviewNodeExecution> executions)
    {
        var estimated = executions.Where(n => n.CostBasis == EstimatedBasis).Sum(n => n.CostUsd);
        return new(name, executions.Sum(n => n.CostUsd) - estimated, estimated,
            executions.Sum(n => n.InputTokens), executions.Sum(n => n.OutputTokens),
            executions.Count(n => n.CacheStatus != CacheHit),
            executions.Select(n => n.Model).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());
    }

    private static bool HasUsage(ReviewNodeExecution execution) =>
        execution.Model is not null || execution.InputTokens != 0 || execution.OutputTokens != 0 || execution.CostUsd != 0;

    private static TimeSpan Elapsed(DateTime start, DateTime now) =>
        start == default || now < start ? TimeSpan.Zero : now - start;

    private static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string CallCount(int calls) => calls == 1 ? "1 model call" : $"{Count(calls)} model calls";

    private static string ModelList(IReadOnlyList<string> models) =>
        models.Count == 0 ? "none" : string.Join(", ", models.Select(ReviewSummaryRenderer.Literal));
}
