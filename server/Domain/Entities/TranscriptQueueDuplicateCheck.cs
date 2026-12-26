namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #394. What the duplicate-queue-row retention pass knows about one ended session. It is kept in the database, so a
/// restart or a second server neither repeats the report nor searches a clean session again. It goes with its session.
/// </summary>
public sealed class TranscriptQueueDuplicateCheck
{
    public Guid AgentSessionId { get; set; }

    /// <summary>When copies were first found and only reported; null while none are waiting. The delete waits one sweep interval from here.</summary>
    public DateTime? ReportedAt { get; set; }

    /// <summary>How many copies that report counted.</summary>
    public int ReportedRows { get; set; }

    /// <summary>
    /// The session's highest sequence when a search last found no copies; null until then. A row above it means the session
    /// ran again, and it is searched again.
    /// </summary>
    public long? CleanThroughSequence { get; set; }

    public DateTime UpdatedAt { get; set; }
}
