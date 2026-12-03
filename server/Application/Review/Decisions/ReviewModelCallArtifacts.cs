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
    private readonly Lazy<int> _lastStoredAttempt = new(() =>
        store.Attempts(location, ReviewExecutionArtifactReadService.Input)
            .Concat(store.Attempts(location, ReviewExecutionArtifactReadService.Output)).DefaultIfEmpty().Max());
    private int _attempt;

    public static ReviewModelCallArtifacts? Enter(IReviewArtifactStore? store, ReviewArtifactLocation location)
    {
        if (store is not { Enabled: true })
            return null;
        return Scope.Value = new(store, location);
    }

    public void Dispose() => Scope.Value = _previous;

    public static async Task<T> RunAsync<T>(string kind, string provider, string transport, string? model,
        Func<Task<T>> run, Func<T, string?>? validationError = null)
    {
        if (Scope.Value is not { } scope)
            return await run();

        var previous = ReviewModelCallCapture.Current;
        var capture = new ReviewModelCallCapture();
        ReviewModelCallCapture.Slot.Value = capture;
        var started = Stopwatch.GetTimestamp();
        T? result = default;
        string? error = null;
        try
        {
            result = await run();
            error = validationError?.Invoke(result);
            return result;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            throw;
        }
        finally
        {
            ReviewModelCallCapture.Slot.Value = previous;
            if (capture.Input is { } input)
            {
                var attempt = scope._lastStoredAttempt.Value + Interlocked.Increment(ref scope._attempt);
                var metadata = JsonSerializer.Serialize(new
                {
                    kind, provider, transport, model, durationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    capture.HttpStatus, exitCode = capture.CliOutput?.ExitCode, capture.CliVersion,
                });
                var output = Redact(metadata, capture.Credential);
                if (capture.HttpBody is { } body)
                    output += "\n\nHTTP body\n" + Redact(body, capture.Credential);
                if (capture.CliOutput is { } cli)
                    output += "\n\nstdout\n" + Redact(cli.Stdout, capture.Credential)
                        + "\n\nstderr\n" + Redact(cli.Stderr, capture.Credential);
                if (result is not null)
                    output += "\n\nParsed result\n" + Redact(JsonSerializer.Serialize(result), capture.Credential);
                if (error is not null)
                    output += "\n\nError\n" + Redact(error, capture.Credential);
                // Preserve calls even when the provider or workflow cancellation token has fired.
                await scope.WriteAsync(attempt, ReviewExecutionArtifactReadService.Input, Redact(input, capture.Credential));
                await scope.WriteAsync(attempt, ReviewExecutionArtifactReadService.Output, output);
            }
        }
    }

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
