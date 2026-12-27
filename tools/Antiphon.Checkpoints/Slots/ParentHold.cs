namespace Antiphon.Checkpoints;

/// <summary>
/// Whether <c>hold --parent</c> still covers the process that took the build slot.
/// </summary>
internal static class ParentHold
{
    /// <summary>
    /// The same process keeps the lease. A reused pid is a different process and
    /// releases it, as does a confirmed exit. An unknown reading keeps the
    /// living-pid check.
    /// </summary>
    public static bool KeepsLease(ProcessVerdict verdict, bool pidAlive) => verdict switch
    {
        ProcessVerdict.AliveSame => true,
        ProcessVerdict.Dead => false,
        ProcessVerdict.ReusedPid => false,
        _ => pidAlive,
    };
}
