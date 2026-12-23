namespace Antiphon.Server.Domain.Entities;

// Independent retention. Pruning an operational task must leave its timing history intact.
public sealed class TaskTimingSummary
{
    public Guid TaskId { get; set; }
    public Guid? ProjectId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public int Revision { get; set; }
    public string Payload { get; set; } = "[]";
    public bool Truncated { get; set; }
    public long DroppedObservations { get; set; }
}
