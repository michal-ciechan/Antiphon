namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// One provider of typed decisions (review engine design 7.1): Jev System One over HTTP, or a
/// standing seat answering <c>decision-request/1</c>. Callers name a chain, never a provider;
/// <c>DecisionChain</c> picks the entries and the implementation that serves each one's dialect.
/// </summary>
public interface IDecisionModel
{
    /// <summary>True when this implementation serves a provider of <paramref name="dialect"/>.</summary>
    bool Serves(string dialect);

    /// <summary>
    /// Answers the questions. Throws <see cref="DecisionProviderException"/> for every failure, with
    /// the kind that decides fallback (design 7.4).
    /// </summary>
    Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct);
}

public enum DecisionQuestionKind
{
    /// <summary>Yes/no: the answer is the probability of yes.</summary>
    Noul,
    Choice,
    Score,
}

/// <summary>A choice value or a score level label, with an optional description (ABF 7.2, OQ-3).</summary>
public sealed record DecisionOption(string Value, string? Description = null);

public sealed record DecisionQuestion(string Name, DecisionQuestionKind Kind, string Instructions, IReadOnlyList<DecisionOption> Options)
{
    public static DecisionQuestion Noul(string name, string instructions) => new(name, DecisionQuestionKind.Noul, instructions, []);
}

/// <summary>One shared state and named questions (Jev System One shape).</summary>
public sealed record DecisionRequest(string State, IReadOnlyList<DecisionQuestion> Questions)
{
    /// <summary>
    /// GitHub #156: which sample of a multi-sample question this request is: 0 for the normal (first) call, k for the k-th
    /// extra sample. It is never sent to a model; it enters the model-call cache key when above 0, so each sample is its own
    /// cache entry (a replay repeats the same samples) and an extra sample is never served the first sample's answer.
    /// </summary>
    public int Sample { get; init; }
}

/// <summary>The chain entry being tried: its provider id, the model to ask for, and its time budget.</summary>
public sealed record DecisionOptions(string ProviderId, string? Model = null, TimeSpan? Timeout = null)
{
    // The chain passes a deadline-linked token to the model. Keep the original cancellation
    // available when a response status is already known and only its diagnostic is optional.
    internal CancellationToken? CallerCancellationToken { get; init; }
}

public sealed record DecisionServedBy(string Provider, string Transport, string ResolvedModel);

/// <summary>
/// One answer. <see cref="Value"/> is the choice value or level label; for <c>noul</c> it is
/// <c>yes</c> or <c>no</c> and <see cref="Probabilities"/> holds the probability of each.
/// </summary>
public sealed record DecisionAnswer(
    string Name,
    DecisionQuestionKind Kind,
    string? Value,
    double? Confidence,
    IReadOnlyDictionary<string, double>? Probabilities,
    bool Refused,
    DecisionServedBy? ServedBy = null);

/// <summary>
/// One call's tokens. <see cref="InputTokens"/> is all input, cached included; GitHub #171: the cached shares are apart
/// (<see cref="CacheReadTokens"/>, <see cref="CacheWriteTokens"/>), so the uncached input is what is left
/// (<see cref="UncachedInputTokens"/>), and <see cref="ThinkingTokens"/> is the share of the output spent thinking, when the
/// provider reports it.
/// </summary>
public sealed record DecisionUsage(long InputTokens, long OutputTokens)
{
    public long CacheReadTokens { get; init; }
    public long CacheWriteTokens { get; init; }
    public long ThinkingTokens { get; init; }

    public long UncachedInputTokens => Math.Max(0, InputTokens - CacheReadTokens - CacheWriteTokens);
}

/// <summary>
/// A provider's answers. <see cref="CostBasis"/> is <c>actual</c> for HTTP and <c>api-equivalent</c>
/// for seats (D-20).
/// </summary>
public sealed record DecisionResult(
    IReadOnlyDictionary<string, DecisionAnswer> Answers,
    DecisionUsage Usage,
    decimal CostUsd,
    string CostBasis,
    DecisionServedBy ServedBy)
{
    /// <summary>
    /// GitHub #152 follow-up: where <see cref="CostUsd"/> came from (<c>cli</c>, <c>price-table</c>, <c>mixed</c>, <c>unpriced</c>)
    /// and which table priced it (<see cref="ReviewPricedCost"/>); null when the dialect does not say (HTTP dialects).
    /// </summary>
    public string? CostSource { get; init; }

    /// <inheritdoc cref="CostSource"/>
    public string? CostTable { get; init; }
}

/// <summary>What went wrong with one provider call; decides fallback versus failing loudly (design 7.4).</summary>
public enum DecisionFailureKind
{
    /// <summary>The provider has no endpoint, key or implementation. Fall back.</summary>
    NotConfigured,

    /// <summary>429 or 529. Back off once, then fall back.</summary>
    RateLimited,

    /// <summary>The call ran out of time. Fall back.</summary>
    Timeout,

    /// <summary>A 5xx or a transport failure. Fall back.</summary>
    Unavailable,

    /// <summary>The response did not have the expected shape. Fall back.</summary>
    SchemaFailure,

    /// <summary>400/401/403/422 (and 415): our request or credentials are wrong. Fail loudly.</summary>
    Rejected,

    /// <summary>
    /// GitHub #168: 413, or a 400/422 whose body says the input is over the model's limit (<c>max_tokens_exceeded</c>,
    /// <c>context_length_exceeded</c>, "maximum context length"). The chain fails like <see cref="Rejected"/>, but a caller that
    /// batches questions can split the request and ask again.
    /// </summary>
    TooLarge,
}

/// <summary>GitHub #168: reads a provider's error body for a "the input is too large" rejection.</summary>
public static class DecisionTooLarge
{
    private static readonly string[] Markers =
        ["max_tokens_exceeded", "context_length_exceeded", "maximum context length", "prompt is too long"];

    /// <summary>The marker the body carries (a fixed string, safe to publish), or null.</summary>
    public static string? Marker(string? body) =>
        body is null ? null : Markers.FirstOrDefault(marker => body.Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>413 always; 400 and 422 when the body names a too-large input.</summary>
    public static bool Is(int status, string? body) => status == 413 || (status is 400 or 422 && Marker(body) is not null);

    /// <summary>A fixed, publishable diagnostic for a too-large rejection.</summary>
    public static string Diagnostic(string? body) =>
        $"The request is too large for the provider ({Marker(body) ?? "413 payload too large"}).";

    /// <summary>True for a failure that fails a chain loudly: a rejection, too large or not.</summary>
    public static bool FailsLoudly(DecisionFailureKind? kind) => kind is DecisionFailureKind.Rejected or DecisionFailureKind.TooLarge;
}

/// <summary>
/// GitHub #169: a provider's HTTP error body read as one enumerated reason token. Only fixed tokens are matched, so the
/// result never carries the body's own text: a body naming none of them reads <see cref="Unknown"/>.
/// </summary>
public static class DecisionErrorReason
{
    public const string MaxTokensExceeded = "max_tokens_exceeded";
    public const string ContextLengthExceeded = "context_length_exceeded";
    public const string InvalidApiKey = "invalid_api_key";
    public const string AuthenticationError = "authentication_error";
    public const string PermissionDenied = "permission_denied";
    public const string InsufficientQuota = "insufficient_quota";
    public const string RateLimit = "rate_limit";
    public const string Overloaded = "overloaded";
    public const string ModelNotFound = "model_not_found";
    public const string ContentFilter = "content_filter";
    public const string InvalidRequest = "invalid_request_error";
    public const string Unknown = "unknown";

    // Each marker the body may carry and the token it reads as, the most specific first (LiteLLM wraps an upstream
    // max_tokens_exceeded inside an invalid_request_error).
    private static readonly (string Marker, string Token)[] Markers =
    [
        ("max_tokens_exceeded", MaxTokensExceeded),
        ("context_length_exceeded", ContextLengthExceeded),
        ("maximum context length", ContextLengthExceeded),
        ("prompt is too long", ContextLengthExceeded),
        ("invalid_api_key", InvalidApiKey),
        ("insufficient_quota", InsufficientQuota),
        ("rate_limit", RateLimit),
        ("model_not_found", ModelNotFound),
        ("content_policy_violation", ContentFilter),
        ("content_filter", ContentFilter),
        ("authentication_error", AuthenticationError),
        ("permission_error", PermissionDenied),
        ("permission_denied", PermissionDenied),
        ("overloaded_error", Overloaded),
        ("invalid_request_error", InvalidRequest),
    ];

    /// <summary>Every token <see cref="From"/> can return.</summary>
    public static IReadOnlyList<string> Known { get; } = Markers.Select(m => m.Token).Append(Unknown).Distinct().ToArray();

    /// <summary>
    /// The token an HTTP <paramref name="status"/> and its error <paramref name="body"/> name (a fixed string, safe to
    /// publish): the first known marker in the body, else 429 as <see cref="RateLimit"/> and 529 as <see cref="Overloaded"/>,
    /// else <see cref="Unknown"/>.
    /// </summary>
    public static string From(int status, string? body)
    {
        if (body is not null)
        {
            foreach (var (marker, token) in Markers)
            {
                if (body.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return token;
            }
        }
        return status switch
        {
            429 => RateLimit,
            529 => Overloaded,
            _ => Unknown,
        };
    }

    /// <summary>The reason a failed call records: the provider's, else one read from its status alone; null without a status.</summary>
    public static string? Of(int? status, string? reason) => reason ?? (status is { } code ? From(code, null) : null);
}

public sealed class DecisionProviderException(DecisionFailureKind kind, string message, int? statusCode = null)
    : Exception(message)
{
    public DecisionFailureKind Kind { get; } = kind;
    public int? StatusCode { get; } = statusCode;
    /// <summary>A provider can charge for a successful HTTP response even when it contains no usable decision.</summary>
    public decimal CostUsd { get; init; }
    /// <summary>An explicitly sanitized diagnostic suitable for a review node summary.</summary>
    public string? PublicDiagnostic { get; init; }

    /// <summary>GitHub #169: the HTTP error body's reason token (<see cref="DecisionErrorReason"/>); null without an HTTP error.</summary>
    public string? ErrorReason { get; init; }
}
