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
    public const string KillGeneration = Pending + "kill-generation:";
    public const string ResumeFence = Pending + "resume-fence:";
    public const string ResumeRecovery = Pending + "resume-recovery:";

    public static bool IsResume(string? marker) =>
        marker?.StartsWith(ResumeFence, StringComparison.Ordinal) == true
        || marker?.StartsWith(ResumeRecovery, StringComparison.Ordinal) == true;

    public const string Orphan = "orphan:";
    public const string Failed = "failed:";
    public const string Closed = "closed:";
    public const string ClosedResumeFence = Closed + ResumeFence;
    public const string Reconciled = "reconciled";
    public const string CustodyRelease = "custody-release:";
    public const string PendingCustodyRelease = Pending + CustodyRelease;
}
