using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0090 S1 writer: one active chain per complexity, Human as overwrite protection,
/// config default when no row, lazy NotAfter.
/// </summary>
[Category("Unit")]
public class ComplexityChainServiceTests
{
    [Test]
    public async Task A_human_chain_cannot_be_overwritten_by_an_auto_write()
    {
        var fixture = new Fixture();
        var service = fixture.Service;
        await service.UpsertAsync(
            TaskComplexity.Hard,
            Put(Human: true, Reason: "operator: plan-grade work") with
            {
                Candidates =
                [
                    new(AgentKind.ClaudeCode, AgentModelLevel.Frontier),
                    new(AgentKind.Grok, AgentModelLevel.Frontier),
                ],
            },
            null,
            CancellationToken.None);

        var refusal = await Should.ThrowAsync<ConflictException>(() => service.UpsertAsync(
            TaskComplexity.Hard,
            Put(Human: false, Reason: "auto sweep"),
            null,
            CancellationToken.None));

        refusal.Code.ShouldBe("complexity_chain_human");
        refusal.StatusCode.ShouldBe(409);
        refusal.Message.ShouldContain("plan-grade work");
        var stored = fixture.Chains.Snapshot().Single(c => c.ClearedAt == null);
        stored.Provenance.ShouldBe(RoutingPinProvenance.Human);
        stored.ParseCandidates()[0].AgentKind.ShouldBe(AgentKind.ClaudeCode);
    }

    [Test]
    public async Task A_human_write_replaces_an_auto_chain_in_place()
    {
        var fixture = new Fixture();
        var service = fixture.Service;
        await service.UpsertAsync(TaskComplexity.Medium, Put(Human: false), null, CancellationToken.None);
        var autoId = (fixture.Chains.Snapshot().Single(c => c.ClearedAt == null)).Id;

        var human = await service.UpsertAsync(
            TaskComplexity.Medium,
            Put(Human: true, Reason: "operator: execute on grok") with
            {
                Candidates = [new(AgentKind.Grok, AgentModelLevel.Frontier)],
            },
            null,
            CancellationToken.None);

        human.Provenance.ShouldBe(RoutingPinProvenance.Human);
        human.Candidates.ShouldHaveSingleItem();
        human.Candidates[0].AgentKind.ShouldBe(AgentKind.Grok);
        var live = fixture.Chains.Snapshot().Where(c => c.ClearedAt == null).ToList();
        live.ShouldHaveSingleItem();
        live[0].Id.ShouldBe(autoId);
    }

    [Test]
    public async Task Duplicate_and_empty_and_non_delegatable_candidates_are_422()
    {
        var fixture = new Fixture();
        var service = fixture.Service;

        var empty = await Should.ThrowAsync<ValidationException>(() =>
            service.UpsertAsync(TaskComplexity.Easy, Put(Human: true) with { Candidates = [] }, null, CancellationToken.None));
        empty.StatusCode.ShouldBe(422);

        var dup = await Should.ThrowAsync<ValidationException>(() =>
            service.UpsertAsync(
                TaskComplexity.Easy,
                Put(Human: true) with
                {
                    Candidates =
                    [
                        new(AgentKind.Grok, AgentModelLevel.Frontier),
                        new(AgentKind.Grok, AgentModelLevel.Frontier),
                    ],
                },
                null,
                CancellationToken.None));
        dup.Errors.ShouldContainKey("Candidates");
        dup.Message.ShouldBe("One or more validation errors occurred.");

        var kind = await Should.ThrowAsync<ValidationException>(() =>
            service.UpsertAsync(
                TaskComplexity.Easy,
                Put(Human: true) with { Candidates = [new(AgentKind.OpenCode, AgentModelLevel.High)] },
                null,
                CancellationToken.None));
        kind.Errors["Candidates"][0].ShouldContain("not a delegate kind");
    }

    [Test]
    public async Task A_notAfter_in_the_past_is_refused()
    {
        var fixture = new Fixture();

        var failure = await Should.ThrowAsync<ValidationException>(() => fixture.Service.UpsertAsync(
            TaskComplexity.Hard,
            Put(Human: true) with { NotAfter = DateTimeOffset.UtcNow.AddHours(-1) },
            null,
            CancellationToken.None));

        failure.StatusCode.ShouldBe(422);
        failure.Errors.ShouldContainKey("NotAfter");
    }

    [Test]
    public async Task A_notAfter_that_has_passed_clears_the_row_on_the_next_read()
    {
        var fixture = new Fixture();
        fixture.Chains.Insert(new ComplexityChain
        {
            Id = Guid.NewGuid(),
            Complexity = TaskComplexity.Hard,
            CandidatesJson = ComplexityChain.SerializeCandidates(
                [new ComplexityCandidatePair(AgentKind.Grok, AgentModelLevel.Frontier)]),
            Provenance = RoutingPinProvenance.Auto,
            Reason = "temporary",
            NotAfter = DateTime.UtcNow.AddSeconds(-2),
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            UpdatedAt = DateTime.UtcNow.AddHours(-1),
        });

        var dto = await fixture.Service.GetAsync(TaskComplexity.Hard, CancellationToken.None);

        dto.Source.ShouldBe("config");
        dto.Candidates.ShouldBeEmpty();
        fixture.Chains.Snapshot().Single().ClearedAt.ShouldNotBeNull();
    }

    [Test]
    public async Task Get_uses_the_config_default_when_no_row_exists()
    {
        var settings = new DelegationSettings
        {
            ComplexityChains =
            {
                ["Easy"] =
                [
                    new DelegationSettings.ComplexityCandidateSettings
                    {
                        Kind = AgentKind.Grok,
                        Level = AgentModelLevel.Frontier,
                    },
                ],
            },
        };

        var dto = await new Fixture(settings).Service.GetAsync(TaskComplexity.Easy, CancellationToken.None);

        dto.Source.ShouldBe("config");
        dto.Provenance.ShouldBe(RoutingPinProvenance.Auto);
        dto.Candidates.ShouldHaveSingleItem();
        dto.Candidates[0].Alias.ShouldBe("grok-4.7");
        dto.Candidates[0].AvailableNow.ShouldBeTrue();
    }

    [Test]
    public async Task Clearing_is_idempotent_and_returns_the_config_default()
    {
        var fixture = new Fixture();
        var service = fixture.Service;
        await service.UpsertAsync(TaskComplexity.Hard, Put(Human: true), null, CancellationToken.None);

        await service.ClearAsync(TaskComplexity.Hard, CancellationToken.None);
        await service.ClearAsync(TaskComplexity.Hard, CancellationToken.None);

        fixture.Chains.Snapshot().Single().ClearedAt.ShouldNotBeNull();
        var dto = await service.GetAsync(TaskComplexity.Hard, CancellationToken.None);
        dto.Source.ShouldBe("config");
        dto.Candidates.ShouldBeEmpty();
    }

    [Test]
    public async Task A_TestDesign_Hard_cell_round_trips()
    {
        var fixture = new Fixture();
        var service = fixture.Service;

        var written = await service.UpsertAsync(
            AgentTaskRole.TestDesign,
            TaskComplexity.Hard,
            Put(Human: true, Reason: "TestDesign/Hard") with
            {
                Candidates = [new(AgentKind.ClaudeCode, AgentModelLevel.Frontier)],
            },
            null,
            CancellationToken.None);

        written.Role.ShouldBe(AgentTaskRole.TestDesign);
        written.Complexity.ShouldBe(TaskComplexity.Hard);
        written.ResolvedFrom.ShouldBe("role");
        written.Candidates.ShouldHaveSingleItem();
        written.Candidates[0].AgentKind.ShouldBe(AgentKind.ClaudeCode);

        var loaded = await service.GetAsync(
            AgentTaskRole.TestDesign, TaskComplexity.Hard, CancellationToken.None);
        loaded.Role.ShouldBe(AgentTaskRole.TestDesign);
        loaded.Complexity.ShouldBe(TaskComplexity.Hard);
        loaded.ResolvedFrom.ShouldBe("role");
        loaded.Source.ShouldBe("pin");
        loaded.Candidates.ShouldHaveSingleItem();
        loaded.Candidates[0].AgentKind.ShouldBe(AgentKind.ClaudeCode);

        var stored = fixture.Chains.Snapshot().Single(c => c.ClearedAt == null);
        stored.Role.ShouldBe(AgentTaskRole.TestDesign);
        stored.Complexity.ShouldBe(TaskComplexity.Hard);
    }

    [Test]
    public async Task List_always_returns_three_tiers()
    {
        var fixture = new Fixture();
        await fixture.Service.UpsertAsync(TaskComplexity.Hard, Put(Human: true), null, CancellationToken.None);

        var list = await fixture.Service.ListAsync(CancellationToken.None);

        list.Chains.Select(c => c.Complexity).ShouldBe(
            [TaskComplexity.Hard, TaskComplexity.Medium, TaskComplexity.Easy]);
        list.Chains.Single(c => c.Complexity == TaskComplexity.Hard).Source.ShouldBe("pin");
        list.Chains.Single(c => c.Complexity == TaskComplexity.Medium).Source.ShouldBe("config");
    }

    [Test]
    public async Task Get_marks_a_held_candidate_unavailable_now()
    {
        var fixture = new Fixture();
        fixture.Holds.Insert(new ModelAvailabilityHold
        {
            Id = Guid.NewGuid(),
            Kind = AgentKind.ClaudeCode,
            ModelAlias = "fable",
            Source = ModelAvailabilitySource.Manual,
            DisabledUntil = DateTime.UtcNow.AddDays(1),
            HitAt = DateTime.UtcNow,
            Reason = "manual hold",
        });
        await fixture.Service.UpsertAsync(
            TaskComplexity.Hard,
            Put(Human: true) with
            {
                Candidates =
                [
                    new(AgentKind.ClaudeCode, AgentModelLevel.Frontier),
                    new(AgentKind.Grok, AgentModelLevel.Frontier),
                ],
            },
            null,
            CancellationToken.None);

        var dto = await fixture.Service.GetAsync(TaskComplexity.Hard, CancellationToken.None);

        var fable = dto.Candidates.Single(c => c.Alias == "fable");
        fable.AvailableNow.ShouldBeFalse();
        fable.UnavailableReason.ShouldContain("held until");
        fable.UnavailableReason.ShouldContain("manual");
        dto.Candidates.Single(c => c.Alias == "grok-4.7").AvailableNow.ShouldBeTrue();
    }

    private static PutComplexityChainRequest Put(bool Human, string? Reason = null) =>
        new(
            [new ComplexityCandidateRequest(AgentKind.ClaudeCode, AgentModelLevel.High)],
            Human ? RoutingPinProvenance.Human : RoutingPinProvenance.Auto,
            Reason);

    /// <summary>CARD-2940. mutation: ask for every candidate of every cell. red: a model is asked for more than once.</summary>
    [Test]
    public async Task The_list_asks_once_for_each_model_however_many_cells_name_it()
    {
        var fixture = new Fixture();
        var put = Put(Human: true, Reason: "operator") with
        {
            Candidates =
            [
                new(AgentKind.ClaudeCode, AgentModelLevel.Frontier),
                new(AgentKind.Grok, AgentModelLevel.Frontier),
            ],
        };
        foreach (var tier in ComplexityRoutingService.Tiers)
            await fixture.Service.UpsertAsync(tier, put, null, CancellationToken.None);
        fixture.Holds.TryInsert(new ModelAvailabilityHold
        {
            Id = Guid.NewGuid(), Kind = AgentKind.Grok, ModelAlias = ModelLevelAliases.For(AgentKind.Grok, AgentModelLevel.Frontier),
            Source = ModelAvailabilitySource.Manual, HitAt = DateTime.UtcNow,
        }, _ => false);
        fixture.Availability.AliasReads.Clear();

        var list = await fixture.Service.ListAsync(CancellationToken.None);

        fixture.Availability.AliasReads.Count.ShouldBe(2);
        list.Chains.Count.ShouldBeGreaterThan(1);
        foreach (var chain in list.Chains)
            chain.Candidates.Select(candidate => candidate.AvailableNow).ShouldBe([true, false]);
    }

    private sealed class Fixture
    {
        public Fixture(DelegationSettings? settings = null)
        {
            var options = Options.Create(settings ?? new DelegationSettings());
            var work = new InMemoryDatabase().OpenUnitOfWork();
            var store = new InMemoryComplexityChainStore(work);
            Chains = store.Chains;
            var availability = new ModelAvailability(Availability = new InMemoryModelAvailabilityStore(Holds), TimeProvider.System,
                NullLogger<ModelAvailability>.Instance);
            var routing = new ComplexityRoutingService(store, options, TimeProvider.System, availability);
            Service = new ComplexityChainService(store, work, TimeProvider.System, routing, options,
                NullLogger<ComplexityChainService>.Instance);
        }

        public InMemoryRows<ComplexityChain> Chains { get; }
        public InMemoryRows<ModelAvailabilityHold> Holds { get; } = new(hold => hold.Id);
        public InMemoryModelAvailabilityStore Availability { get; }
        public ComplexityChainService Service { get; }
    }
}
