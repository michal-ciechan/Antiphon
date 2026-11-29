namespace Antiphon.Server.Domain.Entities;

/// <summary>Dispatch database faults for one queued task revision.</summary>
public sealed class AgentTaskAdmissionRetry
{
    public Guid TaskId { get; set; }
    public Guid Revision { get; set; }
    public int Attempts { get; set; }
    public DateTime FirstFaultAt { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public string? TerminalReason { get; set; }
    public Guid? WaitId { get; set; }
    public string? ActionKey { get; set; }
    public int? GrantVersion { get; set; }
}
