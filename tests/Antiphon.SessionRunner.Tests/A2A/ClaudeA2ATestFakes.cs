using System.Text.Json;

namespace Antiphon.SessionRunner.Tests.Agent2Agent;

/// <summary>
/// claude -p --output-format stream-json --verbose lines in the shapes Claude Code 2.1.354 printed on 2026-12-22 against a
/// local fake Messages API (GitHub #369), trimmed to the fields the runner reads plus a few neighbours.
/// </summary>
internal static class ClaudeLines
{
    /// <summary>Replaced by the session id the fake was started with.</summary>
    public const string Session = GrokLines.Session;

    /// <summary>Verbatim from the capture: the Glob call of a dontAsk turn (session id swapped for the placeholder).</summary>
    public const string CapturedGlobCall =
        """{"type":"assistant","message":{"id":"msg_fake_t","type":"message","role":"assistant","model":"claude-opus-5-6","content":[{"type":"tool_use","id":"toolu_fake1","name":"Glob","input":{"pattern":"*.md"}}],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":1,"cache_creation_input_tokens":0,"cache_read_input_tokens":0},"context_management":null},"parent_tool_use_id":null,"session_id":"__SESSION__","uuid":"1ba898fb-e815-47b9-b4ed-4e422a417cd1","timestamp":"2026-12-22T09:22:11.522Z","request_id":"req_fake"}""";

    /// <summary>Verbatim from the capture: a resume of a session Claude never stored.</summary>
    public const string CapturedNoConversation =
        """{"type":"result","subtype":"error_during_execution","duration_ms":0,"duration_api_ms":0,"is_error":true,"num_turns":0,"stop_reason":null,"session_id":"__SESSION__","total_cost_usd":0,"usage":{"input_tokens":0,"output_tokens":0},"modelUsage":{},"permission_denials":[],"uuid":"377c9bf0-11b9-4290-96e4-4606b2905705","errors":["No conversation found with session ID: __SESSION__"],"startup_failure_reason":"resume_target_not_found","result_index":0}""";

    public static string Init(string permissionMode = "dontAsk") => JsonSerializer.Serialize(new
    {
        type = "system", subtype = "init", cwd = "C:\\work", session_id = Session, model = "claude-opus-5-6", permissionMode,
        apiKeySource = "none", claude_code_version = "2.1.354",
    });

    public static string Text(string text, string? parent = null) => Assistant(new { type = "text", text }, parent);
    public static string Thinking(string thinking) => Assistant(new { type = "thinking", thinking, signature = "sig" });
    public static string ToolUse(string id, string name, object input) => Assistant(new { type = "tool_use", id, name, input });

    public static string ToolResult(string id, string content, bool isError = false) => JsonSerializer.Serialize(new
    {
        type = "user",
        message = new { role = "user", content = new[] { new { tool_use_id = id, type = "tool_result", content, is_error = isError } } },
        parent_tool_use_id = (string?)null,
        session_id = Session,
    });

    public static string Denied(string id, string tool) => JsonSerializer.Serialize(new
    {
        type = "system", subtype = "permission_denied", tool_name = tool, tool_use_id = id, decision_reason_type = "mode",
        message = $"Permission to use {tool} has been denied because Claude Code is running in don't ask mode.",
        session_id = Session,
    });

    public static string ApiRetry(int attempt, int status, string error) => JsonSerializer.Serialize(new
    {
        type = "system", subtype = "api_retry", attempt, max_retries = 10, retry_delay_ms = 581, error_status = status, error,
        session_id = Session,
    });

    public static string Result(string? result, string subtype = "success", bool isError = false, string[]? errors = null) =>
        JsonSerializer.Serialize(new
        {
            duration_api_ms = 372, stop_reason = "end_turn", session_id = Session, total_cost_usd = 0.0003,
            usage = new { input_tokens = 20, output_tokens = 7 },
            modelUsage = new Dictionary<string, object> { ["claude-opus-5-6"] = new { inputTokens = 20, outputTokens = 7, costUSD = 0.0003 } },
            permission_denials = Array.Empty<object>(), terminal_reason = "completed", is_error = isError, num_turns = 2, subtype,
            result, type = "result", duration_ms = 1270, uuid = "9962ee5f-97f9-4b59-a807-752940ef5136", errors,
        });

    public static FakeTurn Turn(string answer) => new([Init(), Text(answer), Result(answer)]);

    private static string Assistant(object block, string? parent = null) => JsonSerializer.Serialize(new
    {
        type = "assistant",
        message = new
        {
            id = "msg_1", type = "message", role = "assistant", model = "claude-opus-5-6", content = new[] { block },
            stop_reason = (string?)null, usage = new { input_tokens = 10, output_tokens = 1 },
        },
        parent_tool_use_id = parent,
        session_id = Session,
    });
}
