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
        CompletionOptions options, string instructions, string userMessage, CancellationToken ct, bool requestLogprobs = false)
    {
        if (string.IsNullOrWhiteSpace(provider.BaseUrl))
            throw CompletionHttp.NotConfigured(options.ProviderId, "has no base URL");
        if (string.IsNullOrWhiteSpace(provider.ApiKey))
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

        using var message = new HttpRequestMessage(HttpMethod.Post, ChatEndpoint(provider.BaseUrl))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provider.ApiKey);

        var (root, reportedCost) = await CompletionHttp.SendAsync(http, message, ct);
        var reportedUsage = root["usage"] as JsonObject;
        var usage = new DecisionUsage(CompletionHttp.Long(reportedUsage, "prompt_tokens"), CompletionHttp.Long(reportedUsage, "completion_tokens"));
        var cost = reportedCost ?? CompletionHttp.PriceTable(usage, provider);
        var resolved = CompletionHttp.String(root["model"]) ?? model;
        var choice = root["choices"] is JsonArray { Count: > 0 } choices ? choices[0] as JsonObject : null;
        if (choice is null)
            throw SchemaFailure("The response has no choices.");

        var reason = CompletionHttp.String(choice["finish_reason"]);
        if (reason == "length")
            throw SchemaFailure("The answer was cut off at the output limit.");
        var answer = choice["message"] as JsonObject;
        var content = answer?["content"];
        if (reason is "content_filter" or "refusal" or "safety"
            || !string.IsNullOrWhiteSpace(CompletionHttp.String(answer?["refusal"]))
            || content is JsonArray parts && parts.OfType<JsonObject>().Any(part => CompletionHttp.String(part["type"]) == "refusal"))
            throw SchemaFailure("The provider filtered or refused the answer.");
        var text = Content(content);
        if (string.IsNullOrWhiteSpace(text))
            throw SchemaFailure("The answer is empty.");

        return new CompletionResult(text, usage, cost, "actual", new DecisionServedBy(options.ProviderId, "Http", resolved))
        {
            TokenConfidence = requestLogprobs ? TokenConfidence(choice) : null,
        };

        CompletionProviderException SchemaFailure(string diagnostic) =>
            new(DecisionFailureKind.SchemaFailure, diagnostic) { Usage = usage, CostUsd = cost, ResolvedModel = resolved };
    }

    private static double? TokenConfidence(JsonObject choice)
    {
        if (choice["logprobs"] is not JsonObject logprobs || logprobs["content"] is not JsonArray { Count: > 0 } tokens)
            return null;

        var mean = 0.0;
        var count = 0;
        foreach (var token in tokens)
        {
            // -9999 is the API's sentinel for an unavailable token probability.
            if (token is not JsonObject entry || entry["logprob"] is not JsonValue value
                || !value.TryGetValue<double>(out var logprob) || !(logprob is > -9999 and <= 0))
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
            .Where(p => p["type"] is null || CompletionHttp.String(p["type"]) == "text")
            .Select(p => CompletionHttp.String(p["text"]))),
        _ => null,
    };
}

/// <summary>
/// The Anthropic Messages API over HTTP (review engine design 7.2), dialect <c>anthropic-messages</c>:
/// <c>POST {baseUrl}/v1/messages</c> with <c>x-api-key</c> (or a bearer token for a gateway) and
/// <c>anthropic-version</c>. The default model is Claude Haiku 5.5. The answer is the text blocks;
/// a refusal or an answer cut off at <c>max_tokens</c> is a schema failure, so the chain moves on. The
/// cost is the proxy's reported cost when present, otherwise the provider's price table. The key is never logged.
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
        CompletionOptions options, string instructions, string userMessage, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(provider.ApiKey))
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

        using var message = new HttpRequestMessage(HttpMethod.Post, MessagesEndpoint(provider.BaseUrl))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (string.Equals(provider.AuthScheme, "bearer", StringComparison.OrdinalIgnoreCase))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provider.ApiKey);
        else
            message.Headers.TryAddWithoutValidation("x-api-key", provider.ApiKey);
        message.Headers.TryAddWithoutValidation("anthropic-version", string.IsNullOrWhiteSpace(provider.ApiVersion) ? DefaultApiVersion : provider.ApiVersion);

        var (root, reportedCost) = await CompletionHttp.SendAsync(http, message, ct);
        var u = root["usage"] as JsonObject;
        var usage = new DecisionUsage(
            CompletionHttp.Long(u, "input_tokens") + CompletionHttp.Long(u, "cache_creation_input_tokens") + CompletionHttp.Long(u, "cache_read_input_tokens"),
            CompletionHttp.Long(u, "output_tokens"));
        var cost = reportedCost ?? CompletionHttp.PriceTable(usage, provider);
        var resolved = CompletionHttp.String(root["model"]) ?? model;
        var stop = CompletionHttp.String(root["stop_reason"]);
        if (stop == "refusal")
        {
            var category = CompletionHttp.String((root["stop_details"] as JsonObject)?["category"]) ?? "unspecified";
            throw SchemaFailure($"The model declined the request ({category}).");
        }

        if (stop == "max_tokens")
            throw SchemaFailure("The answer was cut off at max_tokens.");
        var text = root["content"] is JsonArray blocks
            ? string.Concat(blocks.OfType<JsonObject>()
                .Where(b => CompletionHttp.String(b["type"]) == "text")
                .Select(b => CompletionHttp.String(b["text"])))
            : null;
        if (string.IsNullOrWhiteSpace(text))
            throw SchemaFailure("The answer has no text.");

        return new CompletionResult(text, usage, cost, "actual", new DecisionServedBy(options.ProviderId, "Http", resolved));

        CompletionProviderException SchemaFailure(string diagnostic) =>
            new(DecisionFailureKind.SchemaFailure, diagnostic) { Usage = usage, CostUsd = cost, ResolvedModel = resolved };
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

    /// <summary>Reads the reported cost before decoding the body so an unusable reply retains its charge.</summary>
    public static async Task<(JsonObject Root, decimal? ReportedCost)> SendAsync(HttpClient http, HttpRequestMessage message, CancellationToken ct)
    {
        var capture = ReviewModelCallCapture.Current;
        if (capture is not null)
        {
            capture.Input = await message.Content!.ReadAsStringAsync(ct);
            capture.Credential = message.Headers.Authorization?.Parameter
                ?? (message.Headers.TryGetValues("x-api-key", out var keys) ? keys.FirstOrDefault() : null);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new CompletionProviderException(DecisionFailureKind.Unavailable, $"Transport failure: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CompletionProviderException(DecisionFailureKind.Timeout, "The HTTP client timed out.");
        }

        using var ownedResponse = response;
        var reportedCost = response.Headers.TryGetValues(OpenAiChatCompletionModel.CostHeader, out var values)
            && decimal.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cost)
                ? (decimal?)cost
                : null;
        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException ex)
        {
            throw new CompletionProviderException(DecisionFailureKind.Unavailable, $"Transport failure: {ex.Message}")
                { CostUsd = reportedCost ?? 0m };
        }

        var status = (int)response.StatusCode;
        if (capture is not null)
        {
            capture.HttpStatus = status;
            capture.HttpBody = body;
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new CompletionProviderException(Classify(status), $"HTTP {status}: {ErrorText(body)}", status)
                { CostUsd = reportedCost ?? 0m };
        }

        try
        {
            if (JsonNode.Parse(body) is JsonObject root)
                return (root, reportedCost);
        }
        catch (JsonException ex)
        {
            throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, $"The response is not JSON: {ex.Message}", status)
                { CostUsd = reportedCost ?? 0m };
        }

        throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, "The response is not a JSON object.", status)
            { CostUsd = reportedCost ?? 0m };
    }

    /// <summary>Design 7.4: 429/529 back off then fall back; 400/401/402/403/404/413/415/422 fail loudly; a timeout or 5xx falls back.</summary>
    public static DecisionFailureKind Classify(int status) => status switch
    {
        429 or 529 => DecisionFailureKind.RateLimited,
        400 or 401 or 402 or 403 or 404 or 413 or 415 or 422 => DecisionFailureKind.Rejected,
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

        return body.Length <= 300 ? body : body[..300];
    }

    public static string? String(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static long Long(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<long>(out var n) ? n : 0;

    public static decimal PriceTable(DecisionUsage usage, ReviewCompletionProvider provider) =>
        (usage.InputTokens * provider.InputPricePerMillionUsd + usage.OutputTokens * provider.OutputPricePerMillionUsd) / 1_000_000m;
}
