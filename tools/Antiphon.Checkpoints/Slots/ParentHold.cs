namespace Antiphon.Checkpoints;

/// <summary>
/// Whether <c>hold --parent</c> still covers the process that took the build slot.
/// </summary>
internal static class ParentHold
{
    /// <summary>
    /// A living pid keeps the lease. The start-time verdict is not consulted yet:
    /// a reused id still holds, which is the defect CARD-0765 pins.
    /// </summary>
    public static bool KeepsLease(ProcessVerdict verdict, bool pidAlive)
    {
        _ = verdict;
        return pidAlive;
    }
}
