using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="OrchestratorInstructionsSnapshotBuilder"/>'s hold and pin sections over an in-memory
/// <see cref="IOrchestratorInstructionsSnapshotStore"/> (CARD-1729 Phase 9): the rows, the instant formatting, the
/// card labels read once for the distinct pinned cards, and a failed read recorded as unknown. The other sections'
/// services are absent here, so they record their own failures. OrchestratorInstructionsRefreshTests keeps the full
/// snapshot on PostgreSQL; Phase9OrchestratorInstructionsSnapshotStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class OrchestratorInstructionsSnapshotBuilderUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Holds_are_read_at_now_and_rendered_with_utc_instants()
    {
        var store = new FakeStore();
        store.Holds.Add(new ModelAvailabilityHold
        {
            Kind = AgentKind.Codex, ModelAlias = "gpt-x", Source = ModelAvailabilitySource.Manual,
            DisabledUntil = Now.AddHours(2), Reason = "quota", HitAt = Now.AddMinutes(-5),
        });

        var snapshot = await Builder(store).BuildAsync(default);

        store.HoldReads.ShouldBe([Now]);
        snapshot.Holds.ShouldHaveSingleItem().ShouldBe(new HoldInstructionRow("Codex", "gpt-x", "Manual",
            "2026-12-06T14:00:00Z", "quota", new DateTimeOffset(Now.AddMinutes(-5))));
        snapshot.ReadFailures!.ContainsKey("holds").ShouldBeFalse();
        snapshot.ReadFailures!.ContainsKey("caps").ShouldBeTrue("the policy services are absent in this world");
    }

    [Test]
    public async Task Pins_take_their_card_and_board_labels_from_one_read_of_the_distinct_cards()
    {
        var store = new FakeStore();
        var card = Guid.NewGuid();
        store.Pins.Add(Pin(null, "a, b ,"));
        store.Pins.Add(Pin(card, null));
        store.Pins.Add(Pin(card, " "));
        store.Labels.Add(new PinnedCardLabel(card, "CARD-0042", "Antiphon"));

        var snapshot = await Builder(store).BuildAsync(default);

        store.PinReads.ShouldBe([Now]);
        store.LabelReads.ShouldHaveSingleItem().ShouldBe([card]);
        snapshot.Pins.Count.ShouldBe(3);
        snapshot.Pins[0].StageWide.ShouldBeTrue();
        snapshot.Pins[0].BoardName.ShouldBeNull();
        snapshot.Pins[0].ForbiddenAliases.ShouldBe(["a", "b"]);
        snapshot.Pins[0].NotAfter.ShouldBe("2026-12-07T12:00:00Z");
        snapshot.Pins[1].BoardName.ShouldBe("Antiphon");
        snapshot.Pins[1].CardIdentifier.ShouldBe("CARD-0042");
        snapshot.Pins[1].ForbiddenAliases.ShouldBeEmpty();
        snapshot.Pins[2].ForbiddenAliases.ShouldBeEmpty();
    }

    [Test]
    public async Task Stage_wide_pins_read_no_labels_and_a_failed_read_is_an_unknown_section()
    {
        var store = new FakeStore { FailHolds = true };
        store.Pins.Add(Pin(null, null));

        var snapshot = await Builder(store).BuildAsync(default);

        store.LabelReads.ShouldBeEmpty();
        snapshot.Holds.ShouldBeEmpty();
        snapshot.ReadFailures!["holds"].ShouldBe("holds read failed");
        snapshot.Pins.ShouldHaveSingleItem();
    }

    private static RoutingPin Pin(Guid? card, string? forbidden) => new()
    {
        Id = Guid.NewGuid(), CardId = card, Role = AgentTaskRole.Code, Strength = RoutingPinStrength.Required,
        Provenance = RoutingPinProvenance.Human, ForbiddenAliases = forbidden, NotAfter = Now.AddDays(1), Reason = "r",
        CreatedAt = Now.AddHours(-1),
    };

    private static OrchestratorInstructionsSnapshotBuilder Builder(FakeStore store)
    {
        var settings = new DelegationSettings();
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        var keepSix = new KeepSixService(new EmptyKeepSix(), null!, null!, clock, null!, null!, null!);
        var services = new ServiceCollection().BuildServiceProvider();
        return new OrchestratorInstructionsSnapshotBuilder(store, new UnusedCatalogue(), Options.Create(settings), null!, null!, null!,
            keepSix, clock, services);
    }

    private sealed class FakeStore : IOrchestratorInstructionsSnapshotStore
    {
        public bool FailHolds { get; init; }
        public List<ModelAvailabilityHold> Holds { get; } = [];
        public List<RoutingPin> Pins { get; } = [];
        public List<PinnedCardLabel> Labels { get; } = [];
        public List<DateTime> HoldReads { get; } = [];
        public List<DateTime> PinReads { get; } = [];
        public List<Guid[]> LabelReads { get; } = [];

        public Task<List<ModelAvailabilityHold>> ListActiveHoldsAsync(DateTime now, CancellationToken ct)
        {
            HoldReads.Add(now);
            return FailHolds ? throw new InvalidOperationException("down") : Task.FromResult(Holds.ToList());
        }

        public Task<List<RoutingPin>> ListActivePinsAsync(DateTime now, CancellationToken ct)
        {
            PinReads.Add(now);
            return Task.FromResult(Pins.ToList());
        }

        public Task<List<PinnedCardLabel>> ListCardLabelsAsync(Guid[] cardIds, CancellationToken ct)
        {
            LabelReads.Add(cardIds);
            return Task.FromResult(Labels.Where(l => cardIds.Contains(l.Id)).ToList());
        }
    }

    private sealed class UnusedCatalogue : ISessionRunnerCatalogueStore
    {
        public Task<int> CountDesktopOccupiedAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<int> CountRunnerSessionsAsync(string runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> CountRunnerPendingAsync(string runnerId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class EmptyKeepSix : IKeepSixStore
    {
        public Task<List<Agent>> ReadPopulationAsync(string bundle, AgentTaskRole specialistRole, CancellationToken ct) =>
            Task.FromResult(new List<Agent>());
        public Task<Dictionary<Guid, KeepSixOrchestrator>> ReadRowsAsync(Guid[] agentIds, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<KeepSixOrchestrator?> FindForWriteAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();
        public void Add(KeepSixOrchestrator row) => throw new NotSupportedException();
        public Task SaveSettingsAsync(long expectedRevision, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveExistingAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasTaskTokenAsync(Guid agentId, string hash, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasStandingTokenAsync(Guid agentId, string hash, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasSessionTokenAsync(Guid sessionId, string hash, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadPendingReminderIdsAsync(Guid sessionId, string header, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
