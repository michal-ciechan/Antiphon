using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Application.Review.TranscriptTrace;

/// <summary>
/// GitHub #147: what a transcript trace may carry. Content (prompts, answers, thinking, tool inputs and results, diffs,
/// stderr) is off unless <see cref="IncludeContent"/>; with it on, every value is redacted and then cut to
/// <see cref="ValueLimit"/> characters (head and tail with a visible marker), and a trace keeps at most
/// <see cref="ContentBudget"/> characters of content in all (the earliest and latest spans keep theirs). At most
/// <see cref="MaxSpans"/> spans: past that, chat spans in the middle are dropped first, then tool spans in the middle.
/// </summary>
public sealed record TranscriptTraceOptions
{
    public const int DefaultValueLimit = 16_384;
    public const int DefaultContentBudget = 2_000_000;
    public const int DefaultMaxSpans = 5_000;

    public bool IncludeContent { get; init; }
    public int ValueLimit { get; init; } = DefaultValueLimit;
    public int ContentBudget { get; init; } = DefaultContentBudget;
    public int MaxSpans { get; init; } = DefaultMaxSpans;

    public static TranscriptTraceOptions Off { get; } = new();
    public static TranscriptTraceOptions On { get; } = new() { IncludeContent = true };

    public static TranscriptTraceOptions For(bool content) => content ? On : Off;
}

/// <summary>GitHub #147: the attribute and event names the transcript trace adds (see the review engine api.md).</summary>
public static class TranscriptTraceKeys
{
    public const string InputValue = "input.value";
    public const string InputMimeType = "input.mime_type";
    public const string OutputValue = "output.value";
    public const string OutputMimeType = "output.mime_type";
    public const string ThinkingText = "antiphon.thinking.text";
    public const string ThinkingChars = "antiphon.thinking.chars";
    public const string ToolDiff = "antiphon.tool.diff";
    public const string Stderr = "antiphon.stderr";
    public const string Error = "antiphon.error";
    public const string HttpBody = "antiphon.http.body";
    public const string PromptText = "antiphon.prompt.text";
    public const string CompactionSummaryText = "antiphon.compaction.summary_text";

    /// <summary>A value on this span was cut to the value limit; the value itself carries <see cref="TranscriptContent.Marker"/>.</summary>
    public const string ContentTruncated = "antiphon.content.truncated";

    /// <summary>This span's content was dropped to keep the trace inside its content budget.</summary>
    public const string ContentOmitted = "antiphon.content.omitted";

    /// <summary>On the root: how many spans lost their content to the budget.</summary>
    public const string ContentSpansOmitted = "antiphon.content.spans_omitted";

    /// <summary>On the root: how many spans were dropped past the span cap.</summary>
    public const string SpansOmitted = "antiphon.trace.spans_omitted";

    /// <summary>On every ancestor of an <c>ERROR</c> span: how many <c>ERROR</c> spans are below it.</summary>
    public const string DescendantErrors = "antiphon.descendant_errors";

    /// <summary>On the root of a transcript: how many <c>execute_tool</c> spans below it are <c>ERROR</c>.</summary>
    public const string ToolErrors = "antiphon.tool_errors";

    public const string Timing = "antiphon.timing";
    public const string TimingRecorded = "recorded";
    public const string TimingDerived = "derived";

    /// <summary>Attributes (on spans and events) that hold content: present only when content was requested.</summary>
    public static readonly IReadOnlySet<string> Content = new HashSet<string>(StringComparer.Ordinal)
    {
        InputValue, InputMimeType, OutputValue, OutputMimeType, ThinkingText, ToolDiff, Stderr, Error, HttpBody, PromptText,
        CompactionSummaryText, "gen_ai.tool.call.arguments",
    };

    /// <summary>The content attributes that hold text (the mime types do not count towards the budget).</summary>
    internal static readonly string[] ContentText =
        [InputValue, OutputValue, ThinkingText, ToolDiff, Stderr, Error, HttpBody, PromptText, CompactionSummaryText, "gen_ai.tool.call.arguments"];
}

/// <summary>
/// GitHub #147: redaction and size caps for transcript content. Redaction is the repository's
/// <see cref="DiagnosticsRedactor"/> (paths kept) and, for JSON, the one-shot transcript capture's key redaction
/// (<c>authorization</c>, <c>password</c>, <c>api_key</c>, <c>token</c>, ... become <c>***</c>). Text is always redacted
/// whole before it is cut, so a secret is never split past the redactor.
/// </summary>
public static class TranscriptContent
{
    /// <summary>The marker a cut value carries between its head and tail; <c>{0}</c> is the number of characters cut.</summary>
    public const string MarkerFormat = "\n…[antiphon: {0} characters truncated]…\n";

    /// <summary>The marker's fixed prefix, for a reader that looks for it.</summary>
    public const string Marker = "…[antiphon: ";

    private static readonly DiagnosticsRedactor Redactor = new(includePaths: true);

    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static string Redact(string? text) => Redactor.Redact(text);

    /// <summary>Redacts JSON by key and by pattern; text that is not JSON is redacted by pattern.</summary>
    public static string RedactJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return json ?? "";
        try
        {
            return JsonNode.Parse(json) is { } node ? RedactJson(node) : Redact(json);
        }
        catch (JsonException)
        {
            return Redact(json);
        }
    }

    public static string RedactJson(JsonNode node) => ReviewCliTranscript.Redact(node).ToJsonString(Compact);

    /// <summary>
    /// Cuts <paramref name="text"/> to <paramref name="limit"/> characters plus the marker: two thirds from the head, one
    /// third from the tail, never splitting a surrogate pair.
    /// </summary>
    public static (string Text, bool Truncated) Cap(string text, int limit)
    {
        if (limit <= 0 || text.Length <= limit)
            return (text, false);
        var head = limit * 2 / 3;
        var tail = limit - head;
        if (head > 0 && char.IsHighSurrogate(text[head - 1]))
            head--;
        var tailStart = text.Length - tail;
        if (tailStart < text.Length && char.IsLowSurrogate(text[tailStart]))
            tailStart++;
        var cut = tailStart - head;
        return (string.Concat(text.AsSpan(0, head), string.Format(CultureInfo.InvariantCulture, MarkerFormat, cut),
            text.AsSpan(tailStart)), true);
    }

    /// <summary>Redacted and capped text for a content attribute, or null when content is off or the text is empty.</summary>
    public static (string Text, bool Truncated)? Prepare(TranscriptTraceOptions options, string? text, bool json = false)
    {
        if (!options.IncludeContent || string.IsNullOrEmpty(text))
            return null;
        return Cap(json ? RedactJson(text) : Redact(text), options.ValueLimit);
    }

    /// <summary>Text cut to <paramref name="limit"/> characters with no marker (for short previews such as tool arguments).</summary>
    public static string Preview(string text, int limit)
    {
        if (text.Length <= limit)
            return text;
        var length = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return text[..length];
    }
}

/// <summary>
/// GitHub #147: one span while a transcript is being mapped. Attribute values are a string, long, double, bool or string
/// array (as on <see cref="ReviewTraceSpan"/>); <c>Set</c> replaces a key's value and ignores null.
/// </summary>
public sealed class TraceSpanDraft
{
    public TraceSpanDraft(string spanId, string? parentSpanId, string name, int kind, DateTime start)
    {
        SpanId = spanId;
        ParentSpanId = parentSpanId;
        Name = name;
        Kind = kind;
        Start = ReviewTraceMapper.Utc(start);
        End = Start;
    }

    public string SpanId { get; }
    public string? ParentSpanId { get; set; }
    public string Name { get; set; }
    public int Kind { get; set; }
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public int Status { get; set; }
    public string? StatusMessage { get; set; }
    public List<KeyValuePair<string, object>> Attributes { get; } = [];
    public List<ReviewTraceEvent> Events { get; } = [];

    public static TraceSpanDraft From(ReviewTraceSpan span)
    {
        var draft = new TraceSpanDraft(span.SpanId, span.ParentSpanId, span.Name, span.Kind, span.Start)
        {
            End = span.End, Status = span.StatusCode, StatusMessage = span.StatusMessage,
        };
        draft.Attributes.AddRange(span.Attributes);
        draft.Events.AddRange(span.Events);
        return draft;
    }

    public void Set(string key, string? value) => SetValue(key, value);
    public void Set(string key, long? value) => SetValue(key, value);
    public void Set(string key, double? value) => SetValue(key, value);
    public void Set(string key, bool? value) => SetValue(key, value);
    public void Set(string key, string[]? value) => SetValue(key, value);

    public bool Has(string key) => Attributes.Any(a => a.Key == key);

    public object? Get(string key)
    {
        foreach (var (name, value) in Attributes)
            if (name == key)
                return value;
        return null;
    }

    public void Remove(string key) => Attributes.RemoveAll(a => a.Key == key);

    /// <summary>Widens the span to cover <paramref name="time"/>.</summary>
    public void Cover(DateTime time)
    {
        time = ReviewTraceMapper.Utc(time);
        if (time < Start)
            Start = time;
        if (time > End)
            End = time;
    }

    public void Fail(string errorType, string? message)
    {
        Status = ReviewTraceMapper.StatusError;
        StatusMessage ??= message ?? errorType;
        if (!Has("error.type"))
            Set("error.type", errorType);
    }

    public ReviewTraceSpan ToSpan() => new(SpanId, ParentSpanId, Name, Kind, Start, End < Start ? Start : End, Status,
        StatusMessage, Attributes.ToList(), Events.OrderBy(e => e.Time).ToList());

    private void SetValue(string key, object? value)
    {
        Remove(key);
        if (value is not null)
            Attributes.Add(new(key, value));
    }
}

/// <summary>
/// GitHub #147: the state one transcript mapping shares: its spans (in creation order), deterministic span ids (the
/// review trace's <see cref="ReviewTraceIds.SpanId"/> scheme under <c>{scope}:{key}</c>, unique within the context),
/// the content options and the clock anchors.
/// </summary>
public sealed class TranscriptTraceContext(Guid idSpace, string scope, TranscriptTraceOptions options, DateTime anchor, DateTime now)
{
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

    public Guid IdSpace { get; } = idSpace;
    public string Scope { get; } = scope;
    public TranscriptTraceOptions Options { get; } = options;

    /// <summary>Where derived times start when a transcript records none (the attempt's or session's start).</summary>
    public DateTime Anchor
    {
        get => _anchor;
        set => _anchor = ReviewTraceMapper.Utc(value);
    }

    private DateTime _anchor = ReviewTraceMapper.Utc(anchor);

    /// <summary>Export time: an open span ends here.</summary>
    public DateTime Now { get; } = ReviewTraceMapper.Utc(now);

    public List<TraceSpanDraft> Spans { get; } = [];

    public string SpanId(string key)
    {
        var candidate = key;
        for (var n = 2; !_keys.Add(candidate); n++)
            candidate = $"{key}#{n.ToString(CultureInfo.InvariantCulture)}";
        return ReviewTraceIds.SpanId(IdSpace, $"{Scope}:{candidate}");
    }

    public TraceSpanDraft Add(string key, string? parent, string name, int kind, DateTime start)
    {
        var span = new TraceSpanDraft(SpanId(key), parent, name, kind, start);
        Spans.Add(span);
        return span;
    }

    /// <summary>Sets a content attribute (redacted, capped) and its mime type; nothing when content is off.</summary>
    public void Content(TraceSpanDraft span, string key, string? text, bool json = false)
    {
        if (TranscriptContent.Prepare(Options, text, json) is not { } value)
            return;
        span.Set(key, value.Text);
        if (key == TranscriptTraceKeys.InputValue)
            span.Set(TranscriptTraceKeys.InputMimeType, json ? "application/json" : "text/plain");
        else if (key == TranscriptTraceKeys.OutputValue)
            span.Set(TranscriptTraceKeys.OutputMimeType, json ? "application/json" : "text/plain");
        if (value.Truncated)
            span.Set(TranscriptTraceKeys.ContentTruncated, true);
    }

    /// <summary>A content attribute for an event, or nothing when content is off.</summary>
    public IEnumerable<KeyValuePair<string, object>> EventContent(string key, string? text)
    {
        if (TranscriptContent.Prepare(Options, text) is { } value)
        {
            yield return new(key, value.Text);
            if (value.Truncated)
                yield return new(TranscriptTraceKeys.ContentTruncated, true);
        }
    }
}

/// <summary>GitHub #147: the transcript formats the adapters read.</summary>
public enum TranscriptFormat
{
    Unknown,

    /// <summary>A Claude Code session file (<c>{CLAUDE_CONFIG_DIR}/projects/**/{sessionId}.jsonl</c>), plus its sidechains.</summary>
    ClaudeSession,

    /// <summary><c>claude -p --output-format stream-json --verbose</c> stdout.</summary>
    ClaudeStreamJson,

    /// <summary>A Codex rollout (<c>CODEX_HOME/sessions/**/rollout-*.jsonl</c>).</summary>
    CodexRollout,

    /// <summary><c>codex exec --json</c> stdout.</summary>
    CodexExecJson,

    /// <summary>A Grok Build session's ACP update stream (<c>updates.jsonl</c>).</summary>
    Grok,
}

/// <summary>
/// GitHub #147: what an adapter learned while mapping one transcript: identity, totals (the transcript's own totals when it
/// records them, such as a Claude <c>result</c> event, else the sum of its calls), timing and counts.
/// </summary>
public sealed class TranscriptMapResult
{
    public TranscriptFormat Format { get; set; }
    public string? Model { get; set; }

    /// <summary>The vendor's GenAI provider name when the transcript implies it (<c>anthropic</c>, <c>openai</c>, <c>x_ai</c>).</summary>
    public string? Provider { get; set; }

    public string? SessionId { get; set; }
    public string? CliVersion { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CacheReadTokens { get; set; }
    public long? CacheCreationTokens { get; set; }
    public double? CostUsd { get; set; }
    public long? DurationMs { get; set; }
    public long? DurationApiMs { get; set; }
    public long? Turns { get; set; }
    public bool? IsError { get; set; }
    public string? ResultSubtype { get; set; }
    public string? FinalText { get; set; }

    /// <summary>A Claude <c>result</c> event's <c>modelUsage</c>, as compact JSON (numbers only).</summary>
    public string? ModelUsageJson { get; set; }

    /// <summary>True when the totals came from the transcript's own summary (a <c>result</c> event).</summary>
    public bool TotalsRecorded { get; set; }

    public DateTime? First { get; set; }
    public DateTime? Last { get; set; }

    /// <summary>True when every mapped time was the transcript's own timestamp; false when any was derived from event order.</summary>
    public bool TimesRecorded { get; set; } = true;

    public int ChatSpans { get; set; }
    public int ToolSpans { get; set; }
    public int ToolErrors { get; set; }
    public int SubAgents { get; set; }
    public int Compactions { get; set; }
    public int Events { get; set; }
    public int SkippedLines { get; set; }

    internal void See(DateTime time)
    {
        time = ReviewTraceMapper.Utc(time);
        First = First is { } first && first <= time ? first : time;
        Last = Last is { } last && last >= time ? last : time;
    }

    internal void AddUsage(long? input, long? output, long? cacheRead, long? cacheCreation)
    {
        if (TotalsRecorded)
            return;
        InputTokens = Sum(InputTokens, input);
        OutputTokens = Sum(OutputTokens, output);
        CacheReadTokens = Sum(CacheReadTokens, cacheRead);
        CacheCreationTokens = Sum(CacheCreationTokens, cacheCreation);
    }

    private static long? Sum(long? a, long? b) => a is null ? b : b is null ? a : a + b;
}
