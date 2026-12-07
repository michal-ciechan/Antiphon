using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>One BootPromptDelivery audit entry of a boot brief's history.</summary>
public sealed record BootPromptHistoryEntry(DateTime CreatedAt, string Summary);

/// <summary>
/// CARD-1729 Phase 9, round (d): the audit adds, the unwritten-attempt discard and the history read behind
/// <c>BootPromptDeliveryHistory</c>, on the caller's context. The caller commits an entry with the queue stamp or refund
/// in one save.
/// </summary>
public interface IBootPromptDeliveryHistoryStore
{
    void AddAudit(AuditRecord record);

    /// <summary>
    /// Removes the one BootPromptDelivery audit entry this context holds locally (added, not yet written) whose summary
    /// starts with <paramref name="summaryPrefix"/> (ordinal), if any. Throws as SingleOrDefault does when there are more.
    /// </summary>
    void RemoveLocalAudit(string summaryPrefix);

    /// <summary>
    /// The BootPromptDelivery audit entries created at or after <paramref name="since"/> whose summary starts with
    /// <paramref name="summaryPrefix"/>, untracked, oldest first.
    /// </summary>
    Task<List<BootPromptHistoryEntry>> ListHistoryAsync(string summaryPrefix, DateTime since, CancellationToken ct);
}
