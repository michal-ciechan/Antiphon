using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Infrastructure.Review;

internal static class DecisionResponseJson
{
    public static JsonObject ReadObject(JsonDocument document)
    {
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new DecisionProviderException(DecisionFailureKind.SchemaFailure, "The response is not a JSON object.");

        // JsonObject materializes its dictionary lazily and throws on duplicate properties.
        try
        {
            ValidateUniqueProperties(root);
        }
        catch (InvalidOperationException)
        {
            throw new DecisionProviderException(DecisionFailureKind.SchemaFailure, "The response has an invalid JSON property name.");
        }
        return JsonObject.Create(root)!;
    }

    // Validate names before inspecting any answer payload, including null or refused answers.
    // Return entries under their original request names so the chain uses the same IDs throughout.
    public static IReadOnlyDictionary<string, JsonNode?> ReadRequestedAnswers(DecisionRequest request, JsonNode? answers)
    {
        var requested = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var question in request.Questions)
        {
            if (!requested.TryAdd(NormalizeName(question.Name), question.Name))
                throw new DecisionProviderException(DecisionFailureKind.SchemaFailure, "The request has duplicate question names.");
        }

        var named = answers switch
        {
            JsonArray array => array.OfType<JsonObject>().Select(item => (ReadName(item["name"]), (JsonNode?)item)),
            JsonObject map => map.Select(entry => ((string?)entry.Key, entry.Value)),
            _ => throw new DecisionProviderException(DecisionFailureKind.SchemaFailure, "The answer has no 'answers' list."),
        };

        var entries = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (name, entry) in named)
        {
            if (name is not null && requested.TryGetValue(NormalizeName(name), out var originalName)
                && !entries.TryAdd(originalName, entry))
                throw new DecisionProviderException(DecisionFailureKind.SchemaFailure, "The response has a duplicate answer name.");
        }
        return entries;
    }

    private static string NormalizeName(string name)
    {
        try
        {
            return name.Normalize(NormalizationForm.FormKC).Trim();
        }
        catch (ArgumentException)
        {
            throw new DecisionProviderException(DecisionFailureKind.SchemaFailure, "The decision has an invalid question or answer name.");
        }
    }

    private static string? ReadName(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;

        try
        {
            return value.TryGetValue<string>(out var name) ? name : value.ToString();
        }
        catch (InvalidOperationException)
        {
            throw new DecisionProviderException(DecisionFailureKind.SchemaFailure, "The response has an invalid answer name.");
        }
    }

    private static void ValidateUniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new DecisionProviderException(DecisionFailureKind.SchemaFailure, "The response has duplicate JSON properties.");
                ValidateUniqueProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                ValidateUniqueProperties(item);
        }
    }
}
