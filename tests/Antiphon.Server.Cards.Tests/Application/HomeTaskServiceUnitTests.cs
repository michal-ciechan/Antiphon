using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="HomeTaskService"/> over an in-memory <see cref="IHomeTaskStore"/> (CARD-1729 Phase 9): the done window
/// passed to both reads, the owner-agent read only for owned cards, a bound task as its card's worker and never its own
/// item, the group order and the Done cap. HomeTaskServiceIntegrationTests keeps the end-to-end cases on PostgreSQL;
/// Phase9HomeTaskStoreTests covers the four queries.
/// </summary>
[Category("Unit")]
public sealed class HomeTaskServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static DateTime At => Now.UtcDateTime;

    [Test]
    public async Task Both_windowed_reads_get_seven_days_and_no_owned_card_skips_the_owner_read()
    {
        var store = new FakeStore();
        store.Cards.Add(Card(CardStatus.Backlog));

        var result = await Service(store).GetAsync(default);

        result.GeneratedAt.ShouldBe(At);
        store.DoneSince.ShouldBe([At.AddDays(-7), At.AddDays(-7)]);
        store.OwnerKeys.ShouldBeEmpty();
        result.Items.Single().Group.ShouldBe(HomeTaskGroup.Next);
    }

    [Test]
    public async Task Owned_cards_read_their_owners_once_by_distinct_session_key()
    {
        var store = new FakeStore();
        var session = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var first = Card(CardStatus.InProgress) with { OwnerSessionId = session };
        var second = Card(CardStatus.Backlog) with { OwnerSessionId = session };
        store.Cards.AddRange([first, second]);
        store.Owners.Add(new HomeTaskOwnerAgentRow(agent, session.ToString("D")));
        store.Owners.Add(new HomeTaskOwnerAgentRow(Guid.NewGuid(), "not-a-guid"));

        var result = await Service(store).GetAsync(default);

        store.OwnerKeys.ShouldBe([[session.ToString("D")]]);
        result.Items.ShouldAllBe(item => item.OwnerAgentId == agent);
        result.Items.Single(item => item.Id == first.Id).Group.ShouldBe(HomeTaskGroup.Running);
    }

    [Test]
    public async Task A_bound_task_is_its_cards_worker_and_the_groups_sort_needs_human_first()
    {
        var store = new FakeStore();
        var card = Card(CardStatus.InProgress);
        var decision = Card(CardStatus.NeedsDecision);
        store.Cards.AddRange([card, decision]);
        var older = Bound(card.Id, AgentTaskStatus.Succeeded, At.AddHours(-3));
        var blocked = Bound(card.Id, AgentTaskStatus.Blocked, At.AddHours(-1));
        store.Bound.AddRange([older, blocked]);
        var running = Unbound(AgentTaskStatus.Working);
        store.Unbound.Add(running);

        var items = (await Service(store).GetAsync(default)).Items;

        items.Select(i => i.Key).ShouldBe([$"card:{decision.Id:N}", $"card:{card.Id:N}", $"task:{running.Id:N}"]);
        items[0].HumanReason.ShouldBe(HomeTaskHumanReason.Decision);
        items[1].HumanReason.ShouldBe(HomeTaskHumanReason.Question);
        items[1].Worker.ShouldNotBeNull().TaskId.ShouldBe(blocked.TaskId);
        items[2].Group.ShouldBe(HomeTaskGroup.Running);
        items.ShouldNotContain(i => i.Id == older.TaskId || i.Id == blocked.TaskId);
    }

    [Test]
    public async Task Done_items_are_capped_at_sixty_newest_first()
    {
        var store = new FakeStore();
        for (var i = 0; i < 65; i++)
            store.Unbound.Add(Unbound(AgentTaskStatus.Succeeded) with { CompletedAt = At.AddMinutes(-i) });

        var items = (await Service(store).GetAsync(default)).Items;

        items.Count.ShouldBe(60);
        items.ShouldAllBe(i => i.Group == HomeTaskGroup.Done);
        items.Select(i => i.CompletedAt).ShouldBe(store.Unbound.Take(60).Select(t => t.CompletedAt));
    }

    private static HomeTaskService Service(FakeStore store) => new(store, new FakeTimeProvider(Now));

    private static HomeTaskCardRow Card(CardStatus status) => new(
        Guid.NewGuid(), "C-1", "card", null, status, CardImportance.Normal, CardUrgency.Normal, null, null, null,
        Guid.NewGuid(), null, null, null, "/repo", null, null, At.AddDays(-1), null, At.AddHours(-2), null,
        RequiredPlatform.Any);

    private static HomeTaskBoundRow Bound(Guid cardId, AgentTaskStatus status, DateTime dispatched) => new(
        cardId, Guid.NewGuid(), AgentTaskRole.Code, status, AgentKind.ClaudeCode, AgentModelLevel.Medium, null, null, null,
        0m, dispatched, null, dispatched, "/repo", "/repo", RequiredPlatform.Any, null, null, DesktopWorkspaceKind.Checkout);

    private static HomeTaskUnboundRow Unbound(AgentTaskStatus status) => new(
        Guid.NewGuid(), "task", status, AgentTaskRole.Docs, AgentKind.ClaudeCode, AgentModelLevel.Medium, null, 0m, null,
        null, null, null, null, null, "/repo", null, null, At.AddHours(-1), At.AddHours(-1), null, RequiredPlatform.Any,
        null, null, DesktopWorkspaceKind.Checkout);

    private sealed class FakeStore : IHomeTaskStore
    {
        public List<HomeTaskCardRow> Cards { get; } = [];
        public List<HomeTaskBoundRow> Bound { get; } = [];
        public List<HomeTaskOwnerAgentRow> Owners { get; } = [];
        public List<HomeTaskUnboundRow> Unbound { get; } = [];
        public List<DateTime> DoneSince { get; } = [];
        public List<string[]> OwnerKeys { get; } = [];

        public Task<List<HomeTaskCardRow>> ListCardsAsync(DateTime doneSince, CancellationToken ct)
        {
            DoneSince.Add(doneSince);
            return Task.FromResult(Cards.ToList());
        }

        public Task<List<HomeTaskBoundRow>> ListBoundTasksAsync(CancellationToken ct) => Task.FromResult(Bound.ToList());

        public Task<List<HomeTaskOwnerAgentRow>> ListOwnerAgentsAsync(string[] sessionKeys, CancellationToken ct)
        {
            OwnerKeys.Add(sessionKeys);
            return Task.FromResult(Owners.ToList());
        }

        public Task<List<HomeTaskUnboundRow>> ListUnboundTasksAsync(DateTime doneSince, CancellationToken ct)
        {
            DoneSince.Add(doneSince);
            return Task.FromResult(Unbound.ToList());
        }
    }
}
