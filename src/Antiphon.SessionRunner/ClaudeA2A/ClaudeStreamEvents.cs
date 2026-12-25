using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>
/// What one line of <c>claude -p --output-format stream-json --verbose</c> carries, as captured from Claude Code 2.1.354
/// (2026-12-22, against a local fake Messages API). The lines are NDJSON objects tagged by <c>type</c>:
/// <list type="bullet">
/// <item><c>system</c> lines, by <c>subtype</c>: <c>init</c> (<c>session_id</c>, <c>model</c>), <c>api_retry</c>
/// (<c>attempt</c>, <c>max_retries</c>, <c>error_status</c>, <c>error</c>) and <c>permission_denied</c>
/// (<c>tool_name</c>, <c>tool_use_id</c>).</item>
/// <item><c>assistant</c> lines: one whole API message whose <c>message.content</c> holds <c>text</c>, <c>tool_use</c> and
/// <c>thinking</c> blocks.</item>
/// <item><c>user</c> lines: tool results (<c>tool_result</c> blocks with <c>is_error</c>).</item>
/// <item>A last <c>result</c> line: <c>subtype</c> (<c>success</c>, <c>error_max_turns</c>,
/// <c>error_during_execution</c>), <c>is_error</c>, <c>result</c> (the final text), <c>errors</c> and the spend fields.</item>
/// </list>
/// Lines with a non-null <c>parent_tool_use_id</c> come from a subagent and are not the turn's own progress.
/// </summary>
public abstract record ClaudeStreamEvent
{
    public sealed record Init(string? SessionId, string? Model) : ClaudeStreamEvent;
    public sealed record Text(string Data) : ClaudeStreamEvent;
    public sealed record ToolUse(string? Id, string Name, JsonElement? Input) : ClaudeStreamEvent;
    public sealed record ToolResult(string? ToolUseId, bool IsError) : ClaudeStreamEvent;
    public sealed record PermissionDenied(string? ToolUseId, string ToolName) : ClaudeStreamEvent;
    public sealed record ApiRetry(int? Attempt, int? MaxRetries, int? ErrorStatus, string? Error) : ClaudeStreamEvent;

    /// <param name="Answer">The <c>result</c> field: the final answer, or the error text of an <c>is_error</c> success.</param>
    /// <param name="Errors">The <c>errors</c> field (error_max_turns, error_during_execution).</param>
    public sealed record Result(string? Subtype, bool IsError, string? Answer, string? SessionId,
        IReadOnlyList<string> Errors, JsonElement? Usage) : ClaudeStreamEvent;
}

public static class ClaudeStreamParser
{
    public const string Success = "success";
    private const int MaxSummaryChars = 200;

    /// <summary>The <c>result</c> fields reported as the turn's usage.</summary>
    private static readonly string[] SpendFields =
        ["usage", "num_turns", "total_cost_usd", "modelUsage", "duration_ms", "duration_api_ms"];

    /// <summary>
    /// Parses one line into the events it carries, in order: an assistant message can hold several text and tool blocks.
    /// A blank, non-JSON or unknown line, and any subagent line, gives none.
    /// </summary>
    public static IReadOnlyList<ClaudeStreamEvent> Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return [];
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(line);
            root = document.RootElement.Clone();
        }
        catch (JsonException) { return []; }
        if (root.ValueKind != JsonValueKind.Object || Str(root, "type") is not { } type) return [];
        if (root.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String) return [];

        return type switch
        {
            "system" => SystemLine(root).ToArray(),
            "assistant" => Blocks(root).SelectMany(Assistant).ToArray(),
            "user" => Blocks(root).SelectMany(User).ToArray(),
            "result" =>
            [
                new ClaudeStreamEvent.Result(Str(root, "subtype"), Bool(root, "is_error"), Str(root, "result"),
                    Str(root, "session_id"), Strings(root, "errors"), Spend(root)),
            ],
            _ => [],
        };
    }

    /// <summary>A one-line progress summary of a tool call, named like the Grok and Codex steps.</summary>
    public static string Summarize(ClaudeStreamEvent.ToolUse call)
    {
        string? First(params string[] keys) =>
            call.Input is { } value ? keys.Select(key => Str(value, key)).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) : null;

        var summary = call.Name switch
        {
            "Bash" or "PowerShell" => First("command") is { } command ? $"ran: {command}" : $"ran ({call.Name})",
            "Edit" or "MultiEdit" or "Write" or "NotebookEdit" =>
                First("file_path", "notebook_path") is { } path ? $"edited: {path}" : $"edited ({call.Name})",
            "Read" => First("file_path") is { } path ? $"read: {path}" : "read (Read)",
            "Glob" or "Grep" or "WebSearch" => First("pattern", "query") is { } query ? $"searched: {query}" : $"searched ({call.Name})",
            "WebFetch" => First("url") is { } url ? $"fetched: {url}" : "fetched (WebFetch)",
            _ => $"tool: {call.Name}",
        };
        var oneLine = summary.ReplaceLineEndings(" ");
        return oneLine.Length > MaxSummaryChars ? oneLine[..MaxSummaryChars] + "..." : oneLine;
    }

    private static IEnumerable<ClaudeStreamEvent> SystemLine(JsonElement root) => Str(root, "subtype") switch
    {
        "init" => [new ClaudeStreamEvent.Init(Str(root, "session_id"), Str(root, "model"))],
        "api_retry" => [new ClaudeStreamEvent.ApiRetry(Int(root, "attempt"), Int(root, "max_retries"), Int(root, "error_status"), Str(root, "error"))],
        "permission_denied" => [new ClaudeStreamEvent.PermissionDenied(Str(root, "tool_use_id"), Str(root, "tool_name") ?? "tool")],
        _ => [],
    };

    private static IEnumerable<ClaudeStreamEvent> Assistant(JsonElement block) => Str(block, "type") switch
    {
        "text" when Str(block, "text") is { } text => [new ClaudeStreamEvent.Text(text)],
        "tool_use" => [new ClaudeStreamEvent.ToolUse(Str(block, "id"), Str(block, "name") ?? "tool",
            block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object ? input : null)],
        _ => [],
    };

    private static IEnumerable<ClaudeStreamEvent> User(JsonElement block) =>
        Str(block, "type") == "tool_result"
            ? [new ClaudeStreamEvent.ToolResult(Str(block, "tool_use_id"), Bool(block, "is_error"))]
            : [];

    private static IEnumerable<JsonElement> Blocks(JsonElement root) =>
        root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
        && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray().Where(block => block.ValueKind == JsonValueKind.Object)
            : [];

    private static JsonElement? Spend(JsonElement root)
    {
        var spend = new JsonObject();
        foreach (var field in SpendFields)
            if (root.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null)
                spend[field] = JsonNode.Parse(value.GetRawText());
        return spend.Count == 0 ? null : JsonSerializer.SerializeToElement(spend);
    }

    private static IReadOnlyList<string> Strings(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray()
            : [];

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property)
        && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.True;

    private static int? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number
        && property.TryGetInt32(out var value) ? value : null;
}
