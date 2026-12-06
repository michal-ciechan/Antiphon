using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class LandingProtocolAdmissionReader(AppDbContext db) : ILandingProtocolAdmissionReader
{
    public Task<TaskWorkspaceContext> ResolveWorkspaceAsync(AgentTask task, CancellationToken ct) =>
        new TaskWorkspaceContextResolver(new TaskWorkspaceContextStore(db), new EfUnitOfWork(db), new EfRowLocks(db)).ResolveAsync(task, ct);

    public Task<StageOutcome> LoadRecoveryEvidenceAsync(Guid evidenceId, string expectedSha, AgentTask source, LandRecoveryMode mode, CancellationToken ct) =>
        LandApproval.LoadRecoveryEvidenceAsync(new LandApprovalStore(db), evidenceId, expectedSha, source, ct, mode == LandRecoveryMode.AdoptReviewedSource
            ? LandApproval.EvidenceIdentity.AdoptionSource : LandApproval.EvidenceIdentity.RecoveryOwner);

    public Task<(string Code, string? Detail)?> RevalidateFinalVerificationAsync(Guid ownerId, Guid? evidenceId, string? expectedSha, CancellationToken ct) =>
        LandApproval.RevalidateFinalVerificationAsync(new LandApprovalStore(db), ownerId, evidenceId, expectedSha, ct);
}
