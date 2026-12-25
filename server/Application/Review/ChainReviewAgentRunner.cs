using System.Globalization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #153: what a chain-routed reviewer did beside its answer: the chain calls it made, the GitHub #104 answer trace of a
/// fallback (each hand-off and why the earlier entry's answer was not used; empty when the first entry answered), and the
/// fallback tier when the reviewer agent of that tier answered instead (<see cref="FallbackReason"/> says why).
/// </summary>
public sealed record ChainReviewTrace(IReadOnlyList<DecisionCall> Calls, IReadOnlyList<DecisionAnswerTrace> Answers, string? FallbackTier,
    string? FallbackReason);

/// <summary>A reviewer result and, for a chain-routed group, what the chain did (null for every other group).</summary>
public sealed record ChainReviewOutcome(ReviewAgentResult Result, ChainReviewTrace? Trace);

/// <summary>
/// GitHub #143: a reviewer group whose checks chose a completion chain (<c>model: { chain: completions-cheap }</c>, or a
/// <c>Review:Reviewers</c> row) is answered by that chain instead of an agent: one completion over the reviewer brief with
/// the pack inline and no checkout, finished at once. An answer that is not a <c>review-findings/1</c> document for the
/// group's checks is a schema failure, so the chain tries its next entry. Every other request goes to the inner runner.
/// GitHub #153: the rejection says why (GitHub #151's reason check), and when the chain names a fallback tier
/// (<see cref="ReviewAgentRequest.ChainFallbackTier"/>) and no entry gave a usable answer, the inner runner reviews the group at
/// that tier instead of the reviewer failing. A later pass resumes the recorded fallback even if workspace admission was
/// deferred before a handle was allocated. Polling a handle and retrying an unreadable answer also go straight to the fallback.
/// GitHub #164: the chain's calls run under the group's <c>MaxMinutes</c> cap (<c>Review:Reviewers:Limits</c>, with its
/// <c>Chains:&lt;chain&gt;</c> override): a chain still answering at the cap is stopped, and the group goes to its fallback tier when it
/// has one, else completes with no findings, capped. A chain entry is one completion with no tools, so turns do not apply, and its
/// tokens and cost are only known once it answered.
/// </summary>
public sealed class ChainReviewAgentRunner(IReviewAgentRunner inner, CompletionChain? chains, ReviewAgentSettings settings,
    ReviewReviewerLimitSettings? limits = null, TimeProvider? time = null) : IReviewAgentRunner
{
    private const string CappedReasonPrefix = "capped: ";
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The provider a fallback hand-off goes to in the answer trace: <c>reviewer tier deep</c>.</summary>
    public static string FallbackProvider(string tier) => $"reviewer tier {tier}";

    public async Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct) => (await RunTracedAsync(request, ct)).Result;

    /// <summary>CARD-2316: a chain-routed group finishes in the step and keeps no handle; every other group reserves through the inner runner.</summary>
    public string? ReserveHandle(ReviewAgentRequest request) => string.IsNullOrWhiteSpace(request.Chain) ? inner.ReserveHandle(request) : null;

    public Task<ChainReviewOutcome> RunTracedAsync(ReviewAgentRequest request, CancellationToken ct) =>
        RunTracedAsync(request, resumeFallback: false, ct);

    internal async Task<ChainReviewOutcome> RunTracedAsync(ReviewAgentRequest request, bool resumeFallback, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Chain))
            return new(await inner.RunAsync(request, ct), null);

        var chain = request.Chain.Trim();
        var fallback = string.IsNullOrWhiteSpace(request.ChainFallbackTier) ? null : request.ChainFallbackTier.Trim();
        if (fallback is not null && (resumeFallback || request.Handle is not null || request.Attempt > 1))
            return new(await inner.RunAsync(Fallback(request, fallback), ct), null);

        if (chains is null || !chains.IsConfigured(chain))
            throw new ReviewAgentRunnerException(
                $"Reviewer {request.GroupKey} was not started: its checks chose completion chain '{chain}', which is not configured " +
                "(Review:Completions:Chains).");

        var brief = DelegationReviewAgentRunner.FormatBrief(request, settings, inlineLimit: int.MaxValue, hasCheckout: false).Text;
        // GitHub #164: the chain's wall-time cap.
        var caps = (limits ?? new ReviewReviewerLimitSettings()).For(null, null, chain, request.GroupKey);
        using var deadline = caps.MaxMinutes is { } maxMinutes
            ? new CancellationTokenSource(TimeSpan.FromMinutes(maxMinutes), _time)
            : null;
        using var capStop = deadline is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var started = _time.GetTimestamp();
        CompletionChainResult answer;
        try
        {
            answer = await chains.CompleteAsync(chain, new CompletionRequest(brief, [], "text"), text => Reject(text, request.AssignedChecks), 0,
                capStop?.Token ?? ct);
        }
        catch (DecisionChainException ex)
        {
            if (fallback is null)
                throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey}: completion chain '{chain}' gave no answer: {ex.Message}");

            // GitHub #153: the strong-model fallback. The chain's paid calls stay in the reviewer's usage.
            var reason = ex.Calls.LastOrDefault() is { } last ? last.Reason ?? last.Outcome : ex.Message;
            return await FallBackAsync(ex.Calls, reason);
        }
        catch (OperationCanceledException ex) when (deadline?.IsCancellationRequested == true && !ct.IsCancellationRequested)
        {
            var calls = (ex as CompletionChainCanceledException)?.Calls ?? [];
            var reached = caps.Reached(ReviewCallLimits.Minutes);
            if (fallback is not null)
                return await FallBackAsync(calls, CappedReasonPrefix + reached);
            var spent = calls.Count == 0 ? null : Usage(calls, calls[^1]);
            return new(ReviewAgentResult.Completed("", spent) with
            {
                Cap = new ReviewCallCap(ReviewCallLimits.Minutes, reached)
                {
                    InputTokens = spent?.InputTokens ?? 0,
                    CostUsd = spent?.CostUsd ?? 0m,
                    Minutes = Math.Round(_time.GetElapsedTime(started).TotalMinutes, 2),
                },
            }, null);
        }

        var usage = Usage(answer);
        var trace = answer.Calls.Count > 1 ? new ChainReviewTrace(answer.Calls, [Trace(answer.Calls, null, usage, null)], null, null) : null;
        return new(ReviewAgentResult.Completed(answer.Text, usage), trace);

        async Task<ChainReviewOutcome> FallBackAsync(IReadOnlyList<DecisionCall> calls, string? reason)
        {
            var result = await inner.RunAsync(Fallback(request, fallback!), ct);
            var spent = calls.Count == 0 ? null : Usage(calls, calls[^1]);
            var merged = result with { Usage = Add(spent, result.Usage) };
            return new(merged, new ChainReviewTrace(calls, [Trace(calls, FallbackProvider(fallback!), result.Usage, reason)], fallback,
                FormatFallbackReason(chain, reason)));
        }
    }

    private static string FormatFallbackReason(string chain, string? reason) =>
        $"completion chain '{chain}' gave no usable answer: {reason}";

    /// <summary>Reads the wall-time stop from a stored fallback reason, using the same invariant precision as the cap display.</summary>
    internal static string? WallTimeCapFromFallback(string? chain, string? reason)
    {
        if (string.IsNullOrWhiteSpace(chain) || reason is null)
            return null;

        var prefix = FormatFallbackReason(chain.Trim(), CappedReasonPrefix);
        var capPrefix = prefix + ReviewCallLimits.Minutes + " ";
        const string suffix = " reached";
        var length = reason.Length - capPrefix.Length - suffix.Length;
        if (length <= 0 || !reason.StartsWith(capPrefix, StringComparison.Ordinal) || !reason.EndsWith(suffix, StringComparison.Ordinal))
            return null;

        var minutes = reason.AsSpan(capPrefix.Length, length);
        return decimal.TryParse(minutes, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            && minutes.SequenceEqual(value.ToString("0.#", CultureInfo.InvariantCulture))
            ? reason[prefix.Length..]
            : null;
    }

    /// <summary>GitHub #153 with #151: why a chain answer cannot be the group's review, or null when it can.</summary>
    internal static string? Reject(string text, IReadOnlyList<string> assignedChecks)
    {
        var parsed = AbfParser.ParseReviewFindings(text, AbfMode.Tolerant, assignedChecks);
        if (parsed is { HasErrors: false, Value: not null })
            return null;
        var codes = string.Join(", ", parsed.Document.Diagnostics.Where(d => d.Severity == AbfSeverity.Error).Select(d => d.Code).Distinct().Take(8));
        return codes.Length == 0 ? "not a review-findings/1 document" : $"not a review-findings/1 document ({codes})";
    }

    private static ReviewAgentRequest Fallback(ReviewAgentRequest request, string tier) =>
        request with { Chain = null, ChainFallbackTier = null, Tier = tier };

    /// <summary>
    /// The GitHub #104 trace of the group's one answer (<c>review-findings</c>): the provider and model that gave it and each
    /// hand-off before it, from one chain entry to the next and, after a fallback, from the last entry to the reviewer tier.
    /// </summary>
    private static DecisionAnswerTrace Trace(IReadOnlyList<DecisionCall> calls, string? fallbackProvider, ReviewAgentUsage? answeredBy, string? fallbackReason)
    {
        var handOffs = new List<DecisionEscalation>();
        var asked = calls.Select(c => (c.Provider, Reason: (string?)(c.Reason ?? c.Outcome))).ToList();
        for (var i = 0; i + 1 < asked.Count; i++)
            handOffs.Add(new DecisionEscalation(asked[i].Provider, asked[i + 1].Provider, null, null) { Reason = asked[i].Reason });
        if (fallbackProvider is not null)
            handOffs.Add(new DecisionEscalation(asked.Count > 0 ? asked[^1].Provider : "completion chain", fallbackProvider, null, null)
            {
                Reason = fallbackReason,
            });
        var provider = fallbackProvider is not null ? answeredBy?.Provider ?? fallbackProvider : answeredBy?.Provider;
        return new DecisionAnswerTrace("review-findings", "answered", null, null, false, provider, answeredBy?.Model, null, handOffs.Count > 0, handOffs);
    }

    private static ReviewAgentUsage? Add(ReviewAgentUsage? first, ReviewAgentUsage? second) =>
        first is null ? second
        : second is null ? first
        : second with
        {
            InputTokens = first.InputTokens + second.InputTokens,
            OutputTokens = first.OutputTokens + second.OutputTokens,
            CostUsd = first.CostUsd + second.CostUsd,
        };

    /// <summary>The answering call's provider, model and transport; the tokens and cost of every call the chain made.</summary>
    internal static ReviewAgentUsage Usage(CompletionChainResult answer) =>
        Usage(answer.Calls, answer.Calls.LastOrDefault(c => c.Outcome == "ok"), answer.ServedBy.Provider, answer.ServedBy.ResolvedModel);

    private static ReviewAgentUsage Usage(IReadOnlyList<DecisionCall> calls, DecisionCall? answered, string? provider = null, string? model = null)
    {
        var transport = answered is not null && Enum.TryParse<ReviewTransport>(answered.Transport, ignoreCase: true, out var parsed)
            ? parsed
            : ReviewTransport.Http;
        // GitHub #152 follow-up: a claude-cli chain entry says where its cost came from and which table priced it.
        return new ReviewAgentUsage(provider ?? answered?.Provider ?? "completion-chain", model ?? answered?.ResolvedModel, transport,
            calls.Sum(c => c.InputTokens), calls.Sum(c => c.OutputTokens), calls.Sum(c => c.CostUsd), answered?.CostBasis ?? "actual",
            CostSource: calls.Aggregate((string?)null, (source, c) => ReviewModelPricing.Combine(source, c.CostSource)))
        {
            CostTable = calls.Aggregate((string?)null, (table, c) => ReviewModelPricing.CombineTable(table, c.CostTable)),
        };
    }
}
