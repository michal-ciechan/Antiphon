namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// CARD-2395. One stored content identity for a null-uuid queue row. The primary key is the only
/// index. There is no foreign key and no payload: creating the table must not touch TranscriptEntries,
/// and a transcript delete must not remove the key that stops the next snapshot from inserting again.
/// </summary>
public sealed class TranscriptNullUuidIdentity
{
    public Guid AgentSessionId { get; set; }

    /// <summary>Lowercase SHA-256 hex of the sanitized queue event. 64 characters.</summary>
    public string Identity { get; set; } = string.Empty;
}
