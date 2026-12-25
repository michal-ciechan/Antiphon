namespace Antiphon.Server.Application.Review.TranscriptTrace;

/// <summary>
/// GitHub #147: the passes every transcript trace gets before it is written, in order:
/// <list type="number">
/// <item>Cover: a parent's start and end widen to cover its children (a derived time can place a child outside).</item>
/// <item>Error roll-up: every ancestor of an <c>ERROR</c> span gets <c>antiphon.descendant_errors</c>; the root and every
/// <c>invoke_agent</c> ancestor of a failed <c>execute_tool</c> span get <c>antiphon.tool_errors</c>. A span's own status
/// is never changed by its children.</item>
/// <item>Usage once: a span whose descendants carry <c>gen_ai.usage.input_tokens</c>/<c>output_tokens</c> loses its own
/// token keys (<c>gen_ai.usage.*</c> tokens and <c>llm.token_count.*</c>) and keeps them as <c>antiphon.usage.*</c>; one
/// whose descendants carry <c>gen_ai.usage.cost</c> loses its own and keeps <c>antiphon.cost_usd</c>. A backend that sums
/// usage up the tree counts each token once.</item>
/// <item>Span cap (<see cref="TranscriptTraceOptions.MaxSpans"/>): leaf <c>chat</c> spans in the middle go first, then
/// leaf <c>execute_tool</c> spans in the middle; the root gets <c>antiphon.trace.spans_omitted</c> and an
/// <c>antiphon.trace.truncated</c> event.</item>
/// <item>Content budget (<see cref="TranscriptTraceOptions.ContentBudget"/>): past it, the spans between the first and
/// last halves of the budget lose their content attributes and get <c>antiphon.content.omitted: true</c>; the root gets
/// <c>antiphon.content.spans_omitted</c>.</item>
/// </list>
/// </summary>
public static class TranscriptTraceFinisher
{
    private static readonly string[] LeafTokenKeys =
    [
        "gen_ai.usage.input_tokens", "gen_ai.usage.output_tokens", "gen_ai.usage.cache_read.input_tokens",
        "gen_ai.usage.cache_creation.input_tokens", "llm.token_count.prompt", "llm.token_count.completion", "llm.token_count.total",
    ];

    /// <summary>All passes, for a trace built from drafts (an execution's or a session's transcript trace).</summary>
    public static List<ReviewTraceSpan> Finish(IReadOnlyList<TraceSpanDraft> spans, string rootSpanId, TranscriptTraceOptions options)
    {
        var list = spans.ToList();
        var root = list.FirstOrDefault(s => s.SpanId == rootSpanId) ?? list.FirstOrDefault();
        if (root is null)
            return [];
        Cover(list);
        RollUpErrors(list);
        NormalizeUsage(list);
        CapSpans(list, root, options);
        CapContent(list, root, options);
        return list.Select(s => s.ToSpan()).ToList();
    }

    /// <summary>
    /// The roll-up, usage and content passes over a finished trace (the run trace with transcripts added); spans keep their
    /// times and the span cap is the run trace's own.
    /// </summary>
    public static List<ReviewTraceSpan> FinishRunTrace(IReadOnlyList<ReviewTraceSpan> spans, TranscriptTraceOptions options)
    {
        var list = spans.Select(TraceSpanDraft.From).ToList();
        if (list.Count == 0)
            return [];
        RollUpErrors(list);
        NormalizeUsage(list);
        CapContent(list, list[0], options);
        return list.Select(s => s.ToSpan()).ToList();
    }

    private static ILookup<string, TraceSpanDraft> Children(IEnumerable<TraceSpanDraft> spans) =>
        spans.Where(s => s.ParentSpanId is not null).ToLookup(s => s.ParentSpanId!, StringComparer.Ordinal);

    internal static void Cover(List<TraceSpanDraft> spans)
    {
        var children = Children(spans);
        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (var span in spans)
            Visit(span);

        void Visit(TraceSpanDraft span)
        {
            if (!done.Add(span.SpanId))
                return;
            foreach (var child in children[span.SpanId])
            {
                Visit(child);
                span.Cover(child.Start);
                span.Cover(child.End);
            }
        }
    }

    internal static void RollUpErrors(List<TraceSpanDraft> spans)
    {
        var byId = spans.GroupBy(s => s.SpanId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var errors = new Dictionary<string, long>(StringComparer.Ordinal);
        var toolErrors = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var span in spans.Where(s => s.Status == ReviewTraceMapper.StatusError))
        {
            var tool = Operation(span) == "execute_tool";
            var seen = new HashSet<string>(StringComparer.Ordinal) { span.SpanId };
            for (var parent = Parent(span); parent is not null && seen.Add(parent.SpanId); parent = Parent(parent))
            {
                errors[parent.SpanId] = errors.GetValueOrDefault(parent.SpanId) + 1;
                if (tool && (parent.ParentSpanId is null || !byId.ContainsKey(parent.ParentSpanId) || Operation(parent) == "invoke_agent"))
                    toolErrors[parent.SpanId] = toolErrors.GetValueOrDefault(parent.SpanId) + 1;
            }
        }
        foreach (var span in spans)
        {
            if (errors.TryGetValue(span.SpanId, out var count))
                span.Set(TranscriptTraceKeys.DescendantErrors, count);
            if (toolErrors.TryGetValue(span.SpanId, out var tools))
                span.Set(TranscriptTraceKeys.ToolErrors, tools);
        }

        TraceSpanDraft? Parent(TraceSpanDraft span) =>
            span.ParentSpanId is { } id && byId.TryGetValue(id, out var parent) ? parent : null;
    }

    internal static void NormalizeUsage(List<TraceSpanDraft> spans)
    {
        var children = Children(spans);
        var tokensBelow = new Dictionary<string, bool>(StringComparer.Ordinal);
        var costBelow = new Dictionary<string, bool>(StringComparer.Ordinal);
        var below = spans.Select(Below).ToList();
        for (var index = 0; index < spans.Count; index++)
        {
            var span = spans[index];
            var (tokens, cost) = below[index];
            if (tokens && (span.Has("gen_ai.usage.input_tokens") || span.Has("gen_ai.usage.output_tokens")))
            {
                if (!span.Has("antiphon.usage.input_tokens"))
                    span.Set("antiphon.usage.input_tokens", AsLong(span.Get("gen_ai.usage.input_tokens")));
                if (!span.Has("antiphon.usage.output_tokens"))
                    span.Set("antiphon.usage.output_tokens", AsLong(span.Get("gen_ai.usage.output_tokens")));
                foreach (var key in LeafTokenKeys)
                    span.Remove(key);
            }
            if (cost && span.Get("gen_ai.usage.cost") is { } own)
            {
                if (!span.Has("antiphon.cost_usd"))
                    span.Set("antiphon.cost_usd", own as double?);
                span.Remove("gen_ai.usage.cost");
            }
        }

        // Whether any descendant carries tokens or cost, computed before any key is removed.
        (bool Tokens, bool Cost) Below(TraceSpanDraft span)
        {
            if (tokensBelow.TryGetValue(span.SpanId, out var known))
                return (known, costBelow[span.SpanId]);
            tokensBelow[span.SpanId] = false;
            costBelow[span.SpanId] = false;
            bool tokens = false, cost = false;
            foreach (var child in children[span.SpanId])
            {
                var (childTokens, childCost) = Below(child);
                tokens |= childTokens || child.Has("gen_ai.usage.input_tokens") || child.Has("gen_ai.usage.output_tokens");
                cost |= childCost || child.Has("gen_ai.usage.cost");
            }
            tokensBelow[span.SpanId] = tokens;
            costBelow[span.SpanId] = cost;
            return (tokens, cost);
        }
    }

    internal static void CapSpans(List<TraceSpanDraft> spans, TraceSpanDraft root, TranscriptTraceOptions options)
    {
        var excess = spans.Count - Math.Max(1, options.MaxSpans);
        if (excess <= 0)
            return;
        var omitted = 0;
        foreach (var operation in new[] { "chat", "execute_tool" })
        {
            if (excess <= 0)
                break;
            var parents = spans.Where(s => s.ParentSpanId is not null).Select(s => s.ParentSpanId!).ToHashSet(StringComparer.Ordinal);
            var leaves = spans.Where(s => s != root && Operation(s) == operation && !parents.Contains(s.SpanId)).ToList();
            var drop = Math.Min(excess, leaves.Count);
            if (drop == 0)
                continue;
            var keepHead = (leaves.Count - drop) / 2;
            var removed = leaves.Skip(keepHead).Take(drop).ToHashSet();
            spans.RemoveAll(removed.Contains);
            excess -= drop;
            omitted += drop;
        }
        if (omitted == 0)
            return;
        root.Set(TranscriptTraceKeys.SpansOmitted, (long)omitted);
        root.Events.Add(new ReviewTraceEvent("antiphon.trace.truncated", root.End,
            [new(TranscriptTraceKeys.SpansOmitted, (long)omitted)]));
    }

    internal static void CapContent(List<TraceSpanDraft> spans, TraceSpanDraft root, TranscriptTraceOptions options)
    {
        var sizes = spans.Select(ContentChars).ToList();
        var total = sizes.Sum();
        if (total <= options.ContentBudget)
            return;
        var half = Math.Max(0, options.ContentBudget / 2);
        var keep = new bool[spans.Count];
        long used = 0;
        for (var i = 0; i < spans.Count && used + sizes[i] <= half; i++)
        {
            keep[i] = true;
            used += sizes[i];
        }
        used = 0;
        for (var i = spans.Count - 1; i >= 0 && !keep[i] && used + sizes[i] <= half; i--)
        {
            keep[i] = true;
            used += sizes[i];
        }

        var omitted = 0L;
        for (var i = 0; i < spans.Count; i++)
        {
            if (keep[i] || sizes[i] == 0 || spans[i] == root)
                continue;
            var span = spans[i];
            span.Attributes.RemoveAll(a => TranscriptTraceKeys.Content.Contains(a.Key));
            for (var e = 0; e < span.Events.Count; e++)
            {
                var item = span.Events[e];
                if (item.Attributes.Any(a => TranscriptTraceKeys.Content.Contains(a.Key)))
                    span.Events[e] = item with { Attributes = item.Attributes.Where(a => !TranscriptTraceKeys.Content.Contains(a.Key)).ToList() };
            }
            span.Set(TranscriptTraceKeys.ContentOmitted, true);
            omitted++;
        }
        if (omitted > 0)
            root.Set(TranscriptTraceKeys.ContentSpansOmitted, omitted);
    }

    private static long ContentChars(TraceSpanDraft span)
    {
        long chars = 0;
        foreach (var (key, value) in span.Attributes)
            if (value is string text && Array.IndexOf(TranscriptTraceKeys.ContentText, key) >= 0)
                chars += text.Length;
        foreach (var item in span.Events)
            foreach (var (key, value) in item.Attributes)
                if (value is string text && Array.IndexOf(TranscriptTraceKeys.ContentText, key) >= 0)
                    chars += text.Length;
        return chars;
    }

    private static string? Operation(TraceSpanDraft span) => span.Get("gen_ai.operation.name") as string;

    private static long? AsLong(object? value) => value switch
    {
        long number => number,
        double real => (long)real,
        _ => null,
    };
}
