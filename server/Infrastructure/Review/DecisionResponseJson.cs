using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Infrastructure.Review;

internal static class DecisionResponseJson
{
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const int MaxStringChars = 256 * 1024;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static DecisionProviderException Invalid(string message) => new(DecisionFailureKind.SchemaFailure, message);

    public static void CheckText(string text)
    {
        try
        {
            if (text.Length > MaxResponseBytes || StrictUtf8.GetByteCount(text) > MaxResponseBytes)
                throw Invalid("The decision response exceeds the JSON size limit.");
        }
        catch (EncoderFallbackException)
        {
            throw Invalid("The decision response has invalid Unicode.");
        }
    }

    // A successful provider reply is a separate boundary from HTTP status and transport errors.
    public static async Task<string> ReadBodyAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength > MaxResponseBytes)
            throw Invalid("The decision response exceeds the JSON size limit.");

        await using var source = await content.ReadAsStreamAsync(ct);
        using var body = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var length = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                if (length == 0)
                    return DecodeBody(body.GetBuffer().AsSpan(0, (int)body.Length), content.Headers.ContentType?.CharSet);
                if (body.Length + length > MaxResponseBytes)
                    throw Invalid("The decision response exceeds the JSON size limit.");
                body.Write(buffer, 0, length);
            }
        }
        catch (IOException ex)
        {
            throw new HttpRequestException("The HTTP response body could not be read.", ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string DecodeBody(ReadOnlySpan<byte> bytes, string? charset)
    {
        try
        {
            // Preserve explicit charsets and BOM detection. Throw instead of substituting U+FFFD.
            var encoding = charset is { Length: > 0 }
                ? Encoding.GetEncoding(charset.Trim('"'))
                : bytes.StartsWith(Encoding.UTF32.Preamble) ? Encoding.UTF32
                : bytes.StartsWith(Encoding.Unicode.Preamble) ? Encoding.Unicode
                : bytes.StartsWith(Encoding.BigEndianUnicode.Preamble) ? Encoding.BigEndianUnicode
                : Encoding.UTF8;
            if (bytes.StartsWith(encoding.Preamble))
                bytes = bytes[encoding.Preamble.Length..];

            return Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                .GetString(bytes);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw Invalid("The decision response has an invalid character encoding.");
        }
    }

    public static JsonObject ReadObject(string text)
    {
        CheckText(text);
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Invalid("The response is not a JSON object.");

            // JsonDocument defers UTF decoding and JsonObject defers duplicate-property checks.
            // Force both before handing any document-derived nodes to the adapter.
            ValidateElement(root);
            return JsonObject.Create(root.Clone())!;
        }
        catch (JsonException)
        {
            throw Invalid("The decision response is not valid JSON.");
        }
        catch (InvalidOperationException)
        {
            throw Invalid("The decision response contains an invalid JSON string.");
        }
    }

    // Validate all names before inspecting any answer payload, including null or refused answers.
    // Return requested entries under their original IDs.
    public static IReadOnlyDictionary<string, JsonNode?> ReadRequestedAnswers(DecisionRequest request, JsonNode? answers)
    {
        var requested = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var question in request.Questions)
        {
            if (!requested.TryAdd(NormalizeName(question.Name), question.Name))
                throw Invalid("The request has duplicate question names.");
        }

        var named = answers switch
        {
            JsonArray array => array.Select(ReadNamedAnswer),
            JsonObject map => map.Select(entry => (entry.Key, entry.Value)),
            _ => throw Invalid("The response has no 'answers' list or object."),
        };

        var unique = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, entry) in named)
        {
            if (!unique.TryAdd(NormalizeName(name), entry))
                throw Invalid("The response has a duplicate answer name.");
        }

        var entries = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (normalized, original) in requested)
            if (unique.TryGetValue(normalized, out var entry))
                entries.Add(original, entry);
        return entries;
    }

    private static (string, JsonNode?) ReadNamedAnswer(JsonNode? node)
    {
        if (node is not JsonObject entry || entry["name"] is not JsonValue value || !value.TryGetValue<string>(out var name))
            throw Invalid("The response has an answer without a string name.");
        return (name, entry);
    }

    private static string NormalizeName(string name)
    {
        try
        {
            return name.Normalize(NormalizationForm.FormKC).Trim();
        }
        catch (ArgumentException)
        {
            throw Invalid("The decision has an invalid question or answer name.");
        }
    }

    private static void ValidateElement(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                var name = property.Name;
                CheckStringLength(name);
                if (!names.Add(name))
                    throw Invalid("The response has duplicate JSON properties.");
                ValidateElement(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                ValidateElement(item);
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            CheckStringLength(value.GetString()!);
        }
    }

    private static void CheckStringLength(string value)
    {
        if (value.Length > MaxStringChars)
            throw Invalid("The decision response exceeds the JSON string limit.");
    }

    public static void CheckOptionalKind(JsonObject obj, string name, JsonValueKind kind)
    {
        if (obj[name] is { } node && node.GetValueKind() != kind)
            throw Invalid($"The decision response has an invalid '{name}' field.");
    }

    public static void CheckEnvelope(JsonObject root, bool anthropic = false)
    {
        CheckOptionalKind(root, "id", JsonValueKind.String);
        CheckOptionalKind(root, "model", JsonValueKind.String);
        CheckOptionalKind(root, "usage", JsonValueKind.Object);
        if (root["usage"] is not JsonObject usage)
            return;

        foreach (var name in new[] { "prompt_tokens", "input_tokens", "completion_tokens", "output_tokens",
                     "cache_read_input_tokens", "cache_creation_input_tokens" })
            CheckOptionalCount(usage, name);
        if (anthropic)
        {
            CheckOptionalKind(usage, "output_tokens_details", JsonValueKind.Object);
            if (usage["output_tokens_details"] is JsonObject output)
                CheckOptionalCount(output, "thinking_tokens");
            return;
        }

        CheckOptionalKind(usage, "prompt_tokens_details", JsonValueKind.Object);
        CheckOptionalKind(usage, "completion_tokens_details", JsonValueKind.Object);
        if (usage["prompt_tokens_details"] is JsonObject prompt)
            CheckOptionalCount(prompt, "cached_tokens");
        if (usage["completion_tokens_details"] is JsonObject completion)
            CheckOptionalCount(completion, "reasoning_tokens");
    }

    private static void CheckOptionalCount(JsonObject obj, string name)
    {
        if (obj[name] is { } node && (node is not JsonValue value || !value.TryGetValue<long>(out _)))
            throw Invalid($"The decision response has an invalid '{name}' field.");
    }
}
