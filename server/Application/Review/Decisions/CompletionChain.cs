using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Decisions;

/// <summary>The first admitted answer and every call the chain made.</summary>
public sealed record CompletionChainResult(string Text, IReadOnlyList<DecisionCall> Calls, DecisionServedBy ServedBy)
{
    public decimal CostUsd => Calls.Sum(c => c.CostUsd);

    /// <summary>GitHub #151: the index of the chain entry whose answer was admitted (the last call).</summary>
    public int Entry => Calls[^1].Entry;
}

/// <summary>
/// The caller cancelled the chain mid-call. It is still an <see cref="OperationCanceledException"/>, and carries
/// every call made so far, so a paid answer before the cut keeps its spend.
/// </summary>
public sealed class CompletionChainCanceledException(IReadOnlyList<DecisionCall> calls, Exception inner, CancellationToken token)
    : OperationCanceledException("The completion chain was cancelled.", inner, token)
{
    public IReadOnlyList<DecisionCall> Calls { get; } = calls;
}

/// <summary>
/// Runs a named completion chain (design 7.4) like <see cref="DecisionChain"/>: each entry in order,
/// skipped when its provider is not configured, rate-limited, timed out, unavailable or wrong-shaped;
/// a rejected request fails the chain with no fallback. There is no per-question escalation: one
/// completion is one answer.
/// </summary>
public sealed class CompletionChain(
    IEnumerable<ICompletionModel> models,
    IOptions<ReviewCompletionSettings> settings,
    ILogger<CompletionChain> logger,
    Cache.ReviewModelCache? cache = null,
    TimeProvider? time = null)
{
    // GitHub #128: each call records when it began; the system clock when none is registered.
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    // GitHub #118: with a model-call cache registered, each model is served through it (a pass-through when it is off).
    private readonly IReadOnlyList<ICompletionModel> _models = cache is null ? models.ToList() : models.Select(m => cache.Wrap(m)).ToList();

    /// <summary>True when <paramref name="chain"/> has at least one entry.</summary>
    public bool IsConfigured(string chain) => settings.Value.Chains.TryGetValue(chain, out var entries) && entries.Count > 0;

    /// <summary>GitHub #151: how many entries <paramref name="chain"/> has; 0 when it is not configured.</summary>
    public int EntryCount(string chain) => settings.Value.Chains.TryGetValue(chain, out var entries) ? entries.Count : 0;

    public Task<CompletionChainResult> CompleteAsync(string chain, CompletionRequest request, CancellationToken ct) =>
        CompleteAsync(chain, request, null, 0, ct);

    /// <summary>
    /// Applies <paramref name="validateResponse"/> to each successful adapter response. Return false to
    /// record a schema failure with the call's usage and cost and try the next entry.
    /// </summary>
    public Task<CompletionChainResult> CompleteAsync(
        string chain, CompletionRequest request, Func<string, bool>? validateResponse, CancellationToken ct) =>
        CompleteAsync(chain, request,
            validateResponse is null ? null : text => validateResponse(text) ? null : "The completion failed the node's response validation.", 0, ct);

    /// <summary>
    /// GitHub #151: applies <paramref name="rejectResponse"/> to each successful adapter response. It returns null to admit
    /// the answer, or why the answer is unusable: the call is then a schema failure that keeps its usage, cost and that
    /// reason (<see cref="DecisionCall.Reason"/>), and the next entry is tried. The chain starts at <paramref name="firstEntry"/>,
    /// so a caller can ask the entries after one that answered only part of a request.
    /// </summary>
    public async Task<CompletionChainResult> CompleteAsync(
        string chain, CompletionRequest request, Func<string, string?>? rejectResponse, int firstEntry, CancellationToken ct)
    {
        var options = settings.Value;
        if (!options.Chains.TryGetValue(chain, out var entries) || entries.Count == 0)
            throw new DecisionChainException($"Completion chain '{chain}' is not configured.", [], DecisionFailureKind.NotConfigured);

        var calls = new List<DecisionCall>();
        string[] asked = [request.Expect];
        for (var index = Math.Max(0, firstEntry); index < entries.Count; index++)
        {
            var entry = entries[index];
            if (!options.Providers.TryGetValue(entry.Provider, out var provider)
                || _models.FirstOrDefault(m => m.Serves(provider.Dialect)) is not { } model)
            {
                calls.Add(new DecisionCall(chain, index, entry.Provider, entry.Transport, null, "not-configured", asked, 0, 0, 0m, "actual", TimeSpan.Zero)
                {
                    StartedAt = _time.GetUtcNow().UtcDateTime,
                });
                continue;
            }

            var timeout = TimeSpan.FromSeconds(Math.Max(1, provider.TimeoutSeconds));
            var started = Stopwatch.GetTimestamp();
            var startedAt = _time.GetUtcNow().UtcDateTime;
            CompletionResult result;
            string? rejected = null;
            var link = new ReviewModelCallLink();
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(timeout);
                try
                {
                    result = await ReviewModelCallArtifacts.RunAsync("completion", entry.Provider, entry.Transport, provider.Model,
                        async () =>
                        {
                            var response = await model.CompleteAsync(request,
                                new CompletionOptions(entry.Provider, provider.Model, timeout), budget.Token);
                            rejected = rejectResponse?.Invoke(response.Text);
                            return response;
                        }, ct, _ => rejected, request, link);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    var message = $"No answer within {timeout.TotalSeconds:0}s.";
                    throw new CompletionProviderException(DecisionFailureKind.Timeout, message)
                    {
                        PublicDiagnostic = message,
                    };
                }
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                // The caller's budget ended mid-call: keep the calls already made, paid ones included, for its spend.
                calls.Add(new DecisionCall(chain, index, entry.Provider, entry.Transport, null, "Cancelled", asked, 0, 0, 0m, "actual",
                    Stopwatch.GetElapsedTime(started))
                {
                    StartedAt = startedAt,
                    ArtifactAttempt = link.Attempt,
                    ArtifactParts = DecisionChain.Parts(link),
                });
                throw new CompletionChainCanceledException(calls, ex, ct);
            }
            catch (CompletionProviderException ex)
            {
                var reason = DecisionErrorReason.Of(ex.StatusCode, ex.ErrorReason);
                calls.Add(new DecisionCall(chain, index, entry.Provider, entry.Transport, null, ex.Kind.ToString(), asked, 0, 0, 0m, "actual",
                    Stopwatch.GetElapsedTime(started))
                {
                    PublicDiagnostic = ex.PublicDiagnostic,
                    StartedAt = startedAt,
                    HttpStatus = ex.StatusCode,
                    ErrorReason = reason,
                    ArtifactAttempt = link.Attempt,
                    ArtifactParts = DecisionChain.Parts(link),
                });
                if (DecisionTooLarge.FailsLoudly(ex.Kind))
                {
                    var status = DecisionChain.StatusText(ex.StatusCode, reason);
                    throw new DecisionChainException($"Provider '{entry.Provider}' rejected the completion{status}: {ex.Message}", calls, ex.Kind);
                }
                logger.LogWarning("Completion chain {Chain} entry {Entry} ({Provider}) skipped: {Kind} {Message}",
                    chain, index, entry.Provider, ex.Kind, ex.Message);
                continue;
            }

            var latency = Stopwatch.GetElapsedTime(started);
            var accepted = rejected is null;
            // GitHub #118: a wrong-shaped answer is never cached (and a cached one is dropped).
            if (!accepted)
            {
                Cache.ReviewModelCacheScope.Discard(result.Text);
                logger.LogWarning("Completion chain {Chain} entry {Entry} ({Provider}) answer rejected: {Reason}",
                    chain, index, entry.Provider, rejected);
            }
            var outcome = accepted ? "ok" : nameof(DecisionFailureKind.SchemaFailure);
            calls.Add(new DecisionCall(chain, index, entry.Provider, entry.Transport, result.ServedBy.ResolvedModel, outcome, asked,
                result.Usage.InputTokens, result.Usage.OutputTokens, result.CostUsd, result.CostBasis, latency)
            {
                StartedAt = startedAt,
                Reason = rejected,
                PublicDiagnostic = rejected,
                ArtifactAttempt = link.Attempt,
                ArtifactParts = DecisionChain.Parts(link),
            });
            if (accepted)
                return new CompletionChainResult(result.Text, calls, result.ServedBy);
        }

        throw new DecisionChainException(
            $"Completion chain '{chain}' has no usable entry: {DecisionChainException.SummarizeCalls(calls)}.", calls);
    }
}
