using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Cache;

/// <summary>
/// GitHub #118: one node step's view of the model-call cache. The executor opens one per step
/// (<see cref="ReviewModelCacheScope.Enter"/>) with the run's dry-run flag and <c>modelCache</c> directive; the caching
/// decorators read it to decide whether to use the cache, record what they did for the execution, and queue the good
/// answers they made. The executor commits the queue after the step, so an answer a caller rejected
/// (<see cref="Discard"/>: a completion that failed its schema, a reviewer answer that did not parse) is never stored.
/// GitHub #136: the step's execution identity is stamped on the entries it stores as their origin, and each keyed call's
/// key manifest is kept (<see cref="RecordLookup"/>) for the execution.
/// </summary>
public sealed class ReviewModelCacheContext(Guid runId, bool dryRun, string? directive, Guid? executionId = null, string? nodeId = null,
    string? itemKey = null, int? iteration = null)
{
    private readonly object _gate = new();
    private readonly List<ReviewModelCacheOutcome> _outcomes = [];
    private readonly List<ReviewModelCacheLookup> _lookups = [];
    private readonly List<PendingEntry> _pending = [];
    private readonly Dictionary<string, string?> _hits = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rejected = new(StringComparer.Ordinal);

    public Guid RunId { get; } = runId;
    public bool DryRun { get; } = dryRun;

    /// <summary>
    /// GitHub #177 point 5: the per-kind hashes of the run's layer bundles (<c>prompts</c>, <c>checks</c>, ...); the keys take the kinds
    /// a call reads, so a layer change that alters a prompt misses and one that does not still hits. Null for a run with no bundles.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ConfigHashes { get; init; }

    /// <summary>
    /// GitHub #294: the eval repeat (1..n) of the run this step belongs to; null outside an eval. Each repeat past the first is
    /// its own cache entry, as a decision sample is, so repeats under <c>use</c> are real samples and a later run of the same eval
    /// replays every repeat.
    /// </summary>
    public int? EvalRepeat { get; init; }

    /// <summary>
    /// GitHub #118/#294: the cache context of one node step of <paramref name="run"/>: its dry-run flag and directive, the
    /// execution as the origin, the run's layer hashes and its eval repeat. A step that <paramref name="refresh"/>es (<see cref="Refreshes"/>)
    /// runs with <c>refresh</c> whatever the run's directive.
    /// </summary>
    public static ReviewModelCacheContext ForStep(ReviewRun run, ReviewNodeExecution execution, IReadOnlyDictionary<string, string>? configHashes,
        bool refresh = false) =>
        new(run.Id, run.DryRun, refresh ? ReviewModelCacheDirectives.Refresh : run.ModelCache, execution.Id, execution.NodeId, execution.ItemKey,
            execution.Iteration)
        {
            ConfigHashes = configHashes,
            EvalRepeat = run.EvalRepeat,
        };

    /// <summary>
    /// GitHub #294: whether <paramref name="node"/>'s step runs with <c>refresh</c> for a run whose <c>ModelCacheRefresh</c> is
    /// <paramref name="refreshNodes"/>: the node is listed, or it is a fan-out whose item node is (the reviewer calls run in the
    /// <c>review</c> fan-out's step and are recorded on its <c>reviewer</c> items).
    /// </summary>
    public static bool Refreshes(Workflows.WorkflowNode node, IReadOnlyList<string>? refreshNodes) =>
        refreshNodes is { Count: > 0 } && (refreshNodes.Contains(node.Id, StringComparer.Ordinal)
            || node.Kind == Domain.Enums.ReviewNodeKind.FanOut && node.StringParam("node") is { } item && refreshNodes.Contains(item, StringComparer.Ordinal));

    /// <summary>GitHub #136: where an answer stored in this step was made (the run, and the step's execution when known).</summary>
    public ReviewModelCacheOrigin Origin { get; } = new(runId, executionId, nodeId, itemKey, iteration);

    /// <summary><c>use</c>, <c>refresh</c> or <c>bypass</c>; an absent or unknown directive is <c>use</c>.</summary>
    public string Directive { get; } = ReviewModelCacheDirectives.All.Contains((directive ?? "").Trim().ToLowerInvariant())
        ? directive!.Trim().ToLowerInvariant()
        : ReviewModelCacheDirectives.Use;

    public void Record(ReviewModelCacheOutcome outcome)
    {
        lock (_gate)
            _outcomes.Add(outcome);
    }

    /// <summary>GitHub #136: a keyed call's kind, status, key and key manifest.</summary>
    public void RecordLookup(ReviewModelCacheLookup lookup)
    {
        lock (_gate)
            _lookups.Add(lookup);
    }

    public IReadOnlyList<ReviewModelCacheLookup> Lookups
    {
        get
        {
            lock (_gate)
                return _lookups.ToList();
        }
    }

    /// <summary>Queues a good answer for the commit after the step. <paramref name="answerText"/> is what a caller may reject.</summary>
    public void Queue(ReviewModelCacheEntry entry, string? answerText)
    {
        lock (_gate)
        {
            _pending.RemoveAll(p => p.Entry.Key == entry.Key);
            _pending.Add(new PendingEntry(entry, answerText));
        }
    }

    /// <summary>A served hit, remembered so a rejected cached answer can be deleted and not served again in this step.</summary>
    public void NoteHit(string key, string? answerText)
    {
        lock (_gate)
            _hits[key] = answerText;
    }

    /// <summary>True when this step rejected the key's cached answer: the next lookup calls the model instead.</summary>
    public bool IsRejected(string key)
    {
        lock (_gate)
            return _rejected.Contains(key);
    }

    /// <summary>
    /// The caller rejected <paramref name="answerText"/>: a queued answer with that text is dropped, and a cached one
    /// is deleted at the commit and not served again in this step.
    /// </summary>
    public void Discard(string? answerText)
    {
        if (answerText is null)
            return;
        lock (_gate)
        {
            _pending.RemoveAll(p => p.AnswerText == answerText);
            foreach (var (key, text) in _hits)
            {
                if (text == answerText)
                    _rejected.Add(key);
            }
        }
    }

    public IReadOnlyList<ReviewModelCacheEntry> Pending
    {
        get
        {
            lock (_gate)
                return _pending.Select(p => p.Entry).ToList();
        }
    }

    public IReadOnlyList<string> HitKeys
    {
        get
        {
            lock (_gate)
                return _hits.Keys.Where(k => !_rejected.Contains(k)).ToList();
        }
    }

    public IReadOnlyList<string> RejectedKeys
    {
        get
        {
            lock (_gate)
                return _rejected.Where(k => _pending.All(p => p.Entry.Key != k)).ToList();
        }
    }

    public IReadOnlyList<ReviewModelCacheOutcome> Outcomes
    {
        get
        {
            lock (_gate)
                return _outcomes.ToList();
        }
    }

    /// <summary>
    /// What the execution records: <c>miss</c> when any call was made under the cache, else <c>hit</c> when any was
    /// served, else <c>bypassed</c>; the first keyed call's key; and the sum saved. Null when no call met the cache.
    /// </summary>
    public ReviewModelCacheOutcome? Summary() => Summarise(Outcomes);

    public static ReviewModelCacheOutcome? Summarise(IReadOnlyList<ReviewModelCacheOutcome> outcomes)
    {
        if (outcomes.Count == 0)
            return null;
        var status = outcomes.Any(o => o.Status == ReviewModelCacheOutcome.Miss) ? ReviewModelCacheOutcome.Miss
            : outcomes.Any(o => o.Status == ReviewModelCacheOutcome.Hit) ? ReviewModelCacheOutcome.Hit
            : ReviewModelCacheOutcome.Bypassed;
        return new ReviewModelCacheOutcome(status, outcomes.Select(o => o.Key).FirstOrDefault(k => k is not null), outcomes.Sum(o => o.SavedUsd));
    }

    private sealed record PendingEntry(ReviewModelCacheEntry Entry, string? AnswerText);
}

/// <summary>GitHub #118: the ambient <see cref="ReviewModelCacheContext"/> of the node step being run (none outside a step).</summary>
public static class ReviewModelCacheScope
{
    private static readonly AsyncLocal<ReviewModelCacheContext?> Ambient = new();

    public static ReviewModelCacheContext? Current => Ambient.Value;

    /// <summary>Makes <paramref name="context"/> current until the returned scope is disposed.</summary>
    public static IDisposable Enter(ReviewModelCacheContext context)
    {
        var previous = Ambient.Value;
        Ambient.Value = context;
        return new Restore(previous);
    }

    /// <summary>The current step rejected this answer (see <see cref="ReviewModelCacheContext.Discard"/>); a no-op outside a step.</summary>
    public static void Discard(string? answerText) => Current?.Discard(answerText);

    private sealed class Restore(ReviewModelCacheContext? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
