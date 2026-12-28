using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Application.Dtos;

namespace Antiphon.Server.Application.Interfaces;

public interface IWorktreeRemovalEvidence
{
    Task<AgentTaskLanding?> ReadAsync(Guid operationId, CancellationToken ct);
    Task<VerificationRemovalAuthority?> ReadVerificationAsync(WorktreeRemovalRequest request, CancellationToken ct)
        => Task.FromResult<VerificationRemovalAuthority?>(null);
    Task<bool> RecordVerificationRemovalStartAsync(WorktreeRemovalRequest request, CancellationToken ct)
        => Task.FromResult(false);
    Task<TaskWorktreeRetirement?> ReadRetirementAsync(Guid retirementId, CancellationToken ct)
        => Task.FromResult<TaskWorktreeRetirement?>(null);
    /// <summary>CARD-0665 D-4: the task row whose artifact pointers the ignored-content gate checks; null refuses.</summary>
    Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct)
        => Task.FromResult<AgentTask?>(null);
    /// <summary>CARD-2829: whether anyone could still claim what this creation left. It stays unless this is implemented.</summary>
    Task<UnclaimedCreationVerdict> ReadUnclaimedCreationAsync(WorktreeCreationRecord creation, CancellationToken ct)
        => Task.FromResult(new UnclaimedCreationVerdict(null, "creation_evidence_required"));
    /// <summary>A committed CardDone command, not an evidence-disposal flag.</summary>
    Task<bool> CanDisposeCardDoneAsync(WorktreeRemovalRequest request, CancellationToken ct)
        => Task.FromResult(false);
}
