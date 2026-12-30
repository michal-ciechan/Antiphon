using System.Data;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="PublishedCardCompletion"/>'s mode gate and shadow record over an in-memory
/// <see cref="IPublishedCardCompletionStore"/> (CARD-1729 Phase 9). The proposal, the validation chain and the close
/// stay in PublishedCardCompletionTests on PostgreSQL; Phase9PublishedCardCompletionStoreTests covers the reads.
/// </summary>
[Category("Unit")]
public sealed class PublishedCardCompletionUnitTests
{
    [Test]
    public void The_completion_shares_only_its_store_context()
    {
        var store = new Store();
        var completion = Completion(store, new CardWorkTransitionSettings());

        completion.SharesContext(store.ContextIdentity).ShouldBeTrue();
        completion.SharesContext(new object()).ShouldBeFalse();
    }

    [Test]
    public async Task Disabled_and_shadow_modes_need_no_evidence_and_an_undefined_mode_is_refused()
    {
        var store = new Store();
        (await Completion(store, new() { PublishedClose = PublishedCloseMode.Disabled }).ModeAsync(default))
            .ShouldBe(PublishedCloseMode.Disabled);
        (await Completion(store, new() { PublishedClose = PublishedCloseMode.Shadow }).ModeAsync(default))
            .ShouldBe(PublishedCloseMode.Shadow);
        store.Calls.ShouldBeEmpty();

        (await Should.ThrowAsync<ConflictException>(() =>
                Completion(store, new() { PublishedClose = (PublishedCloseMode)42 }).ModeAsync(default)))
            .Code.ShouldBe("card_completion_mode_invalid");
    }

    [Test]
    public async Task Enabled_mode_counts_stored_adjudications_and_refuses_fewer_than_thirty()
    {
        var store = new Store();
        for (var i = 0; i < 29; i++)
            store.Shadows.Add(new CardCompletionShadowEvent
            {
                Id = Guid.NewGuid(), AcceptanceId = Guid.NewGuid(), OperationId = Guid.NewGuid(), ProposedClose = true,
                ExpectedClose = true, Adjudicator = "reviewer", AdjudicatedAt = DateTime.UtcNow.AddDays(-1),
            });

        var refused = await Should.ThrowAsync<ConflictException>(() =>
            Completion(store, new() { PublishedClose = PublishedCloseMode.Enabled }).ModeAsync(default));

        refused.Code.ShouldBe("card_completion_shadow_unqualified");
        store.Calls.ShouldBe(["shadows"]);
    }

    [Test]
    public async Task A_shadow_proposal_is_recorded_once_per_acceptance()
    {
        var store = new Store();
        var work = new CountingWork();
        var completion = Completion(store, new CardWorkTransitionSettings(), work);
        var acceptance = new CardCompletionAcceptance { Id = Guid.NewGuid(), CardId = Guid.NewGuid(), OperationId = Guid.NewGuid() };

        await completion.RecordShadowProposalAsync(acceptance, "operator", default);
        await completion.RecordShadowProposalAsync(acceptance, "operator", default);

        var shadow = store.Shadows.ShouldHaveSingleItem();
        shadow.AcceptanceId.ShouldBe(acceptance.Id);
        shadow.OperationId.ShouldBe(acceptance.OperationId!.Value);
        shadow.ProposedClose.ShouldBeTrue();
        shadow.Actor.ShouldBe("operator");
        work.Saves.ShouldBe(1);
    }

    private static PublishedCardCompletion Completion(Store store, CardWorkTransitionSettings settings, CountingWork? work = null) =>
        // The acceptance store, locks and review evidence are only reached by ProposeAsync and ValidateAsync.
        new(store, null!, null!, null!, work ?? new CountingWork(), Options.Create(settings), new LandDeliveryBoundary(),
            TimeProvider.System);

    private sealed class Store : IPublishedCardCompletionStore
    {
        public object ContextIdentity { get; } = new();
        public List<CardCompletionShadowEvent> Shadows { get; } = [];
        public List<string> Calls { get; } = [];

        public Task<CardCompletionAcceptance?> ReadAcceptanceAsync(Guid acceptanceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTaskLanding?> ReadLandingAsync(Guid? operationId, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<CardCompletionShadowEvent>> ListAdjudicatedShadowEventsAsync(CancellationToken ct)
        {
            Calls.Add("shadows");
            return Task.FromResult(Shadows.ToList());
        }

        public Task<bool> HasShadowEventAsync(Guid acceptanceId, CancellationToken ct) =>
            Task.FromResult(Shadows.Any(s => s.AcceptanceId == acceptanceId));

        public void AddShadowEvent(CardCompletionShadowEvent shadow) => Shadows.Add(shadow);

        public Task<StageOutcome?> ReadStageOutcomeAsync(Guid stageOutcomeId, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasOpenTaskAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ListSucceededSiblingCodeTaskIdsAsync(Guid cardId, Guid implementationTaskId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<AgentTaskLanding>> ListLandingsAsync(List<Guid> taskIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsOpenCompanionAsync(Guid companionId, Guid boardId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();
    }
}
