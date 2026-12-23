using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentChannelService"/>'s mention routing over an in-memory <see cref="IAgentChannelStore"/> (CARD-1729
/// Phase 9): a source the status-filtered read does not return is refused, and so is a cardless source, both before
/// any target read. An observed-live source is read without the status filter and refused when its generation moved.
/// The AgentChannel PostgreSQL classes cover the routing and Phase9AgentChannelStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentChannelServiceUnitTests
{
    [Test]
    public async Task A_missing_or_cardless_source_is_refused_before_any_target_read()
    {
        var cardless = new AgentSession { Id = Guid.NewGuid(), StartedAt = DateTime.UtcNow };
        var store = new FakeStore(cardless);
        var service = Service(store);

        (await service.RouteMentionAsync(Guid.NewGuid(), new AgentMention("peer", "hi"), Guid.NewGuid(), default, null, false))
            .Accepted.ShouldBeFalse();
        (await service.RouteMentionAsync(cardless.Id, new AgentMention("peer", "hi"), Guid.NewGuid(), default, null, false))
            .Accepted.ShouldBeFalse();
        store.Reads.ShouldBe(["mention-source", "mention-source"]);
    }

    [Test]
    public async Task An_observed_source_is_read_unfiltered_and_refused_when_its_generation_moved()
    {
        var source = new AgentSession { Id = Guid.NewGuid(), StartedAt = DateTime.UtcNow, CardId = Guid.NewGuid() };
        var store = new FakeStore(source);
        var observed = new MentionSourceLiveness(source.StartedAt.AddMinutes(-1), source.CardId, null, WasLive: true);

        (await Service(store).RouteMentionAsync(source.Id, new AgentMention("peer", "hi"), Guid.NewGuid(), default, observed, false))
            .Accepted.ShouldBeFalse();
        store.Reads.ShouldBe(["observed-source"]);
    }

    private static AgentChannelService Service(FakeStore store) =>
        new(store, runtime: null!, cardService: null!, eventBus: null!, NullLogger<AgentChannelService>.Instance);

    private sealed class FakeStore(AgentSession session) : IAgentChannelStore
    {
        public List<string> Reads { get; } = [];

        private Task<AgentSession?> Read(string kind, Guid id)
        {
            Reads.Add(kind);
            return Task.FromResult(id == session.Id ? session : null);
        }

        public Task<AgentSession?> FindObservedSourceAsync(Guid sourceSessionId, CancellationToken ct) =>
            Read("observed-source", sourceSessionId);

        public Task<AgentSession?> FindMentionSourceAsync(Guid sourceSessionId, CancellationToken ct) =>
            Read("mention-source", sourceSessionId);

        public Task<AgentSession?> FindSourceAsync(Guid sessionId, CancellationToken ct) => Read("source", sessionId);

        public Task<AgentSession?> FindTargetAsync(Guid sessionId, CancellationToken ct) => Read("target", sessionId);

        public Task<List<AgentSession>> ListMentionTargetsAsync(
            AgentSession source, HashSet<Guid> liveSessionIds, IReadOnlyList<string> pendingRunnerIds, CancellationToken ct)
        {
            Reads.Add("targets");
            return Task.FromResult(new List<AgentSession>());
        }
    }
}
