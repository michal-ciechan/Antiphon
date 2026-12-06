using System.Text.Json;

namespace Antiphon.Server.Application.Core;

public static class ReviewRepositoryMetadataJson
{
    public static ReviewRepositoryMetadata Read(JsonElement repo)
    {
        if (repo.ValueKind != JsonValueKind.Object)
            return new(null, null);
        var topics = repo.TryGetProperty("topics", out var t) && t.ValueKind == JsonValueKind.Array ? Values(t) : null;
        var properties = repo.TryGetProperty("custom_properties", out var p) && p.ValueKind == JsonValueKind.Object
            ? p.EnumerateObject().ToDictionary(item => item.Name, item => Values(item.Value), StringComparer.Ordinal)
            : null;
        return new(topics, properties);
    }

    public static string[] Values(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
        JsonValueKind.String => [value.GetString()!],
        JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number => [value.GetRawText()],
        _ => [],
    };
}
