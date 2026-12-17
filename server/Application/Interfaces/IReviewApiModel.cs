namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #173: one model call of a reviewer on the <c>api</c> transport, in the dialect its endpoint names
/// (<c>anthropic-messages</c> or <c>openai-chat</c>). The runner (Application) owns the conversation and the tool loop; the
/// adapter (Integrations) owns the wire format, the credential, the prompt-cache breakpoints, the usage split and the cost.
/// </summary>
public interface IReviewApiModel
{
    bool Serves(string dialect);

    /// <summary>One request and its answer. Throws <see cref="CompletionProviderException"/> for every failure.</summary>
    Task<ReviewApiResponse> SendAsync(ReviewApiRequest request, CancellationToken ct);
}

/// <summary>
/// GitHub #173: where an <c>api</c> reviewer's calls go. <see cref="Provider"/> names the endpoint in records and is the key a
/// credential profile's <c>Providers</c> entry uses (GitHub #157); <see cref="ApiKeyConfigKey"/> is read when each call starts,
/// <see cref="ApiKey"/> (resolved at startup) is the last resort. Prices are USD per million tokens; a cache price left null is
/// the input price.
/// </summary>
public sealed record ReviewApiEndpoint(string Provider, string Dialect, string? BaseUrl, string Model, string? ApiKeyConfigKey)
{
    public string? ApiKey { get; init; }
    public int MaxOutputTokens { get; init; }
    public string? Effort { get; init; }
    public string? AuthScheme { get; init; }
    public string? ApiVersion { get; init; }
    public bool? ProxyMetadata { get; init; }
    public decimal InputPricePerMillionUsd { get; init; }
    public decimal OutputPricePerMillionUsd { get; init; }
    public decimal? CacheReadPricePerMillionUsd { get; init; }
    public decimal? CacheWritePricePerMillionUsd { get; init; }

    /// <summary>The price-table cost of <paramref name="usage"/>: uncached, cache-write and cache-read input each at its own rate.</summary>
    public decimal Price(DecisionUsage usage) => ReviewTokenPricing.Price(usage, InputPricePerMillionUsd, OutputPricePerMillionUsd,
        CacheReadPricePerMillionUsd, CacheWritePricePerMillionUsd);

    /// <summary>Never prints the key.</summary>
    public override string ToString() => $"{Dialect} {BaseUrl} {Model}";
}

/// <summary>
/// GitHub #173 (and #171): a price table over the full usage split: uncached input at the input rate, cache writes and cache
/// reads at their own rates (the input rate when none is set, as before), output (thinking included) at the output rate.
/// </summary>
public static class ReviewTokenPricing
{
    public static decimal Price(DecisionUsage usage, decimal input, decimal output, decimal? cacheRead, decimal? cacheWrite) =>
        (usage.UncachedInputTokens * input + usage.CacheWriteTokens * (cacheWrite ?? input) + usage.CacheReadTokens * (cacheRead ?? input)
         + usage.OutputTokens * output) / 1_000_000m;
}

/// <summary>
/// GitHub #173: one part of the reviewer's first user message. <see cref="CacheBreakpoint"/> ends a cacheable prefix: the
/// <c>anthropic-messages</c> dialect puts a <c>cache_control</c> breakpoint on it; <c>openai-chat</c> providers cache by prefix,
/// so the parts are joined as they are.
/// </summary>
public sealed record ReviewApiSegment(string Text, bool CacheBreakpoint = false)
{
    /// <summary>
    /// GitHub #162 follow-up: the part goes in the system text (<c>anthropic-messages</c>: a system block after the system prompt, with
    /// its breakpoint), so the shared prefix is its own cached block; <c>openai-chat</c> joins the parts into the user message as before.
    /// </summary>
    public bool System { get; init; }
}

/// <summary>GitHub #173: a tool the model may call; <see cref="InputSchemaJson"/> is its JSON schema.</summary>
public sealed record ReviewApiTool(string Name, string Description, string InputSchemaJson);

/// <summary>GitHub #173: one tool call the model made: its id, the tool and its arguments as JSON.</summary>
public sealed record ReviewApiToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>GitHub #173: what Antiphon answered one tool call with.</summary>
public sealed record ReviewApiToolResult(string CallId, string Content, bool IsError = false);

/// <summary>
/// GitHub #173: one finished tool turn: the assistant message exactly as the provider sent it (replayed unchanged, thinking
/// blocks included) and the results Antiphon returned for its tool calls.
/// </summary>
public sealed record ReviewApiTurn(string AssistantMessageJson, IReadOnlyList<ReviewApiToolResult> Results);

/// <summary>GitHub #173: one request: the system text, the first user message's parts, the tools (none: no tool loop) and the turns so far.</summary>
public sealed record ReviewApiRequest(ReviewApiEndpoint Endpoint, string System, IReadOnlyList<ReviewApiSegment> User,
    IReadOnlyList<ReviewApiTool> Tools, IReadOnlyList<ReviewApiTurn> Turns)
{
    /// <summary>
    /// GitHub #162 follow-up: extra request headers, such as the cache affinity key (<c>Review:Reviewers:CacheAffinity</c>) a
    /// load-balancing gateway routes on; a header the credential already sets is kept. Null or empty: none.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>Observe the first submitted user block after successful transport. Never sent to the model.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<string, Task>? OnSubmitted { get; init; }
}

/// <summary>
/// GitHub #173: one answer: its text, the tool calls it asks for (empty: a final answer), the stop reason, the usage split, the
/// cost and where it came from (<see cref="ProxyCostSource"/>: the proxy's <c>x-litellm-response-cost</c> header, else
/// <see cref="PriceTableCostSource"/>), the model that served it and the assistant message to replay.
/// </summary>
public sealed record ReviewApiResponse(string Text, IReadOnlyList<ReviewApiToolCall> ToolCalls, string? StopReason, DecisionUsage Usage,
    decimal CostUsd, string CostSource, string? ResolvedModel, string AssistantMessageJson)
{
    public const string ProxyCostSource = "proxy";
    public const string PriceTableCostSource = "price-table";
}
