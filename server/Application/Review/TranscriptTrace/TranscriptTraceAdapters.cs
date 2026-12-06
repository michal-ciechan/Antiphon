using System.Globalization;
using System.Text.Json.Nodes;

namespace Antiphon.Server.Application.Review.TranscriptTrace;

/// <summary>
/// GitHub #147: the snapshot header Antiphon writes as the first line of every retained transcript artifact
/// (<c>{"type":"antiphon_transcript_snapshot", ...}</c>, see <c>ReviewCliTranscript</c>).
/// </summary>
public sealed record TranscriptSnapshotHeader(
    string? Status, bool? Final, DateTime? CapturedAt, long? EventOffset, long? ByteOffset, Guid? TaskId, Guid? RunnerSessionId,
    string? NativeConversationId, bool Truncated, string? SessionId, long? OmittedToolSummaries)
{
    public const string Type = "antiphon_transcript_snapshot";

    public static TranscriptSnapshotHeader? Parse(string? line)
    {
        if (J.Parse(line ?? "") is not { } row || J.Str(row["type"]) != Type)
            return null;
        return new TranscriptSnapshotHeader(J.Str(row["status"]), J.Bool(row["final"]), J.Time(row["capturedAt"]),
            J.Long(row["eventOffset"]), J.Long(row["byteOffset"]), Guid.TryParse(J.Str(row["taskId"]), out var task) ? task : (Guid?)null,
            Guid.TryParse(J.Str(row["runnerSessionId"]), out var runner) ? runner : (Guid?)null, J.Str(row["nativeConversationId"]),
            J.Bool(row["truncated"]) == true, J.Str(row["sessionId"]), J.Long(row["omittedToolSummaries"]));
    }

    /// <summary>The header as <c>antiphon.transcript.*</c> attributes (no content: ids, status, offsets and flags).</summary>
    public void ApplyTo(TraceSpanDraft span, string part)
    {
        span.Set("antiphon.transcript.part", part);
        span.Set("antiphon.transcript.status", Status);
        span.Set("antiphon.transcript.final", Final);
        span.Set("antiphon.transcript.captured_at", CapturedAt?.ToString("O", CultureInfo.InvariantCulture));
        span.Set("antiphon.transcript.event_offset", EventOffset);
        span.Set("antiphon.transcript.byte_offset", ByteOffset);
        span.Set("antiphon.transcript.truncated", Truncated);
        if (OmittedToolSummaries is > 0)
            span.Set("antiphon.transcript.omitted_tool_summaries", OmittedToolSummaries);
        span.Set("antiphon.agent_task.id", TaskId?.ToString());
        span.Set("antiphon.transcript.runner_session_id", RunnerSessionId?.ToString());
        if ((SessionId ?? NativeConversationId) is { Length: > 0 } conversation && !span.Has("gen_ai.conversation.id"))
            span.Set("gen_ai.conversation.id", conversation);
    }
}

/// <summary>
/// GitHub #147: the metadata Antiphon keeps beside a one-shot call's output (the <c>output</c> or <c>output-metadata</c>
/// artifact). Two shapes are read: a CLI reviewer's header lines (<c>Provider:</c>, <c>Transport:</c>, <c>Model:</c>,
/// <c>CLI:</c>, <c>Duration: N ms</c>, <c>Exit code:</c>, <c>Tokens: N in, M out</c>, <c>Reported cost USD:</c>,
/// <c>Recorded cost USD:</c>, <c>Cost basis:</c>, <c>Status:</c>, <c>Error:</c>, then <c>Stderr:</c> and <c>Parsed answer:</c> sections), and a decision or completion
/// call's JSON line (<c>kind</c>, <c>provider</c>, <c>transport</c>, <c>model</c>, <c>durationMs</c>, <c>httpStatus</c>,
/// <c>exitCode</c>, <c>cliVersion</c>) followed by <c>HTTP body</c>, <c>stdout</c>, <c>stderr</c>, <c>Parsed result</c> and
/// <c>Error</c> sections. Any other text is a plain answer (a delegated reviewer's report).
/// </summary>
public sealed record OneShotOutputHeader
{
    public string? Kind { get; init; }
    public string? Provider { get; init; }
    public string? Transport { get; init; }
    public string? Model { get; init; }
    public string? CliName { get; init; }
    public string? CliVersion { get; init; }
    public double? DurationMs { get; init; }
    public long? ExitCode { get; init; }
    public long? HttpStatus { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public double? CostUsd { get; init; }
    public string? CostBasis { get; init; }
    public string? Status { get; init; }
    public string? Error { get; init; }
    public string? Stderr { get; init; }
    public string? HttpBody { get; init; }
    public string? Answer { get; init; }

    /// <summary>True when the text had a header (either shape); false for a plain answer.</summary>
    public bool HasHeader { get; init; }

    public static OneShotOutputHeader? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (text.StartsWith("Provider: ", StringComparison.Ordinal))
            return ParseLines(text);
        var firstEnd = text.IndexOf('\n');
        var first = firstEnd < 0 ? text : text[..firstEnd];
        if (first.StartsWith('{') && J.Parse(first) is { } json && (json["provider"] is not null || json["kind"] is not null))
            return ParseJson(json, firstEnd < 0 ? "" : text[(firstEnd + 1)..]);
        return new OneShotOutputHeader { Answer = text };
    }

    private static OneShotOutputHeader ParseLines(string text)
    {
        var stderrAt = text.IndexOf("\n\nStderr:\n", StringComparison.Ordinal);
        var head = stderrAt < 0 ? text : text[..stderrAt];
        string? stderr = null, answer = null;
        if (stderrAt >= 0)
        {
            var rest = text[(stderrAt + "\n\nStderr:\n".Length)..];
            var answerAt = rest.IndexOf("\n\nParsed answer:\n", StringComparison.Ordinal);
            stderr = answerAt < 0 ? rest : rest[..answerAt];
            answer = answerAt < 0 ? null : rest[(answerAt + "\n\nParsed answer:\n".Length)..];
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in head.Split('\n'))
        {
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0 && !fields.ContainsKey(line[..colon]))
                fields[line[..colon]] = line[(colon + 2)..].Trim();
        }

        string? cliName = null, cliVersion = null;
        if (Field(fields, "CLI") is { } cli)
        {
            var space = cli.IndexOf(' ');
            cliName = space < 0 ? cli : cli[..space];
            cliVersion = space < 0 ? null : Blank(cli[(space + 1)..].Trim());
        }
        long? input = null, output = null;
        if (Field(fields, "Tokens") is { } tokens)
        {
            var parts = tokens.Split(',', StringSplitOptions.TrimEntries);
            input = parts.Length > 0 ? Number(parts[0].Replace(" in", "", StringComparison.Ordinal)) : null;
            output = parts.Length > 1 ? Number(parts[1].Replace(" out", "", StringComparison.Ordinal)) : null;
        }
        return new OneShotOutputHeader
        {
            HasHeader = true,
            Provider = Field(fields, "Provider"),
            Transport = Field(fields, "Transport"),
            Model = Field(fields, "Model"),
            CliName = cliName,
            CliVersion = cliVersion,
            DurationMs = Field(fields, "Duration") is { } duration ? Real(duration.Replace(" ms", "", StringComparison.Ordinal)) : null,
            ExitCode = Number(Field(fields, "Exit code")),
            InputTokens = input,
            OutputTokens = output,
            CostUsd = Real(Field(fields, "Recorded cost USD")) ?? Real(Field(fields, "Reported cost USD")),
            CostBasis = Field(fields, "Cost basis"),
            Status = Field(fields, "Status"),
            Error = Field(fields, "Error"),
            Stderr = Blank(stderr?.TrimEnd('\n')),
            Answer = Blank(answer),
        };
    }

    private static readonly string[] Sections = ["HTTP body", "stdout", "stderr", "Parsed result", "Error"];

    private static OneShotOutputHeader ParseJson(JsonObject json, string rest)
    {
        // Each section runs from its header to the next known header, so a blank line inside a body does not end it.
        var text = "\n" + rest;
        var marks = Sections.Select(name => (At: text.IndexOf($"\n\n{name}\n", StringComparison.Ordinal), Name: name))
            .Where(mark => mark.At >= 0).OrderBy(mark => mark.At).ToList();

        string? Section(string name)
        {
            var index = marks.FindIndex(mark => mark.Name == name);
            if (index < 0)
                return null;
            var start = marks[index].At + name.Length + 3;
            var end = index + 1 < marks.Count ? marks[index + 1].At : text.Length;
            return end > start ? Blank(text[start..end]) : null;
        }

        return new OneShotOutputHeader
        {
            HasHeader = true,
            Kind = J.Str(json["kind"]),
            Provider = J.Str(json["provider"]),
            Transport = J.Str(json["transport"]),
            Model = J.Str(json["model"]),
            CliVersion = J.Str(json["cliVersion"]) ?? J.Str(json["CliVersion"]),
            DurationMs = J.Double(json["durationMs"]),
            HttpStatus = J.Long(json["httpStatus"]) ?? J.Long(json["HttpStatus"]),
            ExitCode = J.Long(json["exitCode"]),
            HttpBody = Section("HTTP body"),
            Stderr = Section("stderr"),
            Answer = Section("Parsed result") ?? Section("stdout"),
            Error = Section("Error"),
            Status = Section("Error") is null ? null : "failed",
        };
    }

    private static string? Field(IReadOnlyDictionary<string, string> fields, string name) =>
        fields.TryGetValue(name, out var value) ? Blank(value) : null;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static long? Number(string? text) =>
        long.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static double? Real(string? text) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
}

/// <summary>GitHub #147: format detection and dispatch to the adapter for one transcript text.</summary>
public static class TranscriptTraceAdapters
{
    /// <summary>The format of the first lines that decide it; Antiphon's own header and marker lines are skipped.</summary>
    public static TranscriptFormat Detect(IEnumerable<string> lines)
    {
        var seen = 0;
        foreach (var line in lines)
        {
            if (seen++ > 200)
                break;
            if (J.Parse(line) is not { } row)
                continue;
            if (row["params"] is JsonObject p && p["update"] is JsonObject)
                return TranscriptFormat.Grok;
            var type = J.Str(row["type"]);
            switch (type)
            {
                case null:
                    continue;
                case "session_meta" or "response_item" or "event_msg" or "turn_context" or "compacted":
                    return TranscriptFormat.CodexRollout;
                case "thread.started" or "turn.started" or "turn.completed" or "turn.failed" or "item.started" or "item.completed"
                    or "item.updated":
                    return TranscriptFormat.CodexExecJson;
                case "result":
                    return TranscriptFormat.ClaudeStreamJson;
                case "assistant" or "user" or "system":
                    if (row["session_id"] is not null || J.Str(row["subtype"]) == "init" || row.ContainsKey("parent_tool_use_id"))
                        return TranscriptFormat.ClaudeStreamJson;
                    if (row["sessionId"] is not null || row["uuid"] is not null || row["timestamp"] is not null)
                        return TranscriptFormat.ClaudeSession;
                    break;
            }
        }
        return TranscriptFormat.Unknown;
    }

    /// <summary>Splits retained transcript text into lines and its snapshot header (when the first line is one).</summary>
    public static (TranscriptSnapshotHeader? Header, IReadOnlyList<string> Lines) Split(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var header = lines.Length > 0 ? TranscriptSnapshotHeader.Parse(lines[0]) : null;
        return (header, header is null ? lines : lines[1..]);
    }

    /// <summary>Maps one transcript under <paramref name="parent"/> with the adapter its format needs.</summary>
    public static TranscriptMapResult Map(TranscriptTraceContext ctx, TraceSpanDraft parent, IReadOnlyList<string> lines,
        DateTime? capturedAt = null, TranscriptFormat? format = null)
    {
        var chosen = format ?? Detect(lines);
        var result = chosen switch
        {
            TranscriptFormat.ClaudeSession => ClaudeTranscriptAdapter.MapSession(ctx, parent, lines),
            TranscriptFormat.ClaudeStreamJson => ClaudeTranscriptAdapter.MapStreamJson(ctx, parent, lines, capturedAt),
            TranscriptFormat.CodexRollout => CodexTranscriptAdapter.MapRollout(ctx, parent, lines),
            TranscriptFormat.CodexExecJson => CodexTranscriptAdapter.MapExecJson(ctx, parent, lines, capturedAt),
            TranscriptFormat.Grok => GrokTranscriptAdapter.Map(ctx, parent, lines),
            _ => new TranscriptMapResult { Format = TranscriptFormat.Unknown, SkippedLines = lines.Count },
        };
        parent.Set("antiphon.transcript.format", FormatName(result.Format));
        return result;
    }

    public static string FormatName(TranscriptFormat format) => format switch
    {
        TranscriptFormat.ClaudeSession => "claude-session",
        TranscriptFormat.ClaudeStreamJson => "claude-stream-json",
        TranscriptFormat.CodexRollout => "codex-rollout",
        TranscriptFormat.CodexExecJson => "codex-exec-json",
        TranscriptFormat.Grok => "grok-updates",
        _ => "unknown",
    };

    /// <summary>
    /// Puts what the transcript learned on the span that owns it (an attempt or session root): model, provider, session,
    /// CLI version and totals. Totals go on as <c>gen_ai.usage.*</c> and <c>gen_ai.usage.cost</c>; the finisher moves
    /// them to the <c>antiphon.usage.*</c> roll-ups when chat spans below carry their own.
    /// </summary>
    public static void ApplyResult(TraceSpanDraft span, TranscriptMapResult result)
    {
        if (!span.Has("gen_ai.provider.name"))
            TranscriptSpans.Provider(span, result.Provider);
        if (result.Model is { } model)
        {
            if (!span.Has("gen_ai.request.model"))
                span.Set("gen_ai.request.model", model);
            span.Set("gen_ai.response.model", model);
            span.Set("llm.model_name", model);
        }
        if (result.SessionId is { Length: > 0 } session && !span.Has("gen_ai.conversation.id"))
            span.Set("gen_ai.conversation.id", session);
        if (result.CliVersion is { } version && !span.Has("antiphon.cli.version"))
            span.Set("antiphon.cli.version", version);
        if (result.InputTokens is not null || result.OutputTokens is not null)
            Usage(span, result.InputTokens ?? 0, result.OutputTokens ?? 0, result.CacheReadTokens, result.CacheCreationTokens);
        if (result.CostUsd is { } cost)
        {
            span.Set("gen_ai.usage.cost", cost);
            span.Set("antiphon.cost_usd", cost);
        }
        span.Set("antiphon.duration_ms", result.DurationMs);
        span.Set("antiphon.duration_api_ms", result.DurationApiMs);
        span.Set("antiphon.turns", result.Turns);
        span.Set("antiphon.result.subtype", result.ResultSubtype);
        span.Set("antiphon.model_usage", result.ModelUsageJson);
        span.Set("antiphon.usage.source", result.TotalsRecorded ? "result" : result.InputTokens is null ? null : "calls");
        span.Set("antiphon.subagents", result.SubAgents > 0 ? result.SubAgents : (long?)null);
        span.Set("antiphon.compactions", result.Compactions > 0 ? result.Compactions : (long?)null);
        if (result.SkippedLines > 0)
            span.Set("antiphon.transcript.skipped_lines", (long)result.SkippedLines);
        if (result.IsError == true)
            span.Fail(result.ResultSubtype is { Length: > 0 } subtype && subtype != "success" ? subtype : "agent_error", null);
        if (result.FinalText is { Length: > 0 } && !span.Has(TranscriptTraceKeys.OutputValue))
            span.Set("antiphon.output.chars", (long)result.FinalText.Length);
    }

    /// <summary>Token usage in both the GenAI and OpenInference names, plus the <c>antiphon.usage.*</c> roll-ups.</summary>
    public static void Usage(TraceSpanDraft span, long input, long output, long? cacheRead = null, long? cacheCreation = null)
    {
        span.Set("gen_ai.usage.input_tokens", input);
        span.Set("gen_ai.usage.output_tokens", output);
        span.Set("gen_ai.usage.cache_read.input_tokens", cacheRead);
        span.Set("gen_ai.usage.cache_creation.input_tokens", cacheCreation);
        span.Set("llm.token_count.prompt", input);
        span.Set("llm.token_count.completion", output);
        span.Set("llm.token_count.total", input + output);
        span.Set("antiphon.usage.input_tokens", input);
        span.Set("antiphon.usage.output_tokens", output);
    }
}
