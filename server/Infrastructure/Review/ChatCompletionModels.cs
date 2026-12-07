using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>
/// OpenAI-compatible chat completions over HTTP (review engine design 7.2), dialect <c>openai-chat</c>:
/// <c>POST {baseUrl}/v1/chat/completions</c> with a bearer key. The enterprise LiteLLM proxy takes the same
/// virtual key as Jev, so its provider names <c>Review:Secrets:JevApiKey</c> by default. The cost is the
/// proxy's <c>x-litellm-response-cost</c> header, else the provider's price table. The key is never logged.
/// </summary>
public sealed class OpenAiChatCompletionModel(HttpClient http, IOptions<ReviewCompletionSettings> settings) : ICompletionModel
{
    public const string CostHeader = "x-litellm-response-cost";

    public bool Serves(string dialect) => dialect.Equals(ReviewCompletionDialects.OpenAiChat, StringComparison.OrdinalIgnoreCase);

    public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct) =>
        SendAsync(http, CompletionHttp.Provider(settings.Value, options.ProviderId), options,
            request.Instructions, CompletionText.UserMessage(request), ct);

    internal static async Task<CompletionResult> SendAsync(HttpClient http, ReviewCompletionProvider provider,
        CompletionOptions options, string instructions, string userMessage, CancellationToken ct, bool requestLogprobs = false,
        bool decisionResponse = false)
    {
        // GitHub #157: the step's credential profile supplies the key, base URL and extra headers when it sets them.
        var credential = CompletionHttp.Credential(options.ProviderId, provider);
        if (string.IsNullOrWhiteSpace(credential.BaseUrl))
            throw CompletionHttp.NotConfigured(options.ProviderId, "has no base URL");
        if (string.IsNullOrWhiteSpace(credential.ApiKey))
            throw CompletionHttp.NotConfigured(options.ProviderId, "has no API key");
        var model = options.Model ?? provider.Model;
        if (string.IsNullOrWhiteSpace(model))
            throw CompletionHttp.NotConfigured(options.ProviderId, "names no model");

        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = instructions },
                new JsonObject { ["role"] = "user", ["content"] = userMessage }),
        };
        if (provider.MaxOutputTokens > 0)
            body["max_tokens"] = provider.MaxOutputTokens;
        if (requestLogprobs)
            body["logprobs"] = true;
        // GitHub #171: the call's ids in the body's metadata, which a LiteLLM proxy logs (and does not forward).
        CompletionHttp.AddProxyMetadata(body, provider.ProxyMetadata ?? !CompletionHttp.IsOpenAi(credential.BaseUrl));

        using var message = new HttpRequestMessage(HttpMethod.Post, ChatEndpoint(credential.BaseUrl))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        ReviewCredentialHttp.AddHeaders(message, credential.Headers);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey);

        var (root, response) = await CompletionHttp.SendAsync(http, message, ct, decisionResponse);
        using (response)
        {
            if (decisionResponse)
                DecisionResponseJson.CheckEnvelope(root);
            CompletionHttp.ReadResponseId(root);
            var choice = root["choices"] is JsonArray { Count: > 0 } choices ? choices[0] as JsonObject : null;
            if (choice is null)
                throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, "The response has no choices.");
            if (choice["message"] is not JsonObject answer)
                throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, "The response has no message object.");
            if (decisionResponse)
            {
                DecisionResponseJson.CheckOptionalKind(choice, "finish_reason", JsonValueKind.String);
                CheckContentParts(answer["content"]);
            }
            var text = Content(answer["content"]);
            if (string.Equals(choice["finish_reason"]?.GetValue<string>(), "length", StringComparison.Ordinal))
                throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, "The answer was cut off at the output limit.");
            if (string.IsNullOrWhiteSpace(text))
                throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, "The answer is empty.");

            var usage = CompletionHttp.OpenAiUsage(root["usage"]);
            var cost = CompletionHttp.ProxyCost(response) ?? CompletionHttp.PriceTable(usage, provider);
            var resolved = root["model"] is JsonValue m && m.TryGetValue<string>(out var name) ? name : model;
            return new CompletionResult(text, usage, cost, "actual", new DecisionServedBy(options.ProviderId, "Http", resolved))
            {
                TokenConfidence = requestLogprobs ? TokenConfidence(choice) : null,
            };
        }
    }

    private static void CheckContentParts(JsonNode? content)
    {
        if (content is not JsonArray parts)
            return; // The caller also accepts a plain string and rejects absent or unreadable content.

        foreach (var part in parts)
        {
            if (part is not JsonObject entry)
                throw DecisionResponseJson.Invalid("The response has an invalid message content part.");
            DecisionResponseJson.CheckOptionalKind(entry, "type", JsonValueKind.String);
            if ((entry["type"]?.GetValue<string>() is null or "text") && entry["text"]?.GetValueKind() != JsonValueKind.String)
                throw DecisionResponseJson.Invalid("The response has a text part without text.");
        }
    }

    private static double? TokenConfidence(JsonObject choice)
    {
        DecisionResponseJson.CheckOptionalKind(choice, "logprobs", JsonValueKind.Object);
        if (choice["logprobs"] is not JsonObject logprobs)
            return null;
        DecisionResponseJson.CheckOptionalKind(logprobs, "content", JsonValueKind.Array);
        if (logprobs["content"] is not JsonArray { Count: > 0 } tokens)
            return null;

        var mean = 0.0;
        var count = 0;
        foreach (var token in tokens)
        {
            if (token is not JsonObject entry || entry["logprob"] is not JsonValue value
                || !value.TryGetValue<double>(out var logprob))
                throw DecisionResponseJson.Invalid("The response has an invalid token log probability.");
            // -9999 is the API's sentinel for an unavailable token probability.
            if (!(logprob is > -9999 and <= 0))
                return null;

            mean += (logprob - mean) / ++count;
        }

        return Math.Exp(mean);
    }

    /// <summary><c>{root}/v1/chat/completions</c>; a root that already ends in <c>/v1</c> or the full path is accepted.</summary>
    public static Uri ChatEndpoint(string baseUrl)
    {
        var root = baseUrl.Trim().TrimEnd('/');
        if (root.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return new Uri(root, UriKind.Absolute);
        return new Uri(root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? root + "/chat/completions" : root + "/v1/chat/completions",
            UriKind.Absolute);
    }

    /// <summary>The message content: a string, or an array of parts whose text is joined.</summary>
    private static string? Content(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray parts => string.Concat(parts.OfType<JsonObject>()
            .Where(p => p["type"]?.GetValue<string>() is null or "text")
            .Select(p => p["text"] is JsonValue t && t.TryGetValue<string>(out var s) ? s : "")),
        _ => null,
    };
}

/// <summary>
/// The Anthropic Messages API over HTTP (review engine design 7.2), dialect <c>anthropic-messages</c>:
/// <c>POST {baseUrl}/v1/messages</c> with <c>x-api-key</c> (or a bearer token for a gateway) and
/// <c>anthropic-version</c>. The default model is Claude Haiku 5.5. The answer is the text blocks;
/// a refusal or an answer cut off at <c>max_tokens</c> is a schema failure, so the chain moves on. The
/// cost is a proxy's <c>x-litellm-response-cost</c> header, else the provider's price table (GitHub #173). The key is never logged.
/// </summary>
public sealed class AnthropicMessagesCompletionModel(HttpClient http, IOptions<ReviewCompletionSettings> settings) : ICompletionModel
{
    public const string DefaultBaseUrl = "https://api.anthropic.com";
    public const string DefaultApiVersion = "2026-10-21";
    public const int DefaultMaxTokens = 16_000;

    public bool Serves(string dialect) => dialect.Equals(ReviewCompletionDialects.AnthropicMessages, StringComparison.OrdinalIgnoreCase);

    public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct) =>
        SendAsync(http, CompletionHttp.Provider(settings.Value, options.ProviderId), options,
            request.Instructions, CompletionText.UserMessage(request), ct);

    internal static async Task<CompletionResult> SendAsync(HttpClient http, ReviewCompletionProvider provider,
        CompletionOptions options, string instructions, string userMessage, CancellationToken ct, bool decisionResponse = false)
    {
        // GitHub #157: the step's credential profile supplies the key, base URL and extra headers when it sets them.
        var credential = CompletionHttp.Credential(options.ProviderId, provider);
        if (string.IsNullOrWhiteSpace(credential.ApiKey))
            throw CompletionHttp.NotConfigured(options.ProviderId, "has no API key");
        var model = options.Model ?? provider.Model;
        if (string.IsNullOrWhiteSpace(model))
            throw CompletionHttp.NotConfigured(options.ProviderId, "names no model");

        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = provider.MaxOutputTokens > 0 ? provider.MaxOutputTokens : DefaultMaxTokens,
            ["system"] = instructions,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = userMessage }),
        };
        if (!string.IsNullOrWhiteSpace(provider.Effort))
            body["output_config"] = new JsonObject { ["effort"] = provider.Effort.Trim().ToLowerInvariant() };
        // GitHub #171: the Messages API's metadata takes a user id only, so the call's ids go in it only when a gateway asks.
        CompletionHttp.AddProxyMetadata(body, provider.ProxyMetadata ?? false);

        using var message = new HttpRequestMessage(HttpMethod.Post, MessagesEndpoint(credential.BaseUrl))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        ReviewCredentialHttp.AddHeaders(message, credential.Headers);
        if (string.Equals(provider.AuthScheme, "bearer", StringComparison.OrdinalIgnoreCase))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey);
        else
        {
            message.Headers.Remove("x-api-key");
            message.Headers.TryAddWithoutValidation("x-api-key", credential.ApiKey);
        }
        message.Headers.TryAddWithoutValidation("anthropic-version", string.IsNullOrWhiteSpace(provider.ApiVersion) ? DefaultApiVersion : provider.ApiVersion);

        var (root, response) = await CompletionHttp.SendAsync(http, message, ct, decisionResponse);
        using (response)
        {
            if (decisionResponse)
            {
                DecisionResponseJson.CheckEnvelope(root, anthropic: true);
                CheckDecisionContent(root);
            }
            CompletionHttp.ReadResponseId(root);
            var stop = root["stop_reason"] is JsonValue s && s.TryGetValue<string>(out var reason) ? reason : null;
            if (stop == "refusal")
            {
                var category = root["stop_details"]?["category"] is JsonValue c && c.TryGetValue<string>(out var cat) ? cat : "unspecified";
                throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, $"The model declined the request ({category}).");
            }

            if (stop == "max_tokens")
                throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, "The answer was cut off at max_tokens.");
            var text = root["content"] is JsonArray blocks
                ? string.Concat(blocks.OfType<JsonObject>()
                    .Where(b => b["type"]?.GetValue<string>() == "text")
                    .Select(b => b["text"] is JsonValue t && t.TryGetValue<string>(out var part) ? part : ""))
                : null;
            if (string.IsNullOrWhiteSpace(text))
                throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, "The answer has no text.");

            // GitHub #171: the input is all of it (uncached, cache writes and cache reads), with the cached shares kept apart.
            // GitHub #173: with the thinking share of the output, and the proxy's cost header ahead of the (split) price table.
            var usage = CompletionHttp.AnthropicUsage(root["usage"]);
            var resolved = root["model"] is JsonValue m && m.TryGetValue<string>(out var name) ? name : model;
            return new CompletionResult(text, usage, CompletionHttp.ProxyCost(response) ?? CompletionHttp.PriceTable(usage, provider), "actual",
                new DecisionServedBy(options.ProviderId, "Http", resolved));
        }
    }

    private static void CheckDecisionContent(JsonObject root)
    {
        DecisionResponseJson.CheckOptionalKind(root, "stop_reason", JsonValueKind.String);
        DecisionResponseJson.CheckOptionalKind(root, "stop_details", JsonValueKind.Object);
        if (root["stop_details"] is JsonObject details)
            DecisionResponseJson.CheckOptionalKind(details, "category", JsonValueKind.String);
        if (root["content"] is not JsonArray blocks)
            return; // The caller rejects absent or unreadable content.

        foreach (var block in blocks)
        {
            if (block is not JsonObject entry || entry["type"]?.GetValueKind() != JsonValueKind.String)
                throw DecisionResponseJson.Invalid("The response has an invalid message content block.");
            if (entry["type"]!.GetValue<string>() == "text" && entry["text"]?.GetValueKind() != JsonValueKind.String)
                throw DecisionResponseJson.Invalid("The response has a text block without text.");
        }
    }

    /// <summary><c>{root}/v1/messages</c>; a root that already ends in <c>/v1</c> is accepted.</summary>
    public static Uri MessagesEndpoint(string? baseUrl)
    {
        var root = (string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim()).TrimEnd('/');
        if (root.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase))
            return new Uri(root, UriKind.Absolute);
        return new Uri(root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? root + "/messages" : root + "/v1/messages", UriKind.Absolute);
    }
}

/// <summary>What the HTTP completion adapters share: the provider lookup, the send, error mapping and the price table.</summary>
internal static class CompletionHttp
{
    public static ReviewCompletionProvider Provider(ReviewCompletionSettings settings, string providerId) =>
        settings.Providers.TryGetValue(providerId, out var provider)
            ? provider
            : throw NotConfigured(providerId, "is not configured (Review:Completions:Providers)");

    public static CompletionProviderException NotConfigured(string providerId, string what) =>
        new(DecisionFailureKind.NotConfigured, $"Completion provider '{providerId}' {what}.");

    /// <summary>
    /// GitHub #157: the provider's credentials under the step's credential profile. A profile past its spend cap refuses the
    /// call before anything is sent: a rejection, so the chain fails loudly instead of trying the next provider on the same budget.
    /// </summary>
    public static ReviewCredentialHttp.Effective Credential(string providerId, ReviewCompletionProvider provider)
    {
        var credential = ReviewCredentialHttp.For(providerId, provider.ApiKey, provider.BaseUrl, provider.ApiKeyConfigKey);
        if (credential.Refusal is { } refusal)
            throw new CompletionProviderException(DecisionFailureKind.Rejected, refusal) { PublicDiagnostic = refusal };
        return credential;
    }

    /// <summary>Sends the request and returns the JSON body, with strict wire validation for decisions.</summary>
    public static async Task<(JsonObject Root, HttpResponseMessage Response)> SendAsync(HttpClient http, HttpRequestMessage message,
        CancellationToken ct, bool decisionResponse = false)
    {
        var capture = ReviewModelCallCapture.Current;
        if (capture is not null)
        {
            capture.Input = await message.Content!.ReadAsStringAsync(ct);
            capture.Credential = message.Headers.Authorization?.Parameter
                ?? (message.Headers.TryGetValues("x-api-key", out var keys) ? keys.FirstOrDefault() : null);
        }
        AddCallIdHeader(message);

        using var budget = decisionResponse ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        budget?.CancelAfter(http.Timeout);
        var token = budget?.Token ?? ct;
        var readMode = decisionResponse ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, readMode, token);
            ReadCallIdHeader(response);
        }
        catch (HttpRequestException ex)
        {
            throw new CompletionProviderException(DecisionFailureKind.Unavailable, $"Transport failure: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CompletionProviderException(DecisionFailureKind.Timeout, "The HTTP client timed out.");
        }

        string body;
        try
        {
            body = decisionResponse && response.IsSuccessStatusCode
                ? await DecisionResponseJson.ReadBodyAsync(response.Content, token)
                : await response.Content.ReadAsStringAsync(token);
        }
        catch (HttpRequestException ex)
        {
            response.Dispose();
            throw new CompletionProviderException(DecisionFailureKind.Unavailable, $"Transport failure: {ex.Message}");
        }
        catch (OperationCanceledException) when (decisionResponse && !ct.IsCancellationRequested)
        {
            response.Dispose();
            throw new CompletionProviderException(DecisionFailureKind.Timeout, "The HTTP client timed out.");
        }
        catch
        {
            response.Dispose();
            throw;
        }

        var status = (int)response.StatusCode;
        if (capture is not null)
        {
            capture.HttpStatus = status;
            capture.HttpBody = body;
        }
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            // GitHub #169: the body's known error token (never its text) rides on the call record and its trace span.
            var reason = DecisionErrorReason.From(status, body);
            // GitHub #168: a 413, or a 400/422 that says the input is over the model's context, is too large: splittable by a batching caller.
            if (DecisionTooLarge.Is(status, body))
            {
                var tooLarge = DecisionTooLarge.Diagnostic(body);
                throw new CompletionProviderException(DecisionFailureKind.TooLarge, $"HTTP {status}: {tooLarge}", status)
                {
                    PublicDiagnostic = tooLarge,
                    ErrorReason = reason,
                };
            }
            throw new CompletionProviderException(Classify(status), $"HTTP {status}: {ErrorText(body)}", status) { ErrorReason = reason };
        }

        try
        {
            if (decisionResponse)
                return (DecisionResponseJson.ReadObject(body), response);
            if (JsonNode.Parse(body) is JsonObject root)
                return (root, response);
        }
        catch (JsonException ex)
        {
            response.Dispose();
            throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, $"The response is not JSON: {ex.Message}");
        }
        catch (DecisionProviderException)
        {
            response.Dispose();
            throw;
        }

        response.Dispose();
        throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, "The response is not a JSON object.");
    }

    /// <summary>
    /// Design 7.4: 429/529 back off then fall back; 400/401/402/403/404/415/422 fail loudly; a timeout or 5xx falls back. GitHub #168:
    /// 413 is too large (it fails loudly too, with its own kind).
    /// </summary>
    public static DecisionFailureKind Classify(int status) => status switch
    {
        429 or 529 => DecisionFailureKind.RateLimited,
        413 => DecisionFailureKind.TooLarge,
        400 or 401 or 402 or 403 or 404 or 415 or 422 => DecisionFailureKind.Rejected,
        408 or 504 => DecisionFailureKind.Timeout,
        _ => DecisionFailureKind.Unavailable,
    };

    /// <summary>The <c>{"error":{"message"}}</c> envelope (OpenAI, LiteLLM and Anthropic all use it) or the first 300 characters.</summary>
    public static string ErrorText(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject root && root["error"] is JsonObject error && error["message"] is JsonValue text)
                return text.ToString();
        }
        catch (JsonException)
        {
        }
        catch (InvalidOperationException)
        {
            return "Provider diagnostic omitted.";
        }

        return body.Length <= 300 ? body : body[..300];
    }

    public static long Long(JsonNode? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<long>(out var n) ? n : 0;

    /// <summary>
    /// GitHub #171: an OpenAI-style <c>usage</c> (prompt and completion tokens, also as LiteLLM and System One report it) with
    /// its cached share (<c>prompt_tokens_details.cached_tokens</c>, or the Anthropic-style cache fields a proxy passes on)
    /// and its reasoning share (<c>completion_tokens_details.reasoning_tokens</c>).
    /// </summary>
    public static DecisionUsage OpenAiUsage(JsonNode? usage)
    {
        long First(params string[] names)
        {
            foreach (var name in names)
                if (Long(usage, name) is > 0 and var n)
                    return n;
            return 0;
        }

        var cached = Long(usage?["prompt_tokens_details"], "cached_tokens");
        return new DecisionUsage(First("prompt_tokens", "input_tokens"), First("completion_tokens", "output_tokens"))
        {
            CacheReadTokens = cached > 0 ? cached : Long(usage, "cache_read_input_tokens"),
            CacheWriteTokens = Long(usage, "cache_creation_input_tokens"),
            ThinkingTokens = Long(usage?["completion_tokens_details"], "reasoning_tokens"),
        };
    }

    /// <summary>True for OpenAI's own API host, which refuses <c>metadata</c> unless completions are stored.</summary>
    public static bool IsOpenAi(string? baseUrl) =>
        Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri) && uri.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>GitHub #171: the call's ids as the body's <c>metadata</c>, when <paramref name="send"/> and a call is being recorded.</summary>
    public static void AddProxyMetadata(JsonObject body, bool send)
    {
        if (!send || ReviewModelCallCapture.Current is not { CallId: var id } capture || id == Guid.Empty)
            return;
        var metadata = new JsonObject();
        foreach (var (key, value) in capture.ProxyMetadata())
            metadata[key] = value;
        body["metadata"] = metadata;
    }

    /// <summary>GitHub #171: Antiphon's call id as <c>x-litellm-call-id</c>, so the proxy's logs name the same call.</summary>
    public static void AddCallIdHeader(HttpRequestMessage message)
    {
        if (ReviewModelCallCapture.Current is { CallId: var id } && id != Guid.Empty)
        {
            message.Headers.Remove(ReviewModelCallCapture.CallIdHeader);
            message.Headers.TryAddWithoutValidation(ReviewModelCallCapture.CallIdHeader, id.ToString("D"));
        }
    }

    /// <summary>GitHub #171: the proxy's call id from the response's <c>x-litellm-call-id</c> header, when it sends one.</summary>
    public static void ReadCallIdHeader(HttpResponseMessage response)
    {
        if (ReviewModelCallCapture.Current is { } capture
            && response.Headers.TryGetValues(ReviewModelCallCapture.CallIdHeader, out var values)
            && values.FirstOrDefault() is { Length: > 0 and <= 200 } id)
            capture.ProviderCallId = id;
    }

    /// <summary>GitHub #171: the response body's <c>id</c> as the provider's call id, when no proxy header named one.</summary>
    public static void ReadResponseId(JsonObject root)
    {
        if (ReviewModelCallCapture.Current is { ProviderCallId: null } capture
            && root["id"] is JsonValue value && value.TryGetValue<string>(out var id) && id is { Length: > 0 and <= 200 })
            capture.ProviderCallId = id;
    }

    /// <summary>GitHub #173: the price table over the usage split (cache reads and writes at their own rates when set, else the input rate).</summary>
    public static decimal PriceTable(DecisionUsage usage, ReviewCompletionProvider provider) =>
        ReviewTokenPricing.Price(usage, provider.InputPricePerMillionUsd, provider.OutputPricePerMillionUsd,
            provider.CacheReadPricePerMillionUsd, provider.CacheWritePricePerMillionUsd);

    /// <summary>GitHub #173: the proxy's <c>x-litellm-response-cost</c> header, when the response carries a number there.</summary>
    public static decimal? ProxyCost(HttpResponseMessage response) =>
        response.Headers.TryGetValues(OpenAiChatCompletionModel.CostHeader, out var values)
        && decimal.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cost)
            ? cost
            : null;

    /// <summary>
    /// GitHub #171 / #173: an Anthropic Messages <c>usage</c>: the input is all of it (uncached, cache writes and cache reads) with
    /// the cached shares apart, and the output's thinking share (<c>output_tokens_details.thinking_tokens</c>) when reported.
    /// </summary>
    public static DecisionUsage AnthropicUsage(JsonNode? usage)
    {
        long fresh = Long(usage, "input_tokens"), write = Long(usage, "cache_creation_input_tokens"), read = Long(usage, "cache_read_input_tokens");
        return new DecisionUsage(fresh + write + read, Long(usage, "output_tokens"))
        {
            CacheReadTokens = read,
            CacheWriteTokens = write,
            ThinkingTokens = Long(usage?["output_tokens_details"], "thinking_tokens"),
        };
    }
}
