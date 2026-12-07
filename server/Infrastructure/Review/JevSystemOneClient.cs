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
/// Jev System One over HTTP (review engine design 7.3), for every dialect: <c>typesafe-native</c>,
/// <c>litellm-systemone</c> (the enterprise default, D-29), <c>litellm-passthrough</c> and
/// <c>openrouter-systemone</c>. The body includes the model, shared state and named questions.
/// Choice and score questions carry their options in <c>criteria</c>.
/// </summary>
public sealed class JevSystemOneClient(HttpClient http, IOptions<ReviewDecisionSettings> settings) : IDecisionModel
{
    public const string CostHeader = "x-litellm-response-cost";
    private const int MaxErrorTextLength = 300;
    private const int MaxErrorBodyBytes = 16 * 1024;
    private const int MaxErrorReadSeconds = 2;
    private const int MaxErrorDepth = 12;
    private const int MaxErrorNodes = 256;
    private const int MaxErrorArrayItems = 64;
    private const string DiagnosticOmitted = "Provider diagnostic omitted.";

    public bool Serves(string dialect) => JevDialects.All.Contains(dialect, StringComparer.OrdinalIgnoreCase);

    public async Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
    {
        if (!settings.Value.Providers.TryGetValue(options.ProviderId, out var provider))
            throw new DecisionProviderException(DecisionFailureKind.NotConfigured, $"Provider '{options.ProviderId}' is not configured.");
        // GitHub #157: the step's credential profile supplies the key, base URL and extra headers when it sets them; past its
        // spend cap the call is refused before anything is sent.
        var credential = ReviewCredentialHttp.For(options.ProviderId, provider.ApiKey, provider.BaseUrl, provider.ApiKeyConfigKey);
        if (credential.Refusal is { } refusal)
            throw new DecisionProviderException(DecisionFailureKind.Rejected, refusal) { PublicDiagnostic = refusal };
        var endpoint = Endpoint(provider.Dialect, credential.BaseUrl)
            ?? throw new DecisionProviderException(DecisionFailureKind.NotConfigured, $"Provider '{options.ProviderId}' has no base URL.");
        var apiKey = credential.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new DecisionProviderException(DecisionFailureKind.NotConfigured, $"Provider '{options.ProviderId}' has no API key.");
        var model = options.Model ?? provider.Model
            ?? throw new DecisionProviderException(DecisionFailureKind.NotConfigured, $"Provider '{options.ProviderId}' names no model.");

        var wire = BuildBody(request, model);
        // GitHub #171: System One's body has no metadata field, so the call's ids go in it only when the provider asks
        // (a proxy that logs and strips it); the x-litellm-call-id header always carries the call id.
        if (provider.ProxyMetadata == true)
            CompletionHttp.AddProxyMetadata(wire, send: true);
        var requestBody = wire.ToJsonString();
        var capture = ReviewModelCallCapture.Current;
        if (capture is not null)
        {
            capture.Input = requestBody;
            capture.Credential = apiKey;
        }
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(requestBody, Encoding.UTF8, "application/json"),
        };
        ReviewCredentialHttp.AddHeaders(message, credential.Headers);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        CompletionHttp.AddCallIdHeader(message);

        // With ResponseHeadersRead, the client's timeout only covers the headers. Keep the
        // same deadline for content reads while passing the caller's cancellation through.
        var callerToken = options.CallerCancellationToken ?? ct;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(http.Timeout);
        try
        {
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (capture is not null)
                capture.HttpStatus = (int)response.StatusCode;
            CompletionHttp.ReadCallIdHeader(response);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var (diagnostic, errorBody) = await ErrorTextAsync(response.Content, request.Questions, budget.Token);
                callerToken.ThrowIfCancellationRequested();
                // GitHub #169: the body's known error token (never its text) rides on the call record and its trace span.
                var reason = DecisionErrorReason.From(status, errorBody);
                // GitHub #168: a 413, or a 400 such as LiteLLM's "{"detail":{"error_type":"max_tokens_exceeded"}}", is a too-large
                // input the caller can split; its diagnostic is a fixed text, never the provider's.
                if (DecisionTooLarge.Is(status, errorBody))
                {
                    var tooLarge = DecisionTooLarge.Diagnostic(errorBody);
                    throw new DecisionProviderException(DecisionFailureKind.TooLarge, $"HTTP {status}: {tooLarge}", status)
                    {
                        PublicDiagnostic = tooLarge,
                        ErrorReason = reason,
                    };
                }
                throw new DecisionProviderException(Classify(status), $"HTTP {status}: {diagnostic}", status) { ErrorReason = reason };
            }

            var body = await response.Content.ReadAsStringAsync(budget.Token);
            if (capture is not null)
                capture.HttpBody = body;
            using var document = ParseResponse(body);
            var root = DecisionResponseJson.ReadObject(document);

            CompletionHttp.ReadResponseId(root);
            if (root["answers"] is not JsonObject answers)
                throw new DecisionProviderException(DecisionFailureKind.SchemaFailure, "The response has no 'answers' object.");
            var entries = DecisionResponseJson.ReadRequestedAnswers(request, answers);

            var resolved = StringValue(root["model"]) ?? model;
            var servedBy = new DecisionServedBy(options.ProviderId, "Http", resolved);
            var usage = ParseUsage(root["usage"] as JsonObject);
            var cost = ParseCost(response, usage, provider);
            var parsed = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
            foreach (var question in request.Questions)
                parsed[question.Name] = ParseAnswer(question, entries.GetValueOrDefault(question.Name), servedBy);
            return new DecisionResult(parsed, usage, cost, "actual", servedBy);
        }
        catch (HttpRequestException ex)
        {
            throw new DecisionProviderException(DecisionFailureKind.Unavailable, $"Transport failure: {ex.Message}");
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new DecisionProviderException(DecisionFailureKind.Timeout, "The HTTP client timed out.");
        }
    }

    private static JsonDocument ParseResponse(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new DecisionProviderException(DecisionFailureKind.SchemaFailure, $"The response is not JSON: {ex.Message}");
        }
    }

    /// <summary>System One uses a choice criteria map and an ordered score criteria array (design 7.3).</summary>
    public static JsonObject BuildBody(DecisionRequest request, string model)
    {
        var questions = new JsonObject();
        foreach (var question in request.Questions)
        {
            var item = new JsonObject
            {
                ["type"] = WireType(question.Kind),
                ["instructions"] = question.Instructions,
            };
            if (question.Kind == DecisionQuestionKind.Choice)
            {
                var criteria = new JsonObject();
                foreach (var option in question.Options)
                    criteria[option.Value] = string.IsNullOrWhiteSpace(option.Description) ? null : option.Description;
                item["criteria"] = criteria;
            }
            else if (question.Kind == DecisionQuestionKind.Score)
            {
                var criteria = new JsonArray();
                foreach (var level in question.Options)
                    criteria.Add(string.IsNullOrWhiteSpace(level.Description) ? level.Value : level.Description);
                item["criteria"] = criteria;
            }
            questions[question.Name] = item;
        }

        return new JsonObject { ["model"] = model, ["state"] = request.State, ["questions"] = questions };
    }

    private static string WireType(DecisionQuestionKind kind) => kind switch
    {
        DecisionQuestionKind.Noul => "noul",
        DecisionQuestionKind.Choice => "choice",
        _ => "score",
    };

    private static Uri? Endpoint(string providerDialect, string? baseUrl)
    {
        var dialect = providerDialect.ToLowerInvariant();
        var root = baseUrl?.TrimEnd('/');
        var path = dialect switch
        {
            JevDialects.TypeSafeNative => (root ?? "https://api.typesafe.ai") + "/v1/systemone",
            JevDialects.OpenRouterSystemOne => (root ?? "https://openrouter.ai/api") + "/v1/systemone",
            JevDialects.LiteLlmSystemOne when root is not null => root + "/v1/systemone",
            JevDialects.LiteLlmPassthrough when root is not null => root + "/typesafe/v1/systemone",
            _ => null,
        };
        return path is null ? null : new Uri(path, UriKind.Absolute);
    }

    /// <summary>
    /// Design 7.4: 429/529 back off then fall back; 400/401/403/422 (and 415) fail loudly; 5xx falls back. GitHub #168: 413 is too
    /// large (and so is a 400 whose body says so, checked before this).
    /// </summary>
    private static DecisionFailureKind Classify(int status) => status switch
    {
        429 or 529 => DecisionFailureKind.RateLimited,
        413 => DecisionFailureKind.TooLarge,
        400 or 401 or 403 or 415 or 422 => DecisionFailureKind.Rejected,
        408 or 504 => DecisionFailureKind.Timeout,
        _ => DecisionFailureKind.Unavailable,
    };

    /// <summary>The public diagnostic and the error body as read (null when it could not be read; never published).</summary>
    private static async Task<(string Diagnostic, string? Body)> ErrorTextAsync(HttpContent content, IReadOnlyList<DecisionQuestion> questions,
        CancellationToken ct)
    {
        // The status is already known. Allow at most two seconds for its diagnostic, bounded
        // by the remaining provider and HttpClient deadlines. The caller checks cancellation separately.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(MaxErrorReadSeconds));
        // SendAsync uses ResponseHeadersRead so the error body has not been buffered.
        // Reserve one extra byte to distinguish an exact-limit body from a truncated one.
        var buffer = new byte[MaxErrorBodyBytes + 1];
        int bytes;
        try
        {
            using var stream = await content.ReadAsStreamAsync(budget.Token);
            bytes = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: budget.Token);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            return (DiagnosticOmitted, null);
        }

        var body = Encoding.UTF8.GetString(buffer, 0, Math.Min(bytes, MaxErrorBodyBytes));
        if (ReviewModelCallCapture.Current is { } capture)
            capture.HttpBody = body + (bytes > MaxErrorBodyBytes ? "\n[error body truncated]" : "");

        if (budget.IsCancellationRequested || bytes > MaxErrorBodyBytes)
            return (DiagnosticOmitted, body);

        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, bytes), new JsonDocumentOptions { MaxDepth = MaxErrorDepth });
            var root = document.RootElement;
            var nodesLeft = MaxErrorNodes;
            if (!WithinErrorBudget(root, ref nodesLeft))
                return (DiagnosticOmitted, body);

            var error = ErrorProperty(root, "error");
            var detail = ErrorProperty(root, "detail");
            var message = PublicMessage(ErrorString(ErrorProperty(error, "message")))
                ?? PublicMessage(ErrorString(error))
                ?? PublicMessage(ErrorString(detail))
                ?? PublicMessage(ErrorString(root));
            if (message is not null)
                return (message, body);

            var diagnostic = string.Join("; ", ValidationMessages(detail, questions));
            return (diagnostic.Length == 0 ? DiagnosticOmitted : BoundErrorText(diagnostic), body);
        }
        catch (JsonException)
        {
            return (DiagnosticOmitted, body);
        }
    }

    private static bool WithinErrorBudget(JsonElement element, ref int nodesLeft)
    {
        if (--nodesLeft < 0)
            return false;

        if (element.ValueKind == JsonValueKind.Array)
        {
            if (element.GetArrayLength() > MaxErrorArrayItems)
                return false;
            foreach (var child in element.EnumerateArray())
                if (!WithinErrorBudget(child, ref nodesLeft))
                    return false;
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
                if (!WithinErrorBudget(property.Value, ref nodesLeft))
                    return false;
        }
        return true;
    }

    private static IEnumerable<string> ValidationMessages(JsonElement detail, IReadOnlyList<DecisionQuestion> questions)
    {
        if (detail.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in detail.EnumerateArray())
                foreach (var message in ValidationMessages(entry, questions))
                    yield return message;
            yield break;
        }

        if (detail.ValueKind != JsonValueKind.Object)
            yield break;

        var text = PublicMessage(ErrorString(ErrorProperty(detail, "msg")) ?? ErrorString(ErrorProperty(detail, "message")));
        if (text is not null)
        {
            var path = PublicLocation(ErrorProperty(detail, "loc"), questions);
            yield return path is null ? text : $"{path}: {text}";
        }

        foreach (var message in ValidationMessages(ErrorProperty(detail, "detail"), questions))
            yield return message;
        foreach (var message in ValidationMessages(ErrorProperty(detail, "errors"), questions))
            yield return message;
    }

    // Provider messages can include input values. Publish fixed reasons and drop all other text.
    private static string? PublicMessage(string? text) => text switch
    {
        "Field required" or "Expected text" or "Expected a question map"
            or "Invalid score question" or "Rubric is invalid" or "bad question type" or "rate limited" => text,
        string value when value.StartsWith("Invalid Decisions request:", StringComparison.Ordinal) => "Invalid Decisions request",
        _ => null,
    };

    private static string? PublicLocation(JsonElement location, IReadOnlyList<DecisionQuestion> questions)
    {
        var segments = location.ValueKind == JsonValueKind.Array
            ? location.EnumerateArray().Select(segment => segment.ValueKind == JsonValueKind.Number
                ? segment.GetRawText() : ErrorString(segment)).ToArray()
            : ErrorString(location)?.Split('.', MaxErrorArrayItems + 1);
        if (segments is null || segments.Length == 0 || segments.Length > MaxErrorArrayItems)
            return null;

        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            var previous = i > 0 ? segments[i - 1] : null;
            segments[i] = previous switch
            {
                // Map a request question to its zero-based position without publishing the name.
                "questions" => QuestionPosition(segment, questions),
                "criteria" when segment is { Length: > 0 and <= 3 }
                    && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    && index is >= 0 and < 255 => index.ToString(CultureInfo.InvariantCulture),
                _ => segment is "body" or "model" or "state" or "questions" or "type" or "instructions"
                    or "criteria" or "choice" or "score" or "noul" ? segment : null,
            };
            if (segments[i] is null)
                return null;
        }
        return string.Join('.', segments);
    }

    private static string? QuestionPosition(string? name, IReadOnlyList<DecisionQuestion> questions)
    {
        for (var i = 0; i < questions.Count; i++)
            if (questions[i].Name == name)
                return i.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    private static JsonElement ErrorProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return default;

        try
        {
            return element.TryGetProperty(name, out var value) ? value : default;
        }
        catch (InvalidOperationException)
        {
            throw new JsonException("The provider diagnostic contains an invalid JSON property name.");
        }
    }

    private static string? ErrorString(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String)
            return null;

        try
        {
            return element.GetString();
        }
        catch (InvalidOperationException)
        {
            // JsonDocument accepts escaped lone surrogates until a string is decoded.
            throw new JsonException("The provider diagnostic contains an invalid JSON string.");
        }
    }

    private static string BoundErrorText(string text) => text.Length <= MaxErrorTextLength ? text : text[..MaxErrorTextLength];

    /// <summary>GitHub #171: the input and output tokens, with any cached and reasoning shares the proxy reports.</summary>
    private static DecisionUsage ParseUsage(JsonObject? usage) => CompletionHttp.OpenAiUsage(usage);

    /// <summary>The proxy's cost header when present (LiteLLM), else the provider's price table (design 7.3).</summary>
    private static decimal ParseCost(HttpResponseMessage response, DecisionUsage usage, ReviewDecisionProvider provider)
    {
        if (response.Headers.TryGetValues(CostHeader, out var values)
            && decimal.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var header))
            return header;
        return (usage.InputTokens * provider.InputPricePerMillionUsd + usage.OutputTokens * provider.OutputPricePerMillionUsd) / 1_000_000m;
    }

    /// <summary>Read the System One fields and legacy aliases. An omitted answer is a refusal.</summary>
    private static DecisionAnswer ParseAnswer(DecisionQuestion question, JsonNode? node, DecisionServedBy servedBy)
    {
        var refused = new DecisionAnswer(question.Name, question.Kind, null, null, null, Refused: true, servedBy);
        if (node is null)
            return refused;
        var obj = node as JsonObject;
        if (obj?["refused"] is JsonValue r && r.TryGetValue<bool>(out var isRefused) && isRefused)
            return refused;
        if (obj?["type"] is { } type && StringValue(type) != WireType(question.Kind))
            throw InvalidAnswer(question, "has a mismatched question type");

        var scoreAnswer = question.Kind == DecisionQuestionKind.Score && obj?.ContainsKey("score") == true;
        var distribution = obj?["probabilities"] ?? obj?["distribution"];
        var probabilities = scoreAnswer
            ? ReadNativeScoreProbabilities(question, distribution)
            : ReadLabelProbabilities(distribution);

        if (question.Kind == DecisionQuestionKind.Noul)
        {
            var hasNoul = obj?.ContainsKey("noul") == true;
            double? yes = hasNoul ? Number(obj!["noul"]) : node switch
            {
                JsonValue v when v.TryGetValue<double>(out var p) => p,
                JsonObject o when Number(o["probability"] ?? o["p_yes"] ?? o["value"] ?? o["answer"]) is { } p => p,
                _ => probabilities.TryGetValue("yes", out var py) ? py : probabilities.TryGetValue("true", out var pt) ? pt : null,
            };
            if (yes is not { } pYes || pYes is not (>= 0 and <= 1))
            {
                if (hasNoul || Text(obj?["value"] ?? obj?["answer"]) is not { } word || !TryYesNo(word, out var isYes))
                    throw InvalidAnswer(question, "has no probability of yes");
                pYes = isYes ? 1 : 0;
            }

            var map = new Dictionary<string, double> { ["yes"] = pYes, ["no"] = 1 - pYes };
            return new DecisionAnswer(question.Name, question.Kind, pYes >= 0.5 ? "yes" : "no", Math.Max(pYes, 1 - pYes), map, false, servedBy);
        }

        string? valueText;
        if (scoreAnswer)
        {
            if (Number(obj!["score"]) is not { } score || !double.IsFinite(score) || score < 0 || score > question.Options.Count - 1)
                throw InvalidAnswer(question, "has a score outside its levels");
            var index = (int)Math.Round(score, MidpointRounding.AwayFromZero);
            valueText = question.Options[index].Value;
        }
        else if (question.Kind == DecisionQuestionKind.Choice && obj?.ContainsKey("choice") == true)
        {
            valueText = StringValue(obj["choice"]);
        }
        else
        {
            valueText = node switch
            {
                JsonValue v => v.ToString(),
                JsonObject o => Text(o["value"] ?? o["answer"] ?? o["label"]),
                _ => null,
            };
            if (valueText is null && probabilities.Count > 0)
                valueText = probabilities.MaxBy(p => p.Value).Key;
        }
        if (valueText is null || question.Options.All(o => o.Value != valueText))
            throw InvalidAnswer(question, "is not one of its options");
        var confidenceNode = obj?["confidence"];
        var confidence = Number(confidenceNode);
        if (confidenceNode is not null && confidence is not (>= 0 and <= 1))
            throw InvalidAnswer(question, "has invalid confidence");
        if (confidence is null && probabilities.TryGetValue(valueText, out var probabilityForValue))
            confidence = probabilityForValue;
        return new DecisionAnswer(question.Name, question.Kind, valueText, confidence, probabilities.Count > 0 ? probabilities : null, false, servedBy);
    }

    private static Dictionary<string, double> ReadLabelProbabilities(JsonNode? distribution)
    {
        var probabilities = new Dictionary<string, double>(StringComparer.Ordinal);
        if (distribution is JsonObject labels)
        {
            foreach (var (label, value) in labels)
                if (Number(value) is { } probability && probability is >= 0 and <= 1)
                    probabilities[label] = probability;
        }
        return probabilities;
    }

    private static Dictionary<string, double> ReadNativeScoreProbabilities(DecisionQuestion question, JsonNode? distribution)
    {
        var probabilities = new Dictionary<string, double>(StringComparer.Ordinal);
        if (distribution is null)
            return probabilities;
        if (distribution is not JsonObject entries)
            throw InvalidAnswer(question, "has an invalid score distribution");

        var indexed = new Dictionary<int, double>();
        foreach (var (key, value) in entries)
        {
            if (key.Any(character => !char.IsAsciiDigit(character))
                || !int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                || index >= question.Options.Count)
                throw InvalidAnswer(question, "has a probability index outside its levels");
            var probability = Number(value);
            if (probability is not (>= 0 and <= 1))
                throw InvalidAnswer(question, "has an invalid score probability");
            if (!indexed.TryAdd(index, probability.Value))
                throw InvalidAnswer(question, "has a duplicate probability index");
        }

        foreach (var (index, probability) in indexed)
            probabilities[question.Options[index].Value] = probability;
        return probabilities;
    }

    private static DecisionProviderException InvalidAnswer(DecisionQuestion question, string problem) =>
        new(DecisionFailureKind.SchemaFailure, $"Answer '{question.Name}' {problem}.");

    private static double? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    private static string? StringValue(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string? Text(JsonNode? node) => node is JsonValue v
        ? v.TryGetValue<string>(out var s) ? s : v.ToString()
        : null;

    private static bool TryYesNo(string word, out bool yes)
    {
        yes = word.Equals("yes", StringComparison.OrdinalIgnoreCase) || word.Equals("true", StringComparison.OrdinalIgnoreCase);
        return yes || word.Equals("no", StringComparison.OrdinalIgnoreCase) || word.Equals("false", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Placeholder for decisions over standing seats (design 7.2, <c>decision-request/1</c> ABF). Seats do
/// not exist yet, so every call reports not configured and the chain moves on.
/// </summary>
public sealed class StandingSeatDecisionModel : IDecisionModel
{
    public bool Serves(string dialect) => dialect.Equals(ReviewDecisionSettings.SeatDialect, StringComparison.OrdinalIgnoreCase);

    public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct) =>
        throw new DecisionProviderException(DecisionFailureKind.NotConfigured,
            $"Standing-seat decisions are not configured yet (provider '{options.ProviderId}').");
}
