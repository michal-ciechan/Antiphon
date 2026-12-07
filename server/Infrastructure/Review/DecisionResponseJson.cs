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
