using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>
/// One line of <c>grok -p --output-format streaming-json</c>: NDJSON, one <c>type</c>-tagged object per line, derived from
/// the agent's ACP session updates (grok 1.0.67's built-in headless docs): <c>text</c> and <c>thought</c> chunks
/// (<c>data</c>), <c>tool_call</c> / <c>tool_call_update</c> (ACP leaf names plus <c>toolName</c>), a per-response
/// <c>usage</c> line, <c>plan</c>, <c>available_commands</c>, and always last either <c>end</c> (<c>stopReason</c>,
/// <c>sessionId</c>, spend fields) or <c>error</c> (<c>message</c>; <c>cwd</c> once the session has started).
/// </summary>
public abstract record GrokStreamEvent
{
    public sealed record Text(string Data) : GrokStreamEvent;
    public sealed record Thought(string Data) : GrokStreamEvent;
    public sealed record ToolCall(string? ToolCallId, string? ToolName, string? Title, string? Kind, JsonElement? RawInput) : GrokStreamEvent;
    public sealed record ToolCallUpdate(string? ToolCallId, string? Status) : GrokStreamEvent;
    public sealed record End(string? StopReason, string? SessionId, JsonElement? Usage) : GrokStreamEvent;
    public sealed record Error(string Message, bool SessionStarted, JsonElement? Usage) : GrokStreamEvent;
    /// <summary>A well-formed line this runner does not act on (usage, plan, available_commands, auto_compact_*, future types).</summary>
    public sealed record Other(string Type) : GrokStreamEvent;
}

public static class GrokStreamParser
{
    public const string EndTurn = "end_turn";
    private const int MaxSummaryChars = 200;

    /// <summary>The <c>end</c> and <c>error</c> fields reported as the turn's usage.</summary>
    private static readonly string[] SpendFields =
    [
        "usage", "num_turns", "total_cost_usd", "total_cost_usd_ticks", "cost_is_partial", "usage_is_incomplete", "modelUsage",
    ];

    /// <summary>Parses one line. Blank or non-JSON lines return null.</summary>
    public static GrokStreamEvent? Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(line);
            root = document.RootElement.Clone();
        }
        catch (JsonException) { return null; }
        if (root.ValueKind != JsonValueKind.Object || Str(root, "type") is not { } type) return null;

        return type switch
        {
            "text" => Str(root, "data") is { } text ? new GrokStreamEvent.Text(text) : null,
            "thought" => Str(root, "data") is { } thought ? new GrokStreamEvent.Thought(thought) : null,
            "tool_call" => new GrokStreamEvent.ToolCall(Str(root, "toolCallId"), Str(root, "toolName"), Str(root, "title"),
                Str(root, "kind"), root.TryGetProperty("rawInput", out var input) && input.ValueKind == JsonValueKind.Object ? input : null),
            "tool_call_update" => new GrokStreamEvent.ToolCallUpdate(Str(root, "toolCallId"), Str(root, "status")),
            "end" => new GrokStreamEvent.End(Str(root, "stopReason"), Str(root, "sessionId"), Spend(root)),
            "error" => new GrokStreamEvent.Error(Str(root, "message") is { Length: > 0 } message ? message : "Grok reported an error.",
                root.TryGetProperty("cwd", out _), Spend(root)),
            _ => new GrokStreamEvent.Other(type),
        };
    }

    /// <summary>A one-line progress summary of a tool call.</summary>
    public static string Summarize(GrokStreamEvent.ToolCall call)
    {
        var name = call.ToolName ?? call.Title ?? "tool";
        var input = call.RawInput;
        string? First(params string[] keys) =>
            input is { } value ? keys.Select(key => Str(value, key)).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) : null;

        var summary = call.Kind switch
        {
            "execute" => First("command", "cmd") is { } command ? $"ran: {command}" : $"ran: {name}",
            "edit" or "delete" or "move" => First("path", "file_path", "target_file", "filePath") is { } path ? $"edited: {path}" : $"edited ({name})",
            "read" => First("path", "file_path", "target_file", "filePath") is { } path ? $"read: {path}" : $"read ({name})",
            "search" => First("query", "pattern", "regex") is { } query ? $"searched: {query}" : $"searched ({name})",
            "fetch" => First("url", "query") is { } url ? $"fetched: {url}" : $"fetched ({name})",
            _ => $"tool: {name}",
        };
        var oneLine = summary.ReplaceLineEndings(" ");
        return oneLine.Length > MaxSummaryChars ? oneLine[..MaxSummaryChars] + "..." : oneLine;
    }

    private static JsonElement? Spend(JsonElement root)
    {
        var spend = new JsonObject();
        foreach (var field in SpendFields)
            if (root.TryGetProperty(field, out var value))
                spend[field] = JsonNode.Parse(value.GetRawText());
        return spend.Count == 0 ? null : JsonSerializer.SerializeToElement(spend);
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property)
        && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
