using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Configuration;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>
/// GitHub #173: the <c>api</c> reviewer transport's model calls over HTTP, in either dialect. <c>anthropic-messages</c> sends the
/// first user message as text blocks with a <c>cache_control</c> breakpoint on each block the runner marks (the end of the shared
/// pack section, the end of the group's checks; GitHub #162 follow-up: a part the runner marks as system, the shared prefix, is a second
/// system block instead) and one rolling breakpoint on the latest tool results, so each tool turn reads the
/// conversation so far from the prompt cache; tools use <c>tool_use</c> / <c>tool_result</c> blocks, and an assistant turn is
/// replayed exactly as it came back. <c>openai-chat</c> sends the same text as one user message (providers cache it by prefix) and
/// tools as functions. Every call goes through the shared completion transport (GitHub #171: the call id header, the request and
/// response captured for the call's record, the provider's call id); the usage keeps the split (uncached, cache write, cache
/// read, output, thinking) and the cost is the proxy's <c>x-litellm-response-cost</c> header, else the endpoint's price table.
/// The key is read when the call starts (GitHub #158), from the step's credential profile (GitHub #157) or
/// <c>ApiKeyConfigKey</c>, and is never logged.
/// </summary>
public sealed class ReviewApiHttpModel : IReviewApiModel
{
    public const string ClientName = "review-api";

    private readonly Func<HttpClient> _client;
    private readonly IConfiguration? _configuration;

    public ReviewApiHttpModel(IHttpClientFactory clients, IConfiguration configuration)
        : this(() => clients.CreateClient(ClientName), configuration)
    {
    }

    internal ReviewApiHttpModel(Func<HttpClient> client, IConfiguration? configuration = null)
    {
        _client = client;
        _configuration = configuration;
    }

    public bool Serves(string dialect) => IsAnthropic(dialect) || IsOpenAi(dialect);

    public async Task<ReviewApiResponse> SendAsync(ReviewApiRequest request, CancellationToken ct)
    {
        var endpoint = request.Endpoint;
        var configured = string.IsNullOrWhiteSpace(endpoint.ApiKeyConfigKey) ? null : _configuration?[endpoint.ApiKeyConfigKey.Trim()];
        var credential = ReviewCredentialHttp.For(endpoint.Provider, string.IsNullOrEmpty(configured) ? endpoint.ApiKey : configured,
            endpoint.BaseUrl, endpoint.ApiKeyConfigKey);
        if (credential.Refusal is { } refusal)
            throw new CompletionProviderException(DecisionFailureKind.Rejected, refusal) { PublicDiagnostic = refusal };
        if (string.IsNullOrWhiteSpace(credential.ApiKey))
            throw NotConfigured(endpoint, "has no API key");
        if (string.IsNullOrWhiteSpace(endpoint.Model))
            throw NotConfigured(endpoint, "names no model");
        if (IsAnthropic(endpoint.Dialect))
            return await AnthropicAsync(_client(), request, credential, ct);
        if (IsOpenAi(endpoint.Dialect))
            return await OpenAiAsync(_client(), request, credential, ct);
        throw NotConfigured(endpoint, $"has dialect '{endpoint.Dialect}', which is not {ReviewCompletionDialects.AnthropicMessages} or {ReviewCompletionDialects.OpenAiChat}");
    }

    /// <summary>The Messages API body: system, the first user message's blocks with their breakpoints, the turns, tools and effort.</summary>
    internal static JsonObject AnthropicBody(ReviewApiRequest request)
    {
        var endpoint = request.Endpoint;
        const int maxBreakpoints = 4;
        var breakpoints = 0;
        var first = new JsonArray();
        // GitHub #162 follow-up: a system part (the shared prefix) is a system block after the system prompt, with its breakpoint, so it
        // is its own cached block that every reviewer group of the iteration sends byte for byte.
        var system = new JsonArray();
        if (!string.IsNullOrWhiteSpace(request.System))
            system.Add(new JsonObject { ["type"] = "text", ["text"] = request.System });
        foreach (var segment in request.User.Where(s => s.Text.Length > 0))
        {
            var block = new JsonObject { ["type"] = "text", ["text"] = segment.Text };
            // One breakpoint is kept back for the rolling one on the latest tool results.
            if (segment.CacheBreakpoint && breakpoints < maxBreakpoints - 1)
            {
                block["cache_control"] = Ephemeral();
                breakpoints++;
            }
            (segment.System ? system : first).Add(block);
        }

        var messages = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = first });
        for (var i = 0; i < request.Turns.Count; i++)
        {
            var turn = request.Turns[i];
            messages.Add(JsonNode.Parse(turn.AssistantMessageJson));
            var results = new JsonArray();
            foreach (var result in turn.Results)
            {
                var block = new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = result.CallId,
                    ["content"] = result.Content.Length == 0 ? "(no output)" : result.Content,
                };
                if (result.IsError)
                    block["is_error"] = true;
                results.Add(block);
            }

            if (i == request.Turns.Count - 1 && results.Count > 0 && breakpoints < maxBreakpoints)
                ((JsonObject)results[^1]!)["cache_control"] = Ephemeral();
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = results });
        }

        var body = new JsonObject
        {
            ["model"] = endpoint.Model,
            ["max_tokens"] = endpoint.MaxOutputTokens > 0 ? endpoint.MaxOutputTokens : AnthropicMessagesCompletionModel.DefaultMaxTokens,
        };
        if (system.Count > 0)
            body["system"] = system;
        body["messages"] = messages;
        if (request.Tools.Count > 0)
            body["tools"] = new JsonArray(request.Tools.Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["input_schema"] = JsonNode.Parse(t.InputSchemaJson),
            }).ToArray());
        if (!string.IsNullOrWhiteSpace(endpoint.Effort))
            body["output_config"] = new JsonObject { ["effort"] = endpoint.Effort.Trim().ToLowerInvariant() };
        // GitHub #171: the Messages API's metadata takes a user id only, so the call's ids go in it only when a gateway asks.
        CompletionHttp.AddProxyMetadata(body, endpoint.ProxyMetadata ?? false);
        return body;
    }

    private static async Task<ReviewApiResponse> AnthropicAsync(HttpClient http, ReviewApiRequest request, ReviewCredentialHttp.Effective credential,
        CancellationToken ct)
    {
        var endpoint = request.Endpoint;
        var body = AnthropicBody(request);
        using var message = new HttpRequestMessage(HttpMethod.Post, AnthropicMessagesCompletionModel.MessagesEndpoint(credential.BaseUrl))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        ReviewCredentialHttp.AddHeaders(message, credential.Headers);
        AddRequestHeaders(message, request.Headers);
        if (string.Equals(endpoint.AuthScheme, "bearer", StringComparison.OrdinalIgnoreCase))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey);
        else
        {
            message.Headers.Remove("x-api-key");
            message.Headers.TryAddWithoutValidation("x-api-key", credential.ApiKey);
        }
        message.Headers.TryAddWithoutValidation("anthropic-version",
            string.IsNullOrWhiteSpace(endpoint.ApiVersion) ? AnthropicMessagesCompletionModel.DefaultApiVersion : endpoint.ApiVersion);

        var (root, response) = await CompletionHttp.SendAsync(http, message, ct);
        using (response)
        {
            if (request.OnSubmitted is { } submitted && Text(body["messages"]?[0]?["content"]?[0]?["text"]) is { } prompt)
                await submitted(prompt);
            CompletionHttp.ReadResponseId(root);
            var stop = Text(root["stop_reason"]);
            if (stop == "refusal")
            {
                var category = Text(root["stop_details"]?["category"]) ?? "unspecified";
                throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, $"The model declined the request ({category}).");
            }

            var content = root["content"] as JsonArray ?? new JsonArray();
            var text = new StringBuilder();
            var calls = new List<ReviewApiToolCall>();
            foreach (var block in content.OfType<JsonObject>())
            {
                switch (Text(block["type"]))
                {
                    case "text":
                        text.Append(Text(block["text"]));
                        break;
                    case "tool_use":
                        calls.Add(new ReviewApiToolCall(Text(block["id"]) ?? "", Text(block["name"]) ?? "", block["input"]?.ToJsonString() ?? "{}"));
                        break;
                }
            }

            var usage = CompletionHttp.AnthropicUsage(root["usage"]);
            var proxy = CompletionHttp.ProxyCost(response);
            var assistant = new JsonObject { ["role"] = "assistant", ["content"] = content.DeepClone() };
            return new ReviewApiResponse(text.ToString(), calls, stop, usage, proxy ?? endpoint.Price(usage),
                proxy is null ? ReviewApiResponse.PriceTableCostSource : ReviewApiResponse.ProxyCostSource,
                Text(root["model"]) ?? endpoint.Model, assistant.ToJsonString());
        }
    }

    /// <summary>The chat completions body: system, the user message (its parts joined), the turns, the tools as functions and effort.</summary>
    internal static JsonObject OpenAiBody(ReviewApiRequest request, string? baseUrl)
    {
        var endpoint = request.Endpoint;
        var messages = new JsonArray();
        if (!string.IsNullOrWhiteSpace(request.System))
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = request.System });
        // A session receipt covers the task envelope alone. Keep it distinct from untrusted reference data.
        if (request.OnSubmitted is not null)
        {
            foreach (var block in request.User)
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = block.Text });
        }
        else
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = string.Concat(request.User.Select(s => s.Text)) });
        foreach (var turn in request.Turns)
        {
            messages.Add(JsonNode.Parse(turn.AssistantMessageJson));
            foreach (var result in turn.Results)
                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = result.CallId,
                    ["content"] = (result.IsError ? "Error: " : "") + (result.Content.Length == 0 ? "(no output)" : result.Content),
                });
        }

        var body = new JsonObject { ["model"] = endpoint.Model, ["messages"] = messages };
        if (endpoint.MaxOutputTokens > 0)
            body["max_tokens"] = endpoint.MaxOutputTokens;
        if (request.Tools.Count > 0)
            body["tools"] = new JsonArray(request.Tools.Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = JsonNode.Parse(t.InputSchemaJson),
                },
            }).ToArray());
        if (!string.IsNullOrWhiteSpace(endpoint.Effort))
            body["reasoning_effort"] = endpoint.Effort.Trim().ToLowerInvariant();
        // GitHub #171: the call's ids in the body's metadata, which a LiteLLM proxy logs (and does not forward).
        CompletionHttp.AddProxyMetadata(body, endpoint.ProxyMetadata ?? !CompletionHttp.IsOpenAi(baseUrl));
        return body;
    }

    private static async Task<ReviewApiResponse> OpenAiAsync(HttpClient http, ReviewApiRequest request, ReviewCredentialHttp.Effective credential,
        CancellationToken ct)
    {
        var endpoint = request.Endpoint;
        if (string.IsNullOrWhiteSpace(credential.BaseUrl))
            throw NotConfigured(endpoint, "has no base URL");
        var body = OpenAiBody(request, credential.BaseUrl);
        using var message = new HttpRequestMessage(HttpMethod.Post, OpenAiChatCompletionModel.ChatEndpoint(credential.BaseUrl))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        ReviewCredentialHttp.AddHeaders(message, credential.Headers);
        AddRequestHeaders(message, request.Headers);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey);

        var (root, response) = await CompletionHttp.SendAsync(http, message, ct);
        using (response)
        {
            if (request.OnSubmitted is { } submitted && body["messages"] is JsonArray messages
                && Text(messages.FirstOrDefault(m => Text(m?["role"]) == "user")?["content"]) is { } prompt)
                await submitted(prompt);
            CompletionHttp.ReadResponseId(root);
            var choice = root["choices"] is JsonArray { Count: > 0 } choices ? choices[0] as JsonObject : null;
            if (choice?["message"] is not JsonObject reply)
                throw new CompletionProviderException(DecisionFailureKind.SchemaFailure, "The response has no choices.");
            var text = reply["content"] switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                JsonArray parts => string.Concat(parts.OfType<JsonObject>().Where(p => Text(p["type"]) is null or "text").Select(p => Text(p["text"]))),
                _ => "",
            };
            var calls = (reply["tool_calls"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .Select(c => new ReviewApiToolCall(Text(c["id"]) ?? "", Text(c["function"]?["name"]) ?? "", Text(c["function"]?["arguments"]) ?? "{}"))
                .ToList();
            var finish = Text(choice["finish_reason"]);
            var stop = finish == "length" ? "max_tokens" : finish;

            // Replayed clean: only the fields an assistant message parameter takes.
            var assistant = new JsonObject { ["role"] = "assistant", ["content"] = text.Length == 0 ? null : text };
            if (calls.Count > 0)
                assistant["tool_calls"] = new JsonArray(calls.Select(c => (JsonNode)new JsonObject
                {
                    ["id"] = c.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.ArgumentsJson },
                }).ToArray());

            var usage = CompletionHttp.OpenAiUsage(root["usage"]);
            var proxy = CompletionHttp.ProxyCost(response);
            return new ReviewApiResponse(text, calls, stop, usage, proxy ?? endpoint.Price(usage),
                proxy is null ? ReviewApiResponse.PriceTableCostSource : ReviewApiResponse.ProxyCostSource,
                Text(root["model"]) ?? endpoint.Model, assistant.ToJsonString());
        }
    }

    /// <summary>
    /// GitHub #162 follow-up: the request's own headers (the cache affinity key a gateway routes on); a header the credential already set
    /// is kept as it is.
    /// </summary>
    internal static void AddRequestHeaders(HttpRequestMessage message, IReadOnlyDictionary<string, string>? headers)
    {
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            if (!message.Headers.Contains(name))
                message.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private static JsonObject Ephemeral() => new() { ["type"] = "ephemeral" };

    private static bool IsAnthropic(string? dialect) =>
        string.Equals(dialect?.Trim(), ReviewCompletionDialects.AnthropicMessages, StringComparison.OrdinalIgnoreCase);

    private static bool IsOpenAi(string? dialect) =>
        string.Equals(dialect?.Trim(), ReviewCompletionDialects.OpenAiChat, StringComparison.OrdinalIgnoreCase);

    private static CompletionProviderException NotConfigured(ReviewApiEndpoint endpoint, string what) =>
        new(DecisionFailureKind.NotConfigured, $"Reviewer API endpoint '{endpoint.Provider}' ({ReviewAgentSettings.SectionName}:Api) {what}.");

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
