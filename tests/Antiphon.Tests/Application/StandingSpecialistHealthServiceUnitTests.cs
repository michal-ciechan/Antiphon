using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class StandingSpecialistHealthServiceUnitTests
{
    [Test]
    public async Task Unqualified_owner_opens_one_unavailable_episode_without_failed_requests()
    {
        var owner = new Agent { Id = Guid.NewGuid(), AlwaysOn = true };
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var store = new SeededHealthStore(work, owner);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var service = new StandingSpecialistHealthService(store, work, new InMemoryRowLocks(work),
            Options.Create(new DelegationSettings()), clock, new MockEventBus(),
            NullLogger<StandingSpecialistHealthService>.Instance);

        await service.ReconcileOwnerAsync(owner.Id, default);
        var health = store.Health.Snapshot().Single();
        health.Status.ShouldBe(StandingSpecialistHealthStatus.Unavailable);
        health.ConsecutiveFailedRequests.ShouldBe(0);
        health.UnavailableSince.ShouldBe(clock.GetUtcNow().UtcDateTime);

        clock.Advance(TimeSpan.FromMinutes(1));
        await service.ReconcileOwnerAsync(owner.Id, default);
        store.Health.Snapshot().Single().UnavailableSince.ShouldBe(health.UnavailableSince);
        store.Incidents.Snapshot().Single().Kind.ShouldBe(AgentIncidentKind.StandingSpecialistHealth);
    }

    private sealed class SeededHealthStore : IStandingSpecialistHealthStore
    {
        private readonly InMemoryRows<Agent> _agents;
        private readonly StandingSpecialistCandidateState _candidate;
        private StandingSpecialistHealth? _pending;
        private AgentIncident? _incident;

        internal InMemoryRows<StandingSpecialistHealth> Health { get; }
        internal InMemoryRows<AgentIncident> Incidents { get; }

        public SeededHealthStore(InMemoryUnitOfWork work, Agent owner)
        {
            var db = work.Database;
            _agents = db.Table(new InMemoryRows<Agent>(a => a.Id), a => a.Id);
            _agents.Insert(owner);
            Health = db.Table(new InMemoryRows<StandingSpecialistHealth>(h => h.AgentId), h => h.AgentId);
            Incidents = db.Table(new InMemoryRows<AgentIncident>(i => i.Id), i => i.Id);
            _candidate = new StandingSpecialistCandidateState
            {
                Id = Guid.NewGuid(), AgentId = owner.Id, PhysicalAgentId = owner.Id,
                AgentKind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Low, ModelAlias = "haiku",
                Enabled = true, Status = StandingSpecialistCandidateStatus.Unqualified,
            };
            work.Participate(Flush, Discard);
        }

        public Task<Agent?> ReadOwnerAsync(Guid ownerId, CancellationToken ct) =>
            Task.FromResult(_agents.FirstOrDefault(a => a.Id == ownerId));

        public Task<StandingSpecialistHealth?> LoadHealthAsync(Guid ownerId, CancellationToken ct)
        {
            _pending = Health.FirstOrDefault(h => h.AgentId == ownerId);
            return Task.FromResult(_pending);
        }

        public void AddHealth(StandingSpecialistHealth row) => _pending = row;

        public void AddIncident(AgentIncident row) => _incident = row;

        public Task<List<Guid>> ListOwnerIdsAsync(CancellationToken ct) =>
            Task.FromResult(_agents.Snapshot().Select(a => a.Id).ToList());

        public Task<List<StandingSpecialistCandidateState>> ReadCandidatesAsync(Guid ownerId, CancellationToken ct) =>
            Task.FromResult<List<StandingSpecialistCandidateState>>(_candidate.AgentId == ownerId ? [_candidate] : []);

        public Task<StandingSpecialistRouting?> ReadRoutingAsync(Guid ownerId, CancellationToken ct) =>
            Task.FromResult<StandingSpecialistRouting?>(null);

        public Task<bool> IsSuspendedAsync(Guid ownerId, CancellationToken ct) => Task.FromResult(false);

        public Task<List<SpecialistRequest>> LoadCompletedChecksAsync(Guid ownerId, CancellationToken ct) =>
            Task.FromResult<List<SpecialistRequest>>([]);

        public Task<SpecialistAttempt?> ReadAttemptAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<List<AgentSession>> ReadSessionsAsync(Guid[] ids, CancellationToken ct) =>
            Task.FromResult<List<AgentSession>>([]);

        public Task<List<ModelAvailabilityHold>> ReadCurrentHoldsAsync(DateTime now, CancellationToken ct) =>
            Task.FromResult<List<ModelAvailabilityHold>>([]);

        public Task<HashSet<Guid>> ReadClosedSeatsAsync(CancellationToken ct) => Task.FromResult(new HashSet<Guid>());

        public Task<DateTime?> ReadOldestWorkAsync(Guid[] physicalIds, CancellationToken ct) => Task.FromResult<DateTime?>(null);

        private void Flush()
        {
            if (_pending is { } health && !Health.Update(health))
                Health.Insert(health);
            if (_incident is { } incident)
                Incidents.Insert(incident);
            Discard();
        }

        private void Discard()
        {
            _pending = null;
            _incident = null;
        }
    }
}
