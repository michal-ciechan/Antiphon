namespace Antiphon.Server.Application.Review;

/// <summary>
/// Correlates code-host log entries across async review calls, including callbacks that reuse an outer host binding.
/// Only the fixed caller names go to metrics. Run and delivery IDs stay in the log and operator report.
/// </summary>
internal sealed record CodeHostCallContext
{
    private static readonly AsyncLocal<CodeHostCallContext?> Ambient = new();
    private static readonly CodeHostCallContext Unscoped = new();

    public static CodeHostCallContext Current => Ambient.Value ?? Unscoped;

    public string Caller { get; private init; } = "other";
    public Guid? RunId { get; private init; }
    public string? EventType { get; private init; }
    public Guid? DeliveryId { get; private init; }

    /// <summary>
    /// GitHub #324: the reads of the refresh, event or pull request poll this call belongs to (null outside one). A refresh nested in
    /// an event shares the event's. Never a workflow's: a review can run for an hour, and its reads must see the host as it is.
    /// </summary>
    public CodeHostReadScope? Reads { get; private init; }

    /// <summary>
    /// GitHub #324: reads made under <see cref="LiveReads"/> always go to the host (a conditional request still revalidates its
    /// ETag), though the scope still remembers and counts them. For a read that is proof, such as the pull request author read after
    /// both reply listings (CARD-2574), an answer from earlier in the refresh is not enough.
    /// </summary>
    public bool LiveRead { get; private init; }

    /// <summary>GitHub #324: no read inside is answered from an earlier read of the scope (<see cref="LiveRead"/>).</summary>
    public static IDisposable LiveReads() => (Current with { LiveRead = true }).Enter();

    public static IDisposable Intake() => (Current with { Caller = "intake" }).Enter();
    public static IDisposable Owners() => (Current with { Caller = "owners" }).Enter();
    public static IDisposable Checks() => (Current with { Caller = "checks" }).Enter();
    public static IDisposable FixCheck() => (Current with { Caller = "fix-check" }).Enter();
    public static IDisposable ThreadSync(Guid runId) =>
        (Current with { Caller = "thread-sync", RunId = runId, Reads = Current.Reads ?? new CodeHostReadScope() }).Enter();
    public static IDisposable Poll() => (Current with { Caller = "poll" }).Enter();
    /// <summary>CARD-2588: a poll read for a run it already knows; keeps the poll caller and the read scope.</summary>
    public static IDisposable Poll(Guid runId) => (Current with { Caller = "poll", RunId = runId }).Enter();
    public static IDisposable Workflow(Guid runId) => (Current with { Caller = "workflow", RunId = runId, Reads = null }).Enter();
    public static IDisposable Refresh(Guid runId) =>
        (Current with { Caller = "refresh", RunId = runId, Reads = Current.Reads ?? new CodeHostReadScope() }).Enter();

    /// <summary>GitHub #324: one pull request's daily reconcile, with its own read scope.</summary>
    public static IDisposable Reconcile(Guid runId) =>
        (Current with { Caller = "reconcile", RunId = runId, Reads = new CodeHostReadScope() }).Enter();

    /// <summary>
    /// GitHub #324: a new read scope for one pull request's share of an event or a poll pass (its own, so a long pass never serves an
    /// old answer and each pull request has its own budget).
    /// </summary>
    public static IDisposable PullRequestReads() => (Current with { Reads = new CodeHostReadScope() }).Enter();

    public static IDisposable Trigger(ReviewTriggerAction action, Guid? runId = null) =>
        new CodeHostCallContext
        {
            Caller = "trigger",
            RunId = runId,
            EventType = ReviewWebhookEvents.KnownEventType(action.EventType),
            DeliveryId = Guid.TryParseExact(action.DeliveryId, "D", out var id) ? id : null,
            Reads = Current.Reads ?? new CodeHostReadScope(),
        }.Enter();

    public IDisposable Enter()
    {
        var restore = new Restore(Ambient.Value);
        Ambient.Value = this;
        return restore;
    }

    private sealed class Restore(CodeHostCallContext? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
