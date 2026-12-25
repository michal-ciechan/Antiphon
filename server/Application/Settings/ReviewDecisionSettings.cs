using System.Text.Json.Serialization;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// Review engine decision providers and chains (design 7.3, 7.4), section <c>Review:Decisions</c>.
/// A provider names its API key by configuration key only (<see cref="ReviewDecisionProvider.ApiKeyConfigKey"/>);
/// Program.cs resolves it into <see cref="ReviewDecisionProvider.ApiKey"/>, which is never serialised or logged.
/// </summary>
public sealed class ReviewDecisionSettings
{
    public const string SectionName = "Review:Decisions";

    public ReviewCategoriseSettings Categorise { get; set; } = new();

    /// <summary>Instance state templates keyed by categorise, select, packs, verify or publish.</summary>
    public Dictionary<string, string> StateTemplates { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Optional lower estimated token limits by input name for prompt templates.</summary>
    public Dictionary<string, int> StateTemplateTokenBudgets { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Input names in order of removal when a rendered state exceeds the total budget.</summary>
    public List<string> StateTemplateTruncationPriority { get; set; } = [];

    /// <summary>GitHub #355: a state template render's first deadline, in seconds; each retry doubles it.</summary>
    public double StateTemplateRenderDeadlineSeconds { get; set; } = 10;

    /// <summary>GitHub #355: render attempts before a state template fails its step (a deadline is transient); at least 1.</summary>
    public int StateTemplateRenderAttempts { get; set; } = 2;

    /// <summary>A passing candidate eval required to activate a named template when configured.</summary>
    public Dictionary<string, string> StateTemplateActivationEvals { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Providers by id.</summary>
    public Dictionary<string, ReviewDecisionProvider> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Chains by name, for example <c>decisions-default</c>: ordered provider entries.</summary>
    public Dictionary<string, List<ReviewDecisionChainEntry>> Chains { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The one backoff before retrying a 429/529 on the same entry.</summary>
    public int RateLimitBackoffMilliseconds { get; set; } = 2000;

    /// <summary>
    /// Fills the design's defaults where configuration gave none: Jev over the enterprise LiteLLM route
    /// (D-29), then the Luna, Haiku and Grok Low seats (design 7.4). Jev is not configured until a base URL
    /// and key are set; the seats are not configured until standing seats exist.
    /// </summary>
    public void ApplyDefaults()
    {
        if (Providers.Count == 0)
        {
            Providers["jev"] = new ReviewDecisionProvider
            {
                Dialect = JevDialects.LiteLlmSystemOne,
                Model = "jev-latest",
                ApiKeyConfigKey = "Review:Secrets:JevApiKey",
            };
            Providers["luna-seat"] = new ReviewDecisionProvider { Dialect = SeatDialect, Model = "gpt-5.6-luna" };
            Providers["haiku-seat"] = new ReviewDecisionProvider { Dialect = SeatDialect, Model = "claude-haiku" };
            Providers["grok-low-seat"] = new ReviewDecisionProvider { Dialect = SeatDialect, Model = "grok-low" };
        }

        if (Chains.Count == 0)
        {
            Chains["decisions-default"] =
            [
                new() { Provider = "jev" },
                new() { Provider = "luna-seat", Transport = "Seat" },
                new() { Provider = "haiku-seat", Transport = "Seat" },
                new() { Provider = "grok-low-seat", Transport = "Seat" },
            ];
        }
    }

    public const string SeatDialect = "seat";

    /// <summary>One-shot <c>claude -p</c> on the local Claude Code sign-in: needs a model, no base URL and no key.</summary>
    public const string ClaudeCliDialect = "claude-cli";
}

public sealed class ReviewCategoriseSettings
{
    public Dictionary<string, ReviewCategoriseQuestionSettings> Questions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> SectionOrder { get; set; } = [];

    public string? Preamble { get; set; }

    public string? ScoreReading { get; set; }

    public double? TailProbability { get; set; }

    /// <summary>
    /// GitHub #156: why the per-question sampling settings cannot work, each naming its key under
    /// <c>Review:Decisions:Categorise:Questions</c>; empty when they can.
    /// </summary>
    public IReadOnlyList<string> SamplingProblems() =>
        Questions.SelectMany(pair => pair.Value?.SamplingProblems($"{ReviewDecisionSettings.SectionName}:Categorise:Questions:{pair.Key}") ?? []).ToList();

    /// <summary>GitHub #156 follow-up: each <c>chain:&lt;name&gt;</c> route that names a chain not in <paramref name="chains"/>.</summary>
    public IReadOnlyList<string> RouteChainProblems(IEnumerable<string> chains)
    {
        var known = new HashSet<string>(chains, StringComparer.OrdinalIgnoreCase);
        return Questions.SelectMany(pair => new[] { ("VarianceRoute", pair.Value?.VarianceRoute), ("UncertainRoute", pair.Value?.UncertainRoute) }
                .Where(r => r.Item2 is not null && ReviewCategoriseQuestionSettings.RouteChain(r.Item2.Trim()) is { } chain && !known.Contains(chain))
                .Select(r => $"{ReviewDecisionSettings.SectionName}:Categorise:Questions:{pair.Key}:{r.Item1} names chain "
                    + $"'{ReviewCategoriseQuestionSettings.RouteChain(r.Item2!.Trim())}', which is not configured."))
            .ToList();
    }
}

public sealed class ReviewCategoriseQuestionSettings
{
    /// <summary>GitHub #156: the most samples one question may take (the chain's own answer included).</summary>
    public const int MaxSamples = 9;

    /// <summary>GitHub #156: the highest sample wins (the most conservative reading).</summary>
    public const string MaxAggregate = "max";

    /// <summary>GitHub #156: the most common sample wins; a tie goes to the stricter answer.</summary>
    public const string MajorityAggregate = "majority";

    public static readonly IReadOnlyList<string> Aggregates = [MaxAggregate, MajorityAggregate];

    public string? Instructions { get; set; }

    public Dictionary<string, string> LevelDescriptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string? ScoreReading { get; set; }

    public double? TailProbability { get; set; }

    /// <summary>
    /// GitHub #156: how many answers decide this question. Absent or 1 (the default): the chain's one answer, as before.
    /// N &gt; 1: the chain's answer and N-1 more samples of the same question, aggregated by <see cref="Aggregate"/>.
    /// With <see cref="SampleProviders"/> and no count, one sample per listed provider after the chain's own.
    /// </summary>
    public int? Samples { get; set; }

    /// <summary>
    /// GitHub #156: decision providers (<c>Review:Decisions:Providers</c> ids) that answer the samples after the first, in turn,
    /// so the samples come from several models. Empty (the default): each extra sample asks the node's chain again.
    /// </summary>
    public List<string> SampleProviders { get; set; } = [];

    /// <summary>GitHub #156: <c>max</c> (the default) or <c>majority</c> (ties to the stricter answer).</summary>
    public string? Aggregate { get; set; }

    /// <summary>
    /// GitHub #156: when the samples spread by more than this, the answer is low confidence and goes to the next entry of the
    /// node's chain (the fallback model). The spread is the levels between the highest and the lowest sample on the 1-5 scale
    /// (a yes/no question read on the same scale); for a choice, the distinct answers less one. Absent: no escalation.
    /// </summary>
    public double? VarianceThreshold { get; set; }

    /// <summary>
    /// GitHub #156 follow-up: take every sample of this question from the chain entry that answered first (normally the cheap
    /// first entry), without that entry's confidence escalation: the chain's own answer is accepted at that entry whatever its
    /// confidence, and the extra samples ask that one provider. A disagreement (<see cref="VarianceThreshold"/>) or an answer
    /// near the gate's cut-off (<see cref="CutoffMargin"/>) is what sends the question on. Absent or false (the default): the
    /// samples go through the whole chain, confidence escalation included, as before. Only a sampled question uses it.
    /// </summary>
    public bool? SampleFirstEntry { get; set; }

    /// <summary>
    /// GitHub #156 follow-up: where an answer whose samples spread past <see cref="VarianceThreshold"/> goes: <c>next-entry</c>
    /// (the default: the node chain's entries after the one that answered, as before; with no later entry the aggregate stands
    /// and the summary says so), <c>human</c> (the human-approval question gets a "needs a person" reason naming the
    /// disagreement) or <c>chain:&lt;name&gt;</c> (a named decision chain answers it).
    /// </summary>
    public string? VarianceRoute { get; set; }

    /// <summary>
    /// GitHub #156 follow-up: an answer within this probability of the gate's cut-off is uncertain (for example 0.05 around the
    /// p 0.625 that makes external contract 4): the cut-off is the human-approval rule the question drives
    /// (<c>HumanRequiredExternalContractAtLeast</c>, <c>HumanRequiredReversalAtLeast</c>, or a <c>HumanRequiredCategories</c>
    /// category at p 0.5). An uncertain answer goes to <see cref="UncertainRoute"/>. Absent (the default): no margin check; the
    /// distance from the cut-off is still recorded on the answer's trace. 0 to 0.5.
    /// </summary>
    public double? CutoffMargin { get; set; }

    /// <summary>
    /// GitHub #156 follow-up: where an uncertain answer (<see cref="CutoffMargin"/>) goes: <c>human</c> (the default: a "needs a
    /// person" reason naming the uncertainty), <c>chain:&lt;name&gt;</c> (a stronger decision chain answers it; still within the
    /// margin, or no answer, and a person decides) or <c>next-entry</c> (the node chain's later entries, the same way).
    /// </summary>
    public string? UncertainRoute { get; set; }

    /// <summary>GitHub #156 follow-up: the chain's later entries (<see cref="VarianceRoute"/>'s default).</summary>
    public const string NextEntryRoute = "next-entry";

    /// <summary>GitHub #156 follow-up: the human-approval question (<see cref="UncertainRoute"/>'s default).</summary>
    public const string HumanRoute = "human";

    /// <summary>GitHub #156 follow-up: <c>chain:&lt;name&gt;</c> routes to a named decision chain.</summary>
    public const string ChainRoutePrefix = "chain:";

    /// <summary>GitHub #156: the samples this question takes (1 when it is not sampled).</summary>
    [JsonIgnore]
    public int SampleCount => Samples ?? (SampleProviders is { Count: > 0 } providers ? 1 + providers.Count : 1);

    /// <summary>GitHub #156: <see cref="Aggregate"/>, or <c>max</c> when unset.</summary>
    [JsonIgnore]
    public string AggregateOrDefault => string.IsNullOrWhiteSpace(Aggregate) ? MaxAggregate : Aggregate.Trim();

    /// <summary>GitHub #156 follow-up: <see cref="VarianceRoute"/>, or <c>next-entry</c> when unset.</summary>
    [JsonIgnore]
    public string VarianceRouteOrDefault => string.IsNullOrWhiteSpace(VarianceRoute) ? NextEntryRoute : VarianceRoute.Trim();

    /// <summary>GitHub #156 follow-up: <see cref="UncertainRoute"/>, or <c>human</c> when unset.</summary>
    [JsonIgnore]
    public string UncertainRouteOrDefault => string.IsNullOrWhiteSpace(UncertainRoute) ? HumanRoute : UncertainRoute.Trim();

    /// <summary>GitHub #156 follow-up: the chain a <c>chain:&lt;name&gt;</c> route names, or null for another route.</summary>
    public static string? RouteChain(string route) =>
        route.StartsWith(ChainRoutePrefix, StringComparison.Ordinal) && route[ChainRoutePrefix.Length..].Trim() is { Length: > 0 } chain ? chain : null;

    private static bool ValidRoute(string? route) =>
        route is null || route.Trim() is NextEntryRoute or HumanRoute || RouteChain(route.Trim()) is not null;

    internal IEnumerable<string> SamplingProblems(string key)
    {
        if (Samples is { } samples && samples is < 1 or > MaxSamples)
            yield return $"{key}:Samples is {samples}; it must be 1 to {MaxSamples}.";
        if (Aggregate is { } aggregate && !Aggregates.Contains(aggregate.Trim(), StringComparer.Ordinal))
            yield return $"{key}:Aggregate '{aggregate}' is not one of {string.Join(", ", Aggregates)}.";
        if (VarianceThreshold is { } threshold && (double.IsNaN(threshold) || threshold < 0))
            yield return $"{key}:VarianceThreshold is {threshold}; it must be 0 or more.";
        if (SampleProviders is null || SampleProviders.Any(string.IsNullOrWhiteSpace))
            yield return $"{key}:SampleProviders names an empty provider.";
        else if (Samples is null && SampleProviders.Count + 1 > MaxSamples)
            yield return $"{key}:SampleProviders lists {SampleProviders.Count} providers; at most {MaxSamples - 1}.";
        if (CutoffMargin is { } margin && (double.IsNaN(margin) || margin is < 0 or > 0.5))
            yield return $"{key}:CutoffMargin is {margin}; it must be 0 to 0.5.";
        if (!ValidRoute(VarianceRoute))
            yield return $"{key}:VarianceRoute '{VarianceRoute}' is not {NextEntryRoute}, {HumanRoute} or {ChainRoutePrefix}<name>.";
        if (!ValidRoute(UncertainRoute))
            yield return $"{key}:UncertainRoute '{UncertainRoute}' is not {HumanRoute}, {NextEntryRoute} or {ChainRoutePrefix}<name>.";
    }
}

public static class JevDialects
{
    public const string TypeSafeNative = "typesafe-native";
    public const string LiteLlmSystemOne = "litellm-systemone";
    public const string LiteLlmPassthrough = "litellm-passthrough";
    public const string OpenRouterSystemOne = "openrouter-systemone";

    public static readonly IReadOnlyList<string> All = [TypeSafeNative, LiteLlmSystemOne, LiteLlmPassthrough, OpenRouterSystemOne];
}

public sealed class ReviewDecisionProvider
{
    /// <summary>A <see cref="JevDialects"/> value, <c>seat</c>, or <c>claude-cli</c> (no base URL or key).</summary>
    public string Dialect { get; set; } = "";

    /// <summary>The proxy or API root. Optional for <c>typesafe-native</c> and <c>openrouter-systemone</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The model to ask for: a proxy alias (<c>jev-latest</c>) or a pinned model.</summary>
    public string? Model { get; set; }

    /// <summary>The configuration key that holds the API key. Never the key itself.</summary>
    public string? ApiKeyConfigKey { get; set; }

    /// <summary>Resolved from <see cref="ApiKeyConfigKey"/> at startup by Program.cs. Never serialised or logged.</summary>
    [JsonIgnore]
    public string? ApiKey { get; set; }

    /// <summary>Answers below this confidence escalate that question to the next entry (design 7.4, 7.5).</summary>
    public double ConfidenceThreshold { get; set; }

    /// <summary>Overrides <see cref="ConfidenceThreshold"/> for named questions.</summary>
    public Dictionary<string, double> QuestionConfidenceThresholds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// OpenAI chat only: request token log probabilities as a cap on answer confidence. GitHub #388 follow-up: each answer is capped by the
    /// probability of its own value tokens, so the answers of a batched request get their own caps.
    /// </summary>
    public bool UseTokenLogprobs { get; set; }

    /// <summary>
    /// GitHub #388 follow-up: the reasoning effort an HTTP decision provider asks for: <c>reasoning_effort</c> on <c>openai-chat</c>,
    /// <c>output_config.effort</c> on <c>anthropic-messages</c>. Sent as given, lower-cased (<c>minimal</c>, <c>low</c>, <c>medium</c>,
    /// <c>high</c>, or what the endpoint accepts). Absent sends none, and a reasoning model then thinks as long as it likes: DeepSeek V4.1
    /// flash took 23-34 s (self-hosted) and 61-81 s (hosted) for a batch of 10 reply questions. <c>claude-cli</c> ignores it.
    /// </summary>
    public string? ReasoningEffort { get; set; }

    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// GitHub #168: the most input tokens one request may carry (<c>Review:Decisions:Providers:&lt;id&gt;:MaxInputTokens</c>). A
    /// caller that batches questions (the verify context scorer) keeps each batch's estimated tokens under the smallest limit
    /// of its chain's entries. Unset or 0: no token limit is applied.
    /// </summary>
    public int? MaxInputTokens { get; set; }

    /// <summary>
    /// <c>claude-cli</c> only (GitHub #76): <c>actual</c> or <c>api-equivalent</c>. Unset, the server's environment decides:
    /// an Anthropic API key, auth token or base URL is metered (<c>actual</c>), else a subscription seat.
    /// </summary>
    public string? CostBasis { get; set; }

    /// <summary><c>claude-cli</c> only: scales the CLI's list-price cost, for a gateway that bills at another rate.</summary>
    public double? PriceMultiplier { get; set; }

    /// <summary>
    /// <c>claude-cli</c> only (GitHub #120): the CLI profile (<c>claude-code</c>, <c>codex</c>); absent is <c>claude-code</c>.
    /// A profile that cannot run tool-less and read-only is refused at startup.
    /// </summary>
    public string? CliProfile { get; set; }

    /// <summary>The proxy retries for us (<c>retry: proxy-managed</c>): no backoff retry on 429/529.</summary>
    public bool ProxyManagedRetry { get; set; }

    /// <summary>
    /// GitHub #171: also send the call's ids in the request body's <c>metadata</c> (LiteLLM logs it and strips it). Every HTTP
    /// call already sends the <c>x-litellm-call-id</c> header. Unset: on for <c>openai-chat</c> (except api.openai.com, which
    /// refuses metadata without stored completions), off for Jev, whose System One body has no such field.
    /// </summary>
    public bool? ProxyMetadata { get; set; }

    /// <summary>Price table when the response carries no cost header. TypeSafe: $0.042 per million input tokens.</summary>
    public decimal InputPricePerMillionUsd { get; set; } = 0.042m;

    public decimal OutputPricePerMillionUsd { get; set; }

    public override string ToString() => $"{Dialect} {BaseUrl} {Model}";
}

public sealed class ReviewDecisionChainEntry
{
    public const string OneShotTransport = "OneShot";

    public string Provider { get; set; } = "";

    /// <summary><c>Http</c>, <c>Seat</c> or <c>OneShot</c>.</summary>
    public string Transport { get; set; } = "Http";

    public bool HasValidOneShotDialect(string? dialect) =>
        !string.Equals(Transport, OneShotTransport, StringComparison.OrdinalIgnoreCase)
        || string.Equals(dialect, ReviewDecisionSettings.ClaudeCliDialect, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Review engine completion providers and chains (design 7.1, 7.4), section <c>Review:Completions</c>.
/// A provider names its API key by configuration key only (<see cref="ReviewCompletionProvider.ApiKeyConfigKey"/>);
/// Program.cs resolves it into <see cref="ReviewCompletionProvider.ApiKey"/>, which is never serialised or logged.
/// <para>
/// <see cref="ApplyDefaults"/> adds four providers: <c>litellm-chat</c> (OpenAI-compatible chat over the
/// enterprise LiteLLM proxy, with Jev's key), <c>anthropic</c> (the Messages API, Claude Haiku 5.5),
/// and the delegate seats <c>haiku-delegate</c> and <c>luna-delegate</c> (a Low delegate task). A chain
/// that is not configured is built from the HTTP providers that have their URL, key and model: with
/// none of them the chain is empty and verify is skipped. Seats join a chain only by configuration.
/// </para>
/// </summary>
public sealed class ReviewCompletionSettings
{
    public const string SectionName = "Review:Completions";
    public const string DefaultChain = "completions-cheap";

    public Dictionary<string, ReviewCompletionProvider> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Chains by name, for example <c>completions-cheap</c>: ordered provider entries.</summary>
    public Dictionary<string, List<ReviewDecisionChainEntry>> Chains { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The built-in providers, filled in where configuration left a field blank.</summary>
    public void ApplyDefaultProviders()
    {
        Fill("litellm-chat", new ReviewCompletionProvider
        {
            Dialect = ReviewCompletionDialects.OpenAiChat,
            ApiKeyConfigKey = "Review:Secrets:JevApiKey",
        });
        Fill("anthropic", new ReviewCompletionProvider
        {
            Dialect = ReviewCompletionDialects.AnthropicMessages,
            Model = "claude-haiku-5-5",
            ApiKeyConfigKey = "Review:Secrets:AnthropicApiKey",
            InputPricePerMillionUsd = 0.10m,
            OutputPricePerMillionUsd = 0.50m,
        });
        Fill("haiku-delegate", new ReviewCompletionProvider
        {
            Dialect = ReviewCompletionDialects.Delegation,
            Model = "claude-code-low",
            AgentKind = Domain.Enums.AgentKind.ClaudeCode,
            ModelLevel = Domain.Enums.AgentModelLevel.Low,
            TimeoutSeconds = 240,
        });
        Fill("luna-delegate", new ReviewCompletionProvider
        {
            Dialect = ReviewCompletionDialects.Delegation,
            Model = "codex-low",
            AgentKind = Domain.Enums.AgentKind.Codex,
            ModelLevel = Domain.Enums.AgentModelLevel.Low,
            TimeoutSeconds = 240,
        });
    }

    /// <summary>
    /// <c>completions-cheap</c>, when configuration names no chain of that name: the HTTP providers that
    /// are ready (key, model, and a base URL where the dialect needs one), LiteLLM first. Call after the keys are resolved.
    /// </summary>
    public void ApplyDefaultChain()
    {
        if (Chains.ContainsKey(DefaultChain))
            return;
        var ready = new[] { "litellm-chat", "anthropic" }
            .Where(id => Providers.TryGetValue(id, out var p) && p.IsHttpReady)
            .Select(id => new ReviewDecisionChainEntry { Provider = id, Transport = "Http" })
            .ToList();
        if (ready.Count > 0)
            Chains[DefaultChain] = ready;
    }

    private void Fill(string id, ReviewCompletionProvider template)
    {
        if (!Providers.TryGetValue(id, out var provider))
        {
            Providers[id] = template;
            return;
        }

        if (string.IsNullOrWhiteSpace(provider.Dialect))
            provider.Dialect = template.Dialect;
        provider.Model ??= template.Model;
        provider.ApiKeyConfigKey ??= template.ApiKeyConfigKey;
        provider.AgentKind ??= template.AgentKind;
        provider.ModelLevel ??= template.ModelLevel;
        if (provider.InputPricePerMillionUsd == 0 && provider.OutputPricePerMillionUsd == 0)
        {
            provider.InputPricePerMillionUsd = template.InputPricePerMillionUsd;
            provider.OutputPricePerMillionUsd = template.OutputPricePerMillionUsd;
        }
    }
}

/// <summary>The completion dialects the built-in <c>ICompletionModel</c>s serve.</summary>
public static class ReviewCompletionDialects
{
    /// <summary>OpenAI-compatible <c>/v1/chat/completions</c>: LiteLLM, OpenRouter, OpenAI.</summary>
    public const string OpenAiChat = "openai-chat";

    /// <summary>The Anthropic Messages API, <c>/v1/messages</c>.</summary>
    public const string AnthropicMessages = "anthropic-messages";

    /// <summary>A small delegate task answers (the subscription seat path).</summary>
    public const string Delegation = "delegation";

    /// <summary>One-shot <c>claude -p</c> with no tools on the local Claude Code sign-in: needs a model, no base URL and no key.</summary>
    public const string ClaudeCli = "claude-cli";
}

public sealed class ReviewCompletionProvider
{
    /// <summary>A <see cref="ReviewCompletionDialects"/> value, or a test dialect.</summary>
    public string Dialect { get; set; } = "";

    /// <summary>The model to ask for (a proxy alias or a pinned id); for a delegate seat, a label for the record.</summary>
    public string? Model { get; set; }

    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// <c>claude-cli</c> only (GitHub #76): <c>actual</c> or <c>api-equivalent</c>. Unset, the server's environment decides:
    /// an Anthropic API key, auth token or base URL is metered (<c>actual</c>), else a subscription seat.
    /// </summary>
    public string? CostBasis { get; set; }

    /// <summary><c>claude-cli</c> only: scales the CLI's list-price cost, for a gateway that bills at another rate.</summary>
    public double? PriceMultiplier { get; set; }

    /// <summary>
    /// <c>claude-cli</c> only (GitHub #120): the CLI profile (<c>claude-code</c>, <c>codex</c>); absent is <c>claude-code</c>.
    /// A profile that cannot run tool-less and read-only is refused at startup.
    /// </summary>
    public string? CliProfile { get; set; }

    /// <summary>
    /// The API root. <c>openai-chat</c> needs it (the LiteLLM proxy, the same root as Jev);
    /// <c>anthropic-messages</c> defaults to <c>https://api.anthropic.com</c>. A root ending in <c>/v1</c> is accepted.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>The configuration key that holds the API key. Never the key itself.</summary>
    public string? ApiKeyConfigKey { get; set; }

    /// <summary>Resolved from <see cref="ApiKeyConfigKey"/> at startup by Program.cs. Never serialised or logged.</summary>
    [JsonIgnore]
    public string? ApiKey { get; set; }

    /// <summary><c>anthropic-messages</c>: <c>x-api-key</c> (default) or <c>bearer</c> for a gateway that takes a bearer token.</summary>
    public string? AuthScheme { get; set; }

    /// <summary><c>anthropic-messages</c>: the <c>anthropic-version</c> header; absent is 2026-10-21.</summary>
    public string? ApiVersion { get; set; }

    /// <summary>The output cap sent with the request; 0 sends none (<c>anthropic-messages</c> then sends 16000).</summary>
    public int MaxOutputTokens { get; set; }

    /// <summary><c>anthropic-messages</c>: <c>output_config.effort</c> (low, medium, high, xhigh, max); absent sends none.</summary>
    public string? Effort { get; set; }

    /// <summary>
    /// GitHub #388 follow-up: <c>openai-chat</c>: <c>reasoning_effort</c> (minimal, low, medium, high, or what the endpoint accepts),
    /// sent lower-cased; absent sends none.
    /// </summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>
    /// GitHub #171: also send the call's ids in the request body's <c>metadata</c> (LiteLLM logs it and strips it). Every HTTP
    /// call already sends the <c>x-litellm-call-id</c> header. Unset: on for <c>openai-chat</c> (except api.openai.com, which
    /// refuses metadata without stored completions), off for <c>anthropic-messages</c> (its metadata takes a user id only).
    /// </summary>
    public bool? ProxyMetadata { get; set; }

    /// <summary>The price table when the response carries no cost header (USD per million tokens).</summary>
    public decimal InputPricePerMillionUsd { get; set; }

    public decimal OutputPricePerMillionUsd { get; set; }

    /// <summary>
    /// GitHub #173: the price-table rates for prompt-cache reads and writes (USD per million tokens). Absent, they are priced at
    /// <see cref="InputPricePerMillionUsd"/>, as before.
    /// </summary>
    public decimal? CacheReadPricePerMillionUsd { get; set; }

    public decimal? CacheWritePricePerMillionUsd { get; set; }

    /// <summary><c>delegation</c>: the agent program of the answering task.</summary>
    public Domain.Enums.AgentKind? AgentKind { get; set; }

    /// <summary><c>delegation</c>: the task's level (Low).</summary>
    public Domain.Enums.AgentModelLevel? ModelLevel { get; set; }

    /// <summary><c>delegation</c>: the read-only task's directory; absent, a scratch directory under the server's temp path.</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>True when an HTTP provider has its key, its model and, for <c>openai-chat</c>, its base URL.</summary>
    [JsonIgnore]
    public bool IsHttpReady => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Model)
        && (Dialect.Equals(ReviewCompletionDialects.AnthropicMessages, StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(BaseUrl));

    public override string ToString() => $"{Dialect} {BaseUrl} {Model}";
}

/// <summary>The review engine's own settings, section <c>Review</c>.</summary>
public sealed class ReviewSettings
{
    public const string SectionName = "Review";

    /// <summary>
    /// Enables <c>POST /api/review-runs/demo</c>. Absent, it follows the environment: on in
    /// Development, off elsewhere (Program.cs).
    /// </summary>
    public bool DemoSeedEnabled { get; set; }

    /// <summary>
    /// The review viewer while sign-in is off (api.md <c>GET /api/review-me</c>). Absent, the
    /// current user's name is used. Mutations record this viewer as the actor.
    /// </summary>
    public string? DefaultViewerLogin { get; set; }

    /// <summary>
    /// Lets the <c>X-Review-Viewer</c> header pick the viewer. Development only: absent, it follows
    /// the environment like <see cref="DemoSeedEnabled"/>.
    /// </summary>
    public bool AllowViewerHeader { get; set; }

    /// <summary>GitHub #96: the header a trusted proxy names the viewer in (with <see cref="AllowViewerHeader"/>).</summary>
    public string ViewerHeaderName { get; set; } = "X-Review-Viewer";

    /// <summary>GitHub #96: an optional header with the viewer's display name, used when <see cref="Viewers"/> has none.</summary>
    public string? ViewerDisplayNameHeader { get; set; }

    /// <summary>GitHub #96: an optional header with the viewer's e-mail address.</summary>
    public string? ViewerEmailHeader { get; set; }

    /// <summary>
    /// GitHub #96: with sign-in off, the repo permission (read, triage, write, maintain, admin) a header or default viewer's
    /// code-host login needs on a repo to decide its gates, checked with the instance's GitHub token. Null: not checked.
    /// CARD-2196: any other value is refused at startup and refuses every decision; a non-GitHub (Local) review's gates are
    /// refused while it is set, because there is no code host to ask.
    /// </summary>
    public string? HeaderViewerRequiredRepoPermission { get; set; }

    /// <summary>
    /// Why the header-viewer settings cannot work, or null (CARD-2196). An unknown required permission (a typo, or none) would
    /// rank 0 and admit everyone, so it is refused at startup, and at decision time too (ReviewService).
    /// </summary>
    public string? Problem() =>
        !string.IsNullOrWhiteSpace(HeaderViewerRequiredRepoPermission) && ReviewAuthSettings.Rank(HeaderViewerRequiredRepoPermission) == 0
            ? $"Review:HeaderViewerRequiredRepoPermission '{HeaderViewerRequiredRepoPermission.Trim()}' is not read, triage, write, maintain or admin; leave it unset to skip the check."
            : null;

    /// <summary>Display names and teams by login, until org sync exists (design 12).</summary>
    public Dictionary<string, ReviewViewerSettings> Viewers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Code owners at intake: CODEOWNERS, then fallbacks (GitHub #75).</summary>
    public ReviewOwnerSettings Owners { get; set; } = new();

    /// <summary>Identity to code-host login mapping (GitHub #97).</summary>
    public ReviewIdentitySettings Identity { get; set; } = new();

    /// <summary>
    /// The instance check catalogue: a folder of <c>&lt;category&gt;/&lt;id&gt;.md</c> check files (design 9).
    /// Repo checks at the base SHA override it by id; with neither, the built-in seed set is used.
    /// </summary>
    public string? InstanceChecksPath { get; set; }

    /// <summary>
    /// GitHub #73: keep the built-in seed checks as a base layer under instance and repo checks, which replace a seed
    /// with the same id. False: the seeds run only when there are no instance and no repo checks.
    /// </summary>
    public bool IncludeSeeds { get; set; } = true;

    /// <summary>
    /// An instance workflow overlay file (GitHub #81): changes to the default <c>pr-review</c> graph, applied
    /// to the current default for every new run. A conflicted or invalid overlay keeps the last good graph.
    /// </summary>
    public string? WorkflowOverlayPath { get; set; }

    /// <summary>
    /// GitHub #72: an instance reviewer instructions file (global "do not flag" rules, comment shape, severity wording,
    /// writing style), added to every reviewer pack before the repo's own <c>.antiphon/review/prompts/reviewer.md</c>.
    /// </summary>
    public string? ReviewerInstructionsPath { get; set; }

    /// <summary>GitHub #94: the folder of regression eval suites, one subfolder per suite holding one YAML case per file.</summary>
    public string? EvalSuitesPath { get; set; }

    /// <summary>GitHub #67: pinned external sources of checks and reviewer instructions.</summary>
    public List<ReviewSourceSettings> Sources { get; set; } = [];

    /// <summary>GitHub #68: how often to compare each watched source's pin with its ref; 0 checks only on request.</summary>
    public int SourceWatchMinutes { get; set; }

    /// <summary>
    /// GitHub #119: the completion chain (<c>Review:Completions:Chains</c>) that drafts the converted checks and reviewer
    /// instructions when a watched source moves. Null, the default: no draft is made; the diff and the accept or reject gate
    /// work without one.
    /// </summary>
    public string? SourceDraftChain { get; set; }

    /// <summary>Let a guarded source conversion accept its upstream pin on the scheduled watch pass.</summary>
    public bool SourceDraftAutoAccept { get; set; }

    /// <summary>Minimum of the conversion and changed-output confidence scores, from 0 to 1.</summary>
    public double SourceDraftMinConfidence { get; set; } = 0.8;

    /// <summary>Maximum added plus removed upstream lines for auto-accept. Zero means no limit.</summary>
    public int SourceDraftMaxDiffLines { get; set; } = 200;

    /// <summary>Record the accepted draft, or also write its declared outputs on auto-accept.</summary>
    public string SourceDraftDelivery { get; set; } = "draft";

    internal bool SourceDraftWritesFiles => string.Equals(SourceDraftDelivery?.Trim(), "files", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #119: reviewer instructions configured on the instance for some repos only (repo- or team-scoped guidance).
    /// Each entry's file joins the reviewer instructions after the instance-wide file and before the repo's own
    /// <c>.antiphon/review/prompts/reviewer.md</c>.
    /// </summary>
    public List<ReviewRepoInstructionsSettings> RepoReviewerInstructions { get; set; } = [];

    /// <summary>
    /// GitHub #174: layered configuration bundles (org, team, facet and repo) for prompts, checks, workflow, models and policy.
    /// Nothing is configured by default.
    /// </summary>
    public ReviewLayerSettings Layers { get; set; } = new();

    /// <summary>GitHub #191: the learn workflow (learn signals to check and prompt change proposals); GitHub #204: self-learning by default (scheduled, A/B, auto-merge).</summary>
    public ReviewLearnSettings Learn { get; set; } = new();

    /// <summary>
    /// GitHub #154: the trust context (threat model) every reviewer applies, for instance "a private network with known
    /// users, so treat read-side isolation findings as notes". It joins the reviewer instructions as their "Trust context"
    /// layer. Empty, the default: reviewers are told no trust context and review the code on its own terms.
    /// </summary>
    public string? TrustContext { get; set; }

    /// <summary>
    /// GitHub #154: trust context for some repos only. The most specific matching entry (<c>owner/name</c>, then
    /// <c>owner/*</c>, then <c>*</c>; the last of equal breadth) replaces <see cref="TrustContext"/> for that repo; an entry
    /// with empty text clears it. The repo's own <c>.antiphon/review/prompts/reviewer.md</c> comes later and wins on conflict.
    /// </summary>
    public List<ReviewRepoTrustContextSettings> RepoTrustContext { get; set; } = [];

    /// <summary>GitHub #154: the trust context in force for <paramref name="repo"/>; null when none is configured.</summary>
    public string? TrustContextFor(string repo)
    {
        var entry = RepoTrustContext.Select((e, index) => (Entry: e, Index: index, Rank: e.Specificity(repo)))
            .Where(e => e.Rank >= 0)
            .OrderByDescending(e => e.Rank).ThenByDescending(e => e.Index)
            .Select(e => e.Entry).FirstOrDefault();
        var text = entry is null ? TrustContext : entry.Text;
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>
    /// GitHub #119: why the <see cref="Sources"/> and <see cref="RepoReviewerInstructions"/> entries cannot work, each naming
    /// its configuration key; empty when they can. Refused at startup.
    /// </summary>
    public IReadOnlyList<string> SourceProblems()
    {
        var problems = new List<string>();
        if (!double.IsFinite(SourceDraftMinConfidence) || SourceDraftMinConfidence is < 0 or > 1)
            problems.Add($"{SectionName}:{nameof(SourceDraftMinConfidence)} must be between 0 and 1.");
        if (SourceDraftMaxDiffLines < 0)
            problems.Add($"{SectionName}:{nameof(SourceDraftMaxDiffLines)} must be zero or positive.");
        if (!SourceDraftWritesFiles && !string.Equals(SourceDraftDelivery?.Trim(), "draft", StringComparison.OrdinalIgnoreCase))
            problems.Add($"{SectionName}:{nameof(SourceDraftDelivery)} must be draft or files.");

        for (var i = 0; i < Sources.Count; i++)
        {
            var source = Sources[i];
            var key = $"{SectionName}:Sources:{i}";
            var mode = source.Mode?.Trim() ?? "";
            if (!ReviewSourceSettings.Modes.Contains(mode, StringComparer.OrdinalIgnoreCase))
                problems.Add($"{key}:Mode '{mode}' (source '{source.Name}') is not one of {string.Join(", ", ReviewSourceSettings.Modes)}.");
            else if (string.Equals(mode, ReviewSourceSettings.WatchMode, StringComparison.OrdinalIgnoreCase)
                     && (string.IsNullOrWhiteSpace(source.Sha) || string.IsNullOrWhiteSpace(source.Ref)))
                problems.Add($"{key} (source '{source.Name}') has Mode watch but no Sha and Ref; a watched source needs both.");
        }

        foreach (var duplicate in Sources.Where(s => !string.IsNullOrWhiteSpace(s.Name)).GroupBy(s => s.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
            problems.Add($"{SectionName}:Sources names '{duplicate.Key}' {duplicate.Count()} times; each source needs its own name.");

        for (var i = 0; i < RepoReviewerInstructions.Count; i++)
        {
            var entry = RepoReviewerInstructions[i];
            if (string.IsNullOrWhiteSpace(entry.Path) || entry.Repos.All(string.IsNullOrWhiteSpace))
                problems.Add($"{SectionName}:RepoReviewerInstructions:{i} ('{entry.Name}') needs a Path and at least one entry in Repos.");
        }

        // GitHub #174: the layer bundle sources.
        problems.AddRange(Layers?.Problems() ?? []);
        // GitHub #204: the learn targets.
        problems.AddRange(Learn?.Problems() ?? []);
        return problems;
    }

    /// <summary>The Antiphon web root that commit statuses link to (<c>{root}/reviews/{runId}</c>); absent, no link.</summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>
    /// GH-62 D-5: logins allowed to save instance-wide workflow revisions (<c>POST /api/review-workflows/revisions</c>
    /// with scope <c>Instance</c>), case-insensitive. Empty (default): any viewer with instance-wide access may.
    /// Repository saves keep the per-repository grant rule.
    /// </summary>
    public List<string> WorkflowEditors { get; set; } = [];

    /// <summary>Sign-in (<c>Review:Auth</c>); off by default.</summary>
    public ReviewAuthSettings Auth { get; set; } = new();

    /// <summary>GitHub #116: the runs list (<c>Review:RunsList</c>): which runs count as active.</summary>
    public ReviewRunsListSettings RunsList { get; set; } = new();

    /// <summary>GitHub #246: the sandboxed NuGet restore behind the packs step's dependency graph (GitHub #222).</summary>
    public ReviewDependencyGraphSettings DependencyGraph { get; set; } = new();

    /// <summary>
    /// GitHub #152: per-provider price tables (<c>Review:Providers:&lt;id&gt;:Prices:&lt;model&gt;</c>), keyed by the usage's
    /// provider (<c>claude-cli</c>, <c>codex-cli</c>). A configured row prices a one-shot reviewer from its recorded tokens and
    /// overrides the CLI's own figure; with none the CLI's figure is kept, as before.
    /// </summary>
    public Dictionary<string, ReviewProviderPriceSettings> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>GitHub #246: <c>Review:DependencyGraph</c>.</summary>
public sealed class ReviewDependencyGraphSettings
{
    /// <summary>
    /// The dotnet host the dependency graph's restore runs: an SDK's <c>dotnet</c>, such as a mounted SDK. Empty runs <c>dotnet</c> from
    /// PATH. The server image ships only the .NET runtime, so without this (or an image built on the SDK) the graph shows declared
    /// versions and says once that the restore is unavailable.
    /// </summary>
    public string? DotnetPath { get; set; }

    /// <summary>
    /// GitHub #251: the package feeds (http(s) URLs or absolute folders) a restore uses when the repository's nuget.config names
    /// none, in place of nuget.org. Repositories whose builds get their feed from the build agent have no nuget.config, so a
    /// deployment with no route to nuget.org lists its internal feed here. Empty: nuget.org.
    /// </summary>
    public List<string> FallbackSources { get; set; } = [];

    /// <summary>
    /// GitHub #251: a feed (http(s) URL or absolute folder) that stands in for nuget.org wherever a restore would use it, the
    /// repository's own nuget.config included, for an air-gapped deployment with a nuget.org mirror. Empty: nuget.org as named.
    /// </summary>
    public string? NuGetOrgMirror { get; set; }

    /// <summary>Why the settings cannot work, each naming its configuration key; empty when they can.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        for (var i = 0; i < FallbackSources.Count; i++)
        {
            if (FeedProblem(FallbackSources[i]) is { } problem)
                problems.Add($"{ReviewSettings.SectionName}:DependencyGraph:FallbackSources:{i} {problem}");
        }

        if (NuGetOrgMirror is not null && FeedProblem(NuGetOrgMirror) is { } mirror)
            problems.Add($"{ReviewSettings.SectionName}:DependencyGraph:NuGetOrgMirror {mirror}");
        return problems;
    }

    private static string? FeedProblem(string? feed)
    {
        if (string.IsNullOrWhiteSpace(feed))
            return "is empty; give an http(s) feed URL or an absolute folder, or remove it.";
        var value = feed.Trim();
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            return null;
        return Path.IsPathFullyQualified(value) ? null : $"is '{value}'; it must be an http(s) feed URL or an absolute folder.";
    }
}

/// <summary>
/// GitHub #251: startup refusal of an unusable <c>Review:DependencyGraph</c> feed setting. Registered with <c>ValidateOnStart</c>
/// (the <see cref="ReviewSettings"/> options are); each problem names its configuration key.
/// </summary>
public sealed class ReviewDependencyGraphSettingsValidator : Microsoft.Extensions.Options.IValidateOptions<ReviewSettings>
{
    public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, ReviewSettings options) =>
        options.DependencyGraph.Problems() is { Count: > 0 } problems
            ? Microsoft.Extensions.Options.ValidateOptionsResult.Fail(problems)
            : Microsoft.Extensions.Options.ValidateOptionsResult.Success;
}

/// <summary>GitHub #116: the runs list's settings, section <c>Review:RunsList</c>.</summary>
public sealed class ReviewRunsListSettings
{
    /// <summary>
    /// How many days a failed run stays active (shown by default, <c>GET /api/review-runs?active=true</c>) after its last
    /// update; after that it counts as finished. 0: a failed run is finished at once. A negative value refuses to start.
    /// </summary>
    public int FailedActiveDays { get; set; } = 7;

    /// <summary>
    /// GitHub #280: the logins (globs, <c>*</c> any run of characters) the review list query's <c>bot:true</c> treats as service accounts.
    /// Null: GitHub apps (<c>*[bot]</c>).
    /// </summary>
    public List<string>? ServiceAccounts { get; set; }

    /// <summary>The service account globs in force: <see cref="ServiceAccounts"/>, or GitHub apps when unset.</summary>
    public IReadOnlyList<string> EffectiveServiceAccounts => ServiceAccounts ?? ["*[bot]"];

    /// <summary>Why the settings cannot work, each naming its configuration key; empty when they can.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (FailedActiveDays < 0)
            problems.Add($"{ReviewSettings.SectionName}:RunsList:FailedActiveDays is {FailedActiveDays}; it must be 0 or more (days a failed run stays active).");
        for (var i = 0; i < (ServiceAccounts?.Count ?? 0); i++)
        {
            if (string.IsNullOrWhiteSpace(ServiceAccounts![i]))
                problems.Add($"{ReviewSettings.SectionName}:RunsList:ServiceAccounts:{i} is blank; give a login or a glob such as *[bot] (GitHub #280).");
        }

        return problems;
    }
}

public sealed class ReviewViewerSettings
{
    public string? DisplayName { get; set; }
    public List<string> Teams { get; set; } = [];
}

/// <summary>
/// GitHub #67: one external source: a repo and path on a code host, at a pinned commit (<see cref="Sha"/>) or a floating
/// <see cref="Ref"/>. <see cref="Mode"/> <c>checks</c> reads every <c>*.md</c> under the path as a check file;
/// <c>instructions</c> reads the file at the path into the reviewer instructions layer; <c>watch</c> (GitHub #119) feeds
/// nothing into reviews and only tracks the pin, for a source the instance converted into its own checks and instructions.
/// </summary>
public sealed class ReviewSourceSettings
{
    public const string ChecksMode = "checks";
    public const string InstructionsMode = "instructions";
    public const string WatchMode = "watch";

    /// <summary>GitHub #119: the modes a source may have; any other value is refused at startup.</summary>
    public static readonly IReadOnlyList<string> Modes = [ChecksMode, InstructionsMode, WatchMode];

    public string Name { get; set; } = "";
    public Antiphon.Server.Domain.Enums.ReviewHost Host { get; set; } = Antiphon.Server.Domain.Enums.ReviewHost.GitHub;
    public string Repo { get; set; } = "";
    public string? Path { get; set; }

    /// <summary>The pinned commit. Moving it is an explicit change; a run reads exactly this commit.</summary>
    public string? Sha { get; set; }

    /// <summary>A branch or tag, used only without <see cref="Sha"/>: resolved to a commit for each run (floating).</summary>
    public string? Ref { get; set; }

    public string Mode { get; set; } = ChecksMode;

    /// <summary>
    /// GitHub #119: what the instance converted from this source, so an upstream move flags exactly these and each check
    /// shows where it came from.
    /// </summary>
    public ReviewSourceOutputs Outputs { get; set; } = new();
}

/// <summary>GitHub #119: the check ids and reviewer instruction files derived from one source.</summary>
public sealed class ReviewSourceOutputs
{
    /// <summary>Check ids (case-insensitive) converted from the source.</summary>
    public List<string> Checks { get; set; } = [];

    /// <summary>Reviewer instruction files converted from the source, as the operator names them (a path on the server or in the deployment repo).</summary>
    public List<string> Instructions { get; set; } = [];
}

/// <summary>
/// GitHub #119: reviewer instructions on the instance for some repos: a file on the server and the repos it applies to,
/// each <c>owner/name</c>, <c>owner/*</c> or <c>*</c> (case-insensitive). A team's guidance is one entry listing its repos.
/// </summary>
public sealed class ReviewRepoInstructionsSettings
{
    /// <summary>Shown as the layer's name in the pack and the packs step's summary.</summary>
    public string Name { get; set; } = "";

    public List<string> Repos { get; set; } = [];

    public string? Path { get; set; }

    /// <summary>How specifically the entry matches <paramref name="repo"/>: -1 not at all, 0 <c>*</c>, 1 <c>owner/*</c>, 2 the repo itself.</summary>
    public int Specificity(string repo) => MatchSpecificity(Repos, repo);

    /// <summary>How specifically any of <paramref name="patterns"/> matches <paramref name="repo"/>, as <see cref="Specificity"/>.</summary>
    public static int MatchSpecificity(IEnumerable<string> patterns, string repo) =>
        patterns.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).Select(pattern =>
            pattern == "*" ? 0
            : pattern.EndsWith("/*", StringComparison.Ordinal) && repo.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase) ? 1
            : string.Equals(pattern, repo, StringComparison.OrdinalIgnoreCase) ? 2
            : -1).DefaultIfEmpty(-1).Max();
}

/// <summary>
/// GitHub #154: the trust context (threat model) for some repos: the text and the repos it applies to, each
/// <c>owner/name</c>, <c>owner/*</c> or <c>*</c> (case-insensitive). Empty text clears the instance-wide trust context.
/// </summary>
public sealed class ReviewRepoTrustContextSettings
{
    public List<string> Repos { get; set; } = [];

    public string? Text { get; set; }

    /// <summary>How specifically the entry matches <paramref name="repo"/>, as <see cref="ReviewRepoInstructionsSettings.Specificity"/>.</summary>
    public int Specificity(string repo) => ReviewRepoInstructionsSettings.MatchSpecificity(Repos, repo);
}
