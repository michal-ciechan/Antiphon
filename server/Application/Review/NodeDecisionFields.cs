using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// Reads the structured decision fields of a stored decision execution for the run view (GH-61).
/// Output is read by shape, not by node id, so a renamed categorise or select step still shows its
/// fields: a <c>changeKind</c> with the six scores and categories, or <c>candidates</c> with the
/// checks marked selected. Anything else, including output stored before these fields existed or
/// output that does not parse, yields null and the execution renders as before.
/// </summary>
public static class NodeDecisionFields
{
    internal static string Write(object? output, IReadOnlyList<DecisionAnswerTrace> answers)
    {
        var root = output is null ? new JsonObject() : JsonSerializer.SerializeToNode(output, ReviewWalk.Json)!.AsObject();
        root["decisionAnswers"] = JsonSerializer.SerializeToNode(answers, ReviewWalk.Json);
        return ReviewWalk.ToJson(root);
    }

    public static NodeDecisionDto? Read(ReviewNodeExecution execution)
    {
        if (execution.OutputJson is not { Length: > 0 } json)
            return null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var answers = root.TryGetProperty("decisionAnswers", out var stored) && stored.ValueKind == JsonValueKind.Array
                ? stored.Deserialize<IReadOnlyList<DecisionAnswerTrace>>(ReviewWalk.Json)
                : null;
            if (execution.Kind != ReviewNodeKind.Decision)
                return answers is { Count: > 0 } ? new NodeDecisionDto(null, null, null, null, answers) : null;

            var changeKind = String(root, "changeKind");
            var scores = Scores(root);
            var categories = Strings(root, "categories");
            var selected = SelectedChecks(root);
            return changeKind is null && scores is null && categories is null && selected is null && answers is null
                ? null
                : new NodeDecisionDto(changeKind, scores, categories, selected, answers);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DecisionScoresDto? Scores(JsonElement root) =>
        Int(root, "reach") is { } reach
        && Int(root, "externalContract") is { } contract
        && Int(root, "data") is { } data
        && Int(root, "rollbackAtRelease") is { } rollback
        && Int(root, "reversalAfterMonths") is { } reversal
        && Int(root, "exposure") is { } exposure
            ? new DecisionScoresDto(reach, contract, data, rollback, reversal, exposure)
            : null;

    private static IReadOnlyList<DecisionCheckDto>? SelectedChecks(JsonElement root)
    {
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array)
            return null;

        var selected = new List<DecisionCheckDto>();
        foreach (var candidate in candidates.EnumerateArray())
        {
            if (candidate.ValueKind == JsonValueKind.Object
                && candidate.TryGetProperty("selected", out var flag) && flag.ValueKind == JsonValueKind.True
                && String(candidate, "id") is { } id)
                selected.Add(new DecisionCheckDto(id, String(candidate, "title"), String(candidate, "layer"), String(candidate, "derivedFrom")));
        }

        return selected;
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static IReadOnlyList<string>? Strings(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToList()
            : null;
}
