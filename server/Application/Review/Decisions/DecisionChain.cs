using System.Diagnostics;
using System.Diagnostics.Metrics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Decisions;

/// <summary>One provider call in a chain, as the <c>llm_call</c> record will hold it (design 7.4).</summary>
public sealed record DecisionCall(
    string Chain,
    int Entry,
    string Provider,
    string Transport,
    string? ResolvedModel,
    string Outcome,
    IReadOnlyList<string> Questions,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    string CostBasis,
    TimeSpan Latency)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? PublicDiagnostic { get; init; }

    /// <summary>GitHub #128: when the call began (UTC); null where the runner had no clock.</summary>
    public DateTime? StartedAt { get; init; }

    /// <summary>
    /// GitHub #151: why the chain did not use this call's answer when the caller's response check rejected it (engine-written,
    /// never response text); null for an admitted answer and for every other outcome.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>GitHub #169: the provider's HTTP status for a failed call; null for a call that got no HTTP error.</summary>
    public int? HttpStatus { get; init; }

    /// <summary>
    /// GitHub #169: the failed call's enumerated reason (<see cref="DecisionErrorReason"/>: <c>max_tokens_exceeded</c>,
    /// <c>invalid_api_key</c>, ... or <c>unknown</c>), read from known tokens of the error body only; null without an HTTP error.
    /// </summary>
    public string? ErrorReason { get; init; }

    /// <summary>GitHub #169: the execution's artifact attempt that kept this call's input and output; null when none was kept.</summary>
    public int? ArtifactAttempt { get; init; }

    /// <summary>GitHub #169: the artifact parts that attempt kept (<c>input</c>, <c>output</c>, transcripts).</summary>
    public IReadOnlyList<string>? ArtifactParts { get; init; }

    /// <summary>
    /// GitHub #171: the id Antiphon gave the call: sent to the proxy (<c>x-litellm-call-id</c>) and naming its record parts
    /// (<c>call-{id}</c>, <c>-request</c>, <c>-response</c>) on <see cref="ArtifactAttempt"/>; null for a call never sent.
    /// </summary>
    public Guid? CallId { get; init; }

    /// <summary>GitHub #171: the provider's or proxy's own id for the call; null when it named none.</summary>
    public string? ProviderCallId { get; init; }

    /// <summary>GitHub #171: the cached shares of <see cref="InputTokens"/> and the thinking share of the output; null when none.</summary>
    public long? CacheReadTokens { get; init; }

    /// <inheritdoc cref="CacheReadTokens"/>
    public long? CacheWriteTokens { get; init; }

    /// <inheritdoc cref="CacheReadTokens"/>
    public long? ThinkingTokens { get; init; }

    /// <summary>
    /// GitHub #152 follow-up: where <see cref="CostUsd"/> came from (<c>cli</c>, <c>price-table</c>, <c>mixed</c>, <c>unpriced</c>)
    /// and which table priced it; null when the provider did not say (HTTP dialects, failed calls).
    /// </summary>
    public string? CostSource { get; init; }

    /// <inheritdoc cref="CostSource"/>
    public string? CostTable { get; init; }

    /// <summary>GitHub #169/#171: the call with its artifact link, call ids and (for an answered call) its token split.</summary>
    internal DecisionCall Linked(ReviewModelCallLink link, DecisionUsage? usage = null) => this with
    {
        ArtifactAttempt = link.Attempt,
        ArtifactParts = DecisionChain.Parts(link),
        CallId = link.CallId,
        ProviderCallId = link.ProviderCallId,
        CacheReadTokens = usage is { CacheReadTokens: > 0 } ? usage.CacheReadTokens : null,
        CacheWriteTokens = usage is { CacheWriteTokens: > 0 } ? usage.CacheWriteTokens : null,
        ThinkingTokens = usage is { ThinkingTokens: > 0 } ? usage.ThinkingTokens : null,
    };
}

/// <summary>
/// One hand-off of a question to the next chain entry. A decision chain escalates below <paramref name="Threshold"/>; GitHub #151:
/// a completion step that falls back (verify) has no threshold and says why in <see cref="Reason"/>.
/// </summary>
public sealed record DecisionEscalation(string FromProvider, string ToProvider, double? Confidence, double? Threshold)
{
    /// <summary>GitHub #151: why the earlier entry's answer was not used; null for a confidence escalation.</summary>
    public string? Reason { get; init; }
}

public sealed record DecisionAnswerTrace(
    string Question, string? Value, double? Confidence, IReadOnlyDictionary<string, double>? Probabilities,
    bool Refused, string? Provider, string? Model, double? Threshold, bool Escalated,
    IReadOnlyList<DecisionEscalation> Escalations)
{
    /// <summary>GitHub #156: every sample of a multi-sample question and how they were aggregated; null for a single answer.</summary>
    public DecisionSampling? Sampling { get; init; }

    /// <summary>
    /// GitHub #156 follow-up: how far the answer is from the cut-off of the human-approval rule it drives, and whether that is
    /// within the question's <c>CutoffMargin</c> (uncertain) and where it went; null for a question that drives no gate or an
    /// answer with no probabilities to measure.
    /// </summary>
    public DecisionGateMargin? Margin { get; init; }
}

/// <summary>
/// GitHub #156 follow-up: an answer's distance from its gate's cut-off. <paramref name="Gate"/> names the rule
/// (<c>HumanRequiredExternalContractAtLeast 4</c>, <c>HumanRequiredCategories persistent-data</c>); <paramref name="Probability"/>
/// is the answer's probability on the gate's side (p(yes), or the mass of the gated levels or choices) and
/// <paramref name="Cutoff"/> the probability at which the gate fires; <paramref name="Distance"/> is their difference (at or above
/// 0 is the gate's side). <paramref name="Margin"/> is the configured <c>CutoffMargin</c> (null when none) and
/// <paramref name="Uncertain"/> whether the distance is within it.
/// </summary>
public sealed record DecisionGateMargin(string Gate, double Probability, double Cutoff, double Distance, double? Margin, bool Uncertain)
{
    /// <summary>Where an uncertain answer went (<c>human</c>, <c>next-entry</c>, <c>chain:&lt;name&gt;</c>); null when it was not uncertain.</summary>
    public string? Route { get; init; }

    /// <summary>What the route did, for the summary and the run page (<c>a person decides</c>, <c>answered by chain x</c>).</summary>
    public string? Outcome { get; init; }

    /// <summary><c>p 0.6 vs cut-off 0.625 (HumanRequiredExternalContractAtLeast 4)</c>.</summary>
    public string Describe() =>
        $"p {Number(Probability)} vs cut-off {Number(Cutoff)} ({Gate})";

    internal static string Number(double value) => value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// GitHub #156: one sample of a multi-sample question: its index (0 is the chain's own answer), the answer, the 1-5 score it
/// reads as (null for a choice or a refusal), and who answered.
/// </summary>
public sealed record DecisionSampleTrace(int Sample, string? Value, int? Score, double? Confidence, IReadOnlyDictionary<string, double>? Probabilities,
    bool Refused, string? Provider, string? Model);

/// <summary>
/// GitHub #156: how a multi-sample question was decided: the aggregate (<c>max</c> or <c>majority</c>), the samples, the value
/// the aggregate picked, whether the samples disagreed (a flip), their spread, the configured variance threshold, and whether
/// the spread passed it (the answer then went to the chain's next entry).
/// </summary>
public sealed record DecisionSampling(string Aggregate, IReadOnlyList<DecisionSampleTrace> Samples, string? AggregateValue, bool Flipped,
    double Spread, double? VarianceThreshold, bool HighVariance)
{
    /// <summary>GitHub #156 follow-up: whether the samples came from the first answering entry alone, without its confidence escalation.</summary>
    public bool? FirstEntry { get; init; }

    /// <summary>GitHub #156 follow-up: where a high-variance answer went (<c>next-entry</c>, <c>human</c>, <c>chain:&lt;name&gt;</c>); null otherwise.</summary>
    public string? Route { get; init; }

    /// <summary>
    /// GitHub #156 follow-up: what that route did (<c>escalated to strong</c>, <c>a person decides</c>, or why the aggregate
    /// stands, for example because the answer already came from the chain's last entry); null when the variance did not pass.
    /// </summary>
    public string? RouteOutcome { get; init; }

    /// <summary><c>3, 4, 4 → 4 (max)</c>: each answered sample, then the aggregate.</summary>
    public string Describe() =>
        string.Join(", ", Samples.Select(s => s.Refused ? "refused" : s.Score?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? s.Value ?? "none"))
        + $" → {AggregateValue ?? "none"} ({Aggregate})";
}

/// <summary>
/// GitHub #128: one chain call as a Decision or Completion execution stores it in <c>decisionCalls</c>: the same metadata a
/// Prompt node keeps per call (GH-63) plus the chain, the entry index, the questions asked and when the call began. Text is
/// truncated and the question list capped (<see cref="NodeDecisionFields"/>); <paramref name="QuestionCount"/> is the full
/// count. No prompt, input, response or provider diagnostic is stored.
/// </summary>
public sealed record DecisionCallTrace(
    string Chain, int Entry, string Provider, string Transport, string? Model, string Outcome,
    IReadOnlyList<string> Questions, int QuestionCount, long InputTokens, long OutputTokens, decimal CostUsd, string CostBasis,
    long LatencyMs, DateTime? StartedAt)
{
    /// <summary>GitHub #151: <see cref="DecisionCall.Reason"/>, truncated; null when the answer was used or in older rows.</summary>
    public string? Reason { get; init; }

    /// <summary>GitHub #169: <see cref="DecisionCall.HttpStatus"/>; null for older rows.</summary>
    public int? HttpStatus { get; init; }

    /// <summary>GitHub #169: <see cref="DecisionCall.ErrorReason"/>; null for older rows.</summary>
    public string? ErrorReason { get; init; }

    /// <summary>GitHub #169: <see cref="DecisionCall.ArtifactAttempt"/>; null for older rows.</summary>
    public int? ArtifactAttempt { get; init; }

    /// <summary>GitHub #169: <see cref="DecisionCall.ArtifactParts"/>; null for older rows.</summary>
    public IReadOnlyList<string>? ArtifactParts { get; init; }

    /// <summary>GitHub #171: <see cref="DecisionCall.CallId"/>; null for older rows.</summary>
    public Guid? CallId { get; init; }

    /// <summary>GitHub #171: <see cref="DecisionCall.ProviderCallId"/>; null for older rows.</summary>
    public string? ProviderCallId { get; init; }

    /// <summary>GitHub #171: <see cref="DecisionCall.CacheReadTokens"/>; null for older rows.</summary>
    public long? CacheReadTokens { get; init; }

    /// <summary>GitHub #171: <see cref="DecisionCall.CacheWriteTokens"/>; null for older rows.</summary>
    public long? CacheWriteTokens { get; init; }

    /// <summary>GitHub #171: <see cref="DecisionCall.ThinkingTokens"/>; null for older rows.</summary>
    public long? ThinkingTokens { get; init; }
}

/// <summary>The merged answers of a chain, one per question, and every call it made.</summary>
public sealed record DecisionChainResult(IReadOnlyDictionary<string, DecisionAnswer> Answers, IReadOnlyList<DecisionCall> Calls)
{
    public decimal CostUsd => Calls.Sum(c => c.CostUsd);
    public IReadOnlyList<DecisionAnswerTrace> AnswerTraces { get; init; } = [];
}

/// <summary>
/// A chain stopped: a provider rejected the request (including a CLI launch or sign-in failure), or every entry
/// was skipped. The node fails and an attention item opens (design 7.4).
/// </summary>
public sealed class DecisionChainException(string message, IReadOnlyList<DecisionCall> calls, DecisionFailureKind? kind = null)
    : Exception(message)
{
    public IReadOnlyList<DecisionCall> Calls { get; } = calls;
    public DecisionFailureKind? Kind { get; } = kind;

    internal static string SummarizeCalls(IReadOnlyList<DecisionCall> calls) => string.Join(", ", calls.Select(c =>
        c.PublicDiagnostic is { } detail ? $"{c.Provider}={c.Outcome} ({detail})" : $"{c.Provider}={c.Outcome}"));
}

/// <summary>
/// Runs a named decision chain (design 7.4). Each entry is tried in order. An entry is skipped when
/// its provider is not configured, rate-limited after one backoff, timed out, unavailable or returned
/// the wrong shape. A rejected request fails the whole chain with no fallback. Answers below the
/// provider's confidence threshold, and refused answers, escalate that question only.
/// </summary>
public sealed class DecisionChain(
    IEnumerable<IDecisionModel> models,
    IOptions<ReviewDecisionSettings> settings,
    TimeProvider time,
    ILogger<DecisionChain> logger,
    Cache.ReviewModelCache? cache = null)
{
    public const string MeterName = "Antiphon.Review.Decisions";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> EvaluatedAnswers = Meter.CreateCounter<long>(
        "review.decision.answers.evaluated", description: "Question answers evaluated by the chain, including refusals.");
    private static readonly Counter<long> EscalatedAnswers = Meter.CreateCounter<long>(
        "review.decision.answers.escalated", description: "Question answers handed off to the next responding provider.");

    // GitHub #118: with a model-call cache registered, each model is served through it (a pass-through when it is off).
    private readonly IReadOnlyList<IDecisionModel> _models = cache is null ? models.ToList() : models.Select(m => cache.Wrap(m)).ToList();

    public Task<DecisionChainResult> DecideAsync(string chain, DecisionRequest request, CancellationToken ct) =>
        DecideAsync(chain, request, fromEntry: 0, ct);

    /// <summary>
    /// GitHub #156: the chain from entry <paramref name="fromEntry"/> on, with the same confidence gating, for a question whose
    /// earlier answer is low confidence for another reason (its samples disagree). Past the last entry nothing is asked and the
    /// result is empty.
    /// </summary>
    public Task<DecisionChainResult> DecideAsync(string chain, DecisionRequest request, int fromEntry, CancellationToken ct)
    {
        var options = settings.Value;
        if (!options.Chains.TryGetValue(chain, out var entries) || entries.Count == 0)
            throw new DecisionChainException($"Decision chain '{chain}' is not configured.", [], DecisionFailureKind.NotConfigured);
        return RunAsync(chain, entries, Math.Max(0, fromEntry), request, ct);
    }

    /// <summary>
    /// GitHub #156 follow-up: the whole chain, except that the questions in <paramref name="firstAnswerStands"/> keep the first
    /// answer an entry gives them, whatever its confidence (no confidence escalation; a refusal still goes on). Used for a
    /// question sampled on the first entry alone, whose disagreement or nearness to the gate's cut-off decides instead.
    /// </summary>
    public Task<DecisionChainResult> DecideAsync(string chain, DecisionRequest request, IReadOnlyCollection<string> firstAnswerStands, CancellationToken ct)
    {
        var options = settings.Value;
        if (!options.Chains.TryGetValue(chain, out var entries) || entries.Count == 0)
            throw new DecisionChainException($"Decision chain '{chain}' is not configured.", [], DecisionFailureKind.NotConfigured);
        return RunAsync(chain, entries, 0, request, ct, firstAnswerStands);
    }

    /// <summary>GitHub #156 follow-up: how many entries <paramref name="chain"/> has (0 when it is not configured).</summary>
    public int EntryCount(string chain) => settings.Value.Chains.GetValueOrDefault(chain)?.Count ?? 0;

    /// <summary>GitHub #156 follow-up: the provider of <paramref name="chain"/>'s first entry, or null.</summary>
    public string? FirstProvider(string chain) => settings.Value.Chains.GetValueOrDefault(chain)?.FirstOrDefault()?.Provider;

    /// <summary>
    /// GitHub #156: one sample of <paramref name="request"/> on one provider, recorded under <paramref name="chain"/>: the chain's
    /// entry for that provider when it has one, else a direct entry with the transport its dialect implies.
    /// </summary>
    public Task<DecisionChainResult> DecideOnAsync(string chain, string providerId, DecisionRequest request, CancellationToken ct)
    {
        var options = settings.Value;
        var entry = options.Chains.GetValueOrDefault(chain)?.FirstOrDefault(e => string.Equals(e.Provider, providerId, StringComparison.OrdinalIgnoreCase))
            ?? new ReviewDecisionChainEntry { Provider = providerId, Transport = TransportOf(options.Providers.GetValueOrDefault(providerId)?.Dialect) };
        return RunAsync(chain, [entry], 0, request, ct);
    }

    /// <summary>
    /// GitHub #168: the smallest <see cref="ReviewDecisionProvider.MaxInputTokens"/> among <paramref name="chain"/>'s configured
    /// entries, so a request sized to it fits whichever entry answers; null when no entry sets one.
    /// </summary>
    public int? MaxInputTokens(string chain)
    {
        var options = settings.Value;
        var limits = (options.Chains.GetValueOrDefault(chain) ?? [])
            .Select(entry => options.Providers.GetValueOrDefault(entry.Provider)?.MaxInputTokens)
            .Where(limit => limit is > 0)
            .ToList();
        return limits.Count == 0 ? null : limits.Min();
    }

    /// <summary>GitHub #156: the index of <paramref name="providerId"/>'s first entry in <paramref name="chain"/>, or -1.</summary>
    public int EntryOf(string chain, string? providerId) =>
        providerId is null ? -1
            : settings.Value.Chains.GetValueOrDefault(chain)?.FindIndex(e => string.Equals(e.Provider, providerId, StringComparison.OrdinalIgnoreCase)) ?? -1;

    private static string TransportOf(string? dialect) => dialect?.Trim().ToLowerInvariant() switch
    {
        ReviewDecisionSettings.ClaudeCliDialect => ReviewDecisionChainEntry.OneShotTransport,
        ReviewDecisionSettings.SeatDialect => "Seat",
        _ => "Http",
    };

    private async Task<DecisionChainResult> RunAsync(string chain, IReadOnlyList<ReviewDecisionChainEntry> entries, int fromEntry,
        DecisionRequest request, CancellationToken ct, IReadOnlyCollection<string>? firstAnswerStands = null)
    {
        var options = settings.Value;
        if (fromEntry >= entries.Count)
            return new DecisionChainResult(new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal), []);

        var calls = new List<DecisionCall>();
        var accepted = new Dictionary<string, (DecisionAnswer Answer, double? Threshold, int Entry)>(StringComparer.Ordinal);
        var fallback = new Dictionary<string, (DecisionAnswer Answer, double? Threshold, int Entry)>(StringComparer.Ordinal);
        var pending = new Dictionary<string, (string Provider, double? Confidence, double Threshold)>(StringComparer.Ordinal);
        var escalations = new Dictionary<string, List<DecisionEscalation>>(StringComparer.Ordinal);
        var remaining = request.Questions.ToList();

        for (var index = fromEntry; index < entries.Count && remaining.Count > 0; index++)
        {
            var entry = entries[index];
            var asked = remaining.Select(q => q.Name).ToList();
            if (!options.Providers.TryGetValue(entry.Provider, out var provider))
            {
                calls.Add(Skipped(chain, index, entry, asked, "not-configured"));
                continue;
            }

            var model = _models.FirstOrDefault(m => m.Serves(provider.Dialect));
            if (model is null)
            {
                calls.Add(Skipped(chain, index, entry, asked, "not-configured"));
                continue;
            }

            var result = await TryEntryAsync(chain, index, entry, provider, model, request with { Questions = remaining }, asked, calls, ct);
            if (result is null)
                continue;

            foreach (var question in remaining)
            {
                if (!pending.Remove(question.Name, out var source))
                    continue;

                if (!escalations.TryGetValue(question.Name, out var history))
                    escalations[question.Name] = history = [];
                history.Add(new DecisionEscalation(source.Provider, entry.Provider, source.Confidence, source.Threshold));
                EscalatedAnswers.Add(1, AnswerTags(chain, question.Name, source.Provider));
                logger.LogInformation(
                    "Decision chain {Chain} escalated {Question} from {FromProvider} to {ToProvider} at confidence {Confidence} and threshold {Threshold}",
                    chain, question.Name, source.Provider, entry.Provider, source.Confidence, source.Threshold);
            }

            var escalate = new List<DecisionQuestion>();
            foreach (var question in remaining)
            {
                EvaluatedAnswers.Add(1, AnswerTags(chain, question.Name, entry.Provider));
                if (!result.Answers.TryGetValue(question.Name, out var answer))
                    answer = new DecisionAnswer(question.Name, question.Kind, null, null, null, Refused: true);
                answer = answer with { ServedBy = result.ServedBy };
                var threshold = provider.QuestionConfidenceThresholds.GetValueOrDefault(question.Name, provider.ConfidenceThreshold);
                var trace = (answer, threshold, index);
                var confident = !answer.Refused
                    && ((answer.Confidence ?? 0) >= threshold || firstAnswerStands?.Contains(question.Name) == true);
                if (confident)
                {
                    accepted[question.Name] = trace;
                    continue;
                }

                // Keep the most confident non-refused answer as the fallback for the end of the chain.
                if (!fallback.TryGetValue(question.Name, out var kept) || kept.Answer.Refused
                    || (!answer.Refused && (answer.Confidence ?? 0) > (kept.Answer.Confidence ?? 0)))
                    fallback[question.Name] = trace;
                pending[question.Name] = (entry.Provider, answer.Confidence, threshold);
                escalate.Add(question);
            }

            remaining = escalate;
        }

        if (accepted.Count == 0 && fallback.Count == 0)
        {
            throw new DecisionChainException(
                $"Decision chain '{chain}' has no usable entry: {DecisionChainException.SummarizeCalls(calls)}.",
                calls);
        }

        // Questions still escalated at the end of the chain keep their best answer (or the refusal).
        foreach (var question in remaining)
        {
            accepted[question.Name] = fallback.TryGetValue(question.Name, out var best)
                ? best
                : (new DecisionAnswer(question.Name, question.Kind, null, null, null, Refused: true), null, 0);
        }

        var traces = request.Questions.Select(question =>
        {
            var (answer, threshold, entry) = accepted[question.Name];
            escalations.TryGetValue(question.Name, out var history);
            return new DecisionAnswerTrace(question.Name, answer.Value, answer.Confidence, answer.Probabilities,
                answer.Refused, answer.ServedBy?.Provider, answer.ServedBy?.ResolvedModel, threshold,
                entry > 0 || history is { Count: > 0 }, history ?? []);
        }).ToList();
        return new DecisionChainResult(accepted.ToDictionary(pair => pair.Key, pair => pair.Value.Answer, StringComparer.Ordinal), calls)
        {
            AnswerTraces = traces,
        };
    }

    private static TagList AnswerTags(string chain, string question, string provider) =>
        new() { { "chain", chain }, { "question", question }, { "provider", provider } };

    private async Task<DecisionResult?> TryEntryAsync(
        string chain,
        int index,
        ReviewDecisionChainEntry entry,
        ReviewDecisionProvider provider,
        IDecisionModel model,
        DecisionRequest request,
        IReadOnlyList<string> asked,
        List<DecisionCall> calls,
        CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, provider.TimeoutSeconds));
        var decisionOptions = new DecisionOptions(entry.Provider, provider.Model, timeout) { CallerCancellationToken = ct };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var started = Stopwatch.GetTimestamp();
            var startedAt = time.GetUtcNow().UtcDateTime;
            var link = new ReviewModelCallLink { Chain = chain, Entry = index };
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(timeout);
                DecisionResult result;
                try
                {
                    result = await ReviewModelCallArtifacts.RunAsync("decision", entry.Provider, entry.Transport, provider.Model,
                        () => model.DecideAsync(request, decisionOptions, budget.Token), ct, link: link);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    var message = $"No answer within {timeout.TotalSeconds:0}s.";
                    throw new DecisionProviderException(DecisionFailureKind.Timeout, message)
                    {
                        PublicDiagnostic = message,
                    };
                }

                calls.Add(new DecisionCall(chain, index, entry.Provider, entry.Transport, result.ServedBy.ResolvedModel, "ok", asked,
                    result.Usage.InputTokens, result.Usage.OutputTokens, result.CostUsd, result.CostBasis, Stopwatch.GetElapsedTime(started))
                {
                    StartedAt = startedAt,
                    CostSource = result.CostSource,
                    CostTable = result.CostTable,
                }.Linked(link, result.Usage));
                return result;
            }
            catch (DecisionProviderException ex)
            {
                var outcome = Outcome(ex.Kind);
                var reason = DecisionErrorReason.Of(ex.StatusCode, ex.ErrorReason);
                calls.Add(new DecisionCall(chain, index, entry.Provider, entry.Transport, null, outcome, asked, 0, 0, ex.CostUsd, "actual",
                    Stopwatch.GetElapsedTime(started))
                {
                    PublicDiagnostic = ex.PublicDiagnostic,
                    StartedAt = startedAt,
                    HttpStatus = ex.StatusCode,
                    ErrorReason = reason,
                }.Linked(link));
                if (DecisionTooLarge.FailsLoudly(ex.Kind))
                {
                    logger.LogError("Decision chain {Chain} entry {Entry} ({Provider}) rejected the request: {Status} {Reason} {Message}",
                        chain, index, entry.Provider, ex.StatusCode, reason, ex.Message);
                    var status = StatusText(ex.StatusCode, reason);
                    // GitHub #168: a too-large rejection still stops the chain, but with its own kind, so a caller can split the request.
                    var what = ex.Kind == DecisionFailureKind.TooLarge ? "rejected the request as too large" : "rejected the request";
                    throw new DecisionChainException(
                        $"Provider '{entry.Provider}' {what}{status}: {ex.Message}", calls, ex.Kind);
                }

                if (ex.Kind == DecisionFailureKind.RateLimited && attempt == 0 && !provider.ProxyManagedRetry)
                {
                    var backoff = TimeSpan.FromMilliseconds(Math.Max(0, settings.Value.RateLimitBackoffMilliseconds));
                    if (backoff > TimeSpan.Zero)
                        await Task.Delay(backoff, time, ct);
                    continue;
                }

                logger.LogWarning("Decision chain {Chain} entry {Entry} ({Provider}) skipped: {Outcome} {Message}",
                    chain, index, entry.Provider, outcome, ex.Message);
                return null;
            }
        }

        return null;
    }

    /// <summary>GitHub #169: the artifact parts a call kept, or null when it kept none.</summary>
    internal static IReadOnlyList<string>? Parts(ReviewModelCallLink link) => link.Parts.Count == 0 ? null : link.Parts.Distinct().ToArray();

    /// <summary>
    /// <c> (400)</c>, and GitHub #169 with a known reason <c> (400, invalid_api_key)</c>, for a rejection's message and so the
    /// node summary; empty without a status.
    /// </summary>
    internal static string StatusText(int? status, string? reason) => status switch
    {
        null => "",
        { } code when reason is null or DecisionErrorReason.Unknown => $" ({code})",
        { } code => $" ({code}, {reason})",
    };

    private DecisionCall Skipped(string chain, int index, ReviewDecisionChainEntry entry, IReadOnlyList<string> asked, string outcome) =>
        new(chain, index, entry.Provider, entry.Transport, null, outcome, asked, 0, 0, 0m, "actual", TimeSpan.Zero)
        {
            StartedAt = time.GetUtcNow().UtcDateTime,
        };

    private static string Outcome(DecisionFailureKind kind) => kind switch
    {
        DecisionFailureKind.NotConfigured => "not-configured",
        DecisionFailureKind.RateLimited => "rate-limited",
        DecisionFailureKind.Timeout => "timeout",
        DecisionFailureKind.Unavailable => "unavailable",
        DecisionFailureKind.SchemaFailure => "schema-failure",
        DecisionFailureKind.Rejected => "rejected",
        DecisionFailureKind.TooLarge => "too-large",
        _ => kind.ToString(),
    };
}
