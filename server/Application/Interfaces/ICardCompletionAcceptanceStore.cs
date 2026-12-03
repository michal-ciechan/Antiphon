using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface ICardCompletionAcceptanceStore
{
    Task<Card?> ReadCardAsync(Guid cardId, bool includeBoard, CancellationToken ct);
    Task<CardCompletionAcceptance?> ReadLatestAsync(Guid cardId, CancellationToken ct);
    Task<CardWorkflowRun?> ReadWorkflowAsync(Guid runId, CancellationToken ct);
    Task<StageOutcome?> ReadEvidenceAsync(Guid evidenceId, CancellationToken ct);
    Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct);
    Task<AgentTaskLanding?> ReadPublicationAsync(Guid operationId, CancellationToken ct);
    Task<CardCompletionReceipt?> ReadReceiptAsync(Guid cardId, CancellationToken ct);
    void Add(CardCompletionAcceptance row);
}

public interface ICardCompletionReviewEvidence
{
    Task RequireUsableAsync(Guid evidenceId, string sourceSha, AgentTask owner, CancellationToken ct);
}
