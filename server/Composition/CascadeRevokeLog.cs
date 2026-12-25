namespace Antiphon.Server.Composition;

/// <summary>
/// CARD-2633 (CARD-2315 D-1): the warning for live delegation capabilities a board or project delete revoked. The
/// runtime stores call it only after the delete committed, so a rolled-back delete never logs a revoke. It carries
/// ids, a count and a reason, never a token. A zero count writes nothing.
/// </summary>
internal static class CascadeRevokeLog
{
    public static void Warn(ILogger? logger, string deletedKind, Guid deletedId, int revokedCount, string reason)
    {
        if (logger is null || revokedCount <= 0)
            return;
        try
        {
            logger.LogWarning(
                "Deleting {DeletedKind} {DeletedId} revoked {RevokedCount} live delegation capabilities (reason {Reason})",
                deletedKind, deletedId, revokedCount, reason);
        }
        catch (Exception)
        {
            // The audit is already committed. A broken provider must not interrupt the next warning or session reload.
        }
    }
}
