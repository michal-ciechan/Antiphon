using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.TranscriptTrace;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>One exported trace document: its body, media type and a download file name.</summary>
public sealed record ReviewTraceDocument(string Content, string ContentType, string FileName);

/// <summary>A span event. Attribute values (here and on spans) are a string, long, double, bool or string array.</summary>
public sealed record ReviewTraceEvent(string Name, DateTime Time, IReadOnlyList<KeyValuePair<string, object>> Attributes);

/// <summary>
/// One span of a review run trace (GitHub #112). <see cref="Kind"/> is the OTLP span kind number
/// (1 internal, 3 client); <see cref="StatusCode"/> the OTLP status code (0 unset, 1 ok, 2 error).
/// </summary>
public sealed record ReviewTraceSpan(
    string SpanId,
    string? ParentSpanId,
    string Name,
    int Kind,
    DateTime Start,
    DateTime End,
    int StatusCode,
    string? StatusMessage,
    IReadOnlyList<KeyValuePair<string, object>> Attributes,
    IReadOnlyList<ReviewTraceEvent> Events);

/// <summary>A review run as one trace: the trace id is the run id without hyphens.</summary>
public sealed record ReviewTrace(Guid RunId, string TraceId, DateTime ExportedAt, IReadOnlyList<ReviewTraceSpan> Spans);

/// <summary>
/// GitHub #112: a read-only export of a stored review run as a trace, in OTLP/JSON
/// (<c>ExportTraceServiceRequest</c>) or JSONL. It reads only what the run already keeps (run, subject,
/// iterations, node executions, gates) through the viewer's read scope, so it needs no new storage.
/// </summary>
/// <remarks>GitHub #131: provider aliases resolve against today's decision and completion provider settings.</remarks>
/// <remarks>
/// GitHub #166: transcript turns are priced from the price table (<paramref name="review"/>), and a model-cache hit names the
/// run its answer came from (<paramref name="caches"/>, through the viewer's read scope); without either they are left out.
/// </remarks>
public sealed class ReviewTraceExportService(IReviewStore store, ReviewReadScope reads, ReviewViewer viewer, TimeProvider time,
    IOptions<ReviewDecisionSettings> decisions, IOptions<ReviewCompletionSettings> completions,
    ReviewExecutionArtifactReadService? artifacts = null, IOptions<ReviewSettings>? review = null,
    ReviewModelCacheReadService? caches = null)
{
    public const string Otlp = "otlp";
    public const string Jsonl = "jsonl";

    /// <summary>GitHub #127: at most this many reviewer tasks' sessions are read for one export.</summary>
    public const int MaxSessionTasks = 200;

    /// <summary>GitHub #127: at most this many transcript rows are read per reviewer task session.</summary>
    public const int MaxSessionRows = 20_000;

    /// <summary>The export format: <c>otlp</c> (default) or <c>jsonl</c>; anything else is a 422.</summary>
    public static string ParseFormat(string? format)
    {
        var chosen = string.IsNullOrWhiteSpace(format) ? Otlp : format.Trim().ToLowerInvariant();
        if (chosen is not (Otlp or Jsonl))
            throw new ValidationException("format", "format must be otlp or jsonl.");
        return chosen;
    }

    public Task<ReviewTraceDocument> ExportAsync(Guid runId, string? format, CancellationToken ct) =>
        ExportAsync(runId, format, sessions: false, ct);

    public Task<ReviewTraceDocument> ExportAsync(Guid runId, string? format, bool sessions, CancellationToken ct) =>
        ExportAsync(runId, format, sessions, content: false, ct);

    /// <param name="sessions">
    /// GitHub #127: also map each delegated reviewer task's session transcript under its <c>invoke_agent</c> span. The
    /// sessions are read through the same scope as the run, after the run itself, so a viewer who cannot read the run
    /// reads none of them. GitHub #147: also each one-shot reviewer's retained attempts and transcripts.
    /// </param>
    /// <param name="content">
    /// GitHub #147: export the transcripts' text (prompts, answers, thinking, tool inputs and results), redacted and capped.
    /// </param>
    public async Task<ReviewTraceDocument> ExportAsync(Guid runId, string? format, bool sessions, bool content, CancellationToken ct)
    {
        var chosen = ParseFormat(format);

        var scope = reads.ScopeFor(viewer);
        var run = await store.FindRunAsync(scope, runId, ReviewRunGraph.Detail, tracked: false, ct)
            ?? throw reads.RunNotFound(runId);
        var transcripts = sessions
            ? await store.ReviewerSessionsAsync(scope, runId, MaxSessionTasks, MaxSessionRows, ct, includeText: content)
            : null;
        var providers = ReviewTraceProviderCatalog.From(decisions.Value, completions.Value);
        var now = time.GetUtcNow().UtcDateTime;
        var options = TranscriptTraceOptions.For(content);
        var trace = ReviewTraceMapper.Map(run, now, providers, transcripts, options);
        if (sessions || content)
        {
            var spans = trace.Spans.ToList();
            if (sessions && artifacts is not null)
                spans.AddRange(await OneShotTranscriptsAsync(run, trace, now, providers, options, ct));
            if (content && artifacts is not null)
                spans = await CallContentAsync(run, spans, options, ct);
            trace = trace with { Spans = TranscriptTraceFinisher.FinishRunTrace(spans, options) };
        }
        // GitHub #166: each transcript turn's estimated cost, and where each model-cache hit's answer was made.
        var priced = ReviewTraceCosts.PriceTurns(trace.Spans, review?.Value.Providers);
        if (caches is not null && ReviewTraceCosts.CacheHitKeys(priced) is { Count: > 0 } keys)
            priced = ReviewTraceCosts.WithCacheOrigins(priced, await caches.OriginsAsync(keys, ct));
        trace = trace with { Spans = priced };
        return chosen == Otlp
            ? new ReviewTraceDocument(ReviewTraceWriter.ToOtlpJson(trace), "application/json", $"review-run-{runId:N}.otlp.json")
            : new ReviewTraceDocument(ReviewTraceWriter.ToJsonLines(trace), "application/x-ndjson", $"review-run-{runId:N}.jsonl");
    }

    /// <summary>
    /// GitHub #147: each one-shot (<c>cli</c>) reviewer's retained attempts as spans under its <c>invoke_agent</c> span, as
    /// the execution trace builds them (without the execution's own span, which the run trace already has).
    /// </summary>
    private async Task<List<ReviewTraceSpan>> OneShotTranscriptsAsync(ReviewRun run, ReviewTrace trace, DateTime now,
        ReviewTraceProviderCatalog providers, TranscriptTraceOptions options, CancellationToken ct)
    {
        var added = new List<ReviewTraceSpan>();
        var reviewers = run.Nodes
            .Where(n => n is { Kind: ReviewNodeKind.Agent, ItemKey: not null, Transport: ReviewTransport.OneShot })
            .OrderBy(n => n.Iteration).ThenBy(n => n.Sequence).Take(MaxSessionTasks);
        foreach (var node in reviewers)
        {
            var execution = new ReviewExecutionRef(node.Id, run.Id, node.Iteration, node.Kind, node.ItemKey, node.Transport, node.OutputJson,
                ReviewArtifactLocation.For(run, node));
            var attempts = await artifacts!.ReadAttemptsAsync(execution, options.IncludeContent, ct);
            if (attempts.Count == 0)
                continue;
            var own = ReviewExecutionTraceBuilder.Build(trace, node, attempts, now, providers, options);
            var nodeSpan = ReviewTraceIds.Node(run.Id, node.Id);
            added.AddRange(own.Where(span => span.SpanId != nodeSpan));
        }
        return added;
    }

    /// <summary>GitHub #171: at most this many model-call spans get their request and response as content in one export.</summary>
    public const int MaxCallContentSpans = 500;

    /// <summary>
    /// GitHub #171: with content on, each model-call span's <c>input.value</c> and <c>output.value</c> from the call's stored
    /// record (its <c>call-{id}-request</c> and <c>-response</c> parts; a call kept before records existed falls back to its
    /// attempt's <c>input</c> and <c>output</c>), redacted again and capped like transcript content. Read through the same
    /// artifact rules as the artifact routes (nothing while pull request text is excluded).
    /// </summary>
    private async Task<List<ReviewTraceSpan>> CallContentAsync(ReviewRun run, List<ReviewTraceSpan> spans, TranscriptTraceOptions options,
        CancellationToken ct)
    {
        var nodes = run.Nodes.ToDictionary(node => node.Id);
        var read = 0;
        for (var index = 0; index < spans.Count && read < MaxCallContentSpans; index++)
        {
            var span = spans[index];
            if (!TryCallLink(span, out var executionId, out var attempt, out var callId) || !nodes.TryGetValue(executionId, out var node))
                continue;
            read++;
            var execution = new ReviewExecutionRef(node.Id, run.Id, node.Iteration, node.Kind, node.ItemKey, node.Transport, node.OutputJson,
                ReviewArtifactLocation.For(run, node));
            var (request, response) = await artifacts!.ReadCallContentAsync(execution, attempt, callId, ct);
            if (request is null && response is null)
                continue;
            var draft = TraceSpanDraft.From(span);
            CallContent(draft, TranscriptTraceKeys.InputValue, TranscriptTraceKeys.InputMimeType, request, options);
            CallContent(draft, TranscriptTraceKeys.OutputValue, TranscriptTraceKeys.OutputMimeType, response, options);
            spans[index] = draft.ToSpan();
        }
        return spans;
    }

    private static void CallContent(TraceSpanDraft span, string key, string mimeKey, string? text, TranscriptTraceOptions options)
    {
        var json = text?.TrimStart() is { Length: > 0 } trimmed && (trimmed[0] == '{' || trimmed[0] == '[');
        if (TranscriptContent.Prepare(options, text, json) is not { } value)
            return;
        span.Set(key, value.Text);
        span.Set(mimeKey, json ? "application/json" : "text/plain");
        if (value.Truncated)
            span.Set(TranscriptTraceKeys.ContentTruncated, true);
    }

    /// <summary>A model-call span's execution, artifact attempt and (GitHub #171) call id; false for any other span.</summary>
    private static bool TryCallLink(ReviewTraceSpan span, out Guid executionId, out int attempt, out Guid? callId)
    {
        executionId = Guid.Empty;
        attempt = 0;
        callId = null;
        string? execution = null, call = null;
        long? number = null;
        foreach (var (key, value) in span.Attributes)
        {
            switch (key)
            {
                case "antiphon.artifact.execution_id": execution = value as string; break;
                case "antiphon.artifact.attempt": number = value as long?; break;
                case "antiphon.call.id": call = value as string; break;
            }
        }
        if (!Guid.TryParse(execution, out executionId) || number is not (> 0 and <= int.MaxValue))
            return false;
        attempt = (int)number.Value;
        callId = Guid.TryParse(call, out var parsed) ? parsed : null;
        return true;
    }
}

/// <summary>
/// Maps a stored review run onto OpenTelemetry GenAI semantic conventions (development status) with the
/// OpenInference equivalents beside them, so Langfuse, Phoenix and Opik each read the same spans. Hierarchy:
/// run, iteration, node execution (a fan-out item under the fan-out that started it), and for a Prompt node
/// one client span per completion-chain call, as for a Decision or Completion node that stored its chain calls (GitHub #128). Token and cost attributes sit only on model-call spans
/// (leaves), so a backend that sums usage up the tree does not count it twice.
/// </summary>
public static partial class ReviewTraceMapper
{
    public const string Schema = "antiphon.review-trace.v1";
    public const int KindInternal = 1;
    public const int KindClient = 3;
    public const int StatusUnset = 0;
    public const int StatusOk = 1;
    public const int StatusError = 2;
    public const int SummaryLimit = 1024;

    /// <summary>GitHub #197: the root span's named policyPaths entries that applied (<c>Path policy 'name' applied: reason (ref)</c>).</summary>
    public const string PolicyPathsKey = "antiphon.policy.paths";

    /// <summary>GitHub #196: the root span's risk tier name (<c>low</c>, <c>standard</c>, ...), when the run has one.</summary>
    public const string RiskTierKey = "antiphon.policy.risk_tier";

    /// <summary>GitHub #248: the aliases the run's risk tier was named by, when not its canonical name (<see cref="RiskTierKey"/>).</summary>
    public const string RiskTierAliasKey = "antiphon.policy.risk_tier_alias";

    private static readonly DiagnosticsRedactor Redactor = new(includePaths: true);

    /// <param name="providers">GitHub #131: resolves provider aliases to <c>gen_ai.provider.name</c>; null uses only the built-in names.</param>
    /// <param name="sessions">
    /// GitHub #127: reviewer task session transcripts to map under their executions' <c>invoke_agent</c> spans; null or
    /// empty leaves the trace exactly as without them.
    /// </param>
    /// <param name="content">GitHub #147: with content on, the session spans carry the rows' text, redacted and capped.</param>
    public static ReviewTrace Map(ReviewRun run, DateTime now, ReviewTraceProviderCatalog? providers = null,
        IReadOnlyList<ReviewerSessionTranscript>? sessions = null, TranscriptTraceOptions? content = null)
    {
        providers ??= ReviewTraceProviderCatalog.Empty;
        now = Utc(now);
        var spans = new List<ReviewTraceSpan>();
        var nodes = run.Nodes.OrderBy(n => n.Iteration).ThenBy(n => n.Sequence).ToList();
        var iterations = run.Iterations.OrderBy(i => i.Iteration).ToList();

        var finished = run.Status is ReviewRunStatus.Merged or ReviewRunStatus.Closed or ReviewRunStatus.Failed
            or ReviewRunStatus.SkippedBudget;
        var runStart = Utc(run.StartedAt);
        var lastNodeEnd = nodes.Select(n => n.CompletedAt).Where(t => t is not null).Select(t => Utc(t!.Value)).DefaultIfEmpty(runStart).Max();
        var runEnd = finished ? Max(Max(Utc(run.UpdatedAt), lastNodeEnd), runStart) : Max(now, runStart);
        var rootId = ReviewTraceIds.Run(run.Id);

        // Iterations: each ends where its last node ends, else where the next one starts, else with the run.
        var iterationSpans = new Dictionary<int, (string Id, DateTime Start)>();
        for (var index = 0; index < iterations.Count; index++)
        {
            var iteration = iterations[index];
            var start = Utc(iteration.StartedAt);
            var own = nodes.Where(n => n.Iteration == iteration.Iteration).ToList();
            var end = own.Count > 0
                ? own.Select(n => NodeEnd(n, start, now)).Max()
                : index + 1 < iterations.Count ? Utc(iterations[index + 1].StartedAt) : runEnd;
            var id = ReviewTraceIds.Iteration(run.Id, iteration.Iteration);
            iterationSpans[iteration.Iteration] = (id, start);
            spans.Add(new ReviewTraceSpan(id, rootId, $"iteration {iteration.Iteration} ({iteration.Trigger})", KindInternal, start,
                Max(end, start), StatusUnset, null,
                [
                    new("openinference.span.kind", "CHAIN"),
                    new("antiphon.iteration", (long)iteration.Iteration),
                    new("antiphon.round", (long)iteration.Round),
                    new("antiphon.iteration.trigger", iteration.Trigger),
                    .. Optional("antiphon.iteration.base_sha", iteration.BaseSha),
                    .. Optional("antiphon.iteration.head_sha", iteration.HeadSha),
                ], []));
        }

        var transcripts = (sessions ?? []).GroupBy(s => s.ExecutionId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ReviewerSessionTranscript>)g.ToList());
        foreach (var node in nodes)
        {
            var parent = ParentOf(run.Id, node, nodes, iterationSpans, rootId);
            var fallbackStart = iterationSpans.TryGetValue(node.Iteration, out var it) ? it.Start : runStart;
            var produced = NodeSpans(run.Id, node, parent, fallbackStart, now, providers).ToList();
            // GitHub #127: a delegated reviewer's session transcript, under its invoke_agent span (the execution's first span).
            if (node is { Kind: ReviewNodeKind.Agent, ItemKey: not null } && node.Transport != ReviewTransport.OneShot
                && transcripts.TryGetValue(node.Id, out var reviewerSessions))
            {
                var (agentSpan, sessionSpans) = SessionSpans(run.Id, node, produced[0], reviewerSessions, now, providers, content);
                produced[0] = agentSpan;
                produced.AddRange(sessionSpans);
            }
            spans.AddRange(produced);
        }

        spans.Insert(0, RootSpan(run, rootId, runStart, runEnd, finished, nodes));
        // GitHub #166: the root and every parent roll up their children's costs, so the root equals the run's cost.
        return new ReviewTrace(run.Id, ReviewTraceIds.TraceId(run.Id), now, ReviewTraceCosts.RollUp(spans, rootId));
    }

    /// <summary>
    /// GitHub #166: the models the run's executions used, the costliest first (then by name), from the stored executions and
    /// their chain calls only, so the list is the same whether reviewer sessions are exported or not.
    /// </summary>
    internal static string[] ModelsByCost(IEnumerable<ReviewNodeExecution> nodes)
    {
        var totals = new Dictionary<string, decimal>(StringComparer.Ordinal);
        void Add(string? model, decimal cost)
        {
            if (string.IsNullOrWhiteSpace(model))
                return;
            totals[model] = totals.GetValueOrDefault(model) + cost;
        }

        foreach (var node in nodes)
        {
            var (calls, _) = StoredCalls(node);
            if (calls.Count == 0)
            {
                Add(node.Model, node.CostUsd);
                continue;
            }
            foreach (var call in calls)
                Add(call.Model ?? call.Provider, call.CostUsd);
            if (node.CostUsd - calls.Sum(c => c.CostUsd) is > 0m and var rest)
                Add(node.Model ?? calls[^1].Model ?? calls[^1].Provider, rest);
        }
        return totals.OrderByDescending(t => t.Value).ThenBy(t => t.Key, StringComparer.Ordinal).Select(t => t.Key).ToArray();
    }

    private static ReviewTraceSpan RootSpan(ReviewRun run, string rootId, DateTime start, DateTime end, bool finished,
        IReadOnlyList<ReviewNodeExecution> nodes)
    {
        var subject = run.Subject;
        var name = subject is null ? "review run" : subject.PrNumber is { } pr ? $"review {subject.Repo}#{pr}" : $"review {subject.Repo}";
        var attributes = new List<KeyValuePair<string, object>>
        {
            new("openinference.span.kind", "CHAIN"),
            new("gen_ai.conversation.id", run.Id.ToString()),
            new("session.id", run.Id.ToString()),
            new("antiphon.run.id", run.Id.ToString()),
            new("antiphon.run.status", run.Status.ToString()),
            new("antiphon.run.stage", run.Stage.ToString()),
            new("antiphon.run.round", (long)run.Round),
            new("antiphon.run.dry_run", run.DryRun),
            new("antiphon.run.open", !finished),
            new("antiphon.workflow.name", run.WorkflowName),
            // Roll-ups for the run row; never gen_ai.usage.* here, or a backend that sums the tree counts twice. GitHub #166: the
            // cost (antiphon.cost_usd) is rolled up from the spans below once the trace is built.
            new("antiphon.usage.input_tokens", nodes.Sum(n => n.InputTokens)),
            new("antiphon.usage.output_tokens", nodes.Sum(n => n.OutputTokens)),
        };
        // GitHub #166: every model the run used, the costliest first; the same with reviewer sessions on or off.
        if (ModelsByCost(nodes) is { Length: > 0 } models)
            attributes.Add(new(ReviewTraceCosts.ModelsKey, models));
        attributes.AddRange(Optional("antiphon.workflow.revision_id", run.WorkflowRevisionId?.ToString()));
        attributes.AddRange(Optional("antiphon.workflow.hash", run.WorkflowHash));
        attributes.AddRange(Optional("antiphon.run.cli_profile", run.CliProfile));
        attributes.AddRange(Optional("antiphon.run.model_cache", run.ModelCache));
        // GitHub #197: each named policyPaths entry that applied to the run (name, reason and ref), so a backend can filter by it.
        if (ReviewPolicyLayering.LabelledSentencesOf(run.EffectivePolicy) is { Count: > 0 } pathPolicies)
            attributes.Add(new(PolicyPathsKey, pathPolicies.Select(p => Bounded(p)).ToArray()));
        // GitHub #196: the run's risk tier by name, so a backend can group runs by tier. GitHub #248: by its canonical name; the
        // aliases that named it follow.
        if (ReviewPolicyLayering.RiskTierOf(run.EffectivePolicy) is { } riskTier)
        {
            attributes.Add(new(RiskTierKey, riskTier.Tier));
            if (riskTier.NamedAs is { Count: > 0 } aliases)
                attributes.Add(new(RiskTierAliasKey, aliases.ToArray()));
        }
        // GitHub #165: an eval case run's labels, so a trace backend can group and filter evals by suite, case, variant and repeat.
        if (run.EvalId is { } evalId)
        {
            attributes.Add(new("antiphon.eval.id", evalId));
            attributes.AddRange(Optional("antiphon.eval.suite", run.EvalSuite));
            attributes.AddRange(Optional("antiphon.eval.case", run.EvalCase));
            attributes.AddRange(Optional("antiphon.eval.variant", run.EvalVariant));
            attributes.Add(new("antiphon.eval.repeat", (long)(run.EvalRepeat ?? 1)));
        }
        if (subject is not null)
        {
            attributes.Add(new("antiphon.subject.host", subject.Host.ToString()));
            attributes.Add(new("antiphon.subject.repo", subject.Repo));
            if (subject.PrNumber is { } number)
                attributes.Add(new("antiphon.subject.pr", (long)number));
            attributes.AddRange(Optional("antiphon.subject.base_sha", Blank(subject.BaseSha)));
            attributes.AddRange(Optional("antiphon.subject.head_sha", Blank(subject.HeadSha)));
        }

        var events = new List<ReviewTraceEvent>();
        foreach (var gate in run.Gates.OrderBy(g => g.OpenedAt))
        {
            events.Add(new ReviewTraceEvent("antiphon.gate.opened", Utc(gate.OpenedAt),
            [
                new("antiphon.gate.id", gate.Id.ToString()),
                new("antiphon.gate.kind", gate.Kind.ToString()),
                new("antiphon.iteration", (long)gate.Iteration),
                .. Optional("antiphon.node.id", gate.NodeId),
            ]));
            if (gate.DecidedAt is { } decided)
                events.Add(new ReviewTraceEvent("antiphon.gate.decided", Utc(decided),
                [
                    new("antiphon.gate.id", gate.Id.ToString()),
                    .. Optional("antiphon.gate.decision", gate.Decision?.ToString()),
                    .. Optional("antiphon.gate.decided_by", gate.DecidedBy),
                ]));
        }

        var status = run.Status == ReviewRunStatus.Failed ? StatusError : finished ? StatusOk : StatusUnset;
        return new ReviewTraceSpan(rootId, null, name, KindInternal, start, end, status, null, attributes, events);
    }

    /// <summary>
    /// A fan-out item (an execution with an item key) belongs to the latest fan-out execution created before it in the
    /// same iteration; other executions belong to their iteration, and iteration 0 (audit nodes) to the run.
    /// </summary>
    private static string ParentOf(Guid runId, ReviewNodeExecution node, IReadOnlyList<ReviewNodeExecution> nodes,
        IReadOnlyDictionary<int, (string Id, DateTime Start)> iterations, string rootId)
    {
        if (node.ItemKey is not null && node.Kind != ReviewNodeKind.FanOut)
        {
            var fanOut = nodes.LastOrDefault(n => n.Iteration == node.Iteration && n.Kind == ReviewNodeKind.FanOut && n.Sequence < node.Sequence);
            if (fanOut is not null)
                return ReviewTraceIds.Node(runId, fanOut.Id);
        }
        return iterations.TryGetValue(node.Iteration, out var iteration) ? iteration.Id : rootId;
    }

    private static IEnumerable<ReviewTraceSpan> NodeSpans(Guid runId, ReviewNodeExecution node, string parentId, DateTime fallbackStart, DateTime now,
        ReviewTraceProviderCatalog providers)
    {
        var start = node.StartedAt is { } started ? Utc(started) : fallbackStart;
        var end = NodeEnd(node, start, now);
        var id = ReviewTraceIds.Node(runId, node.Id);
        var name = node.ItemKey is null ? node.NodeId : $"{node.NodeId} {node.ItemKey}";
        var (calls, omitted) = StoredCalls(node);
        var modelLeaf = calls.Count == 0 && IsModelCall(node);

        var attributes = new List<KeyValuePair<string, object>>
        {
            new("antiphon.node.id", node.NodeId),
            new("antiphon.node.execution_id", node.Id.ToString()),
            new("antiphon.node.kind", node.Kind.ToString()),
            new("antiphon.node.status", node.Status.ToString()),
            new("antiphon.node.sequence", (long)node.Sequence),
            new("antiphon.iteration", (long)node.Iteration),
        };
        attributes.AddRange(Optional("antiphon.node.item", node.ItemKey));
        attributes.AddRange(Optional("antiphon.node.outcome", node.Outcome));
        attributes.AddRange(Optional("antiphon.node.inputs_hash", node.InputsHash));
        if (node.CompletedAt is null && node.Status is ReviewNodeStatus.Running or ReviewNodeStatus.Waiting or ReviewNodeStatus.Pending)
            attributes.Add(new("antiphon.in_progress", true));
        if (node.Summary is { Length: > 0 } summary)
            attributes.Add(new("antiphon.summary", Redactor.Redact(summary.Length > SummaryLimit ? summary[..SummaryLimit] : summary)));

        if (node.Kind == ReviewNodeKind.Agent)
        {
            var agent = node.ItemKey ?? node.NodeId;
            // GitHub #210: a shadow reviewer (shadow checks only): its findings are recorded, never posted or counted.
            if (node.ItemKey?.StartsWith(ReviewGroup.ShadowPrefix, StringComparison.Ordinal) == true)
                attributes.Add(new("antiphon.review.shadow", true));
            attributes.Add(new("gen_ai.operation.name", "invoke_agent"));
            attributes.Add(new("gen_ai.agent.name", agent));
            attributes.Add(new("gen_ai.agent.id", node.Id.ToString()));
            attributes.Add(new("openinference.span.kind", "AGENT"));
            name = $"invoke_agent {agent}";
        }
        else if (modelLeaf)
        {
            attributes.Add(new("gen_ai.operation.name", "chat"));
            attributes.Add(new("openinference.span.kind", "LLM"));
        }
        else
        {
            attributes.Add(new("openinference.span.kind", "CHAIN"));
        }

        if (modelLeaf || node.Kind == ReviewNodeKind.Agent)
            attributes.AddRange(Usage(providers, node.Provider, node.Model, node.InputTokens, node.OutputTokens, node.CostUsd, node.CostBasis));
        attributes.AddRange(Optional("antiphon.transport", node.Transport?.ToString()));
        attributes.AddRange(Optional("antiphon.cli.name", node.CliName));
        attributes.AddRange(Optional("antiphon.cli.version", node.CliVersion));
        if (node.CacheStatus is { } cache)
        {
            attributes.Add(new("antiphon.cache.status", cache));
            attributes.AddRange(Optional("antiphon.cache.key", node.CacheKey));
            attributes.Add(new("antiphon.cache.saved_usd", (double)node.CacheSavedUsd));
        }
        if (NodeDecisionFields.Read(node) is { } decision)
        {
            attributes.AddRange(Optional("antiphon.decision.change_kind", decision.ChangeKind));
            if (decision.Categories is { Count: > 0 } categories)
                attributes.Add(new("antiphon.decision.categories", categories.ToArray()));
            if (decision.SelectedChecks is { Count: > 0 } checks)
                attributes.Add(new("antiphon.decision.selected_checks", checks.Select(c => c.Id).ToArray()));
        }
        // GitHub #168: which scorer ranked each finding's verify context, and why any fallback happened.
        if (ContextScoring(node) is { } scoring)
        {
            if (scoring.Scorers.Length > 0)
                attributes.Add(new("antiphon.context.scorers", scoring.Scorers));
            if (scoring.Fallbacks.Length > 0)
                attributes.Add(new("antiphon.context.fallbacks", scoring.Fallbacks));
            if (scoring.Unscored > 0)
                attributes.Add(new("antiphon.context.unscored_units", (long)scoring.Unscored));
        }
        // GitHub #172: the context plan's ledger: each file's decision, reason, tokens and the rule (or the model) that chose it.
        if (ContextPlan(node) is { } plan)
        {
            attributes.Add(new("antiphon.context_plan.mode", plan.Mode));
            attributes.Add(new("antiphon.context_plan.budget_tokens", (long)plan.BudgetTokens));
            attributes.Add(new("antiphon.context_plan.shared_tokens", (long)plan.SharedTokens));
            foreach (var planned in Enum.GetValues<ReviewContextPlanDecision>())
                attributes.Add(new($"antiphon.context_plan.{planned.ToString().ToLowerInvariant()}", (long)plan.Count(planned)));
            attributes.Add(new("antiphon.context_plan.ledger", plan.PlanLedger.Take(MaxPlanLedgerRows)
                .Select(e => Bounded($"{e.DecisionName} {e.Path}: {e.Reason} ({e.Tokens} tokens, {e.By})", MaxPlanLedgerChars)).ToArray()));
            if (plan.PlanLedger.Count > MaxPlanLedgerRows)
                attributes.Add(new("antiphon.context_plan.ledger_omitted", (long)(plan.PlanLedger.Count - MaxPlanLedgerRows)));
            if (plan.ModelNote is { } note)
                attributes.Add(new("antiphon.context_plan.model_note", Bounded(note)));
            // GitHub #172 follow-up: how the budget was sized and the extra tokens it implies per run.
            if (plan.Budget is { } budget)
            {
                attributes.Add(new("antiphon.context_plan.groups", (long)budget.Groups));
                attributes.Add(new("antiphon.context_plan.run_budget_tokens", (long)budget.RunTokenBudget));
                attributes.Add(new("antiphon.context_plan.expected_cache_writes", budget.ExpectedWrites));
                attributes.Add(new("antiphon.context_plan.extra_tokens", (long)plan.SharedTokens * budget.Groups));
                if (budget.PrefixHitRate is { } rate)
                    attributes.Add(new("antiphon.context_plan.prefix_hit_rate", rate));
            }
        }
        // GitHub #172 follow-up: the iteration's context metrics on its collate (every run, not only evals).
        if (ContextMetrics(node) is { } metrics)
        {
            attributes.Add(new("antiphon.context_metrics.plan_mode", metrics.PlanMode));
            attributes.Add(new("antiphon.context_metrics.groups", (long)metrics.Groups));
            attributes.Add(new("antiphon.context_metrics.pack_tokens", metrics.PackTokens));
            attributes.Add(new("antiphon.context_metrics.shared_plan_tokens", metrics.SharedPlanTokens));
            attributes.Add(new("antiphon.context_metrics.cache_read_tokens", metrics.CacheReadTokens));
            attributes.Add(new("antiphon.context_metrics.cache_write_tokens", metrics.CacheWriteTokens));
            if (metrics.ReadsRecorded)
            {
                attributes.Add(new("antiphon.context_metrics.reads", (long)metrics.Reads));
                attributes.Add(new("antiphon.context_metrics.held_reads", (long)metrics.HeldReads));
                attributes.Add(new("antiphon.context_metrics.missed_reads", (long)metrics.MissedReads));
                attributes.Add(new("antiphon.context_metrics.reads_avoided", (long)metrics.ReadsAvoided));
            }
        }

        var events = new List<ReviewTraceEvent>();
        foreach (var warning in node.Warnings ?? [])
            events.Add(new ReviewTraceEvent("antiphon.warning", end, [new("message", Redactor.Redact(warning))]));
        foreach (var (attempt, taskId) in ReviewerTasks(node))
            events.Add(new ReviewTraceEvent("antiphon.agent_task", start,
            [
                new("antiphon.agent_task.attempt", (long)attempt),
                new("antiphon.agent_task.id", taskId.ToString()),
                new("antiphon.agent_task.url", $"/api/agent-tasks/{taskId:D}"),
            ]));

        // A Prompt node keeps each chain call's metadata (GH-63), and so do Decision and Completion nodes (GitHub #128); latency
        // is real. A call that recorded its start inside the node's span starts there ("recorded"); otherwise start offsets
        // are reconstructed back to back from the node's start ("derived").
        var timings = new (DateTime Start, DateTime End, bool Recorded)[calls.Count];
        var cursor = start;
        for (var index = 0; index < calls.Count; index++)
        {
            var call = calls[index];
            var recorded = call.StartedAt is { } began && Utc(began) >= start && Utc(began) <= end;
            var callStart = recorded ? Utc(call.StartedAt!.Value) : cursor;
            var callEnd = callStart.AddMilliseconds(Math.Max(0, call.LatencyMs));
            timings[index] = (callStart, callEnd, recorded);
            cursor = Max(cursor, callEnd);
        }

        // GitHub #169: each fallback the node took (a chain moving past a failed entry, the verify scorer giving up on the
        // decision model) is an event on the node and an instant child span, so the tree and the waterfall both show it.
        var fallbacks = Fallbacks(node, calls, timings.Select(t => t.End).ToList(), start, end);
        events.AddRange(fallbacks.Select(FallbackEvent));

        var (status, message) = Status(node);
        yield return new ReviewTraceSpan(id, parentId, name, KindInternal, start, end, status, message, attributes, events);

        // GitHub #166: on a model-cache hit, the calls that cost nothing were served from the cache; each says so, with its share of the saving.
        var served = node.CacheStatus == ReviewModelCacheOutcome.Hit ? calls.Count(Served) : 0;
        for (var index = 0; index < calls.Count; index++)
        {
            var call = calls[index];
            var (callStart, callEnd, recorded) = timings[index];
            var ok = call.Outcome == "ok";
            // GitHub #169: a failed call names its HTTP status and enumerated reason (error.type is the reason when it is known),
            // so the span reads "rejected · HTTP 400 · max_tokens_exceeded" instead of "rejected · rejected".
            var reason = ok ? null : call.ErrorReason;
            var errorType = ok ? null : reason is not null && reason != DecisionErrorReason.Unknown ? reason : call.Outcome;
            List<KeyValuePair<string, object>> callAttributes =
            [
                new("gen_ai.operation.name", "chat"),
                new("openinference.span.kind", "LLM"),
                new("antiphon.call.index", (long)index),
                new("antiphon.call.outcome", call.Outcome),
                new("antiphon.call.latency_ms", call.LatencyMs),
                new("antiphon.timing", recorded ? "recorded" : "derived"),
                .. Optional("error.type", errorType),
            ];
            if (!ok && call.HttpStatus is { } httpStatus)
                callAttributes.Add(new("http.response.status_code", (long)httpStatus));
            callAttributes.AddRange(Optional("antiphon.error.reason", reason));
            if (call.Reason is { } rejectedBecause)
                callAttributes.Add(new("antiphon.call.reason", Bounded(rejectedBecause)));
            // GitHub #169: the execution's artifact attempt that kept this call's request and response (or error body).
            if (call.ArtifactAttempt is { } artifactAttempt)
                callAttributes.AddRange(ArtifactLink(runId, node.Id, artifactAttempt, call.ArtifactParts));
            // GitHub #171: the call's own id (its record parts, and the proxy's x-litellm-call-id), the provider's id and the token split.
            if (call.CallId is { } callId)
                callAttributes.AddRange(CallRecordLink(runId, node.Id, callId, call.ArtifactAttempt, call.ArtifactParts));
            if (call.ProviderCallId is { } providerCallId)
            {
                callAttributes.Add(new("antiphon.call.provider_call_id", providerCallId));
                callAttributes.Add(new("gen_ai.response.id", providerCallId));
            }
            if (call.CacheReadTokens is { } cacheRead)
                callAttributes.Add(new("gen_ai.usage.cache_read.input_tokens", cacheRead));
            if (call.CacheWriteTokens is { } cacheWrite)
                callAttributes.Add(new("gen_ai.usage.cache_creation.input_tokens", cacheWrite));
            if (call.ThinkingTokens is { } thinking)
                callAttributes.Add(new("antiphon.usage.thinking_tokens", thinking));
            if (call.Chain is not null)
            {
                callAttributes.Add(new("antiphon.call.chain", call.Chain));
                callAttributes.Add(new("antiphon.call.entry", (long)call.Entry!.Value));
                callAttributes.AddRange(Optional("antiphon.transport", call.Transport));
                if (call.Questions is { Count: > 0 } questions)
                    callAttributes.Add(new("antiphon.call.questions", questions.ToArray()));
                callAttributes.Add(new("antiphon.call.question_count", (long)call.QuestionCount));
            }
            callAttributes.AddRange(Usage(providers, call.Provider, call.Model, call.InputTokens, call.OutputTokens, call.CostUsd, call.CostBasis));
            if (served > 0 && Served(call))
            {
                callAttributes.Add(new(ReviewTraceCosts.CacheStatusKey, ReviewModelCacheOutcome.Hit));
                callAttributes.AddRange(Optional(ReviewTraceCosts.CacheKeyKey, node.CacheKey));
                callAttributes.Add(new("antiphon.cache.saved_usd", (double)(node.CacheSavedUsd / served)));
            }
            yield return new ReviewTraceSpan(ReviewTraceIds.Call(runId, node.Id, index), id, $"chat {call.Model ?? call.Provider}", KindClient,
                callStart, callEnd, ok ? StatusOk : StatusError, ok ? null : call.Outcome, callAttributes, []);
        }

        // GitHub #128: calls past the stored cap are one span holding the rest of the node's usage, so totals still add up.
        if (omitted > 0)
        {
            var input = Math.Max(0, node.InputTokens - calls.Sum(c => c.InputTokens));
            var output = Math.Max(0, node.OutputTokens - calls.Sum(c => c.OutputTokens));
            var cost = Math.Max(0m, node.CostUsd - calls.Sum(c => c.CostUsd));
            yield return new ReviewTraceSpan(ReviewTraceIds.SpanId(runId, $"call:{node.Id:D}:omitted"), id, $"chat ({omitted} more calls)", KindClient,
                cursor, Max(cursor, end), StatusUnset, null,
                [
                    new("gen_ai.operation.name", "chat"),
                    new("openinference.span.kind", "LLM"),
                    new("antiphon.calls.omitted", (long)omitted),
                    new("antiphon.timing", "derived"),
                    .. Usage(providers, null, null, input, output, cost, node.CostBasis),
                ], []);
        }

        for (var index = 0; index < fallbacks.Count; index++)
            yield return FallbackSpan(runId, node.Id, id, index, fallbacks[index]);
    }

    /// <summary>
    /// One stored chain call, from a Prompt node's attempts (GH-63) or a Decision or Completion node's <c>decisionCalls</c>
    /// (GitHub #128); the chain, entry, questions and start time are known only for the latter.
    /// </summary>
    /// <remarks>
    /// GitHub #169: also the #151 reason an answer was not used, a failed call's HTTP status and enumerated reason, and the
    /// artifact attempt (and parts) that kept its input and output.
    /// </remarks>
    private sealed record TraceCall(string Provider, string Outcome, string? Model, long InputTokens, long OutputTokens, decimal CostUsd,
        string CostBasis, long LatencyMs, string? Chain = null, int? Entry = null, string? Transport = null,
        IReadOnlyList<string>? Questions = null, int QuestionCount = 0, DateTime? StartedAt = null)
    {
        public string? Reason { get; init; }
        public int? HttpStatus { get; init; }
        public string? ErrorReason { get; init; }
        public int? ArtifactAttempt { get; init; }
        public IReadOnlyList<string>? ArtifactParts { get; init; }
        public Guid? CallId { get; init; }
        public string? ProviderCallId { get; init; }
        public long? CacheReadTokens { get; init; }
        public long? CacheWriteTokens { get; init; }
        public long? ThinkingTokens { get; init; }
    }

    private static (IReadOnlyList<TraceCall> Calls, int Omitted) StoredCalls(ReviewNodeExecution node)
    {
        if (NodePromptFields.ReadAttempts(node) is { Count: > 0 } attempts)
            return (attempts.Select(a => new TraceCall(a.Provider, a.Outcome, a.Model, a.InputTokens, a.OutputTokens, a.CostUsd, a.CostBasis,
                a.LatencyMs)
            {
                HttpStatus = a.HttpStatus,
                ErrorReason = a.ErrorReason,
                ArtifactAttempt = a.ArtifactAttempt,
                ArtifactParts = a.ArtifactParts,
                CallId = a.CallId,
                ProviderCallId = a.ProviderCallId,
                CacheReadTokens = a.CacheReadTokens,
                CacheWriteTokens = a.CacheWriteTokens,
                ThinkingTokens = a.ThinkingTokens,
            }).ToList(), 0);

        var (calls, omitted) = NodeDecisionFields.ReadCalls(node);
        return (calls.Select(c => new TraceCall(c.Provider, c.Outcome, c.Model, c.InputTokens, c.OutputTokens, c.CostUsd, c.CostBasis,
            c.LatencyMs, c.Chain ?? "", c.Entry, c.Transport, c.Questions, c.QuestionCount, c.StartedAt)
        {
            Reason = c.Reason,
            HttpStatus = c.HttpStatus,
            ErrorReason = c.ErrorReason,
            ArtifactAttempt = c.ArtifactAttempt,
            ArtifactParts = c.ArtifactParts,
            CallId = c.CallId,
            ProviderCallId = c.ProviderCallId,
            CacheReadTokens = c.CacheReadTokens,
            CacheWriteTokens = c.CacheWriteTokens,
            ThinkingTokens = c.ThinkingTokens,
        }).ToList(), calls.Count > 0 ? omitted : 0);
    }

    private static bool Served(TraceCall call) => call.CostUsd == 0m && call.InputTokens == 0 && call.OutputTokens == 0;

    private sealed record ContextOutput(IReadOnlyList<ReviewFindingContext>? ContextSelections, IReadOnlyDictionary<string, string>? ContextFallbacks);

    /// <summary>
    /// GitHub #168: a verify node's context scoring: <c>C1=decision-model:context-relevance</c> per finding, each fallback's
    /// reason, and how many units the model could not score; null for a node with no context selections.
    /// </summary>
    private static (string[] Scorers, string[] Fallbacks, int Unscored)? ContextScoring(ReviewNodeExecution node)
    {
        if (ReadContextOutput(node) is not { } output)
            return null;
        var selections = output.ContextSelections ?? [];
        var fallbacks = selections.Where(s => s.Fallback is not null).Select(s => Bounded($"{s.CandidateId}: {s.Fallback}"))
            .Concat((output.ContextFallbacks ?? new Dictionary<string, string>()).Select(p => Bounded($"{p.Key}: no ranked context, {p.Value}")))
            .ToArray();
        return (selections.Select(s => $"{s.CandidateId}={s.Scorer}").ToArray(), fallbacks, selections.Sum(s => s.UnscoredUnits ?? 0));
    }

    /// <summary>GitHub #168: a verify node's context selections and fallbacks; null for a node with neither.</summary>
    private static ContextOutput? ReadContextOutput(ReviewNodeExecution node)
    {
        if (node.OutputJson is not { Length: > 0 } json
            || (!json.Contains("\"contextSelections\"", StringComparison.Ordinal) && !json.Contains("\"contextFallbacks\"", StringComparison.Ordinal)))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ContextOutput>(json, ReviewWalk.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Engine-written text for an attribute: redacted and cut to <see cref="SummaryLimit"/>.</summary>
    private static string Bounded(string text) => Bounded(text, SummaryLimit);

    private static string Bounded(string text, int limit)
    {
        var redacted = Redactor.Redact(text);
        return redacted.Length > limit ? redacted[..limit] : redacted;
    }

    /// <summary>GitHub #172: the most plan ledger rows a context-plan span carries, and the longest row.</summary>
    internal const int MaxPlanLedgerRows = 400;

    internal const int MaxPlanLedgerChars = 400;

    /// <summary>GitHub #172: a context-plan node's output; null for any other node.</summary>
    internal static ReviewContextPlanOutput? ContextPlan(ReviewNodeExecution node)
    {
        if (node.OutputJson is not { Length: > 0 } json || !json.Contains("\"planLedger\"", StringComparison.Ordinal))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ReviewContextPlanOutput>(json, ReviewWalk.Json) is { PlanLedger: not null } plan ? plan : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>GitHub #172 follow-up: a collate execution's context metrics; null for any other node.</summary>
    internal static ReviewContextMetrics? ContextMetrics(ReviewNodeExecution node)
    {
        if (node.OutputJson is not { Length: > 0 } json || !json.Contains("\"contextMetrics\"", StringComparison.Ordinal))
            return null;
        try
        {
            return JsonSerializer.Deserialize<StoredContextMetrics>(json, ReviewWalk.Json)?.ContextMetrics;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record StoredContextMetrics(ReviewContextMetrics? ContextMetrics);

    private static bool IsModelCall(ReviewNodeExecution node) =>
        node.Kind is ReviewNodeKind.Decision or ReviewNodeKind.Completion or ReviewNodeKind.Prompt
        && (node.Model is not null || node.Provider is not null || node.InputTokens > 0 || node.OutputTokens > 0);

    /// <summary>The delegated reviewer task of each attempt; a one-shot CLI reviewer has none (GH-61 S-RAW's rule).</summary>
    private static IEnumerable<(int Attempt, Guid TaskId)> ReviewerTasks(ReviewNodeExecution node)
    {
        if (node is not { Kind: ReviewNodeKind.Agent, ItemKey: { } group } || node.Transport == ReviewTransport.OneShot)
            yield break;
        var attempts = 1;
        if (node.OutputJson is { Length: > 0 } json)
        {
            try
            {
                attempts = JsonSerializer.Deserialize<ReviewerOutput>(json, ReviewWalk.Json)?.Attempts ?? 1;
            }
            catch (JsonException)
            {
            }
        }
        for (var attempt = 1; attempt <= Math.Clamp(attempts, 1, ReviewReviewSteps.MaxReviewerAttempts); attempt++)
            yield return (attempt, ReviewPackTaskIdentity.ForAttempt(node.RunId, node.Iteration, group, node.Id, attempt));
    }

    private static IEnumerable<KeyValuePair<string, object>> Usage(ReviewTraceProviderCatalog providers, string? provider, string? model,
        long input, long output, decimal cost, string? costBasis)
    {
        if (provider is not null)
        {
            // GitHub #131: the well-known GenAI value (anthropic, openai, x_ai, ...) where Antiphon knows the vendor, else the
            // alias; the alias always rides along. gen_ai.system is the pre-1.37 name; older backends still key on it.
            var name = providers.Resolve(provider);
            yield return new("gen_ai.provider.name", name);
            yield return new("gen_ai.system", name);
            yield return new("llm.provider", ReviewTraceProviders.ToOpenInference(name));
            yield return new("antiphon.provider.alias", provider);
        }
        if (model is not null)
        {
            yield return new("gen_ai.request.model", model);
            yield return new("gen_ai.response.model", model);
            yield return new("llm.model_name", model);
        }
        yield return new("gen_ai.usage.input_tokens", input);
        yield return new("gen_ai.usage.output_tokens", output);
        yield return new("llm.token_count.prompt", input);
        yield return new("llm.token_count.completion", output);
        yield return new("llm.token_count.total", input + output);
        yield return new("gen_ai.usage.cost", (double)cost);
        yield return new("antiphon.cost_usd", (double)cost);
        if (costBasis is not null)
            yield return new("antiphon.cost_basis", costBasis);
    }

    private static (int Code, string? Message) Status(ReviewNodeExecution node) => node.Status switch
    {
        ReviewNodeStatus.Failed or ReviewNodeStatus.FailedContinued => (StatusError, FirstLine(node.Summary)),
        ReviewNodeStatus.Succeeded => (StatusOk, null),
        _ => (StatusUnset, null),
    };

    private static DateTime NodeEnd(ReviewNodeExecution node, DateTime start, DateTime now)
    {
        if (node.CompletedAt is { } completed)
            return Max(Utc(completed), start);
        return node.Status is ReviewNodeStatus.Running or ReviewNodeStatus.Waiting or ReviewNodeStatus.Pending ? Max(now, start) : start;
    }

    private static string? FirstLine(string? text)
    {
        if (text is null)
            return null;
        var line = Redactor.Redact(text.Split('\n', 2)[0].TrimEnd('\r'));
        return line.Length > SummaryLimit ? line[..SummaryLimit] : line.Length > 0 ? line : null;
    }

    private static IEnumerable<KeyValuePair<string, object>> Optional(string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            yield return new(key, value);
    }

    private static string? Blank(string value) => value.Length == 0 ? null : value;

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    internal static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}

/// <summary>
/// The deterministic trace and span ids of a review run trace (GitHub #112), shared by the export
/// (<see cref="ReviewTraceMapper"/>) and the reviewer launch's <c>TRACEPARENT</c> (GitHub #129), so a CLI's own spans
/// nest under the same <c>invoke_agent</c> span the export writes. The trace id is the run id as 32 lower-case hex
/// characters; a span id is the first 8 bytes of <c>SHA-256("antiphon:review-trace:v1:{runId}:{key}")</c>.
/// </summary>
public static class ReviewTraceIds
{
    /// <summary>The run's trace id: the run id without hyphens, lower case.</summary>
    public static string TraceId(Guid runId) => runId.ToString("N");

    /// <summary>The root span (the run).</summary>
    public static string Run(Guid runId) => SpanId(runId, "run");

    public static string Iteration(Guid runId, int iteration) => SpanId(runId, $"iteration:{iteration}");

    /// <summary>A node execution's span; for an Agent execution, the reviewer's <c>invoke_agent</c> span.</summary>
    public static string Node(Guid runId, Guid executionId) => SpanId(runId, $"node:{executionId:D}");

    /// <summary>A Prompt execution's completion-chain call.</summary>
    public static string Call(Guid runId, Guid executionId, int index) => SpanId(runId, $"call:{executionId:D}:{index}");

    /// <summary>
    /// GitHub #127: a span mapped from a reviewer's session transcript, under the execution's <c>invoke_agent</c> span.
    /// <paramref name="kind"/> is <c>chat</c> (keyed by the API call id) or <c>tool</c> (keyed by the tool use id).
    /// </summary>
    public static string Session(Guid runId, Guid executionId, string kind, string key) =>
        SpanId(runId, $"session:{executionId:D}:{kind}:{key}");

    /// <summary>GitHub #127: the <c>chat</c> span of one API call (<c>TranscriptEntry.ApiCallId</c>) in a reviewer's session.</summary>
    public static string SessionChat(Guid runId, Guid executionId, string apiCallId) => Session(runId, executionId, "chat", apiCallId);

    /// <summary>GitHub #127: the <c>execute_tool</c> span of one tool call (<c>TranscriptEntry.ToolUseId</c>) in a reviewer's session.</summary>
    public static string SessionTool(Guid runId, Guid executionId, string toolUseId) => Session(runId, executionId, "tool", toolUseId);

    /// <summary>
    /// GitHub #129: the W3C trace context value for a reviewer started by the node execution <paramref name="executionId"/>,
    /// <c>00-{trace id}-{invoke_agent span id}-01</c> (version 00, sampled).
    /// </summary>
    public static string TraceParent(Guid runId, Guid executionId) => $"00-{TraceId(runId)}-{Node(runId, executionId)}-01";

    /// <summary>A stable, non-zero 8-byte span id from the run id and a key, as 16 lower-case hex characters.</summary>
    public static string SpanId(Guid runId, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"antiphon:review-trace:v1:{runId:D}:{key}"));
        if (hash.AsSpan(0, 8).IndexOfAnyExcept((byte)0) < 0)
            hash[7] = 1;
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }
}

/// <summary>Writes a <see cref="ReviewTrace"/> as OTLP/JSON or as JSONL (one header line, then one line per span).</summary>
public static class ReviewTraceWriter
{
    public const string ServiceName = "antiphon-review";
    public const string ScopeName = "Antiphon.Review.TraceExport";

    /// <summary>
    /// The OTLP/HTTP JSON encoding of <c>ExportTraceServiceRequest</c>: hex trace and span ids, 64-bit integers and
    /// nanosecond times as decimal strings, enum fields as numbers. It can be POSTed as is to an OTLP/HTTP JSON receiver.
    /// </summary>
    public static string ToOtlpJson(ReviewTrace trace)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteStartArray("resourceSpans");
            json.WriteStartObject();
            json.WriteStartObject("resource");
            WriteOtlpAttributes(json, [new("service.name", ServiceName), new("antiphon.trace.schema", ReviewTraceMapper.Schema)]);
            json.WriteEndObject();
            json.WriteStartArray("scopeSpans");
            json.WriteStartObject();
            json.WriteStartObject("scope");
            json.WriteString("name", ScopeName);
            json.WriteString("version", "1");
            json.WriteEndObject();
            json.WriteStartArray("spans");
            foreach (var span in trace.Spans)
            {
                json.WriteStartObject();
                json.WriteString("traceId", trace.TraceId);
                json.WriteString("spanId", span.SpanId);
                if (span.ParentSpanId is { } parent)
                    json.WriteString("parentSpanId", parent);
                json.WriteString("name", span.Name);
                json.WriteNumber("kind", span.Kind);
                json.WriteString("startTimeUnixNano", UnixNanos(span.Start));
                json.WriteString("endTimeUnixNano", UnixNanos(span.End));
                WriteOtlpAttributes(json, span.Attributes);
                json.WriteStartArray("events");
                foreach (var item in span.Events)
                {
                    json.WriteStartObject();
                    json.WriteString("timeUnixNano", UnixNanos(item.Time));
                    json.WriteString("name", item.Name);
                    WriteOtlpAttributes(json, item.Attributes);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteStartObject("status");
                json.WriteNumber("code", span.StatusCode);
                if (span.StatusMessage is { } message)
                    json.WriteString("message", message);
                json.WriteEndObject();
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>One header line (<c>type: trace</c>), then one <c>type: span</c> line per span, each with flat attributes.</summary>
    public static string ToJsonLines(ReviewTrace trace)
    {
        var lines = new StringBuilder();
        lines.Append(Line(json =>
        {
            json.WriteString("type", "trace");
            json.WriteString("schema", ReviewTraceMapper.Schema);
            json.WriteString("traceId", trace.TraceId);
            json.WriteString("runId", trace.RunId);
            json.WriteString("exportedAt", trace.ExportedAt);
            json.WriteNumber("spanCount", trace.Spans.Count);
        })).Append('\n');
        foreach (var span in trace.Spans)
        {
            lines.Append(Line(json =>
            {
                json.WriteString("type", "span");
                json.WriteString("traceId", trace.TraceId);
                json.WriteString("spanId", span.SpanId);
                if (span.ParentSpanId is { } parent)
                    json.WriteString("parentSpanId", parent);
                else
                    json.WriteNull("parentSpanId");
                json.WriteString("name", span.Name);
                json.WriteString("kind", span.Kind == ReviewTraceMapper.KindClient ? "client" : "internal");
                json.WriteString("startTime", span.Start);
                json.WriteString("endTime", span.End);
                json.WriteNumber("durationMs", (long)(span.End - span.Start).TotalMilliseconds);
                json.WriteStartObject("status");
                json.WriteString("code", span.StatusCode switch
                {
                    ReviewTraceMapper.StatusOk => "ok",
                    ReviewTraceMapper.StatusError => "error",
                    _ => "unset",
                });
                if (span.StatusMessage is { } message)
                    json.WriteString("message", message);
                json.WriteEndObject();
                WriteFlatAttributes(json, span.Attributes);
                json.WriteStartArray("events");
                foreach (var item in span.Events)
                {
                    json.WriteStartObject();
                    json.WriteString("name", item.Name);
                    json.WriteString("time", item.Time);
                    WriteFlatAttributes(json, item.Attributes);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            })).Append('\n');
        }
        return lines.ToString();
    }

    private static string Line(Action<Utf8JsonWriter> body)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            body(json);
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteOtlpAttributes(Utf8JsonWriter json, IReadOnlyList<KeyValuePair<string, object>> attributes)
    {
        json.WriteStartArray("attributes");
        foreach (var (key, value) in attributes)
        {
            json.WriteStartObject();
            json.WriteString("key", key);
            json.WriteStartObject("value");
            WriteOtlpValue(json, value);
            json.WriteEndObject();
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    private static void WriteOtlpValue(Utf8JsonWriter json, object value)
    {
        switch (value)
        {
            case string text:
                json.WriteString("stringValue", text);
                break;
            case bool flag:
                json.WriteBoolean("boolValue", flag);
                break;
            case long number:
                json.WriteString("intValue", number.ToString(CultureInfo.InvariantCulture));
                break;
            case double real:
                json.WriteNumber("doubleValue", real);
                break;
            case string[] items:
                json.WriteStartObject("arrayValue");
                json.WriteStartArray("values");
                foreach (var item in items)
                {
                    json.WriteStartObject();
                    json.WriteString("stringValue", item);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(value), value.GetType().Name, "Unsupported trace attribute type.");
        }
    }

    private static void WriteFlatAttributes(Utf8JsonWriter json, IReadOnlyList<KeyValuePair<string, object>> attributes)
    {
        json.WriteStartObject("attributes");
        foreach (var (key, value) in attributes)
        {
            switch (value)
            {
                case string text:
                    json.WriteString(key, text);
                    break;
                case bool flag:
                    json.WriteBoolean(key, flag);
                    break;
                case long number:
                    json.WriteNumber(key, number);
                    break;
                case double real:
                    json.WriteNumber(key, real);
                    break;
                case string[] items:
                    json.WriteStartArray(key);
                    foreach (var item in items)
                        json.WriteStringValue(item);
                    json.WriteEndArray();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(value), value.GetType().Name, "Unsupported trace attribute type.");
            }
        }
        json.WriteEndObject();
    }

    private static string UnixNanos(DateTime time) =>
        ((ReviewTraceMapper.Utc(time) - DateTime.UnixEpoch).Ticks * 100).ToString(CultureInfo.InvariantCulture);
}
