using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #169: the trace's links from a model-call span to the execution artifact attempt that kept its request and response,
/// and the fallbacks a node took, each as an event on the node and an instant child span.
/// </summary>
public static partial class ReviewTraceMapper
{
    /// <summary>
    /// One fallback a node took: <see cref="Kind"/> is <c>chain</c> (a chain moved past a failed entry to the next provider) or
    /// <c>context-scorer</c> (the verify context scorer gave up on the decision model, GitHub #168). <see cref="Reason"/> is
    /// engine-written text, redacted and bounded; <see cref="Finding"/> the finding a context fallback ranked.
    /// </summary>
    private sealed record TraceFallback(string Kind, string From, string To, string Reason, string? Finding, DateTime At);

    internal const string FallbackEventName = "antiphon.fallback";

    private static List<TraceFallback> Fallbacks(ReviewNodeExecution node, IReadOnlyList<TraceCall> calls, IReadOnlyList<DateTime> ends,
        DateTime start, DateTime end)
    {
        DateTime Clamp(DateTime at) => at < start ? start : at > end ? end : at;
        var fallbacks = new List<TraceFallback>();

        // A failed (or #151-rejected) call whose chain's next call is a later entry: the chain fell back to that entry.
        for (var index = 0; index < calls.Count; index++)
        {
            var call = calls[index];
            if (call.Chain is null || call.Outcome == "ok")
                continue;
            var next = -1;
            for (var later = index + 1; later < calls.Count && next < 0; later++)
            {
                if (calls[later].Chain == call.Chain)
                    next = later;
            }
            if (next < 0 || calls[next].Entry <= call.Entry)
                continue;
            var why = call.Reason
                ?? (call.ErrorReason is { } reason && reason != DecisionErrorReason.Unknown ? $"{call.Outcome} ({reason})" : call.Outcome);
            fallbacks.Add(new TraceFallback("chain", call.Provider, calls[next].Provider, Bounded(why), null, Clamp(ends[index])));
        }

        // GitHub #168: the verify context scorer's recorded reasons; placed where its chain's last failed call ended.
        if (ReadContextOutput(node) is { } output)
        {
            DateTime At(string from)
            {
                var chain = from.StartsWith(DecisionModelScorer, StringComparison.Ordinal) ? from[DecisionModelScorer.Length..] : null;
                var lastFailed = -1;
                var lastCall = -1;
                for (var index = 0; index < calls.Count; index++)
                {
                    if (calls[index].Chain != chain)
                        continue;
                    lastCall = index;
                    if (calls[index].Outcome != "ok")
                        lastFailed = index;
                }
                var at = lastFailed >= 0 ? lastFailed : lastCall;
                return at < 0 ? start : Clamp(ends[at]);
            }

            foreach (var selection in (output.ContextSelections ?? []).Where(s => s.Fallback is not null))
            {
                var from = ScorerIn(selection.Fallback!) ?? "decision-model";
                // A partial ranking keeps the model scorer; its unscored units are ordered by the heuristic.
                var to = selection.Scorer == from ? "heuristic (unscored units)" : selection.Scorer;
                fallbacks.Add(new TraceFallback("context-scorer", from, to, Bounded(selection.Fallback!), selection.CandidateId, At(from)));
            }
            foreach (var (finding, reason) in output.ContextFallbacks ?? new Dictionary<string, string>())
            {
                var from = ScorerIn(reason) ?? "decision-model";
                fallbacks.Add(new TraceFallback("context-scorer", from, "diff", Bounded(reason), finding, At(from)));
            }
        }
        return fallbacks;
    }

    private const string DecisionModelScorer = "decision-model:";

    /// <summary>The first <c>decision-model:&lt;chain&gt;</c> scorer a recorded fallback reason names, or null.</summary>
    private static string? ScorerIn(string reason) => DecisionModelScorerName().Match(reason) is { Success: true } match ? match.Value : null;

    [GeneratedRegex(@"decision-model:[A-Za-z0-9_.\-]+")]
    private static partial Regex DecisionModelScorerName();

    private static IReadOnlyList<KeyValuePair<string, object>> FallbackAttributes(TraceFallback fallback) =>
    [
        new("antiphon.fallback.kind", fallback.Kind),
        new("antiphon.fallback.from", fallback.From),
        new("antiphon.fallback.to", fallback.To),
        new("antiphon.fallback.reason", fallback.Reason),
        .. Optional("antiphon.fallback.finding", fallback.Finding),
    ];

    private static ReviewTraceEvent FallbackEvent(TraceFallback fallback) => new(FallbackEventName, fallback.At, FallbackAttributes(fallback));

    private static ReviewTraceSpan FallbackSpan(Guid runId, Guid executionId, string nodeSpanId, int index, TraceFallback fallback) =>
        new(ReviewTraceIds.SpanId(runId, $"fallback:{executionId:D}:{index}"), nodeSpanId, $"fallback {fallback.From} → {fallback.To}",
            KindInternal, fallback.At, fallback.At, StatusUnset, null,
            [
                new("openinference.span.kind", "CHAIN"),
                new("antiphon.timing", "derived"),
                .. FallbackAttributes(fallback),
            ],
            [FallbackEvent(fallback)]);

    /// <summary>
    /// The attributes that link a call span to the execution artifact attempt that kept its request (<c>input</c>) and its
    /// response or error body (<c>output</c>), with each part's route under <c>/api</c>.
    /// </summary>
    private static IEnumerable<KeyValuePair<string, object>> ArtifactLink(Guid runId, Guid executionId, int attempt, IReadOnlyList<string>? parts)
    {
        string[] kept = parts is { Count: > 0 } ? parts.ToArray() : [ReviewExecutionArtifactReadService.Input, ReviewExecutionArtifactReadService.Output];
        yield return new("antiphon.artifact.execution_id", executionId.ToString());
        yield return new("antiphon.artifact.attempt", (long)attempt);
        yield return new("antiphon.attempt", (long)attempt);
        yield return new("antiphon.artifact.parts", kept);
        // GitHub #171: a call's record parts have their own stable keys (CallRecordLink), not one per call id.
        foreach (var part in kept.Where(part => !ReviewArtifactParts.IsCall(part)))
            yield return new($"antiphon.artifact.{part.Replace('-', '_')}_url", ArtifactUrl(runId, executionId, part, attempt));
    }

    /// <summary>
    /// GitHub #171: a call span's record: <c>antiphon.call.id</c> always; with a kept record, <c>antiphon.artifact.part</c> (the
    /// record part) and the routes of the record (<c>antiphon.call.record_url</c>), the request (<c>antiphon.call.request_url</c>)
    /// and the response (<c>antiphon.call.response_url</c>).
    /// </summary>
    private static IEnumerable<KeyValuePair<string, object>> CallRecordLink(Guid runId, Guid executionId, Guid callId, int? attempt,
        IReadOnlyList<string>? parts)
    {
        yield return new("antiphon.call.id", callId.ToString("D"));
        if (attempt is not { } kept || parts is null)
            yield break;
        var record = ReviewArtifactParts.CallRecord(callId);
        if (!parts.Contains(record))
            yield break;
        yield return new("antiphon.artifact.part", record);
        yield return new("antiphon.call.record_url", $"/api/review-runs/{runId:D}/executions/{executionId:D}/calls/{callId:D}");
        if (parts.Contains(ReviewArtifactParts.CallRequest(callId)))
            yield return new("antiphon.call.request_url", ArtifactUrl(runId, executionId, ReviewArtifactParts.CallRequest(callId), kept));
        if (parts.Contains(ReviewArtifactParts.CallResponse(callId)))
            yield return new("antiphon.call.response_url", ArtifactUrl(runId, executionId, ReviewArtifactParts.CallResponse(callId), kept));
    }

    /// <summary>The paged artifact route (<c>GET /api/review-runs/{run}/executions/{execution}/artifacts/{part}?attempt=N</c>).</summary>
    internal static string ArtifactUrl(Guid runId, Guid executionId, string part, int attempt) =>
        $"/api/review-runs/{runId:D}/executions/{executionId:D}/artifacts/{Uri.EscapeDataString(part)}?attempt={attempt}";

    /// <summary>
    /// GitHub #199: the web page that shows one execution's transcript full width
    /// (<c>/reviews/{run}/executions/{execution}/transcript[?attempt=N]</c>), a path on this site for a person to open. It reads
    /// the execution trace route, so it has the run page's read scope; a link to it survives sign-in.
    /// </summary>
    public static string TranscriptPageUrl(Guid runId, Guid executionId, int? attempt = null) =>
        $"/reviews/{runId:D}/executions/{executionId:D}/transcript{(attempt is > 0 ? $"?attempt={attempt}" : "")}";
}
