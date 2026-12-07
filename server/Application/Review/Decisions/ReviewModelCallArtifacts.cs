using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review.Decisions;

/// <summary>
/// GitHub #169: where one model call's retained artifacts went: the execution's artifact attempt number and the parts written
/// for it (<c>input</c> and <c>output</c>, and any transcript). Empty when nothing was retained (no artifact store, or the
/// provider captured no input).
/// </summary>
internal sealed class ReviewModelCallLink
{
    /// <summary>GitHub #171: the chain and entry making the call, for its record (set by the caller).</summary>
    public string? Chain { get; init; }

    /// <inheritdoc cref="Chain"/>
    public int? Entry { get; init; }

    public int? Attempt { get; set; }
    public List<string> Parts { get; } = [];

    /// <summary>GitHub #171: the id Antiphon gave the call (sent to the proxy; names its record parts).</summary>
    public Guid? CallId { get; set; }

    /// <summary>GitHub #171: the provider's or proxy's own id for the call, when it named one.</summary>
    public string? ProviderCallId { get; set; }
}

/// <summary>Numbers actual transport calls within the current workflow execution.</summary>
internal sealed class ReviewModelCallArtifacts(IReviewArtifactStore store, ReviewArtifactLocation location, bool exclude, Func<Guid?, object, Task>? record) : IDisposable
{
    private static readonly AsyncLocal<ReviewModelCallArtifacts?> Scope = new();
    private readonly ReviewModelCallArtifacts? _previous = Scope.Value;
    private readonly Lazy<Task<int?>> _lastStoredAttempt = new(async () =>
    {
        try
        {
            return (await store.ListAsync(location, CancellationToken.None)).Select(part => part.Attempt).DefaultIfEmpty().Max();
        }
        catch (Exception)
        {
            // A failed lookup leaves the existing attempt numbers unknown.
            return null;
        }
    });
    private readonly ReviewArtifactLocation Location = location;
    private readonly IReviewArtifactStore Store = store;
    private readonly bool Exclude = exclude;
    private readonly Func<Guid?, object, Task>? Record = record;
    private int _attempt;
    private int _calls;

    public static ReviewModelCallArtifacts? Enter(IReviewArtifactStore? store, ReviewArtifactLocation location, bool exclude = false,
        Func<Guid?, object, Task>? record = null)
    {
        if (store is not { Enabled: true })
            return null;
        return Scope.Value = new(store, location, exclude, record);
    }

    public void Dispose() => Scope.Value = _previous;

    public static async Task<T> RunAsync<T>(string kind, string provider, string transport, string? model,
        Func<Task<T>> run, CancellationToken callerToken, Func<T, string?>? validationError = null, CompletionRequest? completion = null,
        ReviewModelCallLink? link = null)
    {
        // GitHub #171: every call gets an id of its own, sent to the proxy and kept on the call's record and trace span.
        var callId = Guid.NewGuid();
        if (link is not null)
            link.CallId = callId;
        var previous = ReviewModelCallCapture.Current;
        if (Scope.Value is not { } scope)
        {
            var bare = new ReviewModelCallCapture { CallId = callId };
            ReviewModelCallCapture.Slot.Value = bare;
            try
            {
                return await run();
            }
            finally
            {
                ReviewModelCallCapture.Slot.Value = previous;
                if (link is not null)
                    link.ProviderCallId = bare.ProviderCallId;
            }
        }

        var sequence = Interlocked.Increment(ref scope._calls) - 1;
        var attempt = new Lazy<Task<int?>>(async () => await scope._lastStoredAttempt.Value is { } last
            ? last + Interlocked.Increment(ref scope._attempt) : null);
        using var snapshotStop = new CancellationTokenSource();
        ReviewCliTranscript? transcript = null;
        ReviewCliTranscript? native = null;
        Task? snapshots = null;
        string? cliInit = null;
        var capture = new ReviewModelCallCapture
        {
            CaptureCliEventLineAsync = scope.Exclude ? null : CaptureEventAsync,
            CaptureNativeCliEventLineAsync = scope.Exclude ? null : CaptureNativeEventAsync,
            ArtifactLocation = scope.Location,
            ArtifactAttemptAsync = () => attempt.Value,
            CallId = callId,
        };
        ReviewModelCallCapture.Slot.Value = capture;
        var started = Stopwatch.GetTimestamp();
        var startedAt = DateTime.UtcNow;
        T? result = default;
        string? error = null;
        Exception? failure = null;
        var status = "completed";
        try
        {
            result = await run();
            error = validationError?.Invoke(result);
            return result;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            failure = ex;
            status = ex switch
            {
                OperationCanceledException when callerToken.IsCancellationRequested => "cancelled",
                OperationCanceledException
                    or DecisionProviderException { Kind: DecisionFailureKind.Timeout }
                    or CompletionProviderException { Kind: DecisionFailureKind.Timeout } => "timed_out",
                _ => "failed",
            };
            throw;
        }
        finally
        {
            ReviewModelCallCapture.Slot.Value = previous;
            if (link is not null)
                link.ProviderCallId = capture.ProviderCallId;
            if (transcript is not null)
            {
                await snapshotStop.CancelAsync();
                await snapshots!;
                await transcript.FinishAsync(status, CancellationToken.None);
            }
            if (native is not null)
                await native.FinishAsync(status, CancellationToken.None);
            if (capture.Input is { } input && await attempt.Value is { } number)
            {
                var metadata = JsonSerializer.Serialize(new
                {
                    kind, provider, transport, model, durationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    capture.HttpStatus, exitCode = capture.CliOutput?.ExitCode, capture.CliVersion,
                    // GitHub #150: the caller's correlation id travels here, never in the prompt.
                    correlationId = completion?.CorrelationId,
                });
                var output = ReviewPromptArtifacts.Redact(metadata, capture.Credential);
                if (!scope.Exclude && capture.HttpBody is { } body)
                    output += "\n\nHTTP body\n" + ReviewPromptArtifacts.Redact(body, capture.Credential);
                if (!scope.Exclude && capture.CliOutput is { } cli)
                    output += "\n\nstdout\n" + (transcript is null ? ReviewPromptArtifacts.Redact(cli.Stdout, capture.Credential) : "See transcript artifact.")
                        + "\n\nstderr\n" + ReviewPromptArtifacts.Redact(cli.Stderr, capture.Credential);
                if (!scope.Exclude && result is not null)
                    output += "\n\nParsed result\n" + ReviewPromptArtifacts.Redact(JsonSerializer.Serialize(result), capture.Credential);
                if (!scope.Exclude && error is not null)
                    output += "\n\nError\n" + ReviewPromptArtifacts.Redact(error, capture.Credential);
                // Preserve calls even when the provider or workflow cancellation token has fired.
                await ReviewPromptArtifacts.WriteAsync(scope.Store, scope.Location, number, input,
                    SourceSpans(input, completion, kind), scope.Exclude, capture.Credential, CancellationToken.None);
                var outputPart = scope.Exclude ? ReviewArtifactParts.OutputMetadata : ReviewExecutionArtifactReadService.Output;
                await scope.WriteAsync(number, outputPart, output);
                await RecordRetainedAsync(scope.Store, scope.Location, number, scope.Exclude, kind, provider, transport, model, status);
                if (link is not null)
                {
                    link.Attempt = number;
                    link.Parts.AddRange([ReviewExecutionArtifactReadService.Input, ReviewExecutionArtifactReadService.Output]);
                }

                // GitHub #171: the call's own record, with its exact request and its raw response (or error) beside it.
                capture.CliInitEvent ??= cliInit;
                var call = new ReviewModelCallRecordInput(callId, sequence, kind, provider, transport, model, link?.Chain, link?.Entry,
                    startedAt, Stopwatch.GetElapsedTime(started), status, result, error, failure, completion?.CorrelationId);
                var callParts = await ReviewModelCallRecords.WriteAsync(scope.Store, scope.Location, number, scope.Exclude, capture, call);
                link?.Parts.AddRange(callParts);
            }
            // GitHub #169: the call record names the attempt that kept its input, output and transcripts, for its trace span.
            if (link is not null && attempt.IsValueCreated && await attempt.Value is { } kept)
            {
                link.Attempt = kept;
                if (transcript is not null)
                    link.Parts.Add(ReviewArtifactParts.Transcript);
                if (native is not null)
                    link.Parts.Add(ReviewArtifactParts.NativeTranscript);
            }
        }

        async Task CaptureNativeEventAsync(Guid id, string line)
        {
            if (native is null && await attempt.Value is { } number)
                native = new ReviewCliTranscript(scope.Store, scope.Location, number, TimeProvider.System,
                    ReviewArtifactParts.NativeTranscript, nativeConversationId: id.ToString("D"), publishFirst: false);
            if (native is not null)
                await native.CaptureAsync(line);
        }

        async Task CaptureEventAsync(string line)
        {
            // GitHub #171: the CLI's system/init event (its tools, model and settings) is part of the request it sent.
            if (cliInit is null && ReviewModelCallRecords.IsCliInit(line))
                cliInit = line;
            if (transcript is null && await attempt.Value is { } number)
            {
                transcript = scope.CreateTranscript(number);
                snapshots = transcript.PublishPartialAsync(snapshotStop.Token);
            }
            if (transcript is not null)
                await transcript.CaptureAsync(line);
        }
    }

    internal static async Task RecordRetainedAsync(IReviewArtifactStore store, ReviewArtifactLocation location,
        int attempt, bool exclude, string kind, string provider, string transport, string? model, string status, Guid? callId = null)
    {
        if (Scope.Value?.Record is not { } emit)
            return;

        var artifacts = new List<object>();
        var outputPart = exclude ? ReviewArtifactParts.OutputMetadata : ReviewExecutionArtifactReadService.Output;
        foreach (var part in new[] { ReviewExecutionArtifactReadService.Input, outputPart })
        {
            // A provider can log and return on a failed write. Hash what was actually retained.
            if (await store.ReadAsync(location, attempt, part, CancellationToken.None) is { } retained)
            {
                var id = $"{location.RunId}/{location.ExecutionId}/{attempt}/{part}";
                var routePart = part == ReviewArtifactParts.OutputMetadata ? ReviewExecutionArtifactReadService.Output : part;
                var url = $"/api/review-runs/{location.RunId}/nodes/{location.ExecutionId}/artifacts/{routePart}?attempt={attempt}";
                artifacts.Add(new { id, part, url, sha256 = ReviewPromptArtifacts.Digest(retained) });
            }
        }
        await emit(callId, new
        {
            location.ExecutionId, location.NodeId, location.Iteration, attempt, kind, provider, transport, model, status,
            excludedPullRequestText = exclude, artifacts,
        });
    }

    private ReviewCliTranscript CreateTranscript(int attempt) => new(store, location, attempt, TimeProvider.System);

    private Task WriteAsync(int attempt, string part, string text) =>
        store.WriteAsync(location, attempt, part, text, CancellationToken.None);

    internal static IReadOnlyList<ReviewPromptSpan> SourceSpans(string input, CompletionRequest? completion, string kind)
    {
        var unknown = new ReviewPromptSpan(kind == "decision" ? "decision-context" : "unknown-context", 0, input.Length);
        if (completion is null) return [unknown];

        var bodies = new List<ReviewPromptSpan>();
        var rendered = CompletionText.RenderInputs(completion, bodies);
        var spans = new List<ReviewPromptSpan>();
        if (!Locate(rendered, bodies))
            return [unknown];
        var instructions = completion.Instructions;
        var label = completion.HasArtifactSources ? "instructions" : "unknown-context";
        if (!Locate(instructions, [new(label, 0, instructions.Length)])
            && !Locate(instructions.Trim(), [new(label, 0, instructions.Trim().Length)]))
            return [unknown];

        var result = new List<ReviewPromptSpan>();
        foreach (var span in spans.OrderBy(s => s.Start).ThenByDescending(s => s.Length))
        {
            if (result.Count == 0 || result[^1].Start + result[^1].Length <= span.Start)
            {
                result.Add(span);
                continue;
            }
            var previous = result[^1];
            result[^1] = new(ReviewPromptArtifacts.Private(span.Source) ? span.Source : previous.Source,
                previous.Start, Math.Max(previous.Length, span.Start + span.Length - previous.Start));
        }
        return result;

        bool Locate(string text, IReadOnlyList<ReviewPromptSpan> sources)
        {
            if (text.Length == 0) return true;
            var found = false;
            for (var format = 0; format < 4; format++)
            {
                var candidate = Encode(text, format);
                var index = input.IndexOf(candidate, StringComparison.Ordinal);
                while (index >= 0)
                {
                    found = true;
                    foreach (var source in sources)
                    {
                        if (source.Length == 0) continue;
                        var start = Encode(text[..source.Start], format).Length;
                        var end = Encode(text[..(source.Start + source.Length)], format).Length;
                        spans.Add(new(source.Source, index + start, end - start));
                    }
                    index = input.IndexOf(candidate, index + candidate.Length, StringComparison.Ordinal);
                }
            }
            return found;
        }

        static string Encode(string text, int format)
        {
            if ((format & 1) != 0) text = text.ReplaceLineEndings("\n");
            return format >= 2 ? JsonSerializer.Serialize(text)[1..^1] : text;
        }
    }
}
