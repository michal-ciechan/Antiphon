using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Composition;

internal sealed class CardCompletionReviewEvidence(AppDbContext db) : ICardCompletionReviewEvidence
{
    public Task<StageOutcome> RequireUsableAsync(Guid evidenceId, string sourceSha, AgentTask owner, CancellationToken ct) =>
        LandApproval.LoadUsableEvidenceAsync(new LandApprovalStore(db), evidenceId, sourceSha, owner, ct);
}
