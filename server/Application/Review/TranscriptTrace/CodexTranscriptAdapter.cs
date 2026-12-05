using System.Globalization;
using System.Text.Json.Nodes;

namespace Antiphon.Server.Application.Review.TranscriptTrace;

/// <summary>
/// GitHub #147: Codex transcripts as GenAI spans, in the shapes the session runner's <c>CodexTranscriptNormalizer</c>
/// reads (its row kinds, dialect latching and the <c>token_count</c> usage rule are followed here), plus the tool rows the
/// normalizer deliberately skips:
/// <list type="bullet">
/// <item>A rollout (<see cref="MapRollout"/>): one <c>chat {model}</c> span per model response, closed by its
/// <c>event_msg/token_count</c> (usage from <c>last_token_usage</c>); text from <c>agent_message</c> or a thread item's
/// <c>AgentMessage</c>, thinking from <c>agent_reasoning</c> or <c>Reasoning</c>; tools from
/// <c>response_item</c> <c>function_call</c>/<c>custom_tool_call</c>/<c>local_shell_call</c>/<c>web_search_call</c> paired with
/// their <c>*_output</c> by <c>call_id</c> (a non-zero <c>exit_code</c> is <c>ERROR</c>), or, in a rollout that records
/// tools only as thread items, from <c>item_completed</c> <c>CommandExecution</c>, <c>McpToolCall</c>, <c>FileChange</c>,
/// <c>Extension</c> and <c>WebSearch</c> (the first dialect seen wins, as in the normalizer). <c>task_complete</c> and
/// <c>turn_aborted</c> are <c>antiphon.turn_end</c> events, <c>compacted</c>/<c>context_compacted</c>
/// <c>antiphon.compaction</c>.</item>
/// <item><c>codex exec --json</c> stdout (<see cref="MapExecJson"/>): rows carry no times (derived); one <c>chat</c> span per
/// turn (<c>turn.started</c> to <c>turn.completed</c>, usage from its <c>usage</c>), and one <c>execute_tool</c> span per
/// <c>command_execution</c>, <c>mcp_tool_call</c>, <c>file_change</c> or <c>web_search</c> item.</item>
/// </list>
/// </summary>
public static class CodexTranscriptAdapter
{
    private static readonly HashSet<string> ThreadToolItems = new(StringComparer.Ordinal)
    {
        "CommandExecution", "McpToolCall", "FileChange", "Extension", "WebSearch", "ImageView", "CollabToolCall",
    };

    private static readonly HashSet<string> ExecToolItems = new(StringComparer.Ordinal)
    {
        "command_execution", "mcp_tool_call", "file_change", "web_search", "collab_tool_call",
    };

    public static TranscriptMapResult MapRollout(TranscriptTraceContext ctx, TraceSpanDraft parent, IEnumerable<string> lines)
    {
        var result = new TranscriptMapResult { Format = TranscriptFormat.CodexRollout, Provider = ReviewTraceProviders.OpenAi };
        var rows = Parse(lines, result);
        var clock = new TranscriptClock(ctx.Anchor, null, rows.Count);
        var state = new State(ctx, parent, result);
        string? toolDialect = null;
        string? messageDialect = null;

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var time = clock.At(index, J.Time(row["timestamp"]), result);
            var payload = row["payload"] as JsonObject;
            switch (J.Str(row["type"]))
            {
                case "session_meta":
                    result.SessionId ??= J.Str(payload?["id"]) ?? J.Str(payload?["session_id"]);
                    result.CliVersion ??= J.Str(payload?["cli_version"]);
                    parent.Set("antiphon.codex.originator", J.Str(payload?["originator"]));
                    parent.Set("antiphon.codex.model_provider", J.Str(payload?["model_provider"]));
                    break;
                case "turn_context":
                    if (J.Str(payload?["model"]) is { Length: > 0 } model)
                    {
                        state.Model = model;
                        result.Model ??= model;
                    }
                    break;
                case "compacted":
                    TranscriptSpans.Compaction(parent, time, "auto", null, null, result);
                    break;
                case "event_msg" when payload is not null:
                    Event(payload!, time);
                    break;
                case "response_item" when payload is not null:
                    Response(payload!, time);
                    break;
            }
        }

        state.CloseChat(result.Last ?? ctx.Anchor);
        state.CloseTools(result.Last ?? ctx.Anchor);
        return result;

        void Event(JsonObject payload, DateTime time)
        {
            switch (J.Str(payload["type"]))
            {
                case "task_started":
                    state.Trigger = time;
                    break;
                case "user_message":
                    if ((messageDialect ??= "flat") == "flat" && J.Str(payload["message"]) is { Length: > 0 } prompt)
                        state.Prompt(time, prompt);
                    break;
                case "agent_message":
                    if ((messageDialect ??= "flat") == "flat")
                        state.Text(time, J.Str(payload["message"]));
                    break;
                case "agent_reasoning":
                    state.Thinking(time, J.Str(payload["text"]));
                    break;
                case "item_completed" when payload["item"] is JsonObject item:
                    Item(item, time);
                    break;
                case "token_count":
                    if (payload["info"] is JsonObject info && info["last_token_usage"] is JsonObject usage)
                    {
                        var chat = state.OpenChat(time);
                        chat.InputTokens = J.Long(usage["input_tokens"]);
                        chat.OutputTokens = J.Long(usage["output_tokens"]);
                        chat.CacheReadTokens = J.Long(usage["cached_input_tokens"]);
                        var written = J.Long(usage["cache_write_input_tokens"]);
                        chat.CacheCreationTokens = written > 0 ? written : null;
                        chat.ReasoningTokens = J.Long(usage["reasoning_output_tokens"]);
                        state.CloseChat(time);
                    }
                    break;
                case "task_complete":
                    state.CloseChat(time);
                    if (payload["error"] is { } failure && J.Json(failure) is { Length: > 0 } detail)
                    {
                        result.IsError = true;
                        state.Error(time, detail);
                    }
                    TranscriptSpans.TurnEnd(parent, time, "end_turn", result);
                    break;
                case "turn_aborted":
                    state.CloseChat(time);
                    TranscriptSpans.TurnEnd(parent, time, "cancelled", result);
                    break;
                case "context_compacted":
                    TranscriptSpans.Compaction(parent, time, "auto", null, null, result);
                    break;
                case "error":
                    state.Error(time, J.Str(payload["message"]) ?? "error");
                    break;
            }
        }

        void Item(JsonObject item, DateTime time)
        {
            var type = J.Str(item["type"]);
            switch (type)
            {
                case "UserMessage":
                    if ((messageDialect ??= "item") == "item" && J.Text(item["content"]) is { Length: > 0 } prompt)
                        state.Prompt(time, prompt);
                    break;
                case "AgentMessage":
                    if ((messageDialect ??= "item") == "item")
                        state.Text(time, J.Text(item["content"]));
                    break;
                case "Reasoning":
                    state.Thinking(time, J.Text(item["summary_text"]) ?? J.Text(item["raw_content"]));
                    break;
                default:
                    if (type is not null && ThreadToolItems.Contains(type) && (toolDialect ??= "item") == "item")
                    {
                        var start = J.UnixMs(item["started_at_ms"]) ?? time;
                        var end = J.UnixMs(item["completed_at_ms"]) ?? time;
                        var name = type switch
                        {
                            "CommandExecution" => "shell",
                            "FileChange" => "apply_patch",
                            "McpToolCall" => $"{J.Str(item["server"])}.{J.Str(item["tool"])}".Trim('.'),
                            "Extension" => J.Str(item["kind"]) ?? "extension",
                            _ => type,
                        };
                        var id = J.Str(item["id"]) ?? $"item:{time.Ticks.ToString(CultureInfo.InvariantCulture)}";
                        var input = item.DeepClone().AsObject();
                        foreach (var key in new[] { "aggregated_output", "output", "result", "started_at_ms", "completed_at_ms" })
                            input.Remove(key);
                        var span = state.StartTool(id, name, start, TranscriptContent.RedactJson(input), json: true);
                        var output = J.Str(item["aggregated_output"]) ?? J.Str(item["output"]) ?? J.Json(item["result"]);
                        var failed = J.Long(item["exit_code"]) is { } code ? code != 0 : J.Str(item["status"]) is { } status ? IsFailed(status) : (bool?)null;
                        state.EndTool(id, span, end, failed, output);
                    }
                    break;
            }
        }

        void Response(JsonObject payload, DateTime time)
        {
            var type = J.Str(payload["type"]);
            switch (type)
            {
                case "function_call" or "custom_tool_call" or "local_shell_call" or "web_search_call":
                    if ((toolDialect ??= "response") != "response")
                        return;
                    var id = J.Str(payload["call_id"]) ?? J.Str(payload["id"]) ?? $"call:{time.Ticks.ToString(CultureInfo.InvariantCulture)}";
                    var name = type switch
                    {
                        "local_shell_call" => "local_shell",
                        "web_search_call" => "web_search",
                        _ => J.Str(payload["name"]) ?? type,
                    };
                    var arguments = type switch
                    {
                        "function_call" => J.Str(payload["arguments"]),
                        "custom_tool_call" => J.Str(payload["input"]),
                        _ => J.Json(payload["action"]),
                    };
                    var json = type != "custom_tool_call";
                    var span = state.StartTool(id, name, time, json ? TranscriptContent.RedactJson(arguments) : arguments, json);
                    if (type == "web_search_call")
                        state.EndTool(id, span, time, J.Str(payload["status"]) is { } status ? IsFailed(status) : (bool?)null, null);
                    break;
                case "function_call_output" or "custom_tool_call_output":
                    if (toolDialect != "response")
                        return;
                    var callId = J.Str(payload["call_id"]);
                    var (text, exitCode) = ToolOutput(payload["output"]);
                    if (callId is not null && state.Tool(callId) is { } open)
                        state.EndTool(callId, open, time, exitCode is { } code ? code != 0 : false, text);
                    break;
            }
        }
    }

    public static TranscriptMapResult MapExecJson(TranscriptTraceContext ctx, TraceSpanDraft parent, IEnumerable<string> lines,
        DateTime? capturedAt = null)
    {
        var result = new TranscriptMapResult { Format = TranscriptFormat.CodexExecJson, Provider = ReviewTraceProviders.OpenAi };
        var rows = Parse(lines, result);
        TimeSpan? duration = capturedAt is { } end && ReviewTraceMapper.Utc(end) > ctx.Anchor ? ReviewTraceMapper.Utc(end) - ctx.Anchor : null;
        var clock = new TranscriptClock(ctx.Anchor, duration, rows.Count);
        var state = new State(ctx, parent, result);

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var time = clock.At(index, J.Time(row["timestamp"]), result);
            switch (J.Str(row["type"]))
            {
                case "thread.started":
                    result.SessionId ??= J.Str(row["thread_id"]);
                    break;
                case "turn.started":
                    state.Trigger = time;
                    state.OpenChat(time);
                    break;
                case "item.started" when row["item"] is JsonObject item:
                    if (J.Str(item["type"]) is { } started && ExecToolItems.Contains(started))
                        StartExecTool(state, item, started, time);
                    break;
                case "item.completed" when row["item"] is JsonObject item:
                    switch (J.Str(item["type"]))
                    {
                        case "agent_message":
                            state.Text(time, J.Str(item["text"]));
                            break;
                        case "reasoning":
                            state.Thinking(time, J.Str(item["text"]));
                            break;
                        case "error":
                            state.Error(time, J.Str(item["message"]) ?? "error");
                            break;
                        case { } kind when ExecToolItems.Contains(kind):
                            var id = J.Str(item["id"]) ?? $"item:{index.ToString(CultureInfo.InvariantCulture)}";
                            var span = state.Tool(id) ?? StartExecTool(state, item, kind, time);
                            var output = J.Str(item["aggregated_output"]) ?? J.Json(item["result"]) ?? J.Json(item["changes"]);
                            bool? failed = J.Long(item["exit_code"]) is { } code ? code != 0
                                : J.Json(item["error"]) is { Length: > 0 } ? true
                                : J.Str(item["status"]) is { } status ? IsFailed(status) : (bool?)null;
                            state.EndTool(id, span, time, failed, output, J.Json(item["error"]));
                            break;
                    }
                    break;
                case "turn.completed":
                {
                    var chat = state.OpenChat(time);
                    if (row["usage"] is JsonObject usage)
                    {
                        chat.InputTokens = J.Long(usage["input_tokens"]);
                        chat.OutputTokens = J.Long(usage["output_tokens"]);
                        chat.CacheReadTokens = J.Long(usage["cached_input_tokens"]);
                    }
                    state.CloseChat(time);
                    TranscriptSpans.TurnEnd(parent, time, "end_turn", result);
                    break;
                }
                case "turn.failed":
                    result.IsError = true;
                    state.Error(time, J.Str((row["error"] as JsonObject)?["message"]) ?? "turn failed");
                    state.CloseChat(time);
                    TranscriptSpans.TurnEnd(parent, time, "error", result);
                    break;
                case "error":
                    state.Error(time, J.Str(row["message"]) ?? "error");
                    break;
            }
        }

        state.CloseChat(result.Last ?? ctx.Anchor);
        state.CloseTools(result.Last ?? ctx.Anchor);
        return result;
    }

    private static TraceSpanDraft StartExecTool(State state, JsonObject item, string kind, DateTime time)
    {
        var id = J.Str(item["id"]) ?? $"item:{time.Ticks.ToString(CultureInfo.InvariantCulture)}";
        var name = kind switch
        {
            "command_execution" => "shell",
            "file_change" => "apply_patch",
            "mcp_tool_call" => $"{J.Str(item["server"])}.{J.Str(item["tool"])}".Trim('.'),
            _ => kind,
        };
        var input = item.DeepClone().AsObject();
        foreach (var key in new[] { "aggregated_output", "result", "status", "exit_code", "error" })
            input.Remove(key);
        return state.StartTool(id, name, time, TranscriptContent.RedactJson(input), json: true);
    }

    private static bool IsFailed(string status) =>
        status.Equals("failed", StringComparison.OrdinalIgnoreCase) || status.Equals("error", StringComparison.OrdinalIgnoreCase);

    /// <summary>A function call's output: plain text, or Codex's <c>{ output, metadata: { exit_code } }</c> JSON.</summary>
    private static (string? Text, long? ExitCode) ToolOutput(JsonNode? node)
    {
        var raw = J.Str(node) ?? J.Json(node);
        if (raw is null)
            return (null, null);
        if (raw.StartsWith('{') && J.Parse(raw) is { } parsed && parsed["output"] is not null)
            return (J.Str(parsed["output"]) ?? J.Json(parsed["output"]), J.Long((parsed["metadata"] as JsonObject)?["exit_code"]));
        return (raw, null);
    }

    private static List<JsonObject> Parse(IEnumerable<string> lines, TranscriptMapResult result)
    {
        var rows = new List<JsonObject>();
        foreach (var line in lines)
        {
            if (J.Parse(line) is { } row)
                rows.Add(row);
            else if (!string.IsNullOrWhiteSpace(line))
                result.SkippedLines++;
        }
        return rows;
    }

    /// <summary>The open model call and open tool calls while one Codex transcript is read.</summary>
    private sealed class State(TranscriptTraceContext ctx, TraceSpanDraft parent, TranscriptMapResult result)
    {
        private readonly Dictionary<string, TraceSpanDraft> _tools = new(StringComparer.Ordinal);
        private ChatAccumulator? _chat;
        private string? _pendingInput;
        private int _calls;

        public DateTime? Trigger { get; set; }
        public string? Model { get; set; }

        public ChatAccumulator OpenChat(DateTime time)
        {
            if (_chat is { Closed: false } open)
                return open;
            var start = Trigger is { } trigger && trigger <= time ? trigger : time;
            _chat = TranscriptSpans.Chat(ctx, $"call:{(++_calls).ToString(CultureInfo.InvariantCulture)}", parent.SpanId, start, null);
            _chat.Model = Model;
            _chat.Input = _pendingInput;
            _pendingInput = null;
            return _chat;
        }

        public void CloseChat(DateTime time)
        {
            if (_chat is not { Closed: false } chat)
                return;
            chat.Model ??= Model;
            TranscriptSpans.FinishChat(ctx, chat, result, time);
            Trigger = time;
        }

        public void Prompt(DateTime time, string text)
        {
            TranscriptSpans.Prompt(ctx, parent, time, text, result);
            _pendingInput = _pendingInput is null ? text : _pendingInput + "\n\n" + text;
            if (!parent.Has(TranscriptTraceKeys.InputValue))
                ctx.Content(parent, TranscriptTraceKeys.InputValue, text);
            Trigger = time;
        }

        public void Text(DateTime time, string? text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            var chat = OpenChat(time);
            if (chat.Text.Length > 0)
                chat.Text.Append('\n');
            chat.Text.Append(text);
            chat.Span.Cover(time);
            result.FinalText = text;
        }

        public void Thinking(DateTime time, string? text)
        {
            var chat = OpenChat(time);
            chat.Span.Cover(time);
            if (string.IsNullOrEmpty(text))
                return;
            if (chat.Thinking.Length > 0)
                chat.Thinking.Append('\n');
            chat.Thinking.Append(text);
        }

        public void Error(DateTime time, string message)
        {
            var chat = OpenChat(time);
            chat.ErrorType ??= "api_error";
            chat.ErrorMessage ??= message;
            parent.Events.Add(new ReviewTraceEvent("antiphon.error", time, [.. ctx.EventContent(TranscriptTraceKeys.Error, message)]));
            result.Events++;
        }

        public TraceSpanDraft? Tool(string id) => _tools.GetValueOrDefault(id);

        public TraceSpanDraft StartTool(string id, string name, DateTime time, string? arguments, bool json)
        {
            // A tool call is the model's output: it belongs to the open call, which stays open until its usage row.
            var chat = OpenChat(time);
            chat.ToolNames.Add(name);
            chat.Span.Cover(time);
            var span = TranscriptSpans.Tool(ctx, id, parent.SpanId, name, id, time, arguments, json);
            _tools[id] = span;
            result.ToolSpans++;
            return span;
        }

        public void EndTool(string id, TraceSpanDraft span, DateTime time, bool? failed, string? output, string? error = null)
        {
            TranscriptSpans.FinishTool(ctx, span, time, failed, output, result, error ?? (failed == true ? output : null));
            _tools.Remove(id);
            Trigger = time;
        }

        public void CloseTools(DateTime time)
        {
            foreach (var span in _tools.Values)
                TranscriptSpans.Unfinished(span, time, open: false);
            _tools.Clear();
        }
    }
}
