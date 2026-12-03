using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class StandingSpecialistSeatUnitTests
{
    [Test]
    public async Task Card0415_V25_compatibility_adopts_typed_primary_without_changing_exact_identity()
    {
        var settings = new DelegationSettings { CheckInterpreterAgentSlug = "check-primary" };
        var database = new InMemoryDatabase();
        var owners = database.Table(new InMemoryRows<Agent>(a => a.Id), a => a.Id);
        var candidates = database.Table(new InMemoryRows<StandingSpecialistCandidateState>(c => c.Id), c => c.Id);
        var owner = new Agent
        {
            Id = Guid.NewGuid(), Slug = settings.CheckInterpreterAgentSlug, AlwaysOn = true,
            Kind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Low, ModelId = "claude-opus-4-6",
            WorkingDirectory = Path.GetTempPath(), PersistentSessionId = Guid.NewGuid().ToString("D"),
        };
        owners.Insert(owner);

        await ReconcileAsync();
        await ReconcileAsync();

        var reloaded = owners.Snapshot().Single();
        reloaded.StandingSpecialistOwnerId.ShouldBe(owner.Id);
        reloaded.ModelId.ShouldBe("claude-opus-4-6");
        reloaded.WorkingDirectory.ShouldBe(owner.WorkingDirectory);
        reloaded.PersistentSessionId.ShouldBe(owner.PersistentSessionId);
        var state = candidates.Snapshot().ShouldHaveSingleItem();
        state.PhysicalAgentId.ShouldBe(owner.Id);
        state.QualifiedAt.ShouldBeNull();
        state.Fingerprint.ShouldBeNull();
        state.CapabilityFingerprint.ShouldBeNull();

        Task ReconcileAsync()
        {
            var unit = database.OpenUnitOfWork();
            return new StandingSpecialistSeatService(new OwnerStore(unit, owners, candidates), unit,
                new InMemoryRowLocks(unit), new InMemorySetBasedWriter(database),
                Options.Create(settings), TimeProvider.System, new UnusedRuntime())
                .ReconcileOwnerAsync(owner.Id, default);
        }
    }

    // Only the single-owner path is exercised. Sweep and start-barrier behavior
    // continue to use the SQL-backed runtime and integration test host.
    private sealed class OwnerStore : IStandingSpecialistSeatStore
    {
        private readonly InMemoryRows<Agent> _owners;
        private readonly InMemoryRows<StandingSpecialistCandidateState> _candidates;
        private Agent? _owner;
        private readonly List<StandingSpecialistCandidateState> _tracked = [];

        public OwnerStore(InMemoryUnitOfWork unit, InMemoryRows<Agent> owners,
            InMemoryRows<StandingSpecialistCandidateState> candidates)
        {
            _owners = owners;
            _candidates = candidates;
            unit.Participate(Flush, Discard);
        }

        private void Flush()
        {
            if (_owner is { } owner)
                _owners.Update(owner);
            foreach (var candidate in _tracked)
                if (!_candidates.Update(candidate))
                    _candidates.Insert(candidate);
        }

        private void Discard()
        {
            _owner = null;
            _tracked.Clear();
        }

        public Task<Agent> ReadTrackedOwnerAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(_owner = _owners.Snapshot().Single(a => a.Id == id));

        public Task<StandingSpecialistRouting?> FindRoutingAsync(Guid ownerId, CancellationToken ct) =>
            Task.FromResult<StandingSpecialistRouting?>(null);

        public Task<List<StandingSpecialistCandidateState>> ReadTrackedCandidatesAsync(Guid ownerId, CancellationToken ct)
        {
            _tracked.AddRange(_candidates.Snapshot().Where(c => c.AgentId == ownerId));
            return Task.FromResult(_tracked.ToList());
        }

        public void AddCandidate(StandingSpecialistCandidateState candidate) => _tracked.Add(candidate);
        public void AddAgent(Agent agent) => throw new NotSupportedException();
        public Task<List<Agent>> ReadOwnersAsync(string compatibilitySlug, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Agent>> ReadAlternatesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Agent?> FindOwnerAsync(Guid? id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasEnabledRoutingAsync(Guid ownerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasEnabledCandidateAsync(Guid seatId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasOwnedWorkAsync(Guid seatId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasRunningSessionAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class UnusedRuntime : IStandingSpecialistSeatRuntime
    {
        public Task<string?> StartRefusalAsync(Agent seat, DelegationSettings settings, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> CatchUpAndIsWorkingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task KillAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    }
}
