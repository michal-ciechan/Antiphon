using System.Text.Json;

namespace Antiphon.Server.Application.Review;

/// <summary>CARD-2409: one check captured with the sentence that named it. The outbox lives in Persistence, so this parser is Core.</summary>
public sealed record ReviewCheckReason(string Kind, string CheckId, string Title, string Severity);

/// <summary>Reads and writes the CARD-2409 check list. A missing, null, non-array or unreadable blob is null; an empty array is an empty list.</summary>
public static class ReviewCheckReasonJson
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string? Write(IReadOnlyList<ReviewCheckReason>? reasons) =>
        reasons is null ? null : JsonSerializer.Serialize(reasons, Json);

    /// <summary>The gate column, a JSON array.</summary>
    public static IReadOnlyList<ReviewCheckReason>? Read(string? json) => ReadArray(Parse(json));

    /// <summary>An execution output object: its <c>checkReasons</c> property.</summary>
    public static IReadOnlyList<ReviewCheckReason>? ReadOutput(string? outputJson)
    {
        var root = Parse(outputJson);
        if (root is not { } value || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("checkReasons", out var checks))
            return null;
        return ReadArray(checks);
    }

    private static JsonElement? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<ReviewCheckReason>? ReadArray(JsonElement? element)
    {
        if (element is not { } value || value.ValueKind != JsonValueKind.Array)
            return null;
        var list = new List<ReviewCheckReason>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("checkId", out var id) || id.ValueKind != JsonValueKind.String)
                continue;
            list.Add(new ReviewCheckReason(Text(item, "kind"), id.GetString() ?? "", Text(item, "title"), Text(item, "severity")));
        }
        return list;
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
