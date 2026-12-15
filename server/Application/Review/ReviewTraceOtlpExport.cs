using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #125: which spans of a mapped run trace (<see cref="ReviewTraceMapper"/>) one export carries. A node completion
/// carries its execution's span and the spans under it that are not another execution's (its chain calls, the omitted-calls
/// span, and with sessions its reviewer's <c>chat</c> and <c>execute_tool</c> spans); a fan-out's items complete, and are
/// exported, on their own. A finished run carries its root and iteration spans and every execution that never completed.
/// </summary>
public static class ReviewTraceOtlpPayload
{
    private const string ExecutionIdKey = "antiphon.node.execution_id";

    /// <summary>Attributes that hold free text; removed unless <c>Review:Trace:Otlp:IncludeContent</c>.</summary>
    public static readonly IReadOnlySet<string> ContentAttributes = new HashSet<string>(
        TranscriptTrace.TranscriptTraceKeys.Content.Append("antiphon.summary"), StringComparer.Ordinal);

    /// <summary>The spans of execution <paramref name="executionId"/>, in trace order; empty when the trace has no such execution.</summary>
    public static IReadOnlyList<ReviewTraceSpan> ForNode(ReviewTrace trace, Guid executionId)
    {
        var nodeSpan = ReviewTraceIds.Node(trace.RunId, executionId);
        if (!trace.Spans.Any(span => span.SpanId == nodeSpan))
            return [];
        return Subtrees(trace, [nodeSpan]);
    }

    /// <summary>
    /// The spans a run's finish adds: the root, the iterations, and each execution with no completion time (and what is under
    /// it). With <paramref name="wholeTrace"/>, every span of the trace (a reconcile that re-sends completed nodes too).
    /// </summary>
    public static IReadOnlyList<ReviewTraceSpan> ForRunFinish(ReviewTrace trace, ReviewRun run, bool wholeTrace = false)
    {
        if (wholeTrace)
            return trace.Spans;
        var roots = new HashSet<string>(StringComparer.Ordinal) { ReviewTraceIds.Run(run.Id) };
        foreach (var iteration in run.Iterations)
            roots.Add(ReviewTraceIds.Iteration(run.Id, iteration.Iteration));
        var open = run.Nodes.Where(node => node.CompletedAt is null).Select(node => ReviewTraceIds.Node(run.Id, node.Id)).ToList();
        var under = Subtrees(trace, open).Select(span => span.SpanId).ToHashSet(StringComparer.Ordinal);
        return trace.Spans.Where(span => roots.Contains(span.SpanId) || under.Contains(span.SpanId)).ToList();
    }

    /// <summary>The span without free text: no <see cref="ContentAttributes"/>, no warning message, and no status message on an execution span.</summary>
    public static ReviewTraceSpan WithoutContent(ReviewTraceSpan span) => span with
    {
        Attributes = span.Attributes.Where(attribute => !ContentAttributes.Contains(attribute.Key)).ToList(),
        StatusMessage = IsExecutionSpan(span) ? null : span.StatusMessage,
        Events = span.Events.Select(item => item.Name == "antiphon.warning"
            ? item with { Attributes = item.Attributes.Where(attribute => attribute.Key != "message").ToList() }
            : item).ToList(),
    };

    /// <summary>The spans in requests of at most <paramref name="maxSpans"/> spans each, as traces of the same run.</summary>
    public static IEnumerable<ReviewTrace> Batches(ReviewTrace trace, IReadOnlyList<ReviewTraceSpan> spans, int maxSpans) =>
        spans.Chunk(Math.Max(1, maxSpans)).Select(chunk => trace with { Spans = chunk });

    private static bool IsExecutionSpan(ReviewTraceSpan span) => span.Attributes.Any(attribute => attribute.Key == ExecutionIdKey);

    /// <summary>The named spans and their descendants, stopping at another execution's span.</summary>
    private static List<ReviewTraceSpan> Subtrees(ReviewTrace trace, IReadOnlyCollection<string> roots)
    {
        var children = trace.Spans.Where(span => span.ParentSpanId is not null).ToLookup(span => span.ParentSpanId!, StringComparer.Ordinal);
        var included = new HashSet<string>(roots, StringComparer.Ordinal);
        var queue = new Queue<string>(roots);
        while (queue.TryDequeue(out var id))
            foreach (var child in children[id])
                if (!IsExecutionSpan(child) && included.Add(child.SpanId))
                    queue.Enqueue(child.SpanId);
        return trace.Spans.Where(span => included.Contains(span.SpanId)).ToList();
    }
}

/// <summary>
/// GitHub #125: the binary protobuf encoding of OTLP <c>ExportTraceServiceRequest</c> (opentelemetry-proto
/// <c>collector/trace/v1</c>), written by hand so no protobuf package is needed. It carries exactly what
/// <see cref="ReviewTraceWriter.ToOtlpJson"/> carries.
/// </summary>
public static class ReviewTraceProtobufWriter
{
    public static byte[] ToOtlpProtobuf(ReviewTrace trace)
    {
        var request = new ProtoBuffer();
        request.Message(1, resourceSpans => // ExportTraceServiceRequest.resource_spans
        {
            resourceSpans.Message(1, resource => // ResourceSpans.resource
            {
                KeyValue(resource, 1, "service.name", ReviewTraceWriter.ServiceName);
                KeyValue(resource, 1, "antiphon.trace.schema", ReviewTraceMapper.Schema);
            });
            resourceSpans.Message(2, scopeSpans => // ResourceSpans.scope_spans
            {
                scopeSpans.Message(1, scope => // ScopeSpans.scope
                {
                    scope.String(1, ReviewTraceWriter.ScopeName);
                    scope.String(2, "1");
                });
                var traceId = Convert.FromHexString(trace.TraceId);
                foreach (var span in trace.Spans)
                    scopeSpans.Message(2, message => WriteSpan(message, traceId, span)); // ScopeSpans.spans
            });
        });
        return request.ToArray();
    }

    private static void WriteSpan(ProtoBuffer span, byte[] traceId, ReviewTraceSpan item)
    {
        span.Bytes(1, traceId);
        span.Bytes(2, Convert.FromHexString(item.SpanId));
        if (item.ParentSpanId is { } parent)
            span.Bytes(4, Convert.FromHexString(parent));
        span.String(5, item.Name);
        span.Varint(6, (ulong)item.Kind);
        span.Fixed64(7, UnixNanos(item.Start));
        span.Fixed64(8, UnixNanos(item.End));
        foreach (var (key, value) in item.Attributes)
            KeyValue(span, 9, key, value);
        foreach (var spanEvent in item.Events)
            span.Message(11, message =>
            {
                message.Fixed64(1, UnixNanos(spanEvent.Time));
                message.String(2, spanEvent.Name);
                foreach (var (key, value) in spanEvent.Attributes)
                    KeyValue(message, 3, key, value);
            });
        span.Message(15, status =>
        {
            if (item.StatusMessage is { } text)
                status.String(2, text);
            if (item.StatusCode != 0)
                status.Varint(3, (ulong)item.StatusCode);
        });
    }

    private static void KeyValue(ProtoBuffer owner, int field, string key, object value) =>
        owner.Message(field, pair =>
        {
            pair.String(1, key);
            pair.Message(2, any => AnyValue(any, value));
        });

    private static void AnyValue(ProtoBuffer any, object value)
    {
        switch (value)
        {
            case string text:
                any.String(1, text);
                break;
            case bool flag:
                any.Varint(2, flag ? 1UL : 0UL);
                break;
            case long number:
                any.Varint(3, unchecked((ulong)number));
                break;
            case double real:
                any.Fixed64(4, unchecked((ulong)BitConverter.DoubleToInt64Bits(real)));
                break;
            case string[] items:
                any.Message(5, array =>
                {
                    foreach (var item in items)
                        array.Message(1, element => element.String(1, item));
                });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(value), value.GetType().Name, "Unsupported trace attribute type.");
        }
    }

    private static ulong UnixNanos(DateTime time) => unchecked((ulong)((ReviewTraceMapper.Utc(time) - DateTime.UnixEpoch).Ticks * 100));

    /// <summary>A protobuf message being written: tags, varints, fixed64s and length-delimited fields.</summary>
    private sealed class ProtoBuffer
    {
        private readonly MemoryStream _stream = new();

        public byte[] ToArray() => _stream.ToArray();

        public void Varint(int field, ulong value)
        {
            Tag(field, 0);
            WriteVarint(value);
        }

        public void Fixed64(int field, ulong value)
        {
            Tag(field, 1);
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
            _stream.Write(bytes);
        }

        public void String(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

        public void Bytes(int field, ReadOnlySpan<byte> value)
        {
            Tag(field, 2);
            WriteVarint((ulong)value.Length);
            _stream.Write(value);
        }

        public void Message(int field, Action<ProtoBuffer> write)
        {
            var child = new ProtoBuffer();
            write(child);
            Bytes(field, child._stream.GetBuffer().AsSpan(0, (int)child._stream.Length));
        }

        private void Tag(int field, int wireType) => WriteVarint((ulong)((field << 3) | wireType));

        private void WriteVarint(ulong value)
        {
            while (value >= 0x80)
            {
                _stream.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }
            _stream.WriteByte((byte)value);
        }
    }
}

/// <summary>GitHub #125: how one export request ended.</summary>
public enum ReviewTraceOtlpSendOutcome
{
    /// <summary>The receiver accepted it (2xx).</summary>
    Sent,

    /// <summary>A status that is not retried (a 4xx other than 408 and 429, 500, 501), or an unexpected error: dropped.</summary>
    Rejected,

    /// <summary>Every attempt failed with a retryable outcome: dropped.</summary>
    Exhausted,
}

/// <summary>GitHub #125: one export scan: what it found and what it sent or dropped.</summary>
public sealed record ReviewTraceOtlpPassResult(int Nodes, int Runs, int Requests, int SpansSent, int SpansDropped)
{
    public static ReviewTraceOtlpPassResult Empty { get; } = new(0, 0, 0, 0, 0);
}

/// <summary>
/// GitHub #125: the OTLP exporter for review runs (<c>Review:Trace:Otlp</c>, off by default). Every <c>PollSeconds</c> it reads
/// node executions that completed, and runs that finished, since its last scan (<see cref="IReviewTraceExportFeed"/>), maps
/// each run once with <see cref="ReviewTraceMapper"/> (the GitHub #112 export, the same deterministic ids), and POSTs the
/// completed nodes' spans (<see cref="ReviewTraceOtlpPayload"/>) as OTLP/HTTP JSON (<see cref="ReviewTraceWriter.ToOtlpJson"/>)
/// or protobuf (<see cref="ReviewTraceProtobufWriter"/>).
/// <para>
/// Durability: the review tables are the queue. A completion is exported only after it has committed, because the scan reads
/// committed rows. The scan position is in memory; on startup it begins <c>StartupLookbackMinutes</c> back, so a crash or restart
/// re-sends (with the same span ids) rather than loses whatever completed in that window. Each scan re-reads a short
/// <see cref="Overlap"/> before its position, so a completion committed a little after its <c>CompletedAt</c> is still found,
/// and skips what it already sent. Completions older than the lookback when the server comes back are not exported.
/// </para>
/// <para>
/// Isolation: the exporter is a separate hosted service that only reads review state. It never writes a run, never runs inside
/// the executor's transaction, and a failure (network, receiver, mapping) is logged by type, counted and dropped after the
/// retries; it cannot change, slow or fail a run. Logs never carry the endpoint, headers or span content.
/// </para>
/// </summary>
public sealed class ReviewTraceOtlpExporter(
    IServiceScopeFactory scopes,
    IHttpClientFactory httpClients,
    IOptions<ReviewTraceOtlpSettings> settings,
    IOptions<ReviewDecisionSettings> decisions,
    IOptions<ReviewCompletionSettings> completions,
    TimeProvider time,
    ILogger<ReviewTraceOtlpExporter> logger) : BackgroundService
{
    public const string MeterName = "Antiphon.Review.Trace";
    public const string ClientName = "Review.Trace.Otlp";

    /// <summary>How far before its position each scan looks again, for completions that committed late.</summary>
    public static readonly TimeSpan Overlap = TimeSpan.FromMinutes(2);

    private static readonly HashSet<HttpStatusCode> Retryable =
    [
        HttpStatusCode.RequestTimeout, HttpStatusCode.TooManyRequests, HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout,
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Meter _meter = new(MeterName);
    private readonly Dictionary<(Guid Id, long Ticks), DateTime> _sentNodes = new();
    private readonly Dictionary<(Guid Id, long Ticks), DateTime> _sentRuns = new();
    private Counter<long>? _exported;
    private Counter<long>? _failures;
    private Counter<long>? _dropped;
    private Histogram<double>? _lag;
    private DateTime? _position;

    /// <summary>The wait between attempts; tests replace it to record the backoff without waiting.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (delay, ct) => Task.Delay(delay, ct);

    private void EnsureInstruments()
    {
        if (_exported is not null)
            return;
        _exported = _meter.CreateCounter<long>("review.trace.otlp.spans.exported", description: "Review trace spans the OTLP receiver accepted.");
        _failures = _meter.CreateCounter<long>("review.trace.otlp.export.failures",
            description: "Failed OTLP export attempts and scans, by reason (http_<status>, timeout, transport, error, pass, map).");
        _dropped = _meter.CreateCounter<long>("review.trace.otlp.spans.dropped",
            description: "Review trace spans given up on after their retries, by reason (rejected, exhausted).");
        _lag = _meter.CreateHistogram<double>("review.trace.otlp.export.lag", unit: "s",
            description: "From a node completion (or run finish) to the receiver accepting its spans.");
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        EnsureInstruments();
        return base.StartAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _meter.Dispose();
        _gate.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// CARD-2493: Review:Trace:Otlp is live. Enabled and PollSeconds are read every tick (a wait, not a fixed timer), and each scan reads
    /// the rest, so turning the exporter on or off, or changing its cadence or limits, needs no restart. StartupLookbackMinutes is read
    /// once, by the first scan.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        bool? enabled = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var options = settings.Value;
            if (options.Enabled != enabled)
            {
                if (options.Enabled)
                    logger.LogInformation("The review OTLP trace exporter is on ({Protocol}, content {IncludeContent}, sessions {IncludeSessions}).",
                        options.NormalizedProtocol, options.IncludeContent, options.IncludeSessions);
                else
                    logger.LogInformation("The review OTLP trace exporter is off ({Section}:Enabled).", ReviewTraceOtlpSettings.SectionName);
            }
            enabled = options.Enabled;
            if (options.Enabled)
            {
                try
                {
                    await PassAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // A failed scan (the database, say) keeps its position, so the next scan retries the same completions.
                    _failures?.Add(1, new KeyValuePair<string, object?>("reason", "pass"));
                    logger.LogWarning("A review trace export scan failed ({ErrorType}); the next scan retries.", ex.GetType().Name);
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, settings.Value.PollSeconds)), time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>One scan. Off, it reads nothing and sends nothing.</summary>
    public async Task<ReviewTraceOtlpPassResult> PassAsync(CancellationToken ct)
    {
        var options = settings.Value;
        if (!options.Enabled || options.TracesUri() is not { } uri)
            return ReviewTraceOtlpPassResult.Empty;
        EnsureInstruments();

        await _gate.WaitAsync(ct);
        try
        {
            return await ScanAsync(options, uri, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ReviewTraceOtlpPassResult> ScanAsync(ReviewTraceOtlpSettings options, Uri uri, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var position = _position ??= now.AddMinutes(-Math.Max(0, options.StartupLookbackMinutes));
        var after = position - Overlap;
        var limit = Math.Max(1, options.MaxNodesPerPass);

        await using var scope = scopes.CreateAsyncScope();
        var feed = scope.ServiceProvider.GetRequiredService<IReviewTraceExportFeed>();
        var store = scope.ServiceProvider.GetRequiredService<IReviewStore>();

        // Ask for the limit plus what was already sent inside the window, so already-sent rows never fill a scan.
        var nodeTake = limit + _sentNodes.Count;
        var nodeRows = await feed.CompletedNodesAsync(after, nodeTake, ct);
        var runTake = limit + _sentRuns.Count;
        var runRows = await feed.FinishedRunsAsync(after, runTake, ct);
        var nodes = nodeRows.Where(node => !_sentNodes.ContainsKey((node.ExecutionId, node.CompletedAt.Ticks))).ToList();
        var runs = runRows.Where(run => !_sentRuns.ContainsKey((run.RunId, run.UpdatedAt.Ticks))).ToList();
        var nodesCut = nodeRows.Count >= nodeTake || nodes.Count > limit;
        var runsCut = runRows.Count >= runTake || runs.Count > limit;
        nodes = nodes.Take(limit).ToList();
        runs = runs.Take(limit).ToList();
        // A scan cut short by a limit moves only to the oldest place it stopped, so nothing past that is skipped.
        DateTime? frontier = null;
        if (nodesCut && nodes.Count > 0)
            frontier = nodes[^1].CompletedAt;
        if (runsCut && runs.Count > 0 && (frontier is null || runs[^1].UpdatedAt < frontier))
            frontier = runs[^1].UpdatedAt;
        if (nodes.Count == 0 && runs.Count == 0)
        {
            Advance(now, frontier);
            return ReviewTraceOtlpPassResult.Empty;
        }

        var providers = ReviewTraceProviderCatalog.From(decisions.Value, completions.Value);
        var finished = runs.ToDictionary(run => run.RunId);
        var order = nodes.Select(node => (node.RunId, Time: node.CompletedAt)).Concat(runs.Select(run => (run.RunId, Time: run.UpdatedAt)))
            .GroupBy(item => item.RunId).OrderBy(group => group.Min(item => item.Time)).Select(group => group.Key).ToList();
        var nodesByRun = nodes.ToLookup(node => node.RunId);
        int requests = 0, sent = 0, dropped = 0;

        foreach (var runId in order)
        {
            ct.ThrowIfCancellationRequested();
            var completed = nodesByRun[runId].ToList();
            var finish = finished.TryGetValue(runId, out var found) ? found : null;

            // A failed read is not caught here: the scan keeps its position and the next one retries.
            var run = await store.FindRunAsync(ReviewRunScope.Instance, runId, ReviewRunGraph.Detail, tracked: false, ct);
            if (run is null)
            {
                MarkSent(completed, finish); // deleted since: nothing left to export
                continue;
            }
            var sessions = options.IncludeSessions
                ? await store.ReviewerSessionsAsync(ReviewRunScope.Instance, runId, ReviewTraceExportService.MaxSessionTasks,
                    ReviewTraceExportService.MaxSessionRows, ct)
                : null;

            List<ReviewTraceSpan> spans;
            ReviewTrace trace;
            try
            {
                trace = ReviewTraceMapper.Map(run, now, providers, sessions);
                spans = Select(trace, run, completed, finish is not null, options);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _failures?.Add(1, new KeyValuePair<string, object?>("reason", "map"));
                logger.LogWarning("Review run {RunId}: its trace could not be mapped for export ({ErrorType}); dropped.", runId, ex.GetType().Name);
                MarkSent(completed, finish);
                continue;
            }

            var accepted = true;
            foreach (var batch in ReviewTraceOtlpPayload.Batches(trace, spans, options.MaxSpansPerRequest))
            {
                requests++;
                var outcome = await SendAsync(uri, batch, options, ct);
                if (outcome == ReviewTraceOtlpSendOutcome.Sent)
                {
                    sent += batch.Spans.Count;
                    _exported?.Add(batch.Spans.Count);
                }
                else
                {
                    accepted = false;
                    dropped += batch.Spans.Count;
                    _dropped?.Add(batch.Spans.Count, new KeyValuePair<string, object?>("reason", outcome == ReviewTraceOtlpSendOutcome.Rejected ? "rejected" : "exhausted"));
                }
            }

            if (accepted && spans.Count > 0)
            {
                var at = time.GetUtcNow().UtcDateTime;
                foreach (var node in completed)
                    _lag?.Record(Math.Max(0, (at - node.CompletedAt).TotalSeconds), new KeyValuePair<string, object?>("kind", "node"));
                if (finish is not null)
                    _lag?.Record(Math.Max(0, (at - finish.UpdatedAt).TotalSeconds), new KeyValuePair<string, object?>("kind", "run"));
            }
            // Sent or dropped after its retries, a completion is done: a receiver that refuses never holds up later runs.
            MarkSent(completed, finish);
        }

        Advance(now, frontier);
        return new ReviewTraceOtlpPassResult(nodes.Count, runs.Count, requests, sent, dropped);
    }

    private static List<ReviewTraceSpan> Select(ReviewTrace trace, ReviewRun run, IReadOnlyList<ReviewTraceNodeCompletion> completed,
        bool finished, ReviewTraceOtlpSettings options)
    {
        var spans = new List<ReviewTraceSpan>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in completed)
            spans.AddRange(ReviewTraceOtlpPayload.ForNode(trace, node.ExecutionId).Where(span => seen.Add(span.SpanId)));
        if (finished)
            spans.AddRange(ReviewTraceOtlpPayload.ForRunFinish(trace, run, options.ReconcileOnFinish).Where(span => seen.Add(span.SpanId)));
        return options.IncludeContent ? spans : spans.Select(ReviewTraceOtlpPayload.WithoutContent).ToList();
    }

    private void MarkSent(IEnumerable<ReviewTraceNodeCompletion> completed, ReviewTraceRunCompletion? finish)
    {
        foreach (var node in completed)
            _sentNodes[(node.ExecutionId, node.CompletedAt.Ticks)] = node.CompletedAt;
        if (finish is not null)
            _sentRuns[(finish.RunId, finish.UpdatedAt.Ticks)] = finish.UpdatedAt;
    }

    /// <summary>
    /// Moves the position (never back) to the scan's start, or, when the scan stopped at a limit, to <paramref name="frontier"/>
    /// (the oldest place it stopped), and forgets sent completions that fall before the next scan's overlap.
    /// </summary>
    private void Advance(DateTime now, DateTime? frontier)
    {
        var next = frontier ?? now;
        if (_position is null || next > _position)
            _position = next;
        var forget = _position.Value - Overlap;
        foreach (var key in _sentNodes.Where(pair => pair.Value <= forget).Select(pair => pair.Key).ToList())
            _sentNodes.Remove(key);
        foreach (var key in _sentRuns.Where(pair => pair.Value <= forget).Select(pair => pair.Key).ToList())
            _sentRuns.Remove(key);
    }

    /// <summary>
    /// One POST with retries: 408, 429, 502, 503, 504, a transport error or an attempt timeout is retried after an exponential
    /// delay (a <c>Retry-After</c> that fits under <c>MaxBackoffSeconds</c> is used instead), up to <c>MaxAttempts</c>; any other
    /// status, or an unexpected error, is not.
    /// </summary>
    internal async Task<ReviewTraceOtlpSendOutcome> SendAsync(Uri uri, ReviewTrace batch, ReviewTraceOtlpSettings options, CancellationToken ct)
    {
        var protobuf = options.NormalizedProtocol == ReviewTraceOtlpSettings.HttpProtobuf;
        var body = protobuf ? ReviewTraceProtobufWriter.ToOtlpProtobuf(batch) : Encoding.UTF8.GetBytes(ReviewTraceWriter.ToOtlpJson(batch));
        ReviewTraceOtlpSettings.TryParseHeaders(options.ResolvedHeaders, out var headers);
        var client = httpClients.CreateClient(ClientName);
        var attempts = Math.Max(1, options.MaxAttempts);
        var maxDelay = TimeSpan.FromSeconds(Math.Max(1, options.MaxBackoffSeconds));

        for (var attempt = 1; ; attempt++)
        {
            string reason;
            TimeSpan? hint = null;
            using (var request = new HttpRequestMessage(HttpMethod.Post, uri))
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue(protobuf ? "application/x-protobuf" : "application/json");
                foreach (var (name, value) in headers)
                    request.Headers.TryAddWithoutValidation(name, value);

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
                try
                {
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                    if (response.IsSuccessStatusCode)
                        return ReviewTraceOtlpSendOutcome.Sent;
                    reason = $"http_{(int)response.StatusCode}";
                    if (!Retryable.Contains(response.StatusCode))
                        return Fail(reason, attempt, final: true, ReviewTraceOtlpSendOutcome.Rejected);
                    hint = RetryAfter(response, time.GetUtcNow());
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    reason = "timeout";
                }
                catch (HttpRequestException)
                {
                    reason = "transport";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return Fail("error", attempt, final: true, ReviewTraceOtlpSendOutcome.Rejected);
                }
            }

            if (attempt >= attempts)
                return Fail(reason, attempt, final: true, ReviewTraceOtlpSendOutcome.Exhausted);
            Fail(reason, attempt, final: false, ReviewTraceOtlpSendOutcome.Exhausted);
            await Delay(Backoff(attempt, options, maxDelay, hint), ct);
        }

        ReviewTraceOtlpSendOutcome Fail(string why, int attempt, bool final, ReviewTraceOtlpSendOutcome outcome)
        {
            _failures?.Add(1, new KeyValuePair<string, object?>("reason", why));
            if (final)
                logger.LogWarning("Review run {RunId}: OTLP trace export of {Spans} spans failed ({Reason}, attempt {Attempt}); dropped.",
                    batch.RunId, batch.Spans.Count, why, attempt);
            else
                logger.LogDebug("Review run {RunId}: OTLP trace export attempt {Attempt} failed ({Reason}); retrying.", batch.RunId, attempt, why);
            return outcome;
        }
    }

    /// <summary>The wait after failed attempt <paramref name="attempt"/>: the hint when it fits under the cap, else the doubling schedule, capped.</summary>
    internal static TimeSpan Backoff(int attempt, ReviewTraceOtlpSettings options, TimeSpan maxDelay, TimeSpan? hint)
    {
        if (hint is { } wait && wait >= TimeSpan.Zero && wait <= maxDelay)
            return wait;
        var initial = TimeSpan.FromMilliseconds(Math.Max(1, options.InitialBackoffMilliseconds));
        var doubled = initial.TotalMilliseconds * Math.Pow(2, Math.Min(attempt - 1, 20));
        return TimeSpan.FromMilliseconds(Math.Min(doubled, maxDelay.TotalMilliseconds));
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response, DateTimeOffset now) => response.Headers.RetryAfter switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } => date - now,
        _ => null,
    };
}
