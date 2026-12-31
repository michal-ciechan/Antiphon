namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// CARD-2896 S3. The copy of one deleted task tree, written in the same transaction as the delete, so it commits or rolls back
/// with it and goes into the normal database backups. <see cref="Payload"/> is gzip of a JSON object: step name to the rows as
/// PostgreSQL's <c>to_jsonb</c> gave them (a set-null row as it was before the change). It holds message texts: it never appears in
/// a log line, an API answer or an exception text, only its ids, counts and sizes. No foreign key: the archive outlives its tree.
/// </summary>
public sealed class TaskRetentionArchive
{
    public Guid Id { get; set; }
    public Guid RootTaskId { get; set; }
    public DateTime ArchivedAt { get; set; }

    /// <summary>The newest migration applied when the tree was archived; a restore refuses an archive from a newer one (S4).</summary>
    public string MigrationId { get; set; } = string.Empty;

    /// <summary>The product version that archived it, for the person who restores it a year later.</summary>
    public string ProductVersion { get; set; } = string.Empty;

    public string InventoryVersion { get; set; } = string.Empty;
    public int Members { get; set; }
    public int Rows { get; set; }

    /// <summary>JSON: step name to its row count and the SHA-256 (hex) of its rows' text, sorted ordinally and joined by newlines.</summary>
    public string Manifest { get; set; } = string.Empty;

    public byte[] Payload { get; set; } = [];
}
