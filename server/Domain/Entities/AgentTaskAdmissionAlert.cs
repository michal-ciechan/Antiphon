namespace Antiphon.Server.Domain.Entities;

/// <summary>Durable alert receipt for the most recent queue entry of a task.</summary>
public sealed class AgentTaskAdmissionAlert
{
    public Guid TaskId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public Guid EntryId { get; set; }
    public DateTime EnteredAt { get; set; }
    public int Attempt { get; set; }
}
