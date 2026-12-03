using System.Globalization;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #127: a delegated reviewer's session transcript as GenAI spans under its <c>invoke_agent</c> span, as the trace
/// investigation's "Events per message and tool call" specifies:
/// <list type="bullet">
/// <item>One <c>chat {model}</c> client span per <c>ApiCallId</c>, with usage counted once per call (the largest value any of
/// the call's rows carries, since Claude repeats identical numbers on every row and Codex and Grok put them on the turn end).
/// It starts at the row that triggered the call (the prompt, the tool result, or the previous call's last row) and ends at
/// its own last row (<c>antiphon.timing: derived</c>). An API-error stub, or a call whose rows carry an API error class, is
/// <c>ERROR</c> with <c>error.type</c>.</item>
/// <item>One <c>execute_tool {tool}</c> span per tool call, from the <c>ToolCall</c> row to the first <c>ToolResult</c> with
/// its <c>ToolUseId</c>; <c>ToolIsError</c> makes it <c>ERROR</c>. A call with no recorded result ends at the next row
/// (<c>antiphon.tool.result: unrecorded</c>), or at export time while the task is still open.</item>
/// <item>Thinking, turn end, compaction, prompts, queue operations and session restarts are span events: on the call's
/// <c>chat</c> span when the row belongs to one, else on the <c>invoke_agent</c> span.</item>
/// </list>
/// No prompt, response, thinking or tool result text is exported: only character counts, and a tool call's arguments
/// redacted and cut to <see cref="ToolArgumentsLimit"/> characters. With any <c>chat</c> span present, the reviewer's own
/// usage moves from <c>gen_ai.usage.*</c> to the <c>antiphon.usage.*</c> roll-ups, so a backend that sums usage up the tree
/// does not count it twice. Spans past <see cref="MaxSessionSpansPerReviewer"/> and events past
/// <see cref="MaxSessionEventsPerReviewer"/> per reviewer are dropped and counted on an <c>antiphon.session.truncated</c> event.
/// </summary>
public static partial class ReviewTraceMapper
{
    public const int MaxSessionSpansPerReviewer = 2000;
    public const int MaxSessionEventsPerReviewer = 2000;
    public const int ToolArgumentsLimit = 256;

    private static readonly HashSet<string> LeafUsageKeys = new(StringComparer.Ordinal)
    {
        "gen_ai.usage.input_tokens", "gen_ai.usage.output_tokens", "gen_ai.usage.cost",
        "llm.token_count.prompt", "llm.token_count.completion", "llm.token_count.total",
    };

    private sealed class ChatCall(string key, bool real, DateTime start, long firstSequence)
    {
        public string Key { get; } = key;
        public bool Real { get; } = real;
        public DateTime Start { get; } = start;
        public long FirstSequence { get; } = firstSequence;
        public long LastSequence { get; set; } = firstSequence;
        public DateTime First { get; set; } = DateTime.MaxValue;
        public DateTime Last { get; set; } = DateTime.MinValue;
        public string? Model { get; set; }
        public int? Input { get; set; }
        public int? Output { get; set; }
        public int? CacheRead { get; set; }
        public int? CacheCreation { get; set; }
        public string? StopReason { get; set; }
        public string? ErrorType { get; set; }
        public long OutputChars { get; set; }
        public List<ReviewTraceEvent> Events { get; } = [];
    }

    private static (ReviewTraceSpan Agent, List<ReviewTraceSpan> Spans) SessionSpans(Guid runId, ReviewNodeExecution node,
        ReviewTraceSpan agent, IReadOnlyList<ReviewerSessionTranscript> sessions, DateTime now, ReviewTraceProviderCatalog providers)
    {
        var mapped = new List<(ReviewTraceSpan Span, bool Chat)>();
        var agentEvents = new List<ReviewTraceEvent>();
        var notes = new List<ReviewTraceEvent>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in sessions.OrderBy(s => s.Attempt).ThenBy(s => s.TaskId).ThenBy(s => s.SessionId))
        {
            notes.Add(new ReviewTraceEvent("antiphon.agent_session", Utc(session.Rows.Count > 0 ? session.Rows.Min(r => r.Time) : agent.Start),
            [
                new("antiphon.agent_task.id", session.TaskId.ToString()),
                new("antiphon.agent_task.attempt", (long)session.Attempt),
                new("antiphon.transcript.session_id", session.SessionId.ToString()),
                new("antiphon.agent.kind", session.AgentKind.ToString()),
                new("antiphon.transcript.rows", (long)session.Rows.Count),
            ]));
            if (session.RowsTruncated)
                notes.Add(new ReviewTraceEvent("antiphon.session.rows_truncated", agent.End,
                [
                    new("antiphon.transcript.session_id", session.SessionId.ToString()),
                    new("antiphon.transcript.rows", (long)session.Rows.Count),
                ]));
            MapSession(runId, node, session, now, providers, keys, mapped, agentEvents);
        }

        // Caps: spans first in transcript order, then events in the same order, the reviewer's own events last.
        var kept = mapped.Take(MaxSessionSpansPerReviewer).ToList();
        var spansOmitted = mapped.Count - kept.Count;
        var eventBudget = MaxSessionEventsPerReviewer;
        var eventsOmitted = mapped.Skip(kept.Count).Sum(m => m.Span.Events.Count);
        var spans = new List<ReviewTraceSpan>(kept.Count);
        foreach (var (span, _) in kept)
        {
            var take = Math.Min(eventBudget, span.Events.Count);
            eventBudget -= take;
            eventsOmitted += span.Events.Count - take;
            spans.Add(take == span.Events.Count ? span : span with { Events = span.Events.Take(take).ToList() });
        }
        var agentTake = Math.Min(eventBudget, agentEvents.Count);
        eventsOmitted += agentEvents.Count - agentTake;
        if (spansOmitted > 0 || eventsOmitted > 0)
            notes.Add(new ReviewTraceEvent("antiphon.session.truncated", agent.End,
            [
                new("antiphon.session.spans_omitted", (long)spansOmitted),
                new("antiphon.session.events_omitted", (long)eventsOmitted),
            ]));

        var attributes = agent.Attributes.ToList();
        if (kept.Any(k => k.Chat))
        {
            // Usage only on leaves: the chat spans now carry it, so the reviewer keeps roll-ups only.
            attributes.RemoveAll(a => LeafUsageKeys.Contains(a.Key));
            attributes.Add(new("antiphon.usage.input_tokens", (long)node.InputTokens));
            attributes.Add(new("antiphon.usage.output_tokens", (long)node.OutputTokens));
        }
        var events = agent.Events.Concat(notes).Concat(agentEvents.Take(agentTake)).OrderBy(e => e.Time).ToList();
        return (agent with { Attributes = attributes, Events = events }, spans);
    }

    private static void MapSession(Guid runId, ReviewNodeExecution node, ReviewerSessionTranscript session, DateTime now,
        ReviewTraceProviderCatalog providers, HashSet<string> keys, List<(ReviewTraceSpan Span, bool Chat)> mapped,
        List<ReviewTraceEvent> agentEvents)
    {
        var rows = session.Rows.OrderBy(r => r.Sequence).ToList();
        if (rows.Count == 0)
            return;
        var parent = ReviewTraceIds.Node(runId, node.Id);
        var sessionId = session.SessionId.ToString();
        var calls = new Dictionary<string, ChatCall>(StringComparer.Ordinal);
        var ordered = new List<ChatCall>();
        var callOf = new ChatCall?[rows.Count];
        DateTime? trigger = null;

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var time = Utc(row.Time);
            if (ChatKey(session, row) is { } key)
            {
                if (!calls.TryGetValue(key, out var call))
                {
                    call = new ChatCall(key, row.ApiCallId is { Length: > 0 }, trigger is { } t && t <= time ? t : time, row.Sequence);
                    calls[key] = call;
                    ordered.Add(call);
                }
                Absorb(call, row, time);
                callOf[index] = call;
                trigger = time;
            }
            else if (row.Kind is TranscriptKinds.UserPrompt or TranscriptKinds.QueuedUserPrompt or TranscriptKinds.ToolResult)
            {
                trigger = time;
            }

            if (EventFor(row, time, sessionId) is { } item)
                (callOf[index]?.Events ?? agentEvents).Add(item);
        }

        var spans = new List<(long Sequence, int Order, ReviewTraceSpan Span, bool Chat)>();
        var alias = node.Provider ?? KindProvider(session.AgentKind);
        foreach (var call in ordered)
            spans.Add((call.FirstSequence, 0, ChatSpan(runId, node, session, call, parent, alias, providers, keys), true));

        // Pair each tool call with the first result after it that carries its tool use id.
        var results = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        for (var index = 0; index < rows.Count; index++)
        {
            if (rows[index] is { Kind: TranscriptKinds.ToolResult, ToolUseId: { Length: > 0 } id })
            {
                if (!results.TryGetValue(id, out var queue))
                    results[id] = queue = new Queue<int>();
                queue.Enqueue(index);
            }
        }
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (row.Kind != TranscriptKinds.ToolCall)
                continue;
            int? result = null;
            if (row.ToolUseId is { Length: > 0 } id && results.TryGetValue(id, out var queue))
            {
                while (queue.Count > 0 && queue.Peek() < index)
                    queue.Dequeue();
                if (queue.Count > 0)
                    result = queue.Dequeue();
            }
            spans.Add((row.Sequence, 1, ToolSpan(runId, node, session, rows, index, result, parent, now, keys), false));
        }

        mapped.AddRange(spans.OrderBy(s => s.Sequence).ThenBy(s => s.Order).Select(s => (s.Span, s.Chat)));
    }

    /// <summary>The call a row belongs to: its API call id, or for an API-error stub without one, the stub's own record.</summary>
    private static string? ChatKey(ReviewerSessionTranscript session, ReviewerTranscriptRow row)
    {
        if (row.ApiCallId is { Length: > 0 } id)
            return id;
        if (TranscriptKinds.IsApiErrorStub(row.Kind, row.IsApiError))
            return $"stub:{session.SessionId:N}:{row.Uuid ?? row.Sequence.ToString(CultureInfo.InvariantCulture)}";
        return null;
    }

    private static void Absorb(ChatCall call, ReviewerTranscriptRow row, DateTime time)
    {
        call.First = time < call.First ? time : call.First;
        call.Last = time > call.Last ? time : call.Last;
        call.LastSequence = Math.Max(call.LastSequence, row.Sequence);
        call.Model ??= row.Model;
        call.Input = MaxOf(call.Input, row.InputTokens);
        call.Output = MaxOf(call.Output, row.OutputTokens);
        call.CacheRead = MaxOf(call.CacheRead, row.CacheReadTokens);
        call.CacheCreation = MaxOf(call.CacheCreation, row.CacheCreationTokens);
        if (row.StopReason is { Length: > 0 } stop)
            call.StopReason = stop;
        if (row.Kind == TranscriptKinds.AssistantText)
            call.OutputChars += row.TextChars;
        if (call.ErrorType is null
            && (TranscriptKinds.IsApiErrorStub(row.Kind, row.IsApiError) || row.ApiErrorClass is { Length: > 0 }
                || row.StopReason == TranscriptKinds.StopReasons.Error))
        {
            call.ErrorType = row.ApiErrorClass is { Length: > 0 } errorClass ? errorClass
                : row.ApiErrorStatus is { } status ? status.ToString(CultureInfo.InvariantCulture)
                : "api_error";
        }
    }

    private static int? MaxOf(int? a, int? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    private static ReviewTraceSpan ChatSpan(Guid runId, ReviewNodeExecution node, ReviewerSessionTranscript session, ChatCall call,
        string parent, string? alias, ReviewTraceProviderCatalog providers, HashSet<string> keys)
    {
        var start = call.Start <= call.First ? call.Start : call.First;
        var end = Max(call.Last, start);
        var provider = alias is null ? null : providers.Resolve(alias);
        var model = call.Model ?? node.Model;
        var attributes = new List<KeyValuePair<string, object>>
        {
            new("gen_ai.operation.name", "chat"),
            new("openinference.span.kind", "LLM"),
        };
        if (provider is not null)
        {
            attributes.Add(new("gen_ai.provider.name", provider));
            attributes.Add(new("gen_ai.system", provider));
            attributes.Add(new("llm.provider", ReviewTraceProviders.ToOpenInference(provider)));
            attributes.Add(new("antiphon.provider.alias", alias!));
        }
        attributes.AddRange(Optional("gen_ai.request.model", node.Model));
        attributes.AddRange(Optional("gen_ai.response.model", call.Model));
        attributes.AddRange(Optional("llm.model_name", model));
        if (call.Real)
            attributes.Add(new("gen_ai.response.id", call.Key));
        if (call.StopReason is { } stop)
            attributes.Add(new("gen_ai.response.finish_reasons", new[] { stop }));
        if (call.Input is not null || call.Output is not null || call.CacheRead is not null || call.CacheCreation is not null)
        {
            long input = call.Input ?? 0, output = call.Output ?? 0;
            attributes.Add(new("gen_ai.usage.input_tokens", input));
            attributes.Add(new("gen_ai.usage.output_tokens", output));
            if (call.CacheRead is { } read)
                attributes.Add(new("gen_ai.usage.cache_read.input_tokens", (long)read));
            if (call.CacheCreation is { } creation)
                attributes.Add(new("gen_ai.usage.cache_creation.input_tokens", (long)creation));
            attributes.Add(new("llm.token_count.prompt", input));
            attributes.Add(new("llm.token_count.completion", output));
            attributes.Add(new("llm.token_count.total", input + output));
        }
        if (call.OutputChars > 0)
            attributes.Add(new("antiphon.output.chars", call.OutputChars));
        attributes.Add(new("antiphon.timing", "derived"));
        attributes.AddRange(Linkage(session, call.FirstSequence, call.LastSequence));
        attributes.AddRange(Optional("error.type", call.ErrorType));

        var id = ReviewTraceIds.SessionChat(runId, node.Id, UniqueKey(keys, "chat", call.Key));
        return new ReviewTraceSpan(id, parent, $"chat {model ?? provider ?? "model"}", KindClient, start, end,
            call.ErrorType is null ? StatusOk : StatusError, call.ErrorType, attributes, call.Events);
    }

    private static ReviewTraceSpan ToolSpan(Guid runId, ReviewNodeExecution node, ReviewerSessionTranscript session,
        IReadOnlyList<ReviewerTranscriptRow> rows, int index, int? resultIndex, string parent, DateTime now, HashSet<string> keys)
    {
        var call = rows[index];
        var start = Utc(call.Time);
        var tool = call.ToolName is { Length: > 0 } name ? name : "tool";
        var attributes = new List<KeyValuePair<string, object>>
        {
            new("gen_ai.operation.name", "execute_tool"),
            new("openinference.span.kind", "TOOL"),
            new("gen_ai.tool.name", tool),
            new("tool.name", tool),
        };
        attributes.AddRange(Optional("gen_ai.tool.call.id", call.ToolUseId));
        if (call.ToolInput is { Length: > 0 } input)
        {
            // Redact the whole stored input before cutting it, so a secret is never split past the redactor.
            var redacted = Redactor.Redact(input);
            var preview = Cut(redacted, ToolArgumentsLimit);
            attributes.Add(new("gen_ai.tool.call.arguments", preview));
            attributes.Add(new("antiphon.tool.arguments_bytes", (long)Encoding.UTF8.GetByteCount(input)));
            if (preview.Length < redacted.Length)
                attributes.Add(new("antiphon.tool.arguments_truncated", true));
        }

        DateTime end;
        int status;
        string? message = null;
        long sequenceTo = call.Sequence;
        if (resultIndex is { } at)
        {
            var result = rows[at];
            end = Max(Utc(result.Time), start);
            sequenceTo = result.Sequence;
            attributes.Add(new("antiphon.tool.result_chars", (long)result.TextChars));
            var failed = result.ToolIsError == true;
            attributes.Add(new("antiphon.tool.is_error", failed));
            status = failed ? StatusError : StatusOk;
            if (failed)
            {
                message = "tool error";
                attributes.Add(new("error.type", "tool_error"));
            }
        }
        else
        {
            status = StatusUnset;
            if (index + 1 < rows.Count)
            {
                end = Max(Utc(rows[index + 1].Time), start);
                attributes.Add(new("antiphon.tool.result", "unrecorded"));
            }
            else if (session.Finished)
            {
                end = session.CompletedAt is { } completed ? Max(Utc(completed), start) : start;
                attributes.Add(new("antiphon.tool.result", "unrecorded"));
            }
            else
            {
                end = Max(now, start);
                attributes.Add(new("antiphon.in_progress", true));
            }
        }
        attributes.AddRange(Linkage(session, call.Sequence, sequenceTo));

        var key = call.ToolUseId is { Length: > 0 } toolUseId
            ? toolUseId
            : $"seq:{session.SessionId:N}:{call.Sequence.ToString(CultureInfo.InvariantCulture)}";
        var id = ReviewTraceIds.SessionTool(runId, node.Id, UniqueKey(keys, "tool", key));
        return new ReviewTraceSpan(id, parent, $"execute_tool {tool}", KindInternal, start, end, status, message, attributes, []);
    }

    private static IEnumerable<KeyValuePair<string, object>> Linkage(ReviewerSessionTranscript session, long from, long to)
    {
        yield return new("antiphon.agent_task.id", session.TaskId.ToString());
        yield return new("antiphon.agent_task.attempt", (long)session.Attempt);
        yield return new("antiphon.transcript.session_id", session.SessionId.ToString());
        yield return new("antiphon.transcript.sequence_from", from);
        yield return new("antiphon.transcript.sequence_to", to);
    }

    /// <summary>The event a row maps to, content-free: counts, stop reasons and triggers only.</summary>
    private static ReviewTraceEvent? EventFor(ReviewerTranscriptRow row, DateTime time, string sessionId)
    {
        List<KeyValuePair<string, object>> attributes =
        [
            new("antiphon.transcript.session_id", sessionId),
            new("antiphon.transcript.sequence", row.Sequence),
        ];
        string name;
        switch (row.Kind)
        {
            case TranscriptKinds.Thinking:
                name = "antiphon.thinking";
                attributes.Add(new("antiphon.thinking.chars", (long)row.TextChars));
                break;
            case TranscriptKinds.TurnEnd:
                name = "antiphon.turn_end";
                attributes.AddRange(Optional("antiphon.stop_reason", row.StopReason));
                break;
            case TranscriptKinds.CompactBoundary:
                name = "antiphon.compaction";
                attributes.Add(new("antiphon.compaction.trigger",
                    TranscriptKinds.IsManualCompactBoundary(row.Kind, row.BoundaryText) ? "manual"
                    : TranscriptKinds.IsAutoCompactBoundary(row.Kind, row.BoundaryText) ? "auto"
                    : "unknown"));
                if (row.InputTokens is { } after)
                    attributes.Add(new("antiphon.compaction.tokens_after", (long)after));
                break;
            case TranscriptKinds.UserPrompt:
                name = "antiphon.user_prompt";
                attributes.Add(new("antiphon.prompt.chars", (long)row.TextChars));
                break;
            case TranscriptKinds.QueuedUserPrompt:
                name = "antiphon.queue.prompt";
                attributes.Add(new("antiphon.prompt.chars", (long)row.TextChars));
                break;
            case TranscriptKinds.QueueEnqueue:
                name = "antiphon.queue.enqueue";
                break;
            case TranscriptKinds.QueueDequeue:
                name = "antiphon.queue.dequeue";
                break;
            case TranscriptKinds.QueueRemove:
                name = "antiphon.queue.remove";
                break;
            case TranscriptKinds.SessionRestartBoundary:
                name = "antiphon.session_restart";
                break;
            default:
                return null;
        }
        return new ReviewTraceEvent(name, time, attributes);
    }

    /// <summary>A key unique within the reviewer: a repeat (two sessions, one id) gets <c>#2</c>, <c>#3</c>, ... in order.</summary>
    private static string UniqueKey(HashSet<string> keys, string kind, string key)
    {
        if (keys.Add($"{kind}:{key}"))
            return key;
        for (var n = 2; ; n++)
        {
            var candidate = $"{key}#{n.ToString(CultureInfo.InvariantCulture)}";
            if (keys.Add($"{kind}:{candidate}"))
                return candidate;
        }
    }

    /// <summary>The vendor a session's agent kind runs when the execution names no provider.</summary>
    private static string? KindProvider(AgentKind kind) => kind switch
    {
        AgentKind.ClaudeCode => "anthropic",
        AgentKind.Codex => "openai",
        AgentKind.Grok => "x_ai",
        _ => null,
    };

    private static string Cut(string text, int limit)
    {
        if (text.Length <= limit)
            return text;
        var length = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return text[..length];
    }
}
