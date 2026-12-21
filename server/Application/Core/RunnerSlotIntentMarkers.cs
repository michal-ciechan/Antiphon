namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0653 / CARD-0679 D-7: the <c>FailureReason</c> markers of a runner slot release intent. They are compile-time
/// constants because the intent queries put them into the SQL as literals (CARD-1729 Phase 9 moved them here from
/// <c>RunnerSlotService</c> so its store in Persistence reads the same text).
/// </summary>
public static class RunnerSlotIntentMarkers
{
    /// <summary>An intent the reconcile still owes.</summary>
    public const string Pending = "pending:";
    public const string GhostAuditPrefix = "[ghost-seat-v1 ";
    public const string KillGeneration = Pending + "kill-generation:";
    public const string Orphan = "orphan:";
    public const string Failed = "failed:";
    public const string Closed = "closed:";
    public const string Reconciled = "reconciled";
    public const string CustodyRelease = "custody-release:";
    public const string PendingCustodyRelease = Pending + CustodyRelease;
}
