using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// CARD-2309 D-5: one paid verifier attempt, under its own identity. A <see cref="ReviewVerifyLedger.ChainKind"/> attempt is one
/// completion-chain entry asked for <see cref="Asked"/>; a <see cref="ReviewVerifyLedger.SelectionKind"/> attempt is one units
/// scorer call (D-8). <see cref="State"/> is started, finished or interrupted; a finished attempt carries its call, its cost
/// (booked to the execution and the run in the save that finished it) and, when its answer was admitted, the parsed answers.
/// </summary>
internal sealed record VerifyAttempt(Guid Id, string Kind, string State)
{
    public int Entry { get; init; }
    public string? Provider { get; init; }
    public string? Transport { get; init; }
    public DateTime? StartedAt { get; init; }
    public IReadOnlyList<string> Asked { get; init; } = [];
    public IReadOnlyList<DecisionCall> Calls { get; init; } = [];
    public decimal CostUsd { get; init; }
    public IReadOnlyDictionary<string, VerifyAttemptAnswer>? Answers { get; init; }
}

/// <summary>CARD-2309 D-5: an admitted answer's facts and worth for one finding, and whether it gave a usable facts score.</summary>
internal sealed record VerifyAttemptAnswer(AbfDecisionAnswer? Facts, AbfDecisionAnswer? Worth, bool Answered);

/// <summary>
/// CARD-2309 D-5..D-8: verify's attempt ledger, kept in the verify execution's own output while the step runs
/// (<c>{"decisionCalls": [...], "verifyAttempts": [...]}</c>; older readers see only the usual call list). Each attempt is saved
/// through the walk's fenced <see cref="ReviewWalk.SaveIfOpenAsync"/> before the chain moves past it, and each paid one books its
/// cost in that save. A re-run of the step resumes from it: an attempt that was started but never finished is recorded as
/// interrupted (D-6: $0, unpriced, with <see cref="InterruptedReason"/>) and its entry is asked again. A save refused because the
/// walk lost its claim throws <see cref="ClaimLostException"/> carrying the attempt's cost (D-4). The ledger leaves the output when
/// the step ends other than by cancellation or a lost claim, so the step's own output replaces it.
/// </summary>
internal sealed class ReviewVerifyLedger
{
    internal const string Key = "verifyAttempts";
    internal const string ChainKind = "chain";
    internal const string SelectionKind = "selection";
    internal const string Started = "started";
    internal const string Finished = "finished";
    internal const string Interrupted = "interrupted";
    internal const string InterruptedOutcome = "Interrupted";
    internal const string InterruptedReason = "interrupted before its answer was recorded; the provider may have charged it";

    private readonly ReviewWalk _walk;
    private readonly ReviewNodeExecution _execution;
    private readonly List<VerifyAttempt> _attempts;
    private readonly int _resumed;
    private bool _owned;

    public ReviewVerifyLedger(ReviewWalk walk, ReviewNodeExecution execution, string chain, string expect)
    {
        _walk = walk;
        _execution = execution;
        _attempts = Read(execution.OutputJson);
        _owned = _attempts.Count > 0;
        // D-6: a call that was started and never recorded may or may not have been charged; it is recorded as such, never priced.
        for (var i = 0; i < _attempts.Count; i++)
        {
            if (_attempts[i] is not { State: Started } open)
                continue;
            _attempts[i] = open with
            {
                State = Interrupted,
                Calls = open.Kind != ChainKind ? [] :
                [
                    new DecisionCall(chain, open.Entry, open.Provider ?? "", open.Transport ?? "", null, InterruptedOutcome, [expect], 0, 0, 0m,
                        "actual", TimeSpan.Zero)
                    {
                        StartedAt = open.StartedAt,
                        Reason = InterruptedReason,
                        PublicDiagnostic = InterruptedReason,
                        CostSource = ReviewCostSources.Unpriced,
                    },
                ],
                CostUsd = 0m,
            };
        }
        _resumed = _attempts.Count;
    }

    /// <summary>The attempts saved by earlier runs of the step (reconciled), in the order made.</summary>
    public IEnumerable<VerifyAttempt> Resumed => _attempts.Take(_resumed);

    /// <summary>How many attempts were cut off before their answer was recorded (cost unknown).</summary>
    public int InterruptedCount => _attempts.Count(a => a.State == Interrupted);

    /// <summary>D-7: everything booked to the execution and the run as it was paid, by this run of the step or an earlier one.</summary>
    public decimal Booked => _attempts.Sum(a => a.CostUsd);

    /// <summary>D-8: the scorer calls earlier runs of the step paid for (a resume scores again, a real second charge).</summary>
    public NodeUsage? ResumedSelection
    {
        get
        {
            var earlier = Resumed.Where(a => a.Kind == SelectionKind).ToList();
            return earlier.Count == 0 ? null : NodeUsage.From(earlier.SelectMany(a => a.Calls).ToList(), earlier.Sum(a => a.CostUsd));
        }
    }

    /// <summary>The observer for one chain request asking <paramref name="asked"/>; <paramref name="answers"/> parses an admitted answer.</summary>
    public ICompletionAttemptObserver Observe(IReadOnlyList<string> asked,
        Func<string, IReadOnlyDictionary<string, VerifyAttemptAnswer>> answers) => new Observer(this, asked, answers);

    /// <summary>D-8: books one scorer call's charge and saves it before the next batch is scored.</summary>
    public Task BookSelectionAsync(NodeUsage usage, CancellationToken ct)
    {
        var attempt = new VerifyAttempt(Guid.NewGuid(), SelectionKind, Finished)
        {
            StartedAt = _walk.Now(), Calls = usage.Calls, CostUsd = usage.CostUsd,
        };
        _attempts.Add(attempt);
        return SaveAsync(attempt, ct);
    }

    /// <summary>The step ended (other than by cancellation or a lost claim): its own output replaces the ledger.</summary>
    public void Close()
    {
        if (_owned)
            _execution.OutputJson = null;
    }

    // Both cost columns are numeric(18,6). Keep the exact prices in the ledger and move both tracked
    // totals by the change in its stored value. This also recovers sub-microdollar remainders after reload.
    private static decimal Stored(decimal total) => Math.Round(total, 6, MidpointRounding.AwayFromZero);

    private async Task SaveAsync(VerifyAttempt? paid, CancellationToken ct)
    {
        _owned = true;
        decimal delta = 0m;
        if (paid is { CostUsd: not 0m })
        {
            var total = Booked;
            delta = Stored(total) - Stored(total - paid.CostUsd);
            _execution.CostUsd += delta;
            _walk.Run.CostUsd += delta;
        }
        var root = new JsonObject();
        var calls = _attempts.Where(a => a.Kind == ChainKind).SelectMany(a => a.Calls).ToList();
        if (calls.Count > 0)
            root[NodeDecisionFields.CallsKey] = JsonSerializer.SerializeToNode(NodeDecisionFields.Bound(calls), ReviewWalk.Json);
        root[Key] = JsonSerializer.SerializeToNode(_attempts, ReviewWalk.Json);
        _execution.OutputJson = ReviewWalk.ToJson(root);
        // The attempt save is the walk's heartbeat: it renews the lease while a slow chain runs.
        _walk.Run.UpdatedAt = _walk.Now();
        try
        {
            await _walk.SaveIfOpenAsync(ct);
        }
        catch (ClaimLostException lost) when (paid is { CostUsd: > 0 })
        {
            // D-4: the new owner keeps the node; the executor adds what this attempt paid to the run total.
            throw new ClaimLostException(lost.RunId) { FencedCostUsd = paid.CostUsd, AttemptId = paid.Id };
        }
        catch (Exception) when (paid is { CostUsd: > 0 } && _walk.ClaimId is { } claim)
        {
            // A cancelled commit is uncertain too. Settle the payment before failure closes the ledger or cancellation releases it.
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ReconcileAsync(paid, delta, claim, budget.Token);
            throw;
        }
    }

    private async Task ReconcileAsync(VerifyAttempt paid, decimal delta, Guid claim, CancellationToken ct)
    {
        var run = _walk.Run;
        await using var transaction = await _walk.Work.BeginAsync(ct, joinExisting: false);
        await _walk.Store.LockRunWriteAsync(run.Id, ct);
        var stored = await _walk.Services.GetRequiredService<IReviewStore>()
            .FindRunAsync(ReviewRunScope.Instance, run.Id, ReviewRunGraph.Walk, tracked: false, ct)
            ?? throw new ClaimLostException(run.Id);
        var node = stored.Nodes.Single(n => n.Id == _execution.Id);
        // A chain entry with the same id can still be only "started".
        var booked = Read(node.OutputJson).Any(a => a.Id == paid.Id && a.State == Finished);
        if (!await _walk.Store.HoldsClaimAsync(run.Id, claim, ct))
        {
            _walk.Work.Discard();
            throw new ClaimLostException(run.Id) { FencedCostUsd = booked ? 0m : paid.CostUsd, AttemptId = paid.Id };
        }
        if (booked || ReviewRunActivityRule.IsTerminal(stored.Status))
            return;

        // HoldsClaim rebased the tracked run's original cost. EF may already have accepted the node's
        // changes before rollback, so write its ledger and cost explicitly in the same transaction.
        run.CostUsd = stored.CostUsd + delta;
        await _walk.Services.GetRequiredService<ISetBasedWriter>().UpdateAsync<ReviewNodeExecution>(
            n => n.Id == node.Id,
            [
                ColumnValue<ReviewNodeExecution>.Of(n => n.CostUsd, _execution.CostUsd),
                ColumnValue<ReviewNodeExecution>.Of(n => n.OutputJson, _execution.OutputJson),
            ], ct);
        await _walk.Work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private static List<VerifyAttempt> Read(string? json)
    {
        if (json is not { Length: > 0 })
            return [];
        try
        {
            return JsonNode.Parse(json) is JsonObject root && root[Key] is JsonArray attempts
                ? attempts.Deserialize<List<VerifyAttempt>>(ReviewWalk.Json) ?? []
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed class Observer(ReviewVerifyLedger ledger, IReadOnlyList<string> asked,
        Func<string, IReadOnlyDictionary<string, VerifyAttemptAnswer>> answers) : ICompletionAttemptObserver
    {
        public Task StartingAsync(int entry, string provider, string transport, CancellationToken ct)
        {
            ledger._attempts.Add(new VerifyAttempt(Guid.NewGuid(), ChainKind, Started)
            {
                Entry = entry, Provider = provider, Transport = transport, StartedAt = ledger._walk.Now(), Asked = asked,
            });
            return ledger.SaveAsync(null, ct);
        }

        public Task FinishedAsync(DecisionCall call, string? admittedText, CancellationToken ct)
        {
            var at = ledger._attempts.FindLastIndex(a => a is { Kind: ChainKind, State: Started } && a.Entry == call.Entry);
            if (at < 0)
                throw new InvalidOperationException($"Verify recorded entry {call.Entry} without starting it.");
            var attempt = ledger._attempts[at] with
            {
                State = Finished, Calls = [call], CostUsd = call.CostUsd, Answers = admittedText is null ? null : answers(admittedText),
            };
            ledger._attempts[at] = attempt;
            return ledger.SaveAsync(attempt, ct);
        }
    }
}
