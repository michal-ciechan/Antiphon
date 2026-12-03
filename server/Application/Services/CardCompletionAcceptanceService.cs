using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>Append-only acceptance authority. Writers serialize with close and task admission.</summary>
public sealed class CardCompletionAcceptanceService(ICardCompletionAcceptanceStore store, IUnitOfWork unitOfWork,
    IRowLocks rowLocks, ICardCompletionReviewEvidence reviewEvidence, TimeProvider clock)
{
    public async Task<CardCompletionAcceptance> WriteAsync(Guid cardId, WriteCardCompletionAcceptanceRequest request,
        string actor, CancellationToken ct)
    {
        RequireActor(actor);
        if (request.ExpectedRevision < 0 || request.ExpectedCardToken == Guid.Empty
            || string.IsNullOrWhiteSpace(request.PolicyRevision) || request.PolicyRevision.Length > 200
            || string.IsNullOrWhiteSpace(request.DecisionRevision) || request.DecisionRevision.Length > 200
            || request.AcceptanceItems is null || request.DeploymentItems is null || request.Companion is null)
            throw new ValidationException("acceptance", "Explicit revision, policy, decision and obligation sets are required.");
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await rowLocks.LockAsync<Card>(cardId, ct);
        var card = await store.ReadCardAsync(cardId, includeBoard: true, ct)
            ?? throw new NotFoundException(nameof(Card), cardId);
        if (card.ConcurrencyToken != request.ExpectedCardToken) throw Refuse("card_changed");
        if (card.ArchivedAt is not null || card.Status is CardStatus.Done or CardStatus.Canceled) throw Refuse("card_ineligible");
        await RequireWorkflowAsync(store, rowLocks, card, request.WorkflowRunId, request.PipelineDefinitionRevisionId,
            request.CurrentStageId, request.WorkflowUpdatedAt, ct);
        var latest = await store.ReadLatestAsync(cardId, ct);
        if ((latest?.Revision ?? 0) != request.ExpectedRevision) throw Refuse("acceptance_changed");
        var evidence = await store.ReadEvidenceAsync(request.ReviewEvidenceId, ct)
            ?? throw Refuse("review_missing");
        if (evidence.StageTaskId is not Guid reviewId) throw Refuse("review_missing");
        await ReviewEvidenceRecoveryService.LockTasksAsync(rowLocks, [request.ImplementationTaskId, reviewId], ct);
        var owner = await store.ReadTaskAsync(request.ImplementationTaskId, ct);
        RequireOwner(card, owner, request.RepositoryPath, request.SourceRef);
        await reviewEvidence.RequireUsableAsync(request.ReviewEvidenceId, request.ReviewedSourceSha, owner!, ct);
        if ((request.OperationId is null) != (request.LandedSha is null)) throw Refuse("publication_incomplete");
        if (request.OperationId is Guid operationId)
        {
            var operation = await store.ReadPublicationAsync(operationId, ct);
            RequirePublication(operation, owner!, request.ReviewEvidenceId, request.ReviewedSourceSha, request.LandedSha);
        }
        var instant = clock.GetUtcNow().UtcDateTime;
        // PostgreSQL timestamps have microsecond precision; JSON item stamps must round-trip identically.
        var now = new DateTime(instant.Ticks - instant.Ticks % 10, DateTimeKind.Utc);
        CompletionItem[] Stamp(IReadOnlyList<CompletionItem> items)
        {
            if (items.Count > 100 || items.Any(i => i is null || string.IsNullOrWhiteSpace(i.Id) || i.Id.Length > 200
                    || !Enum.IsDefined(i.State) || i.State == CompletionItemState.Satisfied && !Digest(i.EvidenceDigest))
                || items.Select(i => i.Id).Distinct(StringComparer.Ordinal).Count() != items.Count)
                throw new ValidationException("items", "Bounded unique items, explicit states and SHA-256 evidence for satisfied items are required.");
            return items.Select(i => i with { Actor = actor, RecordedAt = now }).ToArray();
        }
        var empty = request.EmptyObligationsDecision;
        if (empty is not null && (string.IsNullOrWhiteSpace(empty.Category) || string.IsNullOrWhiteSpace(empty.Reason)
            || empty.Category.Length > 200 || empty.Reason.Length > 2000))
            throw new ValidationException("emptyObligationsDecision", "An explicit bounded category decision is required.");
        var row = new CardCompletionAcceptance
        {
            Id = Guid.NewGuid(), CardId = cardId, BoardId = card.BoardId, ProjectId = card.Board.ProjectId,
            Revision = request.ExpectedRevision + 1, ExpectedCardToken = request.ExpectedCardToken,
            WorkflowRunId = request.WorkflowRunId, PipelineDefinitionRevisionId = request.PipelineDefinitionRevisionId,
            CurrentStageId = request.CurrentStageId, WorkflowUpdatedAt = request.WorkflowUpdatedAt,
            ImplementationTaskId = request.ImplementationTaskId, RepositoryPath = request.RepositoryPath,
            SourceRef = request.SourceRef, ReviewedSourceSha = request.ReviewedSourceSha, ReviewEvidenceId = request.ReviewEvidenceId,
            OperationId = request.OperationId, LandedSha = request.LandedSha, PolicyRevision = request.PolicyRevision,
            DecisionRevision = request.DecisionRevision, AcceptanceItemsJson = JsonSerializer.Serialize(Stamp(request.AcceptanceItems)),
            DeploymentItemsJson = JsonSerializer.Serialize(Stamp(request.DeploymentItems)),
            EmptyObligationsDecisionJson = empty is null ? null : JsonSerializer.Serialize(empty with { Actor = actor, RecordedAt = now }),
            CompanionObligationJson = JsonSerializer.Serialize(request.Companion), ReadyForRelease = request.ReadyForRelease,
            Actor = actor, RecordedAt = now,
        };
        store.Add(row);
        await unitOfWork.SaveAsync(ct);
        await tx.CommitAsync(ct);
        return row;
    }

    public async Task<CardCompletionView> GetAsync(Guid cardId, CancellationToken ct)
    {
        var card = await store.ReadCardAsync(cardId, includeBoard: false, ct)
            ?? throw new NotFoundException(nameof(Card), cardId);
        var row = await store.ReadLatestAsync(cardId, ct);
        var receipt = await store.ReadReceiptAsync(cardId, ct);
        return new(row, row is { ReadyForRelease: true } && card.Status == CardStatus.Review
            && card.ConcurrencyToken == row.ExpectedCardToken ? "ready for release" : null, receipt);
    }

    internal static async Task RequireWorkflowAsync(ICardCompletionAcceptanceStore store, IRowLocks rowLocks,
        Card card, Guid? runId, Guid? definition, Guid? stage, DateTime? updated, CancellationToken ct)
    {
        if (card.ActiveWorkflowRunId != runId) throw Refuse("workflow_changed");
        if (runId is Guid id)
        {
            await rowLocks.LockAsync<CardWorkflowRun>(id, ct);
            var run = await store.ReadWorkflowAsync(id, ct);
            if (run is null || run.CardId != card.Id || run.PipelineDefinitionRevisionId != definition
                || run.CurrentStageId != stage || run.UpdatedAt != updated) throw Refuse("workflow_changed");
        }
        else if (definition is not null || stage is not null || updated is not null) throw Refuse("workflow_changed");
    }
    internal static void RequireOwner(Card card, AgentTask? owner, string repository, string sourceRef)
    {
        if (owner is null || owner.Role != AgentTaskRole.Code || owner.Workspace != WorkspaceMode.Worktree
            || owner.Status != AgentTaskStatus.Succeeded || owner.CardId != card.Id || owner.ProjectId != card.Board.ProjectId
            || owner.RepoPath != repository || ReviewEvidenceBindingService.FullRef(owner.WorktreeBranch) != sourceRef)
            throw Refuse("implementation_owner_mismatch");
    }
    internal static void RequirePublication(AgentTaskLanding? operation, AgentTask owner, Guid review, string source, string? landed)
    {
        if (operation is null || !new AgentTaskLandingState().HasPublication(operation)
            || operation.TaskId != owner.Id || operation.RepositoryPath != owner.RepoPath
            || operation.SourceFullRef != ReviewEvidenceBindingService.FullRef(owner.WorktreeBranch)
            || operation.OriginalSourceSha != source || operation.ReviewEvidenceId != review
            || operation.VerifiedSourceSha != landed) throw Refuse("publication_unconfirmed");
    }
    internal static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    internal static void RequireActor(string actor)
    {
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 200) throw new ValidationException("actor", "Authenticated actor is required.");
    }
    internal static ConflictException Refuse(string code) => new("Published card completion refused: " + code, "card_completion_" + code);
}
