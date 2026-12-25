using System.Globalization;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.TranscriptTrace;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #147: one node execution's retained transcripts as a trace. The root is the execution's own span from the run
/// trace (same span id, so a viewer can graft it onto the run), and under it one span per retained attempt:
/// <c>invoke_agent {cli}</c> when the attempt kept a transcript or is a reviewer, else <c>chat {model}</c> (an HTTP model
/// call). The attempt span carries the one-shot output header (provider, transport, model, CLI version, duration, exit
/// code, HTTP status, tokens, cost, status; stderr and the parsed answer as content) and the transcript's snapshot header
/// (<c>antiphon.transcript.*</c>); the transcript's spans (from <see cref="TranscriptTraceAdapters"/>) nest under it.
/// </summary>
public static class ReviewExecutionTraceBuilder
{
    /// <summary>
    /// The execution's spans: its run-trace span as the root, then the attempts. A Decision, Completion or Prompt execution
    /// keeps its stored <c>chat</c> call spans only when no attempt was retained (the attempts are the same calls).
    /// </summary>
    public static List<ReviewTraceSpan> Build(ReviewTrace runTrace, ReviewNodeExecution node, IReadOnlyList<ReviewRetainedAttempt> attempts,
        DateTime now, ReviewTraceProviderCatalog providers, TranscriptTraceOptions options, string? part = null)
    {
        var own = ReviewTraceOtlpPayload.ForNode(runTrace, node.Id);
        if (own.Count == 0)
            return [];
        var root = TraceSpanDraft.From(own[0]);
        root.ParentSpanId = null;
        var ctx = new TranscriptTraceContext(runTrace.RunId, $"exec:{node.Id:D}", options, root.Start, now);
        ctx.Spans.Add(root);
        var added = AddAttempts(ctx, root, node, attempts, providers, part);
        if (added == 0)
        {
            foreach (var call in own.Skip(1).Where(s => s.ParentSpanId == root.SpanId))
                ctx.Spans.Add(TraceSpanDraft.From(call));
        }
        return TranscriptTraceFinisher.Finish(ctx.Spans, root.SpanId, options);
    }

    /// <summary>The attempts under <paramref name="parent"/>; returns how many attempt spans were added.</summary>
    public static int AddAttempts(TranscriptTraceContext ctx, TraceSpanDraft parent, ReviewNodeExecution node,
        IReadOnlyList<ReviewRetainedAttempt> attempts, ReviewTraceProviderCatalog providers, string? part = null)
    {
        var added = 0;
        foreach (var attempt in attempts.OrderBy(a => a.Attempt))
        {
            var transcripts = Choose(attempt.Transcripts, part);
            if (part is not null && transcripts.Count == 0)
                continue;
            if (attempt.Output is null && attempt.Input is null && transcripts.Count == 0)
                continue;
            AddAttempt(ctx, parent, node, attempt, transcripts, providers);
            added++;
        }
        return added;
    }

    /// <summary>
    /// The transcripts to map: the named part, else the one-shot stream (<c>transcript</c>) in preference to the CLI's
    /// native file (<c>transcript-native</c>, the same run), plus every delegated range (<c>transcript-range-*</c>).
    /// </summary>
    private static List<ReviewRetainedTranscript> Choose(IReadOnlyList<ReviewRetainedTranscript> transcripts, string? part)
    {
        if (part is not null)
            return transcripts.Where(t => t.Part == part).ToList();
        var chosen = new List<ReviewRetainedTranscript>();
        var stream = transcripts.FirstOrDefault(t => t.Part == ReviewArtifactParts.Transcript)
            ?? transcripts.FirstOrDefault(t => t.Part == ReviewArtifactParts.NativeTranscript);
        if (stream is not null)
            chosen.Add(stream);
        chosen.AddRange(transcripts.Where(t => t.Part is not (ReviewArtifactParts.Transcript or ReviewArtifactParts.NativeTranscript)));
        return chosen;
    }

    private static void AddAttempt(TranscriptTraceContext ctx, TraceSpanDraft parent, ReviewNodeExecution node, ReviewRetainedAttempt attempt,
        IReadOnlyList<ReviewRetainedTranscript> transcripts, ReviewTraceProviderCatalog providers)
    {
        var header = OneShotOutputHeader.Parse(attempt.Output);
        var parsed = transcripts.Select(t => (t.Part, Split: TranscriptTraceAdapters.Split(t.Text))).ToList();
        var snapshot = parsed.Select(p => p.Split.Header).FirstOrDefault(h => h is not null);
        var end = snapshot?.CapturedAt ?? (node.CompletedAt is { } completed ? ReviewTraceMapper.Utc(completed) : ctx.Now);
        var start = header?.DurationMs is { } ms && ms >= 0 ? end.AddMilliseconds(-ms) : parent.Start;
        if (start > end)
            start = end;

        var agent = parsed.Count > 0 || node.Kind == ReviewNodeKind.Agent;
        var number = attempt.Attempt.ToString(CultureInfo.InvariantCulture);
        var model = header?.Model ?? node.Model;
        var alias = header?.Provider ?? node.Provider;
        TraceSpanDraft span;
        if (agent)
        {
            var agentName = header?.CliName ?? alias ?? node.ItemKey ?? node.NodeId;
            span = ctx.Add($"attempt:{number}", parent.SpanId, $"invoke_agent {agentName}", ReviewTraceMapper.KindInternal, start);
            span.Set("gen_ai.operation.name", "invoke_agent");
            span.Set("openinference.span.kind", "AGENT");
            span.Set("gen_ai.agent.name", agentName);
        }
        else
        {
            span = ctx.Add($"attempt:{number}", parent.SpanId, $"chat {model ?? alias ?? "model"}", ReviewTraceMapper.KindClient, start);
            span.Set("gen_ai.operation.name", "chat");
            span.Set("openinference.span.kind", "LLM");
        }
        span.End = end;
        span.Set("antiphon.attempt", (long)attempt.Attempt);
        span.Set("antiphon.node.execution_id", node.Id.ToString());
        if (alias is { Length: > 0 })
        {
            TranscriptSpans.Provider(span, providers.Resolve(alias));
            span.Set("antiphon.provider.alias", alias);
        }
        span.Set("gen_ai.request.model", model);
        if (header is { HasHeader: true })
        {
            span.Set("antiphon.call.kind", header.Kind);
            span.Set("antiphon.transport", header.Transport);
            span.Set("antiphon.cli.name", header.CliName);
            span.Set("antiphon.cli.version", header.CliVersion);
            span.Set("antiphon.duration_ms", header.DurationMs is { } duration ? (long)Math.Round(duration) : (long?)null);
            span.Set("antiphon.exit_code", header.ExitCode);
            span.Set("http.response.status_code", header.HttpStatus);
            span.Set("antiphon.call.status", header.Status);
            if (header.InputTokens is not null || header.OutputTokens is not null)
                TranscriptTraceAdapters.Usage(span, header.InputTokens ?? 0, header.OutputTokens ?? 0);
            if (header.CostUsd is { } cost)
            {
                span.Set("gen_ai.usage.cost", cost);
                span.Set("antiphon.cost_usd", cost);
            }
            ctx.Content(span, TranscriptTraceKeys.Stderr, header.Stderr);
            ctx.Content(span, TranscriptTraceKeys.Error, header.Error);
            ctx.Content(span, TranscriptTraceKeys.HttpBody, header.HttpBody);
            switch (header.Status)
            {
                case "completed":
                    span.Status = ReviewTraceMapper.StatusOk;
                    break;
                case { Length: > 0 } status:
                    span.Fail(status, status);
                    break;
                default:
                    if (header.Error is { Length: > 0 })
                        span.Fail("failed", "failed");
                    break;
            }
        }
        ctx.Content(span, TranscriptTraceKeys.InputValue, attempt.Input);
        ctx.Content(span, TranscriptTraceKeys.OutputValue, header?.Answer);

        if (parsed.Count > 1)
            span.Set("antiphon.transcript.parts", parsed.Select(p => p.Part).ToArray());
        foreach (var (part, split) in parsed)
        {
            // The first transcript's snapshot header describes the attempt; the others still nest their spans under it.
            if (!span.Has("antiphon.transcript.part"))
            {
                if (split.Header is { } own)
                    own.ApplyTo(span, part);
                else
                    span.Set("antiphon.transcript.part", part);
            }
            ctx.Anchor = start;
            var result = TranscriptTraceAdapters.Map(ctx, span, split.Lines, split.Header?.CapturedAt);
            TranscriptTraceAdapters.ApplyResult(span, result);
            if (result.FinalText is { Length: > 0 } final && !span.Has(TranscriptTraceKeys.OutputValue))
                ctx.Content(span, TranscriptTraceKeys.OutputValue, final);
            if (result.First is { } first)
                span.Cover(first);
            if (result.Last is { } last)
                span.Cover(last);
        }
    }
}

/// <summary>
/// GitHub #147: <c>GET /api/review-runs/{id}/executions/{executionId}/trace</c>. The run and execution are read through the
/// viewer's scope first (a denied or missing id is the same masked 404 as the artifact and transcript routes), then the
/// attempts through <see cref="ReviewExecutionArtifactReadService"/>'s rules.
/// </summary>
public sealed class ReviewExecutionTraceService(IReviewStore store, ReviewReadScope reads, ReviewViewer viewer, TimeProvider time,
    IOptions<ReviewDecisionSettings> decisions, IOptions<ReviewCompletionSettings> completions, ReviewExecutionArtifactReadService artifacts)
{
    public async Task<ReviewTraceDocument> ExportAsync(Guid runId, Guid executionId, string? format, int? attempt, string? part, bool content,
        CancellationToken ct)
    {
        var chosen = ReviewTraceExportService.ParseFormat(format);
        if (attempt is < 1)
            throw new ValidationException("attempt", "attempt must be 1 or more.");
        if (part is not null && !ReviewArtifactParts.IsTranscript(part))
            throw new ValidationException("part", "part must be transcript, transcript-native or transcript-range-{id}.");

        var scope = reads.ScopeFor(viewer);
        var run = await store.FindRunAsync(scope, runId, ReviewRunGraph.Detail, tracked: false, ct)
            ?? throw reads.NotFound("Review execution", executionId);
        var node = run.Nodes.FirstOrDefault(n => n.Id == executionId) ?? throw reads.NotFound("Review execution", executionId);
        return await ExportAsync(run, node, chosen, attempt, part, content, ct);
    }

    /// <summary>
    /// One execution of a run the caller already read through the viewer's scope (with <see cref="ReviewRunGraph.Detail"/>):
    /// the run download writes one of these per execution without reading the run again.
    /// </summary>
    internal async Task<ReviewTraceDocument> ExportAsync(ReviewRun run, ReviewNodeExecution node, string chosen, int? attempt, string? part,
        bool content, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var providers = ReviewTraceProviderCatalog.From(decisions.Value, completions.Value);
        var options = TranscriptTraceOptions.For(content);
        var execution = new ReviewExecutionRef(node.Id, run.Id, node.Iteration, node.Kind, node.ItemKey, node.Transport, node.OutputJson,
            ReviewArtifactLocation.For(run, node));
        var attempts = (await artifacts.ReadAttemptsAsync(execution, content, ct))
            .Where(a => attempt is null || a.Attempt == attempt).ToList();
        var runTrace = ReviewTraceMapper.Map(run, now, providers);
        var spans = ReviewExecutionTraceBuilder.Build(runTrace, node, attempts, now, providers, options, part);
        var trace = new ReviewTrace(run.Id, ReviewTraceIds.TraceId(run.Id), now, spans);
        var name = $"review-run-{run.Id:N}-execution-{node.Id:N}";
        return chosen == ReviewTraceExportService.Otlp
            ? new ReviewTraceDocument(ReviewTraceWriter.ToOtlpJson(trace), "application/json", $"{name}.otlp.json")
            : new ReviewTraceDocument(ReviewTraceWriter.ToJsonLines(trace), "application/x-ndjson", $"{name}.jsonl");
    }
}
