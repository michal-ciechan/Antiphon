using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface ILandingProtocolAdmissionReader
{
    Task<TaskWorkspaceContext> ResolveWorkspaceAsync(AgentTask task, CancellationToken ct);
    Task<StageOutcome> LoadRecoveryEvidenceAsync(Guid evidenceId, string expectedSha, AgentTask source, LandRecoveryMode mode, CancellationToken ct);
    Task<(string Code, string? Detail)?> RevalidateFinalVerificationAsync(Guid ownerId, Guid? evidenceId, string? expectedSha, CancellationToken ct);
}
