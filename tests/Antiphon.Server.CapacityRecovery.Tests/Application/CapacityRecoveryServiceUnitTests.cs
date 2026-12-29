using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CapacityRecoveryService"/> over an in-memory <see cref="ICapacityRecoveryStore"/> (CARD-1729 Phase 9): the
/// counted-slot claim takes its lock before it counts; a wave bump on a caller's store creates the provider row under
/// the provider lock, raises its floor and commits its own transaction; a deferral clears the granting provider and
/// saves once; a successful report turn progresses the wait and records the lifecycle incident only once. The many
/// PostgreSQL Capacity* classes cover the service end to end, and Phase9CapacityRecoveryStoreTests the store.
/// </summary>
[Category("Unit")]
public sealed class CapacityRecoveryServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 16, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task The_counted_slot_claim_locks_before_it_counts_and_refuses_at_the_limit()
    {
        var store = new FakeStore { ActiveLocalTasks = 2 };
        var service = Service(store);

        (await service.TryClaimCountedSlotAsync(store, 3, retainedReturn: false, default)).ShouldBeTrue();
        (await service.TryClaimCountedSlotAsync(store, 2, retainedReturn: false, default)).ShouldBeFalse();

        store.Calls.ShouldBe(["counted-lock", "count", "counted-lock", "count"]);
    }

    [Test]
    public async Task A_wave_bump_creates_the_provider_row_under_the_lock_and_commits_its_transaction()
    {
        var store = new FakeStore();
        var service = Service(store);
        var observed = Now.UtcDateTime.AddMinutes(-1);

        await service.BumpWaveOnAsync(store, AgentKind.Codex, observed, default);

        var state = store.States.ShouldHaveSingleItem();
        state.Kind.ShouldBe(AgentKind.Codex);
        state.WaveRevision.ShouldBe(1);
        state.NextAdmissionAt.ShouldBe(observed.AddSeconds(Math.Max(1, service.Settings.AdmissionIntervalSeconds)));
        store.Calls.ShouldBe(["begin", "lock:Codex", "state:Codex", "add-state", "save", "commit"]);
    }

    [Test]
    public async Task A_deferral_clears_the_granting_provider_and_saves_once()
    {
        var wait = new CapacityRecoveryWait { Id = Guid.NewGuid(), State = CapacityRecoveryWaitState.ActionPending, Version = 3 };
        var state = new CapacityRecoveryProviderState
        {
            Kind = AgentKind.ClaudeCode, GrantedWaitId = wait.Id, GrantedActionKey = "k", GrantedAt = Now.UtcDateTime,
        };
        var store = new FakeStore { Waits = { wait }, States = { state } };

        await Service(store).MarkDeferredAsync(wait.Id, "operator-paused", default);

        (wait.State, wait.OutcomeReason, wait.Version).ShouldBe((CapacityRecoveryWaitState.Deferred, "operator-paused", 4));
        (state.GrantedWaitId, state.GrantedActionKey, state.GrantedAt).ShouldBe((null, null, null));
        store.Work.Saves.ShouldBe(1);
    }

    [Test]
    public async Task A_report_turn_progresses_the_session_wait_and_records_the_incident_once()
    {
        var sessionId = Guid.NewGuid();
        var wait = new CapacityRecoveryWait
        {
            Id = Guid.NewGuid(), SessionId = sessionId, State = CapacityRecoveryWaitState.PromptConfirmed, Version = 1,
        };
        var store = new FakeStore { Waits = { wait } };
        var service = Service(store);

        await service.ObserveTranscriptAsync(sessionId, TranscriptKinds.TurnEnd, isApiError: false, default);
        wait.State = CapacityRecoveryWaitState.PromptConfirmed;
        await service.ObserveTranscriptAsync(sessionId, TranscriptKinds.TurnEnd, isApiError: false, default);

        wait.State.ShouldBe(CapacityRecoveryWaitState.Progressed);
        store.Incidents.ShouldHaveSingleItem().Kind.ShouldBe(AgentIncidentKind.CapacityRecovery);
        store.Work.Saves.ShouldBe(2);
        await service.ObserveTranscriptAsync(Guid.NewGuid(), TranscriptKinds.TurnEnd, isApiError: false, default);
        store.Work.Saves.ShouldBe(2);
    }

    private static CapacityRecoveryService Service(FakeStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICapacityRecoveryStore>(store);
        var provider = services.BuildServiceProvider();
        return new CapacityRecoveryService(
            provider.GetRequiredService<IServiceScopeFactory>(), new FakeTimeProvider(Now),
            Options.Create(new SupervisionSettings()), NullLogger<CapacityRecoveryService>.Instance);
    }

    private sealed class FakeStore : ICapacityRecoveryStore
    {
        public List<string> Calls { get; } = [];
        public List<CapacityRecoveryWait> Waits { get; } = [];
        public List<CapacityRecoveryProviderState> States { get; } = [];
        public List<AgentIncident> Incidents { get; } = [];
        public int ActiveLocalTasks { get; init; }
        public CountingWork Work { get; }

        public FakeStore() => Work = new CountingWork(Calls);

        IUnitOfWork ICapacityRecoveryStore.Work => Work;

        public IStandingSessionOwnershipStore StandingOwnership => throw Unexpected();

        public Task LockSupersedeRowsAsync(Guid taskId, CancellationToken ct) => throw Unexpected();

        public Task TakeProviderLockAsync(AgentKind kind, CancellationToken ct)
        {
            Calls.Add($"lock:{kind}");
            return Task.CompletedTask;
        }

        public Task TakeCountedTaskLockAsync(CancellationToken ct)
        {
            Calls.Add("counted-lock");
            return Task.CompletedTask;
        }

        public Task<int> CountActiveLocalTasksAsync(CancellationToken ct)
        {
            Calls.Add("count");
            return Task.FromResult(ActiveLocalTasks);
        }

        public Task<CapacityRecoveryProviderState?> FindProviderStateAsync(AgentKind kind, CancellationToken ct)
        {
            Calls.Add($"state:{kind}");
            return Task.FromResult(States.FirstOrDefault(s => s.Kind == kind));
        }

        public Task<CapacityRecoveryProviderState?> FindProviderStateGrantingAsync(Guid waitId, CancellationToken ct) =>
            Task.FromResult(States.FirstOrDefault(s => s.GrantedWaitId == waitId));

        public void AddProviderState(CapacityRecoveryProviderState state)
        {
            Calls.Add("add-state");
            States.Add(state);
        }

        public Task<CapacityRecoveryWait?> FindWaitAsync(Guid waitId, CancellationToken ct) =>
            Task.FromResult(Waits.FirstOrDefault(w => w.Id == waitId));

        public Task<CapacityRecoveryWait?> FindUnfinishedBySessionAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(Waits.FirstOrDefault(w => w.SessionId == sessionId
                && w.State is not (CapacityRecoveryWaitState.Progressed or CapacityRecoveryWaitState.Canceled
                    or CapacityRecoveryWaitState.Superseded or CapacityRecoveryWaitState.Exhausted)));

        public Task<bool> HasLifecycleIncidentAsync(string message, CapacityRecoveryWait wait, CancellationToken ct) =>
            Task.FromResult(Incidents.Any(i => i.Message == message && i.SessionId == wait.SessionId && i.AgentId == wait.AgentId));

        public void AddIncident(AgentIncident incident) => Incidents.Add(incident);

        private static NotSupportedException Unexpected() => new("not used by these cases");

        public Task<bool> TryTakeProviderLockAsync(AgentKind kind, CancellationToken ct) => throw Unexpected();
        public Task<bool> TryLockMessageNoWaitAsync(Guid messageId, CancellationToken ct) => throw Unexpected();
        public Task<bool> TryLockRowNoWaitAsync(string table, Guid id, CancellationToken ct) => throw Unexpected();
        public bool IsLockNotAvailable(Exception ex) => false;
        public bool IsSaveFailure(Exception ex) => false;
        public bool HasDirtyLaunchRows() => false;
        public Task ReloadAsync(object entity, CancellationToken ct) => Task.CompletedTask;
        public void Detach(object entity) => throw Unexpected();
        public Task<CapacityRecoveryWait?> FindWaitUntrackedAsync(Guid waitId, CancellationToken ct) => throw Unexpected();
        public Task<CapacityRecoveryWait?> FindUnfinishedByConsumerKeyAsync(string consumerKey, CancellationToken ct) => throw Unexpected();
        public Task<CapacityRecoveryWait> SingleUnfinishedByConsumerKeyAsync(string consumerKey, CancellationToken ct) => throw Unexpected();
        public Task<CapacityRecoveryWait?> FindCompatibilityCursorAsync(CancellationToken ct) => throw Unexpected();
        public void AddWait(CapacityRecoveryWait wait) => throw Unexpected();
        public Task<List<CapacityRecoveryWait>> ListGrantCandidatesAsync(AgentKind kind, DateTime now, int cap, int batch, CancellationToken ct) => throw Unexpected();
        public Task<List<CapacityRecoveryWait>> ListUnfinishedAgentWaitsAsync(Guid agentId, string key, AgentKind kind, CancellationToken ct) => throw Unexpected();
        public Task<List<CapacityRecoveryWait>> ListUnfinishedTaskWaitsAsync(Guid taskId, string key, AgentKind kind, CancellationToken ct) => throw Unexpected();
        public Task<List<AgentKind>> ListTaskWaitKindsAsync(Guid taskId, string key, CancellationToken ct) => throw Unexpected();
        public Task<List<CapacityRecoveryWait>> ListSupersedableTaskWaitsAsync(Guid taskId, string key, AgentKind kind, CancellationToken ct) => throw Unexpected();
        public Task<CapacityRecoveryWait?> FindAdmittedTaskWaitAsync(Guid taskId, string key, AgentKind kind, CancellationToken ct) => throw Unexpected();
        public Task<List<CapacityWaitKindRow>> ListOrphanCandidatesAsync(int batch, CancellationToken ct) => throw Unexpected();
        public Task<List<CapacityRecoveryWait>> ListOrphanedWaitsAsync(List<Guid> ids, CancellationToken ct) => throw Unexpected();
        public Task<AgentSession?> FindOrphanSessionAsync(CapacityRecoveryWait wait, CancellationToken ct) => throw Unexpected();
        public Task<AgentTask?> FindOrphanTaskAsync(CapacityRecoveryWait wait, CancellationToken ct) => throw Unexpected();
        public Task<List<CapacityWaitKindRow>> ListStalledAdmissionsAsync(DateTime cutoff, int batch, CancellationToken ct) => throw Unexpected();
        public Task<List<ModelAvailabilityHold>> ListPendingReleasesAsync(int batch, CancellationToken ct) => throw Unexpected();
        public Task<List<CapacityRecoveryWaitHold>> ListUnacknowledgedLinksAsync(List<Guid> holdIds, int batch, CancellationToken ct) => throw Unexpected();
        public Task<int> CountUnacknowledgedLinksAsync(Guid holdId, CancellationToken ct) => throw Unexpected();
        public Task<CapacityRecoveryWaitHold?> FindLinkAsync(Guid waitId, Guid holdId, CancellationToken ct) => throw Unexpected();
        public void AddLink(CapacityRecoveryWaitHold link) => throw Unexpected();
        public Task<ModelAvailabilityHold?> FindHoldAsync(Guid holdId, CancellationToken ct) => throw Unexpected();
        public Task<SessionQueuedMessage?> FindMessageAsync(Guid messageId, CancellationToken ct) => throw Unexpected();
        public Task<SessionQueuedMessage?> FindMessageUntrackedAsync(Guid messageId, CancellationToken ct) => throw Unexpected();
        public Task<SessionQueuedMessage?> FindOtherMessageWithActionKeyAsync(string actionKey, Guid messageId, CancellationToken ct) => throw Unexpected();
        public Task<List<SessionQueuedMessage>> ListMessagesWithActionKeyAsync(string actionKey, CancellationToken ct) => throw Unexpected();
        public Task<bool> SelectedMessageIsObsoleteAsync(Guid selected, Guid? sessionId, CapacityRecoveryWait wait, int cap, CancellationToken ct) => throw Unexpected();
        public Task<CapacitySelectedMessageRow?> FindSelectedMessageAsync(Guid selected, CancellationToken ct) => throw Unexpected();
        public Task<List<CapacityQueueDemandRow>> ListDeliverableDemandAsync(Guid sessionId, CapacityRecoveryWait wait, DateTime now, int cap, CancellationToken ct) => throw Unexpected();
        public Task<int> ClearObsoleteMessageSelectionAsync(Guid messageId, Guid waitId, string actionKey, Guid sessionId, int cap, CancellationToken ct) => throw Unexpected();
        public Task<int> FinishObsoleteSelectionAsync(CapacityRecoveryWait wait, int version, string actionKey, Guid messageId, int nextOrdinal, string nextKey, DateTime now, CapacityRecoveryWaitState nextState, string reason, DateTime? due, CancellationToken ct) => throw Unexpected();
        public Task<int> SupersedeStandingWaitAsync(CapacityRecoveryWait wait, int version, string actionKey, DateTime now, CancellationToken ct) => throw Unexpected();
        public Task<int> MarkQueueDemandLostAsync(CapacityRecoveryWait wait, DateTime now, CancellationToken ct) => throw Unexpected();
        public Task<List<CapacityObsoleteSelectionRow>> ListObsoleteQueueSelectionsAsync(int batch, int cap, CancellationToken ct) => throw Unexpected();
        public Task<List<CapacityStandingWaitRow>> ListStandingStartWaitsAsync(CancellationToken ct) => throw Unexpected();
        public Task<List<CapacityStandingAgentRow>> ListStandingAgentPointersAsync(HashSet<Guid> agentIds, CancellationToken ct) => throw Unexpected();
        public Task<Dictionary<Guid, CapacityStandingSessionRow>> ListStandingSessionsAsync(Dictionary<Guid, Guid> pointers, CancellationToken ct) => throw Unexpected();
        public Task<Agent?> FindAgentUntrackedAsync(Guid agentId, CancellationToken ct) => throw Unexpected();
        public Task<AgentSession?> FindSessionUntrackedAsync(Guid sessionId, CancellationToken ct) => throw Unexpected();
        public Task<AgentSession> GetSessionUntrackedAsync(Guid sessionId, CancellationToken ct) => throw Unexpected();
        public Task<DateTime> GetSessionStartedAtAsync(Guid sessionId, CancellationToken ct) => throw Unexpected();
        public Task<AgentTask?> FindTaskUntrackedAsync(Guid taskId, CancellationToken ct) => throw Unexpected();
        public Task<bool> HasRedeemableTaskAsync(Guid taskId, CancellationToken ct) => throw Unexpected();
        public Task<List<string>> ListCompatibilitySessionKeysAsync(CancellationToken ct) => throw Unexpected();
        public Task<List<string>> ListCompatibilityTaskKeysAsync(CancellationToken ct) => throw Unexpected();
        public Task<List<string>> ListCompatibilityAgentKeysAsync(CancellationToken ct) => throw Unexpected();
        public Task<ApiErrorRecovery?> FindCompatibilityWallAsync(Guid sessionId, CancellationToken ct) => throw Unexpected();
        public Task<bool> HasHeldQueueAsync(Guid sessionId, CancellationToken ct) => throw Unexpected();
    }

    private sealed class CountingWork(List<string> calls) : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true)
        {
            calls.Add("begin");
            return Task.FromResult<ITransactionScope>(new Scope(calls));
        }

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            calls.Add("save");
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new InvalidOperationException("no TrySave expected");

        public void Discard() { }

        private sealed class Scope(List<string> calls) : ITransactionScope
        {
            public bool Owned => true;
            public Task CommitAsync(CancellationToken ct) { calls.Add("commit"); return Task.CompletedTask; }
            public Task RollbackAsync(CancellationToken ct) { calls.Add("rollback"); return Task.CompletedTask; }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
