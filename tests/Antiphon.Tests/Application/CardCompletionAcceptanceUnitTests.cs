using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class CardCompletionAcceptanceUnitTests
{
    [Test]
    [Arguments("implementation_owner_mismatch")]
    [Arguments("publication_incomplete")]
    [Arguments("publication_unconfirmed")]
    public async Task Refused_coordinates_do_not_append_acceptance(string reason)
    {
        var database = new InMemoryDatabase();
        var unit = database.OpenUnitOfWork();
        var store = new AcceptanceStore(unit);
        var card = new Card
        {
            Id = Guid.NewGuid(), Board = new Board(), ConcurrencyToken = Guid.NewGuid(), Status = CardStatus.Review,
        };
        var owner = new AgentTask
        {
            Id = Guid.NewGuid(), CardId = card.Id, ProjectId = card.Board.ProjectId,
            Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            Status = AgentTaskStatus.Succeeded, RepoPath = "repo", WorktreeBranch = "source",
        };
        var review = new AgentTask { Id = Guid.NewGuid() };
        var evidence = new StageOutcome { Id = Guid.NewGuid(), StageTaskId = review.Id };
        var operation = new AgentTaskLanding { Id = Guid.NewGuid(), TaskId = owner.Id };
        var sha = new string('a', 40);
        var request = new WriteCardCompletionAcceptanceRequest(0, card.ConcurrencyToken, null, null, null, null,
            owner.Id, owner.RepoPath!, "refs/heads/source", sha, evidence.Id, operation.Id, sha,
            "policy", "decision", [], [], null, new(false, null, owner.Id, null), true);
        if (reason == "implementation_owner_mismatch")
            owner.Role = AgentTaskRole.Plan;
        if (reason == "publication_incomplete")
            request = request with { LandedSha = null };
        store.Cards.Insert(card);
        store.Tasks.Insert(owner);
        store.Tasks.Insert(review);
        store.Evidence = evidence;
        store.Operation = operation;
        var service = new CardCompletionAcceptanceService(store, unit, new InMemoryRowLocks(unit),
            new ApprovedReview(), TimeProvider.System);

        var failure = await Should.ThrowAsync<ConflictException>(
            () => service.WriteAsync(card.Id, request, "operator", default));

        failure.Code.ShouldBe("card_completion_" + reason);
        (await service.GetAsync(card.Id, default)).Acceptance.ShouldBeNull();
        unit.InTransaction.ShouldBeFalse();
    }

    private sealed class ApprovedReview : ICardCompletionReviewEvidence
    {
        public Task<StageOutcome> RequireUsableAsync(Guid evidenceId, string sourceSha, AgentTask owner, CancellationToken ct) =>
            Task.FromResult(new StageOutcome { Id = evidenceId });
    }

    private sealed class AcceptanceStore : ICardCompletionAcceptanceStore
    {
        private readonly InMemoryRows<CardCompletionAcceptance> _acceptances;
        private CardCompletionAcceptance? _pending;
        public InMemoryRows<Card> Cards { get; }
        public InMemoryRows<AgentTask> Tasks { get; }
        public StageOutcome? Evidence { get; set; }
        public AgentTaskLanding? Operation { get; set; }

        public AcceptanceStore(InMemoryUnitOfWork unit)
        {
            Cards = unit.Database.Table(new InMemoryRows<Card>(c => c.Id), c => c.Id);
            Tasks = unit.Database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);
            _acceptances = unit.Database.Table(new InMemoryRows<CardCompletionAcceptance>(a => a.Id), a => a.Id);
            unit.Participate(() =>
            {
                if (_pending is { } row)
                    _acceptances.Insert(row);
                _pending = null;
            }, () => _pending = null);
        }

        public Task<Card?> ReadCardAsync(Guid cardId, bool includeBoard, CancellationToken ct) =>
            Task.FromResult(Cards.FirstOrDefault(c => c.Id == cardId));
        public Task<CardCompletionAcceptance?> ReadLatestAsync(Guid cardId, CancellationToken ct) =>
            Task.FromResult(_acceptances.Snapshot().Where(a => a.CardId == cardId).MaxBy(a => a.Revision));
        public Task<CardWorkflowRun?> ReadWorkflowAsync(Guid runId, CancellationToken ct) =>
            Task.FromException<CardWorkflowRun?>(new NotSupportedException("This fixture seeds cards without workflow runs."));
        public Task<StageOutcome?> ReadEvidenceAsync(Guid evidenceId, CancellationToken ct) =>
            Task.FromResult(Evidence?.Id == evidenceId ? Evidence : null);
        public Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(Tasks.FirstOrDefault(t => t.Id == taskId));
        public Task<AgentTaskLanding?> ReadPublicationAsync(Guid operationId, CancellationToken ct) =>
            Task.FromResult(Operation?.Id == operationId ? Operation : null);
        public Task<CardCompletionReceipt?> ReadReceiptAsync(Guid cardId, CancellationToken ct) =>
            Task.FromResult<CardCompletionReceipt?>(null);
        public void Add(CardCompletionAcceptance row) => _pending = row;
    }
}
