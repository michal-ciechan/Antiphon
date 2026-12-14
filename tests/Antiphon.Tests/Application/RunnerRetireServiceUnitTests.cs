using System.Data;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Runner retirement decisions over an in-memory <see cref="IRunnerRetireStore"/> (CARD-1729 Phase 9). The phone-home
/// retire cycles (live client, inventory, lease) stay on PostgreSQL in RunnerRetireJobTests and
/// PhoneHomeRunnerRetirementCycleTests; Phase9RunnerRetireStoreTests covers the reads.
/// </summary>
[Category("Unit")]
public sealed class RunnerRetireServiceUnitTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Force_refuses_a_runner_that_is_not_draining_and_leaves_a_retired_one_alone()
    {
        var store = new Store();
        var work = new Work();
        var service = Build(store, work);

        var refused = await Should.ThrowAsync<ConflictException>(() => service.ForceAsync("server2", "why", default));
        refused.Code.ShouldBe(PhoneHomeProblemTypes.RunnerNotDraining);
        store.States.Add(new SessionRunnerState { RunnerId = "server2", Draining = true, RetiredAt = T0, RetireReason = "idle" });
        await service.ForceAsync("server2", "why", default);

        store.States[0].RetireReason.ShouldBe("idle");
        work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task Force_fails_the_bound_sessions_records_one_incident_and_stamps_the_row()
    {
        var store = new Store();
        var work = new Work();
        var clock = new FakeTimeProvider(T0);
        var first = new AgentSession { Id = Guid.NewGuid(), RunnerId = "server2", Status = SessionStatus.Running };
        var second = new AgentSession { Id = Guid.NewGuid(), RunnerId = "server2", Status = SessionStatus.Starting };
        store.Sessions.AddRange([first, second]);
        store.States.Add(new SessionRunnerState { RunnerId = "server2", Draining = true, DrainedAt = T0 });

        await Build(store, work, clock).ForceAsync("server2", "host lost", default);

        foreach (var session in new[] { first, second })
        {
            session.Status.ShouldBe(SessionStatus.Failed);
            session.FailureReason.ShouldBe("runner server2 retired by operator: host lost");
            session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
            session.EndedAt.ShouldBe(T0.UtcDateTime);
        }
        var incident = store.Incidents.ShouldHaveSingleItem();
        (incident.Kind, incident.SessionId, incident.Message)
            .ShouldBe((AgentIncidentKind.RunnerForceRetired, (Guid?)first.Id, "Runner server2 retired by operator: host lost"));
        store.States[0].RetiredAt.ShouldBe(T0);
        store.States[0].RetireReason.ShouldBe("forced:host lost");
        work.Saves.ShouldBe(2, "the failed sessions and the incident, then the stamp");
    }

    [Test]
    public async Task C2438_force_on_an_already_retired_runner_settles_its_stuck_Stopping_row_and_keeps_the_stamp()
    {
        var store = new Store();
        var work = new Work();
        var clock = new FakeTimeProvider(T0.AddHours(1));
        var stuck = new AgentSession { Id = Guid.NewGuid(), RunnerId = "server2-temp", Status = SessionStatus.Stopping };
        var finished = new AgentSession
        {
            Id = Guid.NewGuid(), RunnerId = "server2-temp", Status = SessionStatus.Stopped, EndedAt = T0.UtcDateTime,
        };
        store.Sessions.AddRange([stuck, finished]);
        store.States.Add(new SessionRunnerState
        {
            RunnerId = "server2-temp", Draining = true, DrainedAt = T0, RetiredAt = T0, RetireReason = "idle_disconnected",
        });

        await Build(store, work, clock).ForceAsync("server2-temp", "container exited", default);

        stuck.Status.ShouldBe(SessionStatus.Failed, "the retired runner can never confirm the kill");
        stuck.FailureReason.ShouldBe("runner server2-temp retired by operator: container exited");
        stuck.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        stuck.EndedAt.ShouldBe(T0.AddHours(1).UtcDateTime);
        (await store.HasBoundSessionAsync("server2-temp", default)).ShouldBeFalse("no bound work is left to count");
        finished.Status.ShouldBe(SessionStatus.Stopped);
        finished.EndedAt.ShouldBe(T0.UtcDateTime);
        var incident = store.Incidents.ShouldHaveSingleItem();
        (incident.Kind, incident.SessionId).ShouldBe((AgentIncidentKind.RunnerForceRetired, (Guid?)stuck.Id));
        store.States[0].RetiredAt.ShouldBe(T0, "the original retirement stamp stands");
        store.States[0].RetireReason.ShouldBe("idle_disconnected");
        work.Saves.ShouldBe(1, "the settled session and its incident only");
    }

    [Test]
    public async Task An_idle_retire_waits_for_the_minimum_drain_and_a_bound_session_clears_the_idle_observation()
    {
        var store = new Store();
        var work = new Work();
        var clock = new FakeTimeProvider(T0);
        var settings = new PhoneHomeRunnerSettings { RetireMinDrainSeconds = 60 };
        var row = new SessionRunnerState
        {
            RunnerId = "server2", Draining = true, RetireWhenIdle = true, DrainedAt = T0, IdleObservedAt = T0,
        };
        store.States.Add(row);
        store.Sessions.Add(new AgentSession { Id = Guid.NewGuid(), RunnerId = "server2", Status = SessionStatus.Running });
        var service = Build(store, work, clock, settings);

        (await service.RunAsync(default)).ShouldBe(0);
        row.IdleObservedAt.ShouldBe(T0, "inside the minimum drain nothing is read or changed");
        work.Saves.ShouldBe(0);

        clock.Advance(TimeSpan.FromSeconds(60));
        (await service.RunAsync(default)).ShouldBe(0);
        row.IdleObservedAt.ShouldBeNull();
        row.UpdatedAt.ShouldBe(T0.AddSeconds(60));
        row.RetiredAt.ShouldBeNull();
        work.Saves.ShouldBe(1);
    }

    private static RunnerRetireService Build(Store store, Work work, TimeProvider? clock = null, PhoneHomeRunnerSettings? settings = null) =>
        new(store, work, new Directory(), settings ?? new PhoneHomeRunnerSettings(), clock ?? new FakeTimeProvider(T0),
            NullLogger.Instance);

    private sealed class Store : IRunnerRetireStore
    {
        public List<SessionRunnerState> States { get; } = [];
        public List<AgentSession> Sessions { get; } = [];
        public List<AgentTask> Tasks { get; } = [];
        public List<AgentIncident> Incidents { get; } = [];

        public Task<List<SessionRunnerState>> ListRetiringAsync(CancellationToken ct) =>
            Task.FromResult(States.Where(row => row.Draining && row.RetireWhenIdle && row.RetiredAt == null).ToList());

        public Task<bool> HasBoundSessionAsync(string runnerId, CancellationToken ct) =>
            Task.FromResult(Bound(runnerId).Any());

        public Task<List<Guid>> ListQueuedUnboundTaskIdsAsync(string runnerId, CancellationToken ct) =>
            Task.FromResult(Tasks.Where(t => t.RunnerId == runnerId && t.Status == AgentTaskStatus.Queued && t.AgentSessionId == null)
                .Select(t => t.Id).ToList());

        public Task<SessionRunnerState?> FindStateAsync(string runnerId, CancellationToken ct) =>
            Task.FromResult(States.SingleOrDefault(s => s.RunnerId == runnerId));

        public Task<List<AgentSession>> ListBoundSessionsAsync(string runnerId, CancellationToken ct) =>
            Task.FromResult(Bound(runnerId).ToList());

        public void AddIncident(AgentIncident incident) => Incidents.Add(incident);

        private IEnumerable<AgentSession> Bound(string runnerId) =>
            Sessions.Where(s => s.RunnerId == runnerId && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed);
    }

    private sealed class Work : IUnitOfWork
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

    /// <summary>A directory with no phone-home side: no live client, no status, no mirroring.</summary>
    private sealed class Directory : ISessionRunnerDirectory
    {
        public IReadOnlyList<string> KnownRunnerIds => ["server2"];
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public int? DeclaredCapacity(string runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
    }
}
