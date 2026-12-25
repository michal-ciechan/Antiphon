using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ChannelReplyDispatcher"/> over an in-memory <see cref="IChannelReplyStore"/> resolved from each scope it
/// opens (CARD-1729 Phase 9): the pending count is one count of the session's open correlations; a trigger with no
/// completed turn boundary routes nowhere after one read; the stale sweep reads once with the TTL cutoff and no session
/// and abandons nothing when nothing is stale; a debt below both give-up bounds reads nothing, and an exhausted debt
/// whose trigger has no boundary and no late-confirmed rows is abandoned after the boundary read alone; the store's page
/// sizes equal the discovery and runtime-action page sizes they stand for. The Channel* classes keep the routing
/// scenarios on PostgreSQL through BridgeQueueHarness; Phase9ChannelReplyStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ChannelReplyDispatcherUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task The_pending_count_is_one_count_of_the_sessions_open_correlations()
    {
        var store = new FakeStore { OpenCount = 3 };
        var sessionId = Guid.NewGuid();

        (await Dispatcher(store).PendingCountAsync(sessionId)).ShouldBe(3);

        store.Calls.ShouldBe(["count:" + sessionId]);
    }

    [Test]
    public async Task A_trigger_without_a_completed_turn_routes_nowhere_after_one_read()
    {
        var store = new FakeStore();
        var sessionId = Guid.NewGuid();

        (await Dispatcher(store).ResolveActionRouteAsync(sessionId, 42, default)).ShouldBeNull();

        store.Calls.ShouldBe([$"boundary:{sessionId}:42"]);
    }

    [Test]
    public async Task The_stale_sweep_reads_once_with_the_ttl_cutoff_and_abandons_nothing_when_nothing_is_stale()
    {
        var store = new FakeStore();

        (await Dispatcher(store, new ChannelBridgeSettings { PendingReplyTtlMinutes = 30 })
            .SweepStaleCorrelationsAsync(default)).ShouldBe(0);

        store.Calls.ShouldBe([$"stale:{Now.AddMinutes(-30):O}:"]);
    }

    [Test]
    public async Task A_debt_below_both_bounds_reads_nothing_and_an_exhausted_bare_debt_reads_only_its_boundary()
    {
        var store = new FakeStore();
        var sessionId = Guid.NewGuid();
        var dispatcher = Dispatcher(store, new ChannelBridgeSettings { ReplyDebtGiveUpAttempts = 5, ReplyDebtGiveUpMinutes = 10 });

        (await dispatcher.TryAbandonExhaustedDebtAsync(sessionId, 7, [],
            new ChannelReplyDebtState(1, Now.AddMinutes(-1), null), default)).ShouldBeFalse();
        store.Calls.ShouldBeEmpty();

        (await dispatcher.TryAbandonExhaustedDebtAsync(sessionId, 7, [],
            new ChannelReplyDebtState(5, Now.AddMinutes(-1), "boom"), default)).ShouldBeTrue();
        store.Calls.ShouldBe([$"boundary:{sessionId}:7"]);
    }

    [Test]
    public void The_stores_page_sizes_equal_the_page_sizes_they_stand_for()
    {
        IChannelReplyStore.DiscoveryPageSize.ShouldBe(ChannelOutboundDiscoveryService.PageSize);
        IChannelReplyStore.ActionPageSize.ShouldBe(SessionRuntimeActionCoordinator.PageSize);
    }

    private static ChannelReplyDispatcher Dispatcher(FakeStore store, ChannelBridgeSettings? settings = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<IChannelReplyStore>(_ => store);
        return new ChannelReplyDispatcher(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new FakeAntiphonMessagingClient(), Options.Create(settings ?? new ChannelBridgeSettings()),
            new FakeTimeProvider(new DateTimeOffset(Now)), NullLogger<ChannelReplyDispatcher>.Instance);
    }

    private sealed class FakeStore : IChannelReplyStore
    {
        public int OpenCount { get; init; }
        public List<string> Calls { get; } = [];

        private Task<T> Call<T>(string name, T value)
        {
            Calls.Add(name);
            return Task.FromResult(value);
        }

        public IChannelOutboundTerminalTranscriptStore TerminalTranscript => throw new NotSupportedException();
        public IGrokRulesStore GrokRules => throw new NotSupportedException();
        public IChannelOutboundFailureStore Failures => throw new NotSupportedException();
        public IUnitOfWork Work => throw new NotSupportedException();

        public Task<int> CountOpenCorrelationsAsync(Guid sessionId, CancellationToken ct) => Call("count:" + sessionId, OpenCount);
        public Task<List<SessionQueuedMessage>> ListOpenCorrelationsAsync(Guid sessionId, Guid[] ids, CancellationToken ct) =>
            Call("open:" + string.Join(",", ids), new List<SessionQueuedMessage>());
        public Task<List<SessionQueuedMessage>> ListOpenCorrelationsInOrderAsync(Guid sessionId, IReadOnlyCollection<Guid> messageIds,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<List<SessionQueuedMessage>> ListOpenCorrelationsTrackedAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<SessionQueuedMessage>> ListStaleCorrelationsTrackedAsync(DateTime cutoff, Guid? sessionId, CancellationToken ct) =>
            Call($"stale:{cutoff:O}:{sessionId}", new List<SessionQueuedMessage>());
        public Task<bool> IsOpenCorrelationAsync(Guid messageId, CancellationToken ct) => throw new NotSupportedException();
        public Task SettleCorrelationsAsync(Guid[] ids, DateTime settledAt, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> FindNewestConversationKeyAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<SessionQueuedMessage>> ListChannelMatchCandidatesAsync(Guid sessionId, long promptSequence, DateTime? latestStart,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<List<SessionQueuedMessage>> ListMachineMatchCandidatesAsync(Guid sessionId, long promptSequence, DateTime? latestStart,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<List<SessionQueuedMessage>> ListUnsettledMachineRowsTrackedAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SessionQueuedMessage?> FindOriginalMachineContextAsync(Guid sessionId, long beforeSequence, DateTime injectionAt,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasOriginalMachineContextAsync(Guid sessionId, long beforeSequence, DateTime injectionAt, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task CloseDiscoveryAsync(Guid sourceId, long? next, DateTime? terminalGeneration, DateTime closedAt, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> IsSourceResolvedAsync(Guid sourceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<long?> FindActionBoundaryAsync(Guid sessionId, long triggerSequence, CancellationToken ct) =>
            Call($"boundary:{sessionId}:{triggerSequence}", (long?)null);
        public Task<TranscriptEntry?> FindOwningPromptAsync(Guid sessionId, long turnEndSequence, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<long?> FindNextTurnOpeningPromptSeqAsync(Guid sessionId, long promptSequence, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<long?> FindLatestApiErrorRecoveryStubAsync(Guid sessionId, long beforeSequence, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SessionQueuedMessage?> FindResumeContinueRowAsync(Guid sessionId, long promptSequence, CancellationToken ct) =>
            Task.FromResult<SessionQueuedMessage?>(null);
        public Task<long?> FindLastSequenceAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<long?> FindLastTurnEndSequenceAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<TranscriptEntry>> ListPromptPageAsync(Guid sessionId, long after, long through, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<TranscriptEntry>> ListPromptPageAsync(Guid sessionId, long after, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<long?> FindTurnEndAsync(Guid sessionId, long promptSequence, long? next, long through, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<long?> FindTurnEndAsync(Guid sessionId, long promptSequence, long? next, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<TranscriptEntry>> ListTurnEndsTrackedAsync(Guid sessionId, long promptSequence, long? next, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<TranscriptEntry>> ListPromptCandidatesTrackedAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<ChannelReplyTurnWindowRow>> ListTurnWindowAsync(Guid sessionId, long afterSequence, long? cap, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> HasApiErrorTurnEndAsync(Guid sessionId, long promptSequence, long? cap, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<TranscriptEntry?> FindLatestApiErrorTurnEndTrackedAsync(Guid sessionId, long promptSequence, long? cap,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> FindApiErrorAssistantTextAsync(Guid sessionId, string stubUuid, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ChannelReplyCatalogRow?> FindCatalogReplyHandleAsync(string provider, string externalId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ChatChannel?> FindChatChannelAsync(string provider, string externalId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> HasChatChannelAsync(string provider, string externalId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ChannelReplyEnvelopeRow>> ListInboundEnvelopesAsync(Guid[] inboundIds, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ListDurableRootIdsAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ChannelOutboundDelivery?> FindDeliveryAsync(Guid deliveryId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ChannelOutboundDelivery> GetDeliveryAsync(Guid deliveryId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<SessionQueuedMessage>> ListDeliveryMembersAsync(Guid deliveryId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<int> CountUncertainDirectMembersAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ChannelReplyDirectRootRow>> ListDirectReplyRootsAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<Guid[]> ListDirectReplyMemberIdsAsync(Guid sessionId, long? promptSequence, string? provider, string? conversationId,
            string? handle, long through, CancellationToken ct) => throw new NotSupportedException();
        public Task CloseDirectReplyTailAsync(Guid[] memberIds, long through, long? next, Guid sessionId, DateTime? terminalGeneration,
            DateTime closedAt, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask?> FindTaskTrackedAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasAttachmentsDroppedIncidentAsync(Guid sessionId, string failureReason, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<Guid?> FindSessionOwnerAgentIdAsync(string sessionIdText, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid?> FindChannelAgentIdAsync(string provider, string externalId, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
