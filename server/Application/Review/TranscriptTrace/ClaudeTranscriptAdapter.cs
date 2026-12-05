using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Antiphon.Server.Application.Review.TranscriptTrace;

/// <summary>
/// GitHub #147: Claude Code transcripts as GenAI spans. One mapper reads both shapes Claude writes, because they share the
/// message rows (<c>assistant</c> and <c>user</c> lines with <c>message.content</c> blocks):
/// <list type="bullet">
/// <item>A session file (<see cref="MapSession"/>): rows carry <c>timestamp</c>, <c>uuid</c> and <c>isSidechain</c>.
/// Sub-agents live in <c>{sessionId}/subagents/agent-{agentId}.jsonl</c> (or, in older files, inline as
/// <c>isSidechain: true</c> rows); each becomes an <c>invoke_agent</c> span nested under the <c>Task</c>/<c>Agent</c> tool
/// span that started it, matched by the tool result's <c>toolUseResult.agentId</c>, else by the prompt, else in order.</item>
/// <item>A one-shot <c>claude -p --output-format stream-json --verbose</c> stream (<see cref="MapStreamJson"/>): rows carry no
/// times (they are derived from event order and the <c>result</c> event's <c>duration_ms</c>); a sub-agent's rows carry
/// <c>parent_tool_use_id</c>, which nests them under that tool span; <c>system/init</c> gives the model and CLI version and
/// <c>result</c> the totals (<c>total_cost_usd</c>, <c>usage</c>, <c>modelUsage</c>, <c>duration_ms</c>).</item>
/// </list>
/// One <c>chat {model}</c> span per <c>message.id</c> (text, thinking and tool-use blocks of one API call share it; its
/// usage is the largest any of its rows carries), one <c>execute_tool {name}</c> span per <c>tool_use</c> block, closed by
/// the <c>tool_result</c> with its id (<c>is_error</c> makes it <c>ERROR</c>; <c>toolUseResult.structuredPatch</c> becomes
/// <c>antiphon.tool.diff</c>). <c>compact_boundary</c> and <c>isCompactSummary</c> rows are <c>antiphon.compaction</c> and
/// <c>antiphon.compaction.summary</c> events on the agent span; prompts are <c>antiphon.user_prompt</c> events.
/// </summary>
public static class ClaudeTranscriptAdapter
{
    private static readonly HashSet<string> AgentTools = new(StringComparer.Ordinal) { "Task", "Agent" };

    public static TranscriptMapResult MapSession(TranscriptTraceContext ctx, TraceSpanDraft parent, IEnumerable<string> lines,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? sidechains = null)
    {
        var mapper = new Mapper(ctx, parent, TranscriptFormat.ClaudeSession);
        var main = new List<JsonObject>();
        var inline = new List<(string Key, List<JsonObject> Rows)>();
        foreach (var row in Rows(lines, mapper.Result))
        {
            if (J.Bool(row["isSidechain"]) == true)
            {
                var key = J.Str(row["agentId"]) ?? "inline";
                var index = inline.FindIndex(g => g.Key == key);
                if (index < 0)
                {
                    inline.Add((key, new List<JsonObject>()));
                    index = inline.Count - 1;
                }
                inline[index].Rows.Add(row);
            }
            else
            {
                main.Add(row);
            }
        }

        var clock = new TranscriptClock(ctx.Anchor, null, main.Count);
        mapper.Run(main, clock, mapper.Main);

        var pending = inline.Select(g => (g.Key, Rows: (IReadOnlyList<JsonObject>)g.Rows)).ToList();
        foreach (var (key, file) in sidechains ?? new Dictionary<string, IReadOnlyList<string>>())
            pending.Add((key, Rows(file, mapper.Result).ToList()));
        mapper.RunSidechains(pending);
        return mapper.Finish();
    }

    /// <param name="capturedAt">When the stream's snapshot was taken (its end), used to place derived times.</param>
    public static TranscriptMapResult MapStreamJson(TranscriptTraceContext ctx, TraceSpanDraft parent, IEnumerable<string> lines,
        DateTime? capturedAt = null)
    {
        var mapper = new Mapper(ctx, parent, TranscriptFormat.ClaudeStreamJson);
        var rows = Rows(lines, mapper.Result).ToList();
        var durationMs = rows.Where(r => J.Str(r["type"]) == "result").Select(r => J.Long(r["duration_ms"])).LastOrDefault(d => d is not null);
        var start = ctx.Anchor;
        TimeSpan? duration = durationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null;
        if (capturedAt is { } end)
        {
            end = ReviewTraceMapper.Utc(end);
            if (duration is { } known)
                start = end - known;
            else if (end > start)
                duration = end - start;
        }
        mapper.Run(rows, new TranscriptClock(start, duration, rows.Count), mapper.Main);
        return mapper.Finish();
    }

    /// <summary>The parsed rows, without the snapshot header and Antiphon's own markers (a gap is an event on the parent).</summary>
    private static IEnumerable<JsonObject> Rows(IEnumerable<string> lines, TranscriptMapResult result)
    {
        foreach (var line in lines)
        {
            if (J.Parse(line) is not { } row)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    result.SkippedLines++;
                continue;
            }
            yield return row;
        }
    }

    private sealed class AgentStream(TraceSpanDraft span)
    {
        public TraceSpanDraft Span { get; } = span;
        public Dictionary<string, ChatAccumulator> Chats { get; } = new(StringComparer.Ordinal);
        public DateTime? Trigger { get; set; }
        public string? PendingInput { get; set; }
        public DateTime Last { get; set; }
    }

    private sealed class ToolCall(TraceSpanDraft span, string name, string? prompt, string? agentType)
    {
        public TraceSpanDraft Span { get; } = span;
        public string Name { get; } = name;
        public string? Prompt { get; } = prompt;
        public string? AgentType { get; } = agentType;
        public string? AgentId { get; set; }
        public bool Done { get; set; }
        public bool HasSubAgent { get; set; }
    }

    private sealed class Mapper
    {
        private readonly TranscriptTraceContext _ctx;
        private readonly Dictionary<string, ToolCall> _tools = new(StringComparer.Ordinal);
        private readonly List<ToolCall> _toolOrder = [];
        private readonly List<ChatAccumulator> _chats = [];
        private readonly Dictionary<string, AgentStream> _subAgents = new(StringComparer.Ordinal);

        public Mapper(TranscriptTraceContext ctx, TraceSpanDraft parent, TranscriptFormat format)
        {
            _ctx = ctx;
            Main = new AgentStream(parent);
            Result = new TranscriptMapResult { Format = format, Provider = ReviewTraceProviders.Anthropic };
        }

        public AgentStream Main { get; }
        public TranscriptMapResult Result { get; }

        public void Run(IReadOnlyList<JsonObject> rows, TranscriptClock clock, AgentStream stream)
        {
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                var time = clock.At(index, J.Time(row["timestamp"]), Result);
                var target = stream;
                if (J.Str(row["parent_tool_use_id"]) is { Length: > 0 } parentTool && _tools.TryGetValue(parentTool, out var owner))
                    target = SubAgentFor(parentTool, owner, time);
                Process(row, time, target);
                target.Last = time;
            }
        }

        public void RunSidechains(List<(string Key, IReadOnlyList<JsonObject> Rows)> pending)
        {
            // Rounds, so a sub-agent's own Task call can claim a deeper sidechain once its parent has been mapped.
            var progress = true;
            while (pending.Count > 0 && progress)
            {
                progress = false;
                foreach (var item in pending.ToList())
                {
                    var agentId = AgentIdOf(item.Key, item.Rows);
                    var owner = _toolOrder.FirstOrDefault(t => !t.HasSubAgent && agentId is not null && t.AgentId == agentId);
                    if (owner is null)
                        continue;
                    RunSidechain(item, owner);
                    pending.Remove(item);
                    progress = true;
                }
            }

            foreach (var item in pending.ToList())
            {
                var prompt = FirstPrompt(item.Rows);
                var owner = _toolOrder.FirstOrDefault(t => !t.HasSubAgent && AgentTools.Contains(t.Name) && prompt is not null && t.Prompt == prompt)
                    ?? _toolOrder.FirstOrDefault(t => !t.HasSubAgent && AgentTools.Contains(t.Name));
                RunSidechain(item, owner);
                pending.Remove(item);
            }
        }

        private void RunSidechain((string Key, IReadOnlyList<JsonObject> Rows) item, ToolCall? owner)
        {
            var first = item.Rows.Select(r => J.Time(r["timestamp"])).FirstOrDefault(t => t is not null) ?? owner?.Span.Start ?? _ctx.Anchor;
            AgentStream stream;
            if (owner is not null)
            {
                owner.HasSubAgent = true;
                stream = new AgentStream(TranscriptSpans.SubAgent(_ctx, $"side:{item.Key}", owner.Span.SpanId, owner.AgentType ?? "subagent", first));
            }
            else
            {
                stream = new AgentStream(TranscriptSpans.SubAgent(_ctx, $"side:{item.Key}", Main.Span.SpanId, "sidechain", first));
                stream.Span.Set("antiphon.subagent.unmatched", true);
            }
            stream.Span.Set("antiphon.subagent.id", AgentIdOf(item.Key, item.Rows));
            Result.SubAgents++;
            Run(item.Rows, new TranscriptClock(first, null, item.Rows.Count), stream);
            CloseStream(stream);
        }

        private static string? AgentIdOf(string key, IReadOnlyList<JsonObject> rows) =>
            rows.Select(r => J.Str(r["agentId"])).FirstOrDefault(id => id is not null)
            ?? (key.StartsWith("agent-", StringComparison.Ordinal) ? key["agent-".Length..] : key == "inline" ? null : key);

        private static string? FirstPrompt(IReadOnlyList<JsonObject> rows)
        {
            foreach (var row in rows)
            {
                if (J.Str(row["type"]) != "user" || row["message"] is not JsonObject message)
                    continue;
                if (PromptText(message["content"]) is { Length: > 0 } text)
                    return text;
            }
            return null;
        }

        private AgentStream SubAgentFor(string toolUseId, ToolCall owner, DateTime time)
        {
            if (_subAgents.TryGetValue(toolUseId, out var stream))
                return stream;
            owner.HasSubAgent = true;
            stream = new AgentStream(TranscriptSpans.SubAgent(_ctx, $"tool:{toolUseId}", owner.Span.SpanId, owner.AgentType ?? "subagent", time));
            stream.Span.Set("antiphon.subagent.tool_call_id", toolUseId);
            _subAgents[toolUseId] = stream;
            Result.SubAgents++;
            return stream;
        }

        private void Process(JsonObject row, DateTime time, AgentStream stream)
        {
            switch (J.Str(row["type"]))
            {
                case "system":
                    SystemRow(row, time, stream);
                    break;
                case "user":
                    User(row, time, stream);
                    break;
                case "assistant":
                    Assistant(row, time, stream);
                    break;
                case "result":
                    ResultRow(row);
                    break;
                case "antiphon_native_gap":
                    Main.Span.Events.Add(new ReviewTraceEvent("antiphon.transcript.gap", time, []));
                    Result.Events++;
                    break;
                case "antiphon_transcript_snapshot" or "antiphon_tool_summary" or "summary" or null:
                    break;
                default:
                    Result.SkippedLines++;
                    break;
            }
        }

        private void SystemRow(JsonObject row, DateTime time, AgentStream stream)
        {
            switch (J.Str(row["subtype"]))
            {
                case "init":
                    Result.Model ??= J.Str(row["model"]);
                    Result.CliVersion ??= J.Str(row["claude_code_version"]);
                    Result.SessionId ??= J.Str(row["session_id"]);
                    if (row["tools"] is JsonArray tools)
                        stream.Span.Set("antiphon.tools.count", (long)tools.Count);
                    break;
                case "compact_boundary":
                    var metadata = row["compactMetadata"] as JsonObject ?? row["compact_metadata"] as JsonObject;
                    TranscriptSpans.Compaction(stream.Span, time, J.Str(metadata?["trigger"]) ?? "unknown",
                        J.Long(metadata?["preTokens"] ?? metadata?["pre_tokens"]), null, Result);
                    break;
            }
            Result.SessionId ??= J.Str(row["sessionId"]) ?? J.Str(row["session_id"]);
        }

        private void User(JsonObject row, DateTime time, AgentStream stream)
        {
            Result.SessionId ??= J.Str(row["sessionId"]) ?? J.Str(row["session_id"]);
            if (row["message"] is not JsonObject message)
                return;
            var content = message["content"];
            if (J.Bool(row["isCompactSummary"]) == true)
            {
                var summary = J.Text(content) ?? "";
                stream.Span.Events.Add(new ReviewTraceEvent("antiphon.compaction.summary", time,
                [
                    new("antiphon.compaction.summary_chars", (long)summary.Length),
                    .. _ctx.EventContent(TranscriptTraceKeys.CompactionSummaryText, summary),
                ]));
                Result.Events++;
                return;
            }

            var toolResult = row["toolUseResult"] ?? row["tool_use_result"];
            if (content is JsonArray blocks)
            {
                foreach (var block in blocks.OfType<JsonObject>())
                {
                    if (J.Str(block["type"]) == "tool_result")
                        ToolResult(block, toolResult, time, stream);
                }
            }

            if (PromptText(content) is { Length: > 0 } prompt)
            {
                var meta = J.Bool(row["isMeta"]) == true;
                TranscriptSpans.Prompt(_ctx, stream.Span, time, prompt, Result, meta ? "antiphon.meta_prompt" : "antiphon.user_prompt");
                if (!meta)
                {
                    stream.PendingInput = stream.PendingInput is null ? prompt : stream.PendingInput + "\n\n" + prompt;
                    if (!stream.Span.Has(TranscriptTraceKeys.InputValue))
                        _ctx.Content(stream.Span, TranscriptTraceKeys.InputValue, prompt);
                }
            }
            stream.Trigger = time;
        }

        /// <summary>A user row's own text (a string, or its text blocks), not its tool results.</summary>
        private static string? PromptText(JsonNode? content)
        {
            if (content is JsonArray blocks)
            {
                var builder = new StringBuilder();
                foreach (var block in blocks.OfType<JsonObject>())
                {
                    if (J.Str(block["type"]) != "text" || J.Str(block["text"]) is not { Length: > 0 } text)
                        continue;
                    if (builder.Length > 0)
                        builder.Append('\n');
                    builder.Append(text);
                }
                return builder.Length > 0 ? builder.ToString() : null;
            }
            return J.Str(content);
        }

        private void ToolResult(JsonObject block, JsonNode? toolResult, DateTime time, AgentStream stream)
        {
            var id = J.Str(block["tool_use_id"]);
            if (id is null || !_tools.TryGetValue(id, out var tool) || tool.Done)
            {
                Result.Events++;
                List<KeyValuePair<string, object>> orphan = [];
                if (id is not null)
                    orphan.Add(new("gen_ai.tool.call.id", id));
                stream.Span.Events.Add(new ReviewTraceEvent("antiphon.tool.orphan_result", time, orphan));
                return;
            }
            tool.Done = true;
            var span = tool.Span;
            if (toolResult is JsonObject detail)
            {
                if (detail["structuredPatch"] is JsonArray hunks && hunks.Count > 0)
                {
                    span.Set("antiphon.tool.diff.hunks", (long)hunks.Count);
                    _ctx.Content(span, TranscriptTraceKeys.ToolDiff, Diff(J.Str(detail["filePath"]), hunks));
                }
                if (J.Str(detail["agentId"]) is { Length: > 0 } agentId)
                {
                    tool.AgentId = agentId;
                    span.Set("antiphon.subagent.id", agentId);
                }
                span.Set("antiphon.subagent.duration_ms", J.Long(detail["totalDurationMs"]));
                span.Set("antiphon.subagent.total_tokens", J.Long(detail["totalTokens"]));
                span.Set("antiphon.subagent.tool_uses", J.Long(detail["totalToolUseCount"]));
            }
            var output = J.Text(block["content"]) ?? "";
            var failed = J.Bool(block["is_error"]) == true;
            TranscriptSpans.FinishTool(_ctx, span, time, failed, output, Result, failed ? output : null);
        }

        private static string Diff(string? path, JsonArray hunks)
        {
            var diff = new StringBuilder();
            if (path is { Length: > 0 })
                diff.Append("--- a/").Append(path).Append("\n+++ b/").Append(path).Append('\n');
            foreach (var hunk in hunks.OfType<JsonObject>())
            {
                diff.Append(CultureInfo.InvariantCulture, $"@@ -{J.Long(hunk["oldStart"]) ?? 0},{J.Long(hunk["oldLines"]) ?? 0} ")
                    .Append(CultureInfo.InvariantCulture, $"+{J.Long(hunk["newStart"]) ?? 0},{J.Long(hunk["newLines"]) ?? 0} @@\n");
                if (hunk["lines"] is JsonArray lines)
                    foreach (var line in lines)
                        diff.Append(J.Str(line)).Append('\n');
            }
            return diff.ToString();
        }

        private void Assistant(JsonObject row, DateTime time, AgentStream stream)
        {
            Result.SessionId ??= J.Str(row["sessionId"]) ?? J.Str(row["session_id"]);
            if (row["message"] is not JsonObject message)
                return;
            var messageId = J.Str(message["id"]);
            var key = messageId ?? J.Str(row["uuid"]) ?? $"row:{time.Ticks.ToString(CultureInfo.InvariantCulture)}";
            if (!stream.Chats.TryGetValue(key, out var chat))
            {
                var start = stream.Trigger is { } trigger && trigger <= time ? trigger : time;
                chat = TranscriptSpans.Chat(_ctx, key, stream.Span.SpanId, start, messageId);
                chat.Input = stream.PendingInput;
                stream.PendingInput = null;
                stream.Chats[key] = chat;
                _chats.Add(chat);
            }
            chat.Span.Cover(time);
            if (J.Str(message["model"]) is { Length: > 0 } model && model != "<synthetic>")
            {
                chat.Model ??= model;
                Result.Model ??= model;
            }
            if (J.Str(message["stop_reason"]) is { Length: > 0 } stop)
                chat.StopReason = stop;
            if (message["usage"] is JsonObject usage)
                chat.Usage(J.Long(usage["input_tokens"]), J.Long(usage["output_tokens"]),
                    J.Long(usage["cache_read_input_tokens"]), J.Long(usage["cache_creation_input_tokens"]));
            var error = row["error"];
            if (J.Bool(row["isApiErrorMessage"]) == true || error is not null)
            {
                chat.ErrorType ??= J.Str(error) ?? J.Str((error as JsonObject)?["type"]) ?? "api_error";
                chat.ErrorMessage ??= J.Text(message["content"]);
            }

            if (message["content"] is JsonArray blocks)
            {
                foreach (var block in blocks.OfType<JsonObject>())
                {
                    switch (J.Str(block["type"]))
                    {
                        case "text":
                            if (J.Str(block["text"]) is { Length: > 0 } text)
                            {
                                if (chat.Text.Length > 0)
                                    chat.Text.Append('\n');
                                chat.Text.Append(text);
                            }
                            break;
                        case "thinking":
                            if (J.Str(block["thinking"]) is { Length: > 0 } thought)
                            {
                                if (chat.Thinking.Length > 0)
                                    chat.Thinking.Append('\n');
                                chat.Thinking.Append(thought);
                            }
                            break;
                        case "redacted_thinking":
                            chat.Span.Set("antiphon.thinking.redacted", true);
                            break;
                        case "tool_use" or "server_tool_use":
                            ToolUse(block, time, stream, chat);
                            break;
                    }
                }
            }
            else if (J.Str(message["content"]) is { Length: > 0 } plain)
            {
                chat.Text.Append(plain);
            }
            stream.Trigger = time;
        }

        private void ToolUse(JsonObject block, DateTime time, AgentStream stream, ChatAccumulator chat)
        {
            var id = J.Str(block["id"]) ?? $"anon:{_toolOrder.Count.ToString(CultureInfo.InvariantCulture)}";
            if (_tools.ContainsKey(id))
                return;
            var name = J.Str(block["name"]) ?? "tool";
            var input = block["input"];
            var arguments = input is null ? null : TranscriptContent.RedactJson(input);
            var span = TranscriptSpans.Tool(_ctx, id, stream.Span.SpanId, name, id, time, arguments, json: true);
            var fields = input as JsonObject;
            var call = new ToolCall(span, name, J.Str(fields?["prompt"]), J.Str(fields?["subagent_type"]) ?? J.Str(fields?["description"]));
            _tools[id] = call;
            _toolOrder.Add(call);
            chat.ToolNames.Add(name);
            Result.ToolSpans++;
        }

        private void ResultRow(JsonObject row)
        {
            Result.TotalsRecorded = true;
            Result.DurationMs = J.Long(row["duration_ms"]) ?? Result.DurationMs;
            Result.DurationApiMs = J.Long(row["duration_api_ms"]) ?? Result.DurationApiMs;
            Result.Turns = J.Long(row["num_turns"]) ?? Result.Turns;
            Result.CostUsd = J.Double(row["total_cost_usd"]) ?? Result.CostUsd;
            Result.IsError = J.Bool(row["is_error"]) ?? Result.IsError;
            Result.ResultSubtype = J.Str(row["subtype"]) ?? Result.ResultSubtype;
            Result.FinalText = J.Str(row["result"]) ?? Result.FinalText;
            Result.SessionId ??= J.Str(row["session_id"]);
            if (row["usage"] is JsonObject usage)
            {
                Result.InputTokens = J.Long(usage["input_tokens"]);
                Result.OutputTokens = J.Long(usage["output_tokens"]);
                Result.CacheReadTokens = J.Long(usage["cache_read_input_tokens"]);
                Result.CacheCreationTokens = J.Long(usage["cache_creation_input_tokens"]);
            }
            if (row["modelUsage"] is JsonObject models)
            {
                Result.ModelUsageJson = models.ToJsonString();
                if (Result.Model is null && models.Count > 0)
                    Result.Model = models.First().Key;
            }
        }

        private void CloseStream(AgentStream stream)
        {
            foreach (var chat in stream.Chats.Values)
                TranscriptSpans.FinishChat(_ctx, chat, Result, chat.Span.End);
        }

        public TranscriptMapResult Finish()
        {
            foreach (var chat in _chats)
                TranscriptSpans.FinishChat(_ctx, chat, Result, chat.Span.End);
            // A call without a result ends where the transcript ends (TranscriptTraceFinisher widens parents to cover children).
            var last = Result.Last ?? _ctx.Anchor;
            foreach (var tool in _toolOrder.Where(t => !t.Done))
                TranscriptSpans.Unfinished(tool.Span, last, open: false);
            foreach (var stream in _subAgents.Values)
                stream.Span.Cover(stream.Last);
            return Result;
        }
    }
}
