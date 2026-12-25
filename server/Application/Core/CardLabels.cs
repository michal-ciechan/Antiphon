using System.Text.Json;

namespace Antiphon.Server.Application.Services;

internal static class CardLabels
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static IReadOnlyList<string> ParseLabels(string labelsJson)
    {
        if (string.IsNullOrWhiteSpace(labelsJson))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<string>>(labelsJson, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
