namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// One provider of completions (review engine design 7.1): instructions over named inputs, answered
/// with an ABF document of the expected type, or free text. Callers name a chain, never a provider;
/// <c>CompletionChain</c> picks the entries and the implementation that serves each one's dialect.
/// </summary>
public interface ICompletionModel
{
    /// <summary>True when this implementation serves a provider of <paramref name="dialect"/>.</summary>
    bool Serves(string dialect);

    /// <summary>Completes the request. Throws <see cref="CompletionProviderException"/> for every failure.</summary>
    Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct);
}

/// <summary>One named input (ABF <c>completion-request/1</c> <c>input</c>, spec 7.4).</summary>
public sealed record CompletionInput(string Name, string Body, string? Title = null)
{
    public string? ArtifactSource { get; init; }
}

/// <summary>
/// <see cref="Expect"/> is the ABF type the answer must be (<c>decision-response/1.0</c>), or <c>text</c>.
/// </summary>
public sealed record CompletionRequest(string Instructions, IReadOnlyList<CompletionInput> Inputs, string Expect)
{
    public bool HasArtifactSources { get; init; }

    /// <summary>
    /// GitHub #150: who asked (for verify, <c>verify-&lt;runId&gt;-&lt;iteration&gt;</c>), for traces and artifacts only. It is
    /// metadata: never sent to the model and never part of the model-cache key, so the same request from another run
    /// is the same call.
    /// </summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// GitHub #218 (reopened): the time this one call may take on each provider of its chain, in place of the provider's own
    /// <c>TimeoutSeconds</c> (a deck call's <c>deck.timeoutSeconds</c>). Null keeps the provider's. Metadata: never sent to the model.
    /// </summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>
    /// GitHub #240: pictures sent with the request (a scenario step's screenshot). The HTTP dialects (OpenAI chat, Anthropic messages)
    /// attach them to the user message; the others answer from the text alone. Part of the cache key only when there are any.
    /// </summary>
    public IReadOnlyList<CompletionImage> Images { get; init; } = [];
}

/// <summary>GitHub #240: one picture of a request: its media type (<c>image/png</c>) and bytes.</summary>
public sealed record CompletionImage(string MediaType, byte[] Data)
{
    public string Base64 => Convert.ToBase64String(Data);

    public string Sha256 => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Data)).ToLowerInvariant();
}

public sealed record CompletionOptions(string ProviderId, string? Model = null, TimeSpan? Timeout = null);

/// <summary>GitHub #388 follow-up: one answer token: its text, its log probability (-9999: the API had none) and its UTF-8 byte count.</summary>
public sealed record CompletionTokenLogprob(string Token, double Logprob, int Bytes);

public sealed record CompletionResult(string Text, DecisionUsage Usage, decimal CostUsd, string CostBasis, DecisionServedBy ServedBy)
{
    /// <summary>
    /// GitHub #388 follow-up: the answer's tokens with their log probabilities, when the call asked for them (<c>openai-chat</c> with
    /// <c>UseTokenLogprobs</c>); null otherwise, or when the response did not give every token's.
    /// </summary>
    public IReadOnlyList<CompletionTokenLogprob>? TokenLogprobs { get; init; }

    /// <summary>
    /// GitHub #152 follow-up: where <see cref="CostUsd"/> came from (<c>cli</c>, <c>price-table</c>, <c>mixed</c>, <c>unpriced</c>)
    /// and which table priced it (<see cref="ReviewPricedCost"/>); null when the dialect does not say (HTTP dialects).
    /// </summary>
    public string? CostSource { get; init; }

    /// <inheritdoc cref="CostSource"/>
    public string? CostTable { get; init; }
}

/// <summary>What went wrong with one completion provider; the kind decides fallback as for decisions (design 7.4).</summary>
public sealed class CompletionProviderException(DecisionFailureKind kind, string message, int? statusCode = null)
    : Exception(message)
{
    public DecisionFailureKind Kind { get; } = kind;
    public int? StatusCode { get; } = statusCode;
    /// <summary>A provider can charge for a successful HTTP response even when it contains no usable answer.</summary>
    public decimal CostUsd { get; init; }
    /// <summary>An explicitly sanitized diagnostic suitable for a review node summary.</summary>
    public string? PublicDiagnostic { get; init; }

    /// <summary>GitHub #169: the HTTP error body's reason token (<see cref="DecisionErrorReason"/>); null without an HTTP error.</summary>
    public string? ErrorReason { get; init; }
}

/// <summary>
/// How a completion request reads as chat text, for the HTTP adapters and the delegate seat: each
/// input under its name, its body in a fence longer than any backtick run inside it, then what the
/// answer must be.
/// </summary>
public static class CompletionText
{
    /// <summary>The user turn: the inputs and the expected answer.</summary>
    public static string UserMessage(CompletionRequest request) => Inputs(request) + Expectation(request);

    public static string Inputs(CompletionRequest request) => RenderInputs(request, null);

    public static string RenderInputs(CompletionRequest request, List<ReviewPromptSpan>? spans)
    {
        var text = new System.Text.StringBuilder();
        foreach (var input in request.Inputs)
        {
            text.Append("## ").Append(input.Name);
            if (!string.IsNullOrWhiteSpace(input.Title))
                text.Append(" (").Append(input.Title.Trim()).Append(')');
            text.Append('\n');
            var fence = new string('`', Math.Max(3, LongestRun(input.Body, '`') + 1));
            text.Append(fence).Append('\n');
            var body = input.Body.TrimEnd();
            if (body.Length > 0)
                spans?.Add(new(input.ArtifactSource ?? "unknown-context", text.Length, body.Length));
            text.Append(body).Append('\n').Append(fence).Append("\n\n");
        }

        return text.ToString();
    }

    public static string Expectation(CompletionRequest request) =>
        string.Equals(request.Expect, "text", StringComparison.OrdinalIgnoreCase)
            ? "Answer in plain text."
            : $"Answer with one ABF {request.Expect} document as the instructions describe, not inside a code fence.";

    private static int LongestRun(string text, char c)
    {
        int longest = 0, run = 0;
        foreach (var ch in text)
        {
            run = ch == c ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }
}
