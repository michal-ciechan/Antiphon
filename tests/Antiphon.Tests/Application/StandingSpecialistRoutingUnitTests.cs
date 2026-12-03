using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class StandingSpecialistRoutingUnitTests
{
    [Test]
    public async Task Card0415_V09_revalidate_rejects_a_stale_revision()
    {
        var h = new Harness();
        var original = await h.PutAsync(null, h.Pairs);
        var updated = await h.PutAsync(original.ConcurrencyToken, h.Pairs);
        var error = await Should.ThrowAsync<ConflictException>(() => h.Service.RevalidateAsync(h.AgentId,
            new RevalidateStandingSpecialistRequest(original.ConcurrencyToken!.Value), default));
        error.Code.ShouldBe("specialist_routing_stale");
        (await h.GetAsync()).ConcurrencyToken.ShouldBe(updated.ConcurrencyToken);
    }

    [Test]
    [Arguments("empty")]
    [Arguments("too-many")]
    [Arguments("duplicate")]
    [Arguments("partial")]
    [Arguments("unsupported")]
    [Arguments("unknown-level")]
    [Arguments("wrong-head")]
    public async Task Card0415_V09_invalid_pairs_preserve_the_last_valid_revision(string defect)
    {
        var h = new Harness();
        var current = await h.PutAsync(null, h.Pairs);
        RoutingCandidate[] bad = defect switch
        {
            "empty" => [],
            "too-many" => [.. h.Pairs, new(AgentKind.ClaudeCode, AgentModelLevel.Low), new(AgentKind.Codex, AgentModelLevel.High)],
            "duplicate" => [h.Pairs[0], h.Pairs[0]],
            "partial" => [h.Pairs[0], new(null, AgentModelLevel.Low)],
            "unsupported" => [h.Pairs[0], new(AgentKind.Grok, AgentModelLevel.Low)],
            "unknown-level" => [h.Pairs[0], new(AgentKind.Codex, (AgentModelLevel)999)],
            _ => [h.Pairs[1], h.Pairs[0]],
        };
        await Should.ThrowAsync<ValidationException>(() => h.PutAsync(current.ConcurrencyToken, bad));
        var after = await h.GetAsync();
        after.ConcurrencyToken.ShouldBe(current.ConcurrencyToken);
        after.Candidates.ShouldBe(current.Candidates);
    }

    private sealed class Harness
    {
        public Guid AgentId { get; } = Guid.NewGuid();
        public StandingSpecialistRoutingService Service { get; }
        public RoutingCandidate[] Pairs { get; } =
            [new(AgentKind.ClaudeCode, AgentModelLevel.High), new(AgentKind.Codex, AgentModelLevel.Low)];

        public Harness()
        {
            var database = new InMemoryDatabase();
            var unit = database.OpenUnitOfWork();
            var store = new RoutingStore(unit);
            store.Agents.Insert(new Agent
            {
                Id = AgentId, Name = "routing fixture", Slug = CheckInterpreterProvisioner.DefaultSlug,
                Kind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.High, ModelId = "sonnet", AlwaysOn = true,
            });
            Service = new StandingSpecialistRoutingService(store, unit, new InMemorySetBasedWriter(database),
                Options.Create(new DelegationSettings()), TimeProvider.System, new MockEventBus(),
                NullLogger<StandingSpecialistRoutingService>.Instance);
        }

        public Task<StandingSpecialistRoutingDto> GetAsync() => Service.GetAsync(AgentId, default);
        public Task<StandingSpecialistRoutingDto> PutAsync(Guid? token, IReadOnlyList<RoutingCandidate> pairs) =>
            Service.PutAsync(AgentId, new PutStandingSpecialistRoutingRequest(token, true, pairs), default);
    }

    private sealed class RoutingStore : IStandingSpecialistRoutingStore
    {
        private readonly InMemoryRowLocks _locks;
        private readonly InMemoryRows<StandingSpecialistRouting> _routing;
        private readonly InMemoryRows<StandingSpecialistCandidateState> _candidates;
        private readonly List<Action> _pending = [];
        public InMemoryRows<Agent> Agents { get; }

        public RoutingStore(InMemoryUnitOfWork unit)
        {
            Agents = unit.Database.Table(new InMemoryRows<Agent>(a => a.Id), a => a.Id);
            _routing = unit.Database.Table(new InMemoryRows<StandingSpecialistRouting>(r => r.Id), r => r.Id);
            _candidates = unit.Database.Table(new InMemoryRows<StandingSpecialistCandidateState>(c => c.Id), c => c.Id);
            _locks = new InMemoryRowLocks(unit);
            unit.Participate(() =>
            {
                foreach (var write in _pending)
                    write();
                _pending.Clear();
            }, _pending.Clear);
        }

        public async Task<Agent?> ReadOwnerAsync(Guid agentId, bool locked, CancellationToken ct)
        {
            if (locked)
                await _locks.LockAsync<Agent>(agentId, ct);
            return Agents.FirstOrDefault(a => a.Id == agentId);
        }

        public Task<StandingSpecialistRouting?> ReadRoutingAsync(Guid agentId, CancellationToken ct) =>
            Task.FromResult(_routing.FirstOrDefault(r => r.AgentId == agentId));
        public Task<StandingSpecialistHealth?> ReadHealthAsync(Guid agentId, CancellationToken ct) =>
            Task.FromResult<StandingSpecialistHealth?>(null);
        public Task<List<StandingSpecialistCandidateState>> ReadCandidatesAsync(Guid agentId, CancellationToken ct) =>
            Task.FromResult(_candidates.Snapshot().Where(c => c.AgentId == agentId).ToList());
        public Task<List<StandingSpecialistCandidateState>> ReadEnabledCandidatesAsync(Guid agentId, CancellationToken ct) =>
            Task.FromResult(_candidates.Snapshot().Where(c => c.AgentId == agentId && c.Enabled).ToList());
        public Task<List<StandingSpecialistCandidateState>> ReadOrderedCandidatesAsync(Guid agentId, CancellationToken ct) =>
            Task.FromResult(_candidates.Snapshot().Where(c => c.AgentId == agentId)
                .OrderBy(c => c.DeclaredAt).ThenBy(c => c.Id).ToList());

        public void Add(StandingSpecialistRouting row) => _pending.Add(() => _routing.Insert(row));
        public void Add(StandingSpecialistCandidateState row) => _pending.Add(() => _candidates.Insert(row));
        public void Detach(StandingSpecialistRouting row) { }
        public void Detach(StandingSpecialistCandidateState row) { }
    }
}
