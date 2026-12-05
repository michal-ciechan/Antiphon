using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Antiphon.Server.Application.Review.TranscriptTrace;

/// <summary>
/// GitHub #147: a Grok Build session's ACP update stream (<c>updates.jsonl</c>, one <c>session/update</c> notification per
/// line) as GenAI spans, reading the rows the session runner's <c>GrokTranscriptNormalizer</c> reads. Times are
/// <c>params._meta.agentTimestampMs</c>, else the row's unix-seconds <c>timestamp</c>. Message and thought chunks are
/// coalesced per <c>promptId</c> into one <c>chat</c> span per response segment (a <c>tool_call</c> closes the segment, as
/// the normalizer does); the turn's usage (<c>turn_completed.usage</c>, model from <c>modelUsage</c>) lands on the turn's
/// last segment, and <c>stop_reason: error</c> makes it <c>ERROR</c>. <c>tool_call</c> starts an <c>execute_tool</c> span
/// (name from <c>_meta["x.ai/tool"].name</c>, else <c>title</c>; input <c>rawInput</c>) that a <c>tool_call_update</c> with
/// status <c>completed</c> or <c>failed</c> closes. <c>auto_compact_completed</c> is an <c>antiphon.compaction</c> event.
/// </summary>
public static class GrokTranscriptAdapter
{
    public static TranscriptMapResult Map(TranscriptTraceContext ctx, TraceSpanDraft parent, IEnumerable<string> lines)
    {
        var result = new TranscriptMapResult { Format = TranscriptFormat.Grok, Provider = ReviewTraceProviders.XAi };
        var rows = new List<JsonObject>();
        foreach (var line in lines)
        {
            if (J.Parse(line) is { } row)
                rows.Add(row);
            else if (!string.IsNullOrWhiteSpace(line))
                result.SkippedLines++;
        }

        var clock = new TranscriptClock(ctx.Anchor, null, rows.Count);
        var tools = new Dictionary<string, TraceSpanDraft>(StringComparer.Ordinal);
        var segments = new Dictionary<string, ChatAccumulator>(StringComparer.Ordinal);
        var lastSegment = new Dictionary<string, ChatAccumulator>(StringComparer.Ordinal);
        var segmentCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var chats = new List<ChatAccumulator>();
        var prompt = new StringBuilder();
        DateTime? promptAt = null;
        DateTime? trigger = null;
        string? pendingInput = null;

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (row["params"] is not JsonObject p || p["update"] is not JsonObject update)
            {
                result.SkippedLines++;
                continue;
            }
            var meta = p["_meta"] as JsonObject;
            var recorded = J.UnixMs(meta?["agentTimestampMs"])
                ?? (J.Long(row["timestamp"]) is { } seconds and > 0 ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : (DateTime?)null);
            var time = clock.At(index, recorded, result);
            var promptId = J.Str(meta?["promptId"]) ?? "";
            result.SessionId ??= J.Str(p["sessionId"]);
            var kind = J.Str(update["sessionUpdate"]);
            if (kind != "user_message_chunk")
                FlushPrompt();

            switch (kind)
            {
                case "user_message_chunk":
                    if (J.Text(update["content"]) is { Length: > 0 } chunk)
                    {
                        promptAt ??= time;
                        prompt.Append(chunk);
                    }
                    break;
                case "agent_message_chunk" or "agent_thought_chunk":
                {
                    if (J.Text(update["content"]) is not { Length: > 0 } text)
                        break;
                    var chat = Segment(promptId, time);
                    var target = kind == "agent_message_chunk" ? chat.Text : chat.Thinking;
                    target.Append(text);
                    chat.Span.Cover(time);
                    if (kind == "agent_message_chunk")
                        result.FinalText = chat.Text.ToString();
                    break;
                }
                case "tool_call":
                {
                    CloseSegment(promptId, time);
                    var id = J.Str(update["toolCallId"]) ?? $"call:{index.ToString(CultureInfo.InvariantCulture)}";
                    var tool = (update["_meta"] as JsonObject)?["x.ai/tool"] as JsonObject;
                    var name = J.Str(tool?["name"]) ?? J.Str(update["title"]) ?? "tool";
                    var arguments = update["rawInput"] is { } raw ? TranscriptContent.RedactJson(raw) : null;
                    var span = TranscriptSpans.Tool(ctx, id, parent.SpanId, name, id, time, arguments, json: true);
                    span.Set("antiphon.tool.kind", J.Str(tool?["kind"]) ?? J.Str(update["kind"]));
                    if (lastSegment.TryGetValue(promptId, out var owner))
                        owner.ToolNames.Add(name);
                    tools[id] = span;
                    result.ToolSpans++;
                    trigger = time;
                    break;
                }
                case "tool_call_update":
                {
                    var id = J.Str(update["toolCallId"]);
                    var status = J.Str(update["status"]);
                    if (id is null || !tools.TryGetValue(id, out var span)
                        || status is not ("completed" or "failed" or "error"))
                        break;
                    var output = J.Text(update["content"]) ?? J.Json(update["rawOutput"]);
                    TranscriptSpans.FinishTool(ctx, span, time, status != "completed", output, result, status != "completed" ? output : null);
                    tools.Remove(id);
                    trigger = time;
                    break;
                }
                case "turn_completed":
                {
                    var chat = lastSegment.GetValueOrDefault(promptId) ?? Segment(promptId, time);
                    CloseSegment(promptId, time);
                    if (update["usage"] is JsonObject usage)
                    {
                        chat.InputTokens = J.Long(usage["inputTokens"]);
                        chat.OutputTokens = J.Long(usage["outputTokens"]);
                        chat.CacheReadTokens = J.Long(usage["cachedReadTokens"]);
                        chat.CacheCreationTokens = J.Long(usage["cacheCreationTokens"]);
                        if (usage["modelUsage"] is JsonObject models && models.Count > 0)
                        {
                            chat.Model ??= models.First().Key;
                            result.Model ??= chat.Model;
                        }
                        chat.Span.Set("antiphon.grok.model_calls", J.Long(usage["modelCalls"]));
                    }
                    var stop = J.Str(update["stop_reason"]);
                    chat.StopReason = stop;
                    if (stop == "error")
                    {
                        chat.ErrorType = "api_error";
                        chat.ErrorMessage = J.Str(update["agent_result"]);
                        result.IsError = true;
                    }
                    TranscriptSpans.FinishChat(ctx, chat, result, time);
                    TranscriptSpans.TurnEnd(parent, time, stop, result);
                    lastSegment.Remove(promptId);
                    trigger = time;
                    break;
                }
                case "auto_compact_completed":
                    TranscriptSpans.Compaction(parent, time, "auto", J.Long(update["tokens_before"]), J.Long(update["tokens_after"]), result);
                    break;
            }
        }

        FlushPrompt();
        var end = result.Last ?? ctx.Anchor;
        foreach (var chat in chats)
            TranscriptSpans.FinishChat(ctx, chat, result, chat.Span.End);
        foreach (var span in tools.Values)
            TranscriptSpans.Unfinished(span, end, open: false);
        return result;

        ChatAccumulator Segment(string promptId, DateTime time)
        {
            if (segments.TryGetValue(promptId, out var open))
                return open;
            var number = segmentCount.GetValueOrDefault(promptId) + 1;
            segmentCount[promptId] = number;
            var key = promptId.Length == 0 ? $"segment:{number}" : $"{promptId}:{number}";
            var start = trigger is { } t && t <= time ? t : time;
            var chat = TranscriptSpans.Chat(ctx, key, parent.SpanId, start, promptId.Length == 0 ? null : promptId);
            chat.Input = pendingInput;
            pendingInput = null;
            segments[promptId] = chat;
            lastSegment[promptId] = chat;
            chats.Add(chat);
            return chat;
        }

        // A tool call ends the response segment; the turn's last segment still takes the turn's usage on turn_completed.
        void CloseSegment(string promptId, DateTime time) => segments.Remove(promptId);

        void FlushPrompt()
        {
            if (prompt.Length == 0)
                return;
            var text = prompt.ToString();
            TranscriptSpans.Prompt(ctx, parent, promptAt ?? ctx.Anchor, text, result);
            pendingInput = pendingInput is null ? text : pendingInput + "\n\n" + text;
            if (!parent.Has(TranscriptTraceKeys.InputValue))
                ctx.Content(parent, TranscriptTraceKeys.InputValue, text);
            trigger = promptAt;
            prompt.Clear();
            promptAt = null;
        }
    }
}
