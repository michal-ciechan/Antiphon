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

    public static IDisposable Intake() => (Current with { Caller = "intake" }).Enter();
    public static IDisposable Owners() => (Current with { Caller = "owners" }).Enter();
    public static IDisposable Checks() => (Current with { Caller = "checks" }).Enter();
    public static IDisposable FixCheck() => (Current with { Caller = "fix-check" }).Enter();
    public static IDisposable ThreadSync(Guid runId) => (Current with { Caller = "thread-sync", RunId = runId }).Enter();
    public static IDisposable Poll() => (Current with { Caller = "poll" }).Enter();
    public static IDisposable Workflow(Guid runId) => (Current with { Caller = "workflow", RunId = runId }).Enter();
    public static IDisposable Refresh(Guid runId) => (Current with { Caller = "refresh", RunId = runId }).Enter();

    public static IDisposable Trigger(ReviewTriggerAction action, Guid? runId = null) =>
        new CodeHostCallContext
        {
            Caller = "trigger",
            RunId = runId,
            EventType = ReviewWebhookEvents.KnownEventType(action.EventType),
            DeliveryId = Guid.TryParseExact(action.DeliveryId, "D", out var id) ? id : null,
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
