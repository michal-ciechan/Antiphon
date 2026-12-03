using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Application.Review.Decisions;

/// <summary>Numbers actual transport calls within the current workflow execution.</summary>
internal sealed class ReviewModelCallArtifacts(IReviewArtifactStore store, ReviewArtifactLocation location) : IDisposable
{
    private static readonly AsyncLocal<ReviewModelCallArtifacts?> Scope = new();
    private static readonly DiagnosticsRedactor Redactor = new(includePaths: true);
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
    private int _attempt;

    public static ReviewModelCallArtifacts? Enter(IReviewArtifactStore? store, ReviewArtifactLocation location)
    {
        if (store is not { Enabled: true })
            return null;
        return Scope.Value = new(store, location);
    }

    public void Dispose() => Scope.Value = _previous;

    public static async Task<T> RunAsync<T>(string kind, string provider, string transport, string? model,
        Func<Task<T>> run, CancellationToken callerToken, Func<T, string?>? validationError = null)
    {
        if (Scope.Value is not { } scope)
            return await run();

        var previous = ReviewModelCallCapture.Current;
        var attempt = new Lazy<Task<int?>>(async () => await scope._lastStoredAttempt.Value is { } last
            ? last + Interlocked.Increment(ref scope._attempt) : null);
        using var snapshotStop = new CancellationTokenSource();
        ReviewCliTranscript? transcript = null;
        ReviewCliTranscript? native = null;
        Task? snapshots = null;
        var capture = new ReviewModelCallCapture
        {
            CaptureCliEventLineAsync = CaptureEventAsync,
            CaptureNativeCliEventLineAsync = CaptureNativeEventAsync,
            ArtifactLocation = scope.Location,
            ArtifactAttemptAsync = () => attempt.Value,
        };
        ReviewModelCallCapture.Slot.Value = capture;
        var started = Stopwatch.GetTimestamp();
        T? result = default;
        string? error = null;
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
                });
                var output = Redact(metadata, capture.Credential);
                if (capture.HttpBody is { } body)
                    output += "\n\nHTTP body\n" + Redact(body, capture.Credential);
                if (capture.CliOutput is { } cli)
                    output += "\n\nstdout\n" + (transcript is null ? Redact(cli.Stdout, capture.Credential) : "See transcript artifact.")
                        + "\n\nstderr\n" + Redact(cli.Stderr, capture.Credential);
                if (result is not null)
                    output += "\n\nParsed result\n" + Redact(JsonSerializer.Serialize(result), capture.Credential);
                if (error is not null)
                    output += "\n\nError\n" + Redact(error, capture.Credential);
                // Preserve calls even when the provider or workflow cancellation token has fired.
                await scope.WriteAsync(number, ReviewExecutionArtifactReadService.Input, Redact(input, capture.Credential));
                await scope.WriteAsync(number, ReviewExecutionArtifactReadService.Output, output);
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
            if (transcript is null && await attempt.Value is { } number)
            {
                transcript = scope.CreateTranscript(number);
                snapshots = transcript.PublishPartialAsync(snapshotStop.Token);
            }
            if (transcript is not null)
                await transcript.CaptureAsync(line);
        }
    }

    private ReviewCliTranscript CreateTranscript(int attempt) => new(store, location, attempt, TimeProvider.System);

    private Task WriteAsync(int attempt, string part, string text) =>
        store.WriteAsync(location, attempt, part, text, CancellationToken.None);

    private static string Redact(string text, string? credential)
    {
        if (!string.IsNullOrWhiteSpace(credential))
        {
            var escaped = JsonSerializer.Serialize(credential)[1..^1];
            text = text.Replace(escaped, "***", StringComparison.Ordinal).Replace(credential, "***", StringComparison.Ordinal);
        }
        return Redactor.Redact(text);
    }
}
