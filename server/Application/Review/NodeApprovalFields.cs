using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// Reads the approval rationale and facts (GitHub #117) of a stored code execution for the run view: needs-human-approval's
/// <c>rationale</c> and <c>facts</c>, and bot-approve's <c>rationale</c>. Read by shape, so a renamed step still shows them;
/// any other output, or output that does not parse, yields null and the execution renders as before.
/// </summary>
public static class NodeApprovalFields
{
    public static NodeApprovalDto? Read(ReviewNodeExecution execution)
    {
        if (execution.Kind != ReviewNodeKind.Code || execution.OutputJson is not { Length: > 0 } json)
            return null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var rationale = root.TryGetProperty("rationale", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            IReadOnlyList<NodeFactDto>? facts = null;
            IReadOnlyList<string>? notes = null;
            if (root.TryGetProperty("facts", out var set) && set.ValueKind == JsonValueKind.Object)
            {
                if (set.TryGetProperty("facts", out var list) && list.ValueKind == JsonValueKind.Array)
                    facts = list.EnumerateArray().Select(Fact).OfType<NodeFactDto>().ToList();
                if (set.TryGetProperty("notes", out var noted) && noted.ValueKind == JsonValueKind.Array)
                    notes = noted.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!).ToList();
            }

            return rationale is null && facts is null && notes is null ? null : new NodeApprovalDto(rationale, facts, notes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static NodeFactDto? Fact(JsonElement fact)
    {
        if (fact.ValueKind != JsonValueKind.Object
            || !fact.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String
            || !fact.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array)
            return null;
        var source = fact.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "";
        return new NodeFactDto(key.GetString()!, values.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList(), source);
    }
}
