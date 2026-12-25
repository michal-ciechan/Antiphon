using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.Server.Application.Review.TranscriptTrace;

/// <summary>GitHub #147: one model call while its rows are read; <see cref="TranscriptSpans.FinishChat"/> turns it into attributes.</summary>
internal sealed class ChatAccumulator(TraceSpanDraft span)
{
    public TraceSpanDraft Span { get; } = span;
    public StringBuilder Text { get; } = new();
    public StringBuilder Thinking { get; } = new();
    public List<string> ToolNames { get; } = [];
    public string? Input { get; set; }
    public string? Model { get; set; }
    public string? StopReason { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CacheReadTokens { get; set; }
    public long? CacheCreationTokens { get; set; }
    public long? ReasoningTokens { get; set; }
    public string? ErrorType { get; set; }
    public string? ErrorMessage { get; set; }
    public bool Closed { get; set; }

    public void Usage(long? input, long? output, long? cacheRead, long? cacheCreation)
    {
        // Claude repeats one call's usage on every row of the call; the largest value is the call's.
        InputTokens = Max(InputTokens, input);
        OutputTokens = Max(OutputTokens, output);
        CacheReadTokens = Max(CacheReadTokens, cacheRead);
        CacheCreationTokens = Max(CacheCreationTokens, cacheCreation);
    }

    private static long? Max(long? a, long? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
}

/// <summary>
/// GitHub #147: the span shapes every adapter shares, so a Claude, Codex and Grok transcript map to the same names:
/// <c>chat {model}</c> (client span, <c>openinference.span.kind: LLM</c>) and <c>execute_tool {tool}</c>
/// (<c>openinference.span.kind: TOOL</c>), with sub-agents as <c>invoke_agent {agent}</c> (<c>AGENT</c>).
/// </summary>
internal static class TranscriptSpans
{
    public static ChatAccumulator Chat(TranscriptTraceContext ctx, string key, string parent, DateTime start, string? responseId)
    {
        var span = ctx.Add($"chat:{key}", parent, "chat", ReviewTraceMapper.KindClient, start);
        span.Set("gen_ai.operation.name", "chat");
        span.Set("openinference.span.kind", "LLM");
        span.Set("gen_ai.response.id", responseId);
        return new ChatAccumulator(span);
    }

    public static void FinishChat(TranscriptTraceContext ctx, ChatAccumulator chat, TranscriptMapResult result, DateTime end)
    {
        if (chat.Closed)
            return;
        chat.Closed = true;
        var span = chat.Span;
        span.Cover(end);
        var model = chat.Model ?? result.Model;
        span.Name = $"chat {model ?? "model"}";
        Provider(span, result.Provider);
        if (model is not null)
        {
            span.Set("gen_ai.request.model", model);
            span.Set("gen_ai.response.model", model);
            span.Set("llm.model_name", model);
        }
        if (chat.InputTokens is not null || chat.OutputTokens is not null || chat.CacheReadTokens is not null || chat.CacheCreationTokens is not null)
        {
            long input = chat.InputTokens ?? 0, output = chat.OutputTokens ?? 0;
            span.Set("gen_ai.usage.input_tokens", input);
            span.Set("gen_ai.usage.output_tokens", output);
            span.Set("gen_ai.usage.cache_read.input_tokens", chat.CacheReadTokens);
            span.Set("gen_ai.usage.cache_creation.input_tokens", chat.CacheCreationTokens);
            span.Set("llm.token_count.prompt", input);
            span.Set("llm.token_count.completion", output);
            span.Set("llm.token_count.total", input + output);
            result.AddUsage(chat.InputTokens, chat.OutputTokens, chat.CacheReadTokens, chat.CacheCreationTokens);
        }
        span.Set("antiphon.usage.reasoning_tokens", chat.ReasoningTokens);
        if (chat.StopReason is { Length: > 0 } stop)
            span.Set("gen_ai.response.finish_reasons", new[] { stop });
        if (chat.Text.Length > 0)
            span.Set("antiphon.output.chars", (long)chat.Text.Length);
        if (chat.ToolNames.Count > 0)
            span.Set("antiphon.tool_calls", chat.ToolNames.ToArray());
        if (chat.Thinking.Length > 0)
        {
            span.Set(TranscriptTraceKeys.ThinkingChars, (long)chat.Thinking.Length);
            span.Events.Add(new ReviewTraceEvent("antiphon.thinking", span.Start,
            [
                new(TranscriptTraceKeys.ThinkingChars, (long)chat.Thinking.Length),
            ]));
            ctx.Content(span, TranscriptTraceKeys.ThinkingText, chat.Thinking.ToString());
        }
        ctx.Content(span, TranscriptTraceKeys.InputValue, chat.Input);
        ctx.Content(span, TranscriptTraceKeys.OutputValue, chat.Text.Length > 0 ? chat.Text.ToString() : null);
        if (chat.ErrorType is { } error)
        {
            span.Fail(error, chat.ErrorMessage is null ? error : TranscriptContent.Preview(TranscriptContent.Redact(chat.ErrorMessage), 256));
        }
        else
        {
            span.Status = ReviewTraceMapper.StatusOk;
        }
        span.Set(TranscriptTraceKeys.Timing, result.TimesRecorded ? TranscriptTraceKeys.TimingRecorded : TranscriptTraceKeys.TimingDerived);
        result.ChatSpans++;
    }

    public static TraceSpanDraft Tool(TranscriptTraceContext ctx, string key, string parent, string name, string? callId, DateTime start,
        string? arguments, bool json)
    {
        var tool = string.IsNullOrWhiteSpace(name) ? "tool" : name;
        var span = ctx.Add($"tool:{key}", parent, $"execute_tool {tool}", ReviewTraceMapper.KindInternal, start);
        span.Set("gen_ai.operation.name", "execute_tool");
        span.Set("openinference.span.kind", "TOOL");
        span.Set("gen_ai.tool.name", tool);
        span.Set("tool.name", tool);
        span.Set("gen_ai.tool.call.id", callId);
        if (!string.IsNullOrEmpty(arguments))
        {
            span.Set("antiphon.tool.arguments_bytes", (long)Encoding.UTF8.GetByteCount(arguments));
            if (TranscriptContent.Prepare(ctx.Options, arguments, json) is { } value)
                span.Set("gen_ai.tool.call.arguments", value.Text);
            ctx.Content(span, TranscriptTraceKeys.InputValue, arguments, json);
        }
        return span;
    }

    /// <param name="isError">True for a failed call, false for a successful one, null when the transcript does not say.</param>
    public static void FinishTool(TranscriptTraceContext ctx, TraceSpanDraft span, DateTime end, bool? isError, string? output,
        TranscriptMapResult result, string? errorMessage = null)
    {
        span.Cover(end);
        span.Remove("antiphon.tool.result");
        if (output is not null)
            span.Set("antiphon.tool.result_chars", (long)output.Length);
        ctx.Content(span, TranscriptTraceKeys.OutputValue, output);
        if (isError == true)
        {
            span.Set("antiphon.tool.is_error", true);
            span.Fail("tool_error", errorMessage is null ? "tool error" : TranscriptContent.Preview(TranscriptContent.Redact(errorMessage), 256));
            result.ToolErrors++;
        }
        else if (isError == false)
        {
            span.Set("antiphon.tool.is_error", false);
            span.Status = ReviewTraceMapper.StatusOk;
        }
    }

    /// <summary>A tool call with no recorded result: it ends at <paramref name="end"/>, or is open at export time.</summary>
    public static void Unfinished(TraceSpanDraft span, DateTime end, bool open)
    {
        span.Cover(end);
        if (open)
            span.Set("antiphon.in_progress", true);
        else
            span.Set("antiphon.tool.result", "unrecorded");
    }

    public static TraceSpanDraft SubAgent(TranscriptTraceContext ctx, string key, string parent, string agent, DateTime start)
    {
        var span = ctx.Add($"agent:{key}", parent, $"invoke_agent {agent}", ReviewTraceMapper.KindInternal, start);
        span.Set("gen_ai.operation.name", "invoke_agent");
        span.Set("openinference.span.kind", "AGENT");
        span.Set("gen_ai.agent.name", agent);
        return span;
    }

    public static void Provider(TraceSpanDraft span, string? provider)
    {
        if (provider is not { Length: > 0 })
            return;
        span.Set("gen_ai.provider.name", provider);
        span.Set("gen_ai.system", provider);
        span.Set("llm.provider", ReviewTraceProviders.ToOpenInference(provider));
    }

    public static void Prompt(TranscriptTraceContext ctx, TraceSpanDraft span, DateTime time, string text, TranscriptMapResult result,
        string name = "antiphon.user_prompt")
    {
        span.Events.Add(new ReviewTraceEvent(name, ReviewTraceMapper.Utc(time),
        [
            new("antiphon.prompt.chars", (long)text.Length),
            .. ctx.EventContent(TranscriptTraceKeys.PromptText, text),
        ]));
        result.Events++;
    }

    public static void Compaction(TraceSpanDraft span, DateTime time, string trigger, long? before, long? after, TranscriptMapResult result)
    {
        List<KeyValuePair<string, object>> attributes = [new("antiphon.compaction.trigger", trigger)];
        if (before is { } b)
            attributes.Add(new("antiphon.compaction.tokens_before", b));
        if (after is { } a)
            attributes.Add(new("antiphon.compaction.tokens_after", a));
        span.Events.Add(new ReviewTraceEvent("antiphon.compaction", ReviewTraceMapper.Utc(time), attributes));
        result.Compactions++;
        result.Events++;
    }

    public static void TurnEnd(TraceSpanDraft span, DateTime time, string? stopReason, TranscriptMapResult result)
    {
        List<KeyValuePair<string, object>> attributes = [];
        if (stopReason is { Length: > 0 })
            attributes.Add(new("antiphon.stop_reason", stopReason));
        span.Events.Add(new ReviewTraceEvent("antiphon.turn_end", ReviewTraceMapper.Utc(time), attributes));
        result.Events++;
    }
}

/// <summary>GitHub #147: tolerant reads from one parsed transcript line.</summary>
internal static class J
{
    public static JsonObject? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static long? Long(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;
        if (value.TryGetValue<long>(out var number))
            return number;
        if (value.TryGetValue<double>(out var real))
            return (long)real;
        if (value.TryGetValue<int>(out var small))
            return small;
        return value.TryGetValue<string>(out var text) && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : null;
    }

    public static double? Double(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;
        if (value.TryGetValue<double>(out var real))
            return real;
        if (value.TryGetValue<long>(out var number))
            return number;
        if (value.TryGetValue<decimal>(out var exact))
            return (double)exact;
        return null;
    }

    public static bool? Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    public static DateTime? Time(JsonNode? node)
    {
        if (Str(node) is { Length: > 0 } text
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed.UtcDateTime;
        return null;
    }

    public static DateTime? UnixMs(JsonNode? node) =>
        Long(node) is { } ms && ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;

    /// <summary>The text of a content value: a string, or the <c>text</c> of each text block in an array, joined.</summary>
    public static string? Text(JsonNode? node)
    {
        switch (node)
        {
            case JsonValue:
                return Str(node);
            case JsonArray array:
            {
                var builder = new StringBuilder();
                foreach (var item in array)
                {
                    var text = item is JsonObject block
                        ? Str(block["text"]) ?? (block["content"] is { } inner ? Text(inner) : null)
                        : Str(item);
                    if (string.IsNullOrEmpty(text))
                        continue;
                    if (builder.Length > 0)
                        builder.Append('\n');
                    builder.Append(text);
                }
                return builder.Length > 0 ? builder.ToString() : null;
            }
            case JsonObject block:
                return Str(block["text"]) ?? (block["content"] is { } nested ? Text(nested) : null);
            default:
                return null;
        }
    }

    /// <summary>A node as compact JSON (arguments and inputs), or a string node's own text.</summary>
    public static string? Json(JsonNode? node) => node switch
    {
        null => null,
        JsonValue when Str(node) is { } text => text,
        _ => node.ToJsonString(),
    };
}

/// <summary>
/// GitHub #147: times for a transcript whose lines may carry none. A line's own timestamp is used when present; otherwise
/// times are spread evenly from <c>start</c> over <c>duration</c> in line order (the one-shot stream's <c>result</c>
/// <c>duration_ms</c>, else the gap between the attempt's start and its snapshot), and the trace says
/// <c>antiphon.timing: derived</c>.
/// </summary>
internal sealed class TranscriptClock
{
    private readonly DateTime _start;
    private readonly double _stepMs;
    private DateTime _last;

    public TranscriptClock(DateTime start, TimeSpan? duration, int lineCount)
    {
        _start = ReviewTraceMapper.Utc(start);
        var total = duration is { } d && d > TimeSpan.Zero ? d.TotalMilliseconds : lineCount;
        _stepMs = lineCount > 1 ? total / (lineCount - 1) : 0;
        _last = _start;
    }

    public DateTime At(int index, DateTime? recorded, TranscriptMapResult result)
    {
        DateTime time;
        if (recorded is { } own)
        {
            time = ReviewTraceMapper.Utc(own);
        }
        else
        {
            result.TimesRecorded = false;
            time = _start.AddMilliseconds(_stepMs * index);
            if (time < _last)
                time = _last;
        }
        _last = time > _last ? time : _last;
        result.See(time);
        return time;
    }
}
