namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// CARD-2896 S2. A task tree that the retention pass found free to go. It may go once <see cref="DeleteAfter"/> has passed and
/// a fresh look still gives the same <see cref="Fingerprint"/> under the same <see cref="InventoryVersion"/>; any difference
/// restarts the wait. No writer touches this row: a reopen, a new event, note or reference changes the fingerprint instead.
/// </summary>
public sealed class TaskRetentionMark
{
    public Guid RootTaskId { get; set; }
    public DateTime MarkedAt { get; set; }
    public DateTime DeleteAfter { get; set; }
    /// <summary>SHA-256 (hex) of the members, their newest time and statuses, events, notes and incoming references.</summary>
    public string Fingerprint { get; set; } = string.Empty;
    /// <summary>The <c>TaskReferenceInventory</c> version the tree was checked against.</summary>
    public string InventoryVersion { get; set; } = string.Empty;
    public int Members { get; set; }
    public long EstimatedBytes { get; set; }

    /// <summary>
    /// CARD-2896 S3. The constraint that refused this tree's delete (23503) although the fresh check found nothing; the delete leaves
    /// the tree out until the mark is restarted (a changed fingerprint or inventory version writes a new mark without it).
    /// </summary>
    public string? DeleteRefusal { get; set; }
}
