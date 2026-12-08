using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.TranscriptTrace;

namespace Antiphon.Server.Application.Review.Decisions;

/// <summary>GitHub #171: one call's tokens, split: uncached input, cache writes, cache reads, output and thinking.</summary>
public sealed record ReviewModelCallUsage(long InputTokens, long UncachedInputTokens, long CacheWriteTokens, long CacheReadTokens,
    long OutputTokens, long ThinkingTokens);

/// <summary>
/// GitHub #171: one model call's stored record (artifact part <c>call-{callId}</c>, beside the call's request
/// <c>call-{callId}-request</c> and response <c>call-{callId}-response</c> on the same execution attempt). <see cref="CallId"/>
/// is the id Antiphon generated and sent to the proxy (<c>x-litellm-call-id</c>); <see cref="ProviderCallId"/> is the provider's
/// or proxy's own (its <c>x-litellm-call-id</c> response header, else the response <c>id</c>, else a delegate task id).
/// <see cref="CallSequence"/> counts the transport calls of the execution from 0; <see cref="Entry"/> is the chain entry.
/// <see cref="Outcome"/> is <c>ok</c> or the failure (<c>rejected</c>, <c>rate-limited</c>, <c>schema-failure</c>, ...);
/// <see cref="ErrorClass"/> the failure kind, <see cref="ErrorReason"/> the #169 enumerated reason and
/// <see cref="ErrorMessage"/> the provider's message, redacted and capped (absent while pull request text is excluded).
/// </summary>
public sealed record ReviewModelCallRecord(
    string Schema,
    Guid CallId,
    Guid RunId,
    int Iteration,
    Guid ExecutionId,
    string? NodeId,
    int Attempt,
    int CallSequence,
    string? Chain,
    int? Entry,
    string Kind,
    string Provider,
    string Transport,
    string? Model,
    string? ResolvedModel,
    string? RequestPart,
    string? ResponsePart,
    ReviewModelCallUsage? Usage,
    decimal? CostUsd,
    string? CostBasis,
    string? ProviderCallId,
    string? CorrelationId,
    string Outcome,
    string Status,
    int? HttpStatus,
    string? ErrorClass,
    string? ErrorReason,
    string? ErrorMessage,
    DateTime StartedAt,
    double DurationMs,
    string? CliVersion,
    bool ExcludedPullRequestText)
{
    public const string SchemaName = "antiphon.model-call.v1";

    /// <summary>
    /// GitHub #152 follow-up: where <see cref="CostUsd"/> came from (<c>cli</c>, <c>price-table</c>, <c>mixed</c>, <c>unpriced</c>)
    /// and which table priced it (a <c>Review:Providers</c> table's name, or the CLI and version whose built-in table did); null when
    /// the provider did not say.
    /// </summary>
    public string? CostSource { get; init; }

    /// <inheritdoc cref="CostSource"/>
    public string? CostTable { get; init; }

    public static ReviewModelCallRecord? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ReviewModelCallRecord>(json, ReviewModelCallRecords.Json) is { Schema: SchemaName } record
                ? record
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>What <see cref="ReviewModelCallArtifacts"/> knows about a finished call when it writes the record.</summary>
internal sealed record ReviewModelCallRecordInput(Guid CallId, int Sequence, string Kind, string Provider, string Transport, string? Model,
    string? Chain, int? Entry, DateTime StartedAt, TimeSpan Duration, string Status, object? Result, string? Error, Exception? Failure,
    string? CorrelationId);

/// <summary>
/// GitHub #171: writes each model call's record, request and response as artifact parts on the call's execution attempt.
/// Text is redacted as retained transcripts are (the call's credential, secret-named JSON keys and secret patterns) and the
/// store caps each part at its size limit; retention follows <c>Review:Artifacts</c> like every other part. While pull request
/// text is excluded from retention, only the record is kept (no request, response or provider message).
/// </summary>
internal static class ReviewModelCallRecords
{
    public const int MaxErrorMessageChars = 2_000;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>True for a CLI <c>{"type":"system","subtype":"init"}</c> stream event.</summary>
    public static bool IsCliInit(string line)
    {
        if (!line.Contains("\"init\"", StringComparison.Ordinal) || !line.Contains("\"system\"", StringComparison.Ordinal))
            return false;
        try
        {
            return JsonNode.Parse(line) is JsonObject root && Text(root["type"]) == "system" && Text(root["subtype"]) == "init";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Writes the call's parts; returns the parts written (record last).</summary>
    public static async Task<IReadOnlyList<string>> WriteAsync(IReviewArtifactStore store, ReviewArtifactLocation location, int attempt,
        bool exclude, ReviewModelCallCapture capture, ReviewModelCallRecordInput call)
    {
        var written = new List<string>();
        string? requestPart = null, responsePart = null;
        if (!exclude && Request(capture) is { } request)
        {
            requestPart = ReviewArtifactParts.CallRequest(call.CallId);
            await store.WriteAsync(location, attempt, requestPart, Redact(request, capture.Credential), CancellationToken.None);
            written.Add(requestPart);
        }
        if (!exclude && Response(capture, call) is { } response)
        {
            responsePart = ReviewArtifactParts.CallResponse(call.CallId);
            await store.WriteAsync(location, attempt, responsePart, Redact(response, capture.Credential), CancellationToken.None);
            written.Add(responsePart);
        }

        var record = Record(location, attempt, exclude, capture, call, requestPart, responsePart);
        var recordPart = ReviewArtifactParts.CallRecord(call.CallId);
        await store.WriteAsync(location, attempt, recordPart, JsonSerializer.Serialize(record, Json), CancellationToken.None);
        written.Add(recordPart);
        return written;
    }

    internal static ReviewModelCallRecord Record(ReviewArtifactLocation location, int attempt, bool exclude, ReviewModelCallCapture capture,
        ReviewModelCallRecordInput call, string? requestPart, string? responsePart)
    {
        (DecisionUsage? Usage, decimal? Cost, string? Basis, string? Resolved) served = call.Result switch
        {
            DecisionResult decision => (decision.Usage, decision.CostUsd, decision.CostBasis, decision.ServedBy.ResolvedModel),
            CompletionResult completion => (completion.Usage, completion.CostUsd, completion.CostBasis, completion.ServedBy.ResolvedModel),
            _ => (null, null, null, null),
        };
        (DecisionFailureKind? Kind, int? Status, string? Reason) failed = call.Failure switch
        {
            DecisionProviderException ex => (ex.Kind, ex.StatusCode, ex.ErrorReason),
            CompletionProviderException ex => (ex.Kind, ex.StatusCode, ex.ErrorReason),
            _ => (null, null, null),
        };
        var (usage, cost, basis, resolved) = served;
        var (kind, status, reason) = failed;
        var httpStatus = status ?? (call.Failure is not null || capture.HttpStatus is >= 400 ? capture.HttpStatus : null);
        var outcome = call.Status switch
        {
            "cancelled" => "cancelled",
            "timed_out" => "timeout",
            "capped" => "capped",
            _ when kind is { } failure => Outcome(failure),
            "failed" => "failed",
            _ when call.Error is not null => Outcome(DecisionFailureKind.SchemaFailure),
            _ => "ok",
        };
        var errorClass = kind?.ToString()
            ?? (call.Failure is not null ? call.Failure.GetType().Name : call.Error is not null ? nameof(DecisionFailureKind.SchemaFailure) : null);
        var message = exclude || call.Error is null ? null : Cap(ReviewPromptArtifacts.Redact(call.Error, capture.Credential));
        return new ReviewModelCallRecord(ReviewModelCallRecord.SchemaName, call.CallId, location.RunId, location.Iteration, location.ExecutionId,
            location.NodeId, attempt, call.Sequence, call.Chain, call.Entry, call.Kind, call.Provider, call.Transport, call.Model, resolved,
            requestPart, responsePart,
            usage is null ? null : new ReviewModelCallUsage(usage.InputTokens, usage.UncachedInputTokens, usage.CacheWriteTokens,
                usage.CacheReadTokens, usage.OutputTokens, usage.ThinkingTokens),
            cost, basis, capture.ProviderCallId, call.CorrelationId, outcome, call.Status, httpStatus, errorClass,
            httpStatus is { } code && outcome != "ok" ? DecisionErrorReason.Of(code, reason) : reason,
            message, call.StartedAt, call.Duration.TotalMilliseconds, capture.CliVersion, exclude)
        {
            CostSource = call.Result switch { DecisionResult d => d.CostSource, CompletionResult c => c.CostSource, _ => null },
            CostTable = call.Result switch { DecisionResult d => d.CostTable, CompletionResult c => c.CostTable, _ => null },
        };
    }

    /// <summary>
    /// The request as sent: an HTTP call's exact body; a one-shot CLI call's prompt with the CLI's own <c>system</c>/<c>init</c>
    /// event (its tools, model and settings; the CLI does not print its system prompt) and version; a delegate's brief.
    /// </summary>
    internal static string? Request(ReviewModelCallCapture capture)
    {
        if (capture.Input is not { } input)
            return null;
        if (capture.CliOutput is null && capture.CliInitEvent is null)
            return input;

        var init = capture.CliInitEvent ?? Lines(capture.CliOutput?.Stdout).FirstOrDefault(IsCliInit);
        JsonNode? initNode = null;
        try
        {
            initNode = init is null ? null : JsonNode.Parse(init);
        }
        catch (JsonException)
        {
        }
        var request = new JsonObject
        {
            ["transport"] = "cli",
            ["cliVersion"] = capture.CliVersion,
            ["systemInit"] = initNode,
            ["systemPrompt"] = initNode?["system_prompt"]?.DeepClone(),
            ["prompt"] = input,
        };
        // GitHub #162 follow-up: the shared prefix the call appended to the CLI's system prompt, ahead of the prompt on stdin.
        if (capture.AppendSystemPrompt is { } appended)
            request["appendSystemPrompt"] = appended;
        return request.ToJsonString();
    }

    /// <summary>The raw response: the HTTP body (or error body), a CLI's <c>result</c> event (else its stdout), or the parsed answer.</summary>
    internal static string? Response(ReviewModelCallCapture capture, ReviewModelCallRecordInput call)
    {
        if (capture.HttpBody is { } body)
            return body;
        if (capture.CliOutput is { } cli)
            return Lines(cli.Stdout).LastOrDefault(IsCliResult) ?? (cli.Stdout.Length > 0 ? cli.Stdout : cli.Stderr is { Length: > 0 } err ? err : null);
        return call.Result switch
        {
            CompletionResult completion => completion.Text,
            null => call.Error,
            var other => JsonSerializer.Serialize(other, Json),
        };
    }

    private static bool IsCliResult(string line) =>
        line.Contains("\"result\"", StringComparison.Ordinal) && line.TrimStart().StartsWith('{')
        && TryType(line) == "result";

    private static string? TryType(string line)
    {
        try
        {
            return JsonNode.Parse(line) is JsonObject root ? Text(root["type"]) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Lines(string? text) =>
        string.IsNullOrEmpty(text) ? [] : text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0);

    /// <summary>
    /// The call's credential first, then as a transcript is: secret patterns and secret-named JSON keys. JSON is rewritten only
    /// when a key is masked, so a body with nothing to mask stays exactly as it was sent.
    /// </summary>
    internal static string Redact(string text, string? credential)
    {
        var safe = ReviewPromptArtifacts.Redact(text, credential);
        var trimmed = safe.TrimStart();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
            return safe;
        try
        {
            if (JsonNode.Parse(safe) is not { } node)
                return safe;
            var masked = ReviewCliTranscript.Redact(node);
            return JsonNode.DeepEquals(node, masked) ? safe : TranscriptContent.RedactJson(masked);
        }
        catch (JsonException)
        {
            return safe;
        }
    }

    private static string Cap(string text) => text.Length <= MaxErrorMessageChars ? text : TranscriptContent.Preview(text, MaxErrorMessageChars);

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

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
