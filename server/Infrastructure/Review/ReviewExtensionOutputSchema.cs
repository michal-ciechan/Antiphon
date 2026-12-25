using System.Text;
using System.Text.Json;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>Local structural JSON Schema checks for bounded extension responses.</summary>
internal static class ReviewExtensionOutputSchema
{
    public static bool TryParse(string? json, out JsonElement schema)
    {
        schema = default;
        if (json is null)
            return true;
        if (Encoding.UTF8.GetByteCount(json) > HttpReviewExtensionRegistry.MaxResponseBytes)
            return false;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            if (!Supported(document.RootElement))
                return false;
            schema = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool Supported(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return schema.ValueKind is JsonValueKind.True or JsonValueKind.False;

        var keywords = new HashSet<string>(StringComparer.Ordinal);
        return schema.EnumerateObject().All(keyword => keywords.Add(keyword.Name) && (keyword.Name switch
        {
            "type" => keyword.Value.ValueKind == JsonValueKind.String && keyword.Value.GetString()
                is "object" or "array" or "string" or "number" or "boolean" or "null",
            "properties" => keyword.Value.ValueKind == JsonValueKind.Object && SupportedProperties(keyword.Value),
            "required" => keyword.Value.ValueKind == JsonValueKind.Array && SupportedRequired(keyword.Value),
            "additionalProperties" or "items" => Supported(keyword.Value),
            _ => false,
        }));
    }

    private static bool SupportedProperties(JsonElement properties)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return properties.EnumerateObject().All(property => names.Add(property.Name) && Supported(property.Value));
    }

    private static bool SupportedRequired(JsonElement required)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return required.EnumerateArray().All(name => name.ValueKind == JsonValueKind.String && names.Add(name.GetString()!));
    }

    public static bool Matches(JsonElement schema, JsonElement value)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return schema.ValueKind is JsonValueKind.True or JsonValueKind.Undefined;

        if (schema.TryGetProperty("type", out var type) && type.GetString() != (value.ValueKind switch
            {
                JsonValueKind.True or JsonValueKind.False => "boolean",
                _ => value.ValueKind.ToString().ToLowerInvariant(),
            }))
            return false;

        return value.ValueKind switch
        {
            JsonValueKind.Object => MatchesObject(schema, value),
            JsonValueKind.Array when schema.TryGetProperty("items", out var items) =>
                value.EnumerateArray().All(item => Matches(items, item)),
            _ => true,
        };
    }

    private static bool MatchesObject(JsonElement schema, JsonElement value)
    {
        schema.TryGetProperty("properties", out var properties);
        schema.TryGetProperty("additionalProperties", out var additional);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!names.Add(property.Name))
                return false;
            var memberSchema = properties.ValueKind == JsonValueKind.Object
                && properties.TryGetProperty(property.Name, out var member) ? member : additional;
            if (!Matches(memberSchema, property.Value))
                return false;
        }

        return !schema.TryGetProperty("required", out var required)
            || required.EnumerateArray().All(name => names.Contains(name.GetString()!));
    }
}
