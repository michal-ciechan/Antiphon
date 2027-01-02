namespace Antiphon.Server.Domain.Entities;

/// <summary>Minimal evidence from task and session retention. Neither deleted row is a foreign key.</summary>
public sealed class WorkerTaskEnd
{
    public Guid TaskId { get; set; }
    public Guid? AgentId { get; set; }
    public Guid? SessionId { get; set; }
    public DateTime? CompletedAt { get; set; }
    public bool WorkCleared { get; set; }

    /// <summary>Last activity or exit, whichever was later. Only session pruning can supply this proof.</summary>
    public DateTime? PrunedSessionLastActivityAt { get; set; }
}
