using System.Data;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="RoutingPinService"/>'s reads, lazy expiry and writes over an in-memory <see cref="IRoutingPinStore"/>
/// (CARD-1729 Phase 9). The create-time resolution stays in the RoutingPinCandidate* and Complexity* classes;
/// Phase9RoutingPinStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class RoutingPinServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 8, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task FindActive_skips_specialists_and_clears_expired_rows_in_one_save()
    {
        var world = new World();
        (await world.Service.FindActiveAsync(null, AgentTaskRole.Check, default)).ShouldBeNull();
        world.Store.Grains.ShouldBeEmpty();

        var cardId = Guid.NewGuid();
        var expired = world.Pin(cardId, AgentTaskRole.Code, notAfter: Now.UtcDateTime);
        var live = world.Pin(cardId, AgentTaskRole.Code);
        var found = await world.Service.FindActiveAsync(cardId, AgentTaskRole.Code, default);

        found.ShouldBeSameAs(live);
        expired.ClearedAt.ShouldBe(Now.UtcDateTime);
        world.Work.Saves.ShouldBe(1);
        world.Store.Grains.ShouldBe([(cardId, AgentTaskRole.Code)]);
    }

    [Test]
    public async Task Clear_is_false_for_a_missing_pin_idempotent_for_a_cleared_one_and_saves_once_otherwise()
    {
        var world = new World();
        (await world.Service.ClearAsync(Guid.NewGuid(), default)).ShouldBeFalse();

        var pin = world.Pin(null, AgentTaskRole.Plan);
        (await world.Service.ClearAsync(pin.Id, default)).ShouldBeTrue();
        pin.ClearedAt.ShouldBe(Now.UtcDateTime);
        (await world.Service.ClearAsync(pin.Id, default)).ShouldBeTrue();
        world.Work.Saves.ShouldBe(1);
    }

    [Test]
    public async Task An_automatic_upsert_never_replaces_a_human_pin_and_a_human_one_does()
    {
        var world = new World();
        var human = world.Pin(null, AgentTaskRole.Code);
        human.Provenance = RoutingPinProvenance.Human;
        human.Reason = "operator";

        var refused = await Should.ThrowAsync<ConflictException>(() => world.Service.UpsertAsync(
            new PutRoutingPinRequest(AgentTaskRole.Code, AgentKind: AgentKind.ClaudeCode, Reason: "auto"), null, default));
        refused.Code.ShouldBe(RoutingPinService.HumanOverwriteCode);
        world.Work.Saves.ShouldBe(0);

        var dto = await world.Service.UpsertAsync(new PutRoutingPinRequest(AgentTaskRole.Code,
            Provenance: RoutingPinProvenance.Human, AgentKind: AgentKind.ClaudeCode, Reason: "  replaced  "), null, default);
        dto.Id.ShouldBe(human.Id);
        human.Reason.ShouldBe("replaced");
        human.AgentKind.ShouldBe(AgentKind.ClaudeCode);
        world.Store.Pins.Count.ShouldBe(1);
        world.Work.Saves.ShouldBe(1);
    }

    [Test]
    public async Task An_upsert_adds_a_new_card_pin_and_refuses_a_missing_agent_a_pool_delegate_and_a_missing_card()
    {
        var world = new World();
        var cardId = Guid.NewGuid();
        world.Store.Cards[cardId] = "CARD-0305";

        var dto = await world.Service.UpsertAsync(new PutRoutingPinRequest(AgentTaskRole.Plan, Card: cardId.ToString(),
            AgentKind: AgentKind.ClaudeCode), Guid.NewGuid(), default);
        var added = world.Store.Pins.ShouldHaveSingleItem();
        added.CardId.ShouldBe(cardId);
        added.Reason.ShouldBe("routing pin");
        dto.CardIdentifier.ShouldBe("CARD-0305");
        world.Work.Saves.ShouldBe(1);

        var pool = Guid.NewGuid();
        world.Store.Agents[pool] = new RoutingPinAgent(pool, "pooled", true);
        (await Should.ThrowAsync<ValidationException>(() => world.Service.UpsertAsync(
            new PutRoutingPinRequest(AgentTaskRole.Plan, AgentId: pool), null, default))).Errors.Values.SelectMany(e => e).ShouldContain(e => e.Contains("pool delegate"));
        (await Should.ThrowAsync<ValidationException>(() => world.Service.UpsertAsync(
            new PutRoutingPinRequest(AgentTaskRole.Plan, AgentId: Guid.NewGuid()), null, default))).Errors.Values.SelectMany(e => e).ShouldContain(e => e.Contains("No agent"));
        (await Should.ThrowAsync<ValidationException>(() => world.Service.UpsertAsync(
            new PutRoutingPinRequest(AgentTaskRole.Plan, Card: Guid.NewGuid().ToString()), null, default))).Errors.Values.SelectMany(e => e).ShouldContain(e => e.Contains("No card"));
        world.Work.Saves.ShouldBe(1);
    }

    [Test]
    public async Task List_expires_first_then_reads_with_the_card_filter_and_names_the_cards()
    {
        var world = new World();
        var cardId = Guid.NewGuid();
        world.Store.Cards[cardId] = "CARD-0042";
        world.Store.Identifiers["CARD-0042"] = cardId;
        var expired = world.Pin(null, AgentTaskRole.Code, notAfter: Now.UtcDateTime.AddMinutes(-1));
        world.Pin(cardId, AgentTaskRole.Code);

        var list = await world.Service.ListAsync("CARD-42", AgentTaskRole.Code, default);

        expired.ClearedAt.ShouldBe(Now.UtcDateTime);
        world.Work.Saves.ShouldBe(1);
        world.Store.Resolved.ShouldBe(["CARD-0042"]);
        world.Store.Listed.ShouldBe([(cardId, AgentTaskRole.Code)]);
        list.ShouldHaveSingleItem().CardIdentifier.ShouldBe("CARD-0042");
    }

    private sealed class World
    {
        public Store Store { get; } = new();
        public CountingWork Work { get; } = new();
        public RoutingPinService Service { get; }

        public World() => Service = new RoutingPinService(Store, Work, new FakeTimeProvider(Now), NullLogger<RoutingPinService>.Instance);

        public RoutingPin Pin(Guid? cardId, AgentTaskRole role, DateTime? notAfter = null)
        {
            var pin = new RoutingPin
            {
                Id = Guid.NewGuid(), CardId = cardId, Role = role, NotAfter = notAfter, Reason = "pin",
                CreatedAt = Now.UtcDateTime.AddHours(-1), UpdatedAt = Now.UtcDateTime.AddHours(-1),
            };
            Store.Pins.Add(pin);
            return pin;
        }
    }

    private sealed class Store : IRoutingPinStore
    {
        public List<RoutingPin> Pins { get; } = [];
        public Dictionary<Guid, RoutingPinAgent> Agents { get; } = [];
        public Dictionary<Guid, string> Cards { get; } = [];
        public Dictionary<string, Guid> Identifiers { get; } = [];
        public List<(Guid?, AgentTaskRole)> Grains { get; } = [];
        public List<(Guid?, AgentTaskRole?)> Listed { get; } = [];
        public List<string> Resolved { get; } = [];

        public Task<List<RoutingPin>> ListActiveForGrainAsync(Guid? cardId, AgentTaskRole role, CancellationToken ct)
        {
            Grains.Add((cardId, role));
            return Task.FromResult(Pins.Where(p => p.ClearedAt == null && p.Role == role && p.CardId == cardId).ToList());
        }

        public Task<List<RoutingPin>> ListActiveAsync(Guid? cardId, AgentTaskRole? role, CancellationToken ct)
        {
            Listed.Add((cardId, role));
            return Task.FromResult(Pins.Where(p => p.ClearedAt == null
                && (cardId is null || p.CardId == cardId || p.CardId == null)
                && (role is null || p.Role == role)).ToList());
        }

        public Task<RoutingPin?> FindForScheduledAdmissionAsync(Guid? cardId, AgentTaskRole role, DateTime now, CancellationToken ct) =>
            Task.FromResult(Pins.Where(p => p.Role == role && p.ClearedAt == null
                && (p.CardId == null || p.CardId == cardId)
                && (p.NotAfter == null || p.NotAfter > now))
                .OrderBy(p => p.CardId.HasValue)
                .FirstOrDefault());

        public Task<List<RoutingPin>> ListExpiredAsync(DateTime now, CancellationToken ct) =>
            Task.FromResult(Pins.Where(p => p.ClearedAt == null && p.NotAfter != null && p.NotAfter <= now).ToList());

        public Task<RoutingPin?> FindAsync(Guid id, CancellationToken ct) => Task.FromResult(Pins.FirstOrDefault(p => p.Id == id));

        public void Add(RoutingPin pin) => Pins.Add(pin);

        public Task<RoutingPinAgent?> ReadAgentAsync(Guid agentId, CancellationToken ct) => Task.FromResult(Agents.GetValueOrDefault(agentId));

        public Task<bool> CardExistsAsync(Guid cardId, CancellationToken ct) => Task.FromResult(Cards.ContainsKey(cardId));

        public Task<CardScopeResult> ResolveCardIdentifierAsync(string canonical, CancellationToken ct)
        {
            Resolved.Add(canonical);
            var match = Identifiers.TryGetValue(canonical, out var id)
                ? new CardMatch(id, canonical, canonical, CardStatus.Backlog, Guid.Empty, "board")
                : null;
            return Task.FromResult(new CardScopeResult(match, match is null ? [] : [match], "all"));
        }

        public Task<Dictionary<Guid, string>> ReadIdentifiersAsync(List<Guid> cardIds, CancellationToken ct) =>
            Task.FromResult(cardIds.Where(Cards.ContainsKey).ToDictionary(id => id, id => Cards[id]));

        public Task<string?> ReadIdentifierAsync(Guid cardId, CancellationToken ct) => Task.FromResult(Cards.GetValueOrDefault(cardId));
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
