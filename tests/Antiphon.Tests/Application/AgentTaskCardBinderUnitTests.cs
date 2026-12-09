using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentTaskCardBinder"/> over an in-memory <see cref="IAgentTaskCardBinderStore"/> (CARD-1729 Phase 9): a
/// specialist binds nothing without a read, an explicit guid naming no card is a 422, and a title naming an unknown
/// card keeps the inherited card with the scope's warning. CardIdentifierResolutionTests and the AgentTaskService
/// classes cover the binder on PostgreSQL and Phase9AgentTaskCardBinderStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentTaskCardBinderUnitTests
{
    [Test]
    public async Task A_specialist_binds_nothing_and_an_explicit_guid_naming_no_card_is_refused()
    {
        var store = new FakeStore();

        (await AgentTaskCardBinder.BindAsync(store, "CARD-0001", Context(AgentTaskRole.Check, "t", null), default))
            .ShouldBe(AgentTaskCardBinding.None);
        store.Reads.ShouldBeEmpty();

        var missing = Guid.NewGuid();
        await Should.ThrowAsync<ValidationException>(() =>
            AgentTaskCardBinder.BindAsync(store, missing.ToString(), Context(AgentTaskRole.Code, "t", null), default));
        store.Reads.ShouldBe([$"id:{missing}"]);
    }

    [Test]
    public async Task An_unresolved_title_card_keeps_the_inherited_card_with_the_warning()
    {
        var inherited = Guid.NewGuid();
        var store = new FakeStore();
        store.Cards[inherited] = new AgentTaskBoundCardRow(inherited, "CARD-0007");

        var binding = await AgentTaskCardBinder.BindAsync(
            store, null, Context(AgentTaskRole.Code, "Fix CARD-0042 now", inherited), default);

        binding.ShouldBe(new AgentTaskCardBinding(inherited, "CARD-0007", "Identifier CARD-0042 matches no card on any board."));
        store.Reads.ShouldBe([$"inherited:{inherited}", "scope:CARD-0042"]);
        (await AgentTaskCardBinder.BindAsync(store, null, Context(AgentTaskRole.Code, "no card here", inherited), default))
            .ShouldBe(new AgentTaskCardBinding(inherited, "CARD-0007", null));
    }

    private static AgentTaskCardBinder.Context Context(AgentTaskRole role, string title, Guid? inherited) =>
        new(role, title, inherited, null, null, Path.GetTempPath());

    private sealed class FakeStore : IAgentTaskCardBinderStore
    {
        public Dictionary<Guid, AgentTaskBoundCardRow> Cards { get; } = [];
        public List<string> Reads { get; } = [];

        public Task<AgentTaskBoundCardRow?> FindInheritedCardAsync(Guid inheritedId, CancellationToken ct)
        {
            Reads.Add($"inherited:{inheritedId}");
            return Task.FromResult(Cards.GetValueOrDefault(inheritedId));
        }

        public Task<AgentTaskBoundCardRow?> FindCardByIdAsync(Guid cardGuid, CancellationToken ct)
        {
            Reads.Add($"id:{cardGuid}");
            return Task.FromResult(Cards.GetValueOrDefault(cardGuid));
        }

        public Task<CardScopeResult> ResolveIdentifierAsync(string canonical, CardScopeContext context, CancellationToken ct)
        {
            Reads.Add($"scope:{canonical}");
            return Task.FromResult(new CardScopeResult(null, [], "none"));
        }
    }
}
