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

    public Task<CompletionChainResult> CompleteAsync(string chain, CompletionRequest request, CancellationToken ct) =>
        CompleteAsync(chain, request, null, ct);

    /// <summary>
    /// Applies <paramref name="validateResponse"/> to each successful adapter response. Return false to
    /// record a schema failure with the call's usage and cost and try the next entry.
    /// </summary>
    public Task<CompletionChainResult> CompleteAsync(
        string chain, CompletionRequest request, Func<string, bool>? validateResponse, CancellationToken ct) =>
        CompleteAsync(chain, request, validateResponse, null, ct);

    internal async Task<CompletionChainResult> CompleteAsync(
        string chain, CompletionRequest request, Func<string, bool>? validateResponse,
        Func<TimeSpan>? remainingBudget, CancellationToken ct)
    {
        var options = settings.Value;
        if (!options.Chains.TryGetValue(chain, out var entries) || entries.Count == 0)
            throw new DecisionChainException($"Completion chain '{chain}' is not configured.", [], DecisionFailureKind.NotConfigured);

        var calls = new List<DecisionCall>();
        string[] asked = [request.Expect];
        for (var index = 0; index < entries.Count; index++)
        {
            if (ct.IsCancellationRequested)
                throw new CompletionChainCanceledException(calls, new OperationCanceledException(ct), ct);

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
            if (remainingBudget is not null && timeout > remainingBudget())
            {
                throw new DecisionChainException(
                    $"Completion chain '{chain}' exhausted the Verify deadline: provider '{entry.Provider}' needs its {timeout.TotalSeconds:0}s timeout.", calls);
            }

            var started = Stopwatch.GetTimestamp();
            var startedAt = _time.GetUtcNow().UtcDateTime;
            CompletionResult result;
            var accepted = true;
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
                            accepted = validateResponse?.Invoke(response.Text) ?? true;
                            return response;
                        }, ct, _ => accepted ? null : "The completion failed the node's response validation.", request);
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
                    Stopwatch.GetElapsedTime(started)) { StartedAt = startedAt });
                throw new CompletionChainCanceledException(calls, ex, ct);
            }
            catch (CompletionProviderException ex)
            {
                calls.Add(new DecisionCall(chain, index, entry.Provider, entry.Transport, ex.ResolvedModel, ex.Kind.ToString(), asked,
                    ex.Usage?.InputTokens ?? 0, ex.Usage?.OutputTokens ?? 0, ex.CostUsd, "actual",
                    Stopwatch.GetElapsedTime(started)) { PublicDiagnostic = ex.PublicDiagnostic, StartedAt = startedAt });
                if (ex.Kind == DecisionFailureKind.Rejected)
                {
                    var status = ex.StatusCode is { } code ? $" ({code})" : "";
                    throw new DecisionChainException($"Provider '{entry.Provider}' rejected the completion{status}: {ex.Message}", calls, ex.Kind);
                }
                logger.LogWarning("Completion chain {Chain} entry {Entry} ({Provider}) skipped: {Kind} {Message}",
                    chain, index, entry.Provider, ex.Kind, ex.Message);
                continue;
            }

            var latency = Stopwatch.GetElapsedTime(started);
            // GitHub #118: a wrong-shaped answer is never cached (and a cached one is dropped).
            if (!accepted)
                Cache.ReviewModelCacheScope.Discard(result.Text);
            var outcome = accepted ? "ok" : nameof(DecisionFailureKind.SchemaFailure);
            calls.Add(new DecisionCall(chain, index, entry.Provider, entry.Transport, result.ServedBy.ResolvedModel, outcome, asked,
                result.Usage.InputTokens, result.Usage.OutputTokens, result.CostUsd, result.CostBasis, latency)
            {
                StartedAt = startedAt,
            });
            if (accepted)
                return new CompletionChainResult(result.Text, calls, result.ServedBy);
        }

        throw new DecisionChainException(
            $"Completion chain '{chain}' has no usable entry: {DecisionChainException.SummarizeCalls(calls)}.", calls);
    }
}
