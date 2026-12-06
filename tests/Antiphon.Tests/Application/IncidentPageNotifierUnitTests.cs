using System.Reflection;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="IncidentPageNotifier"/> over an in-memory <see cref="IIncidentPageStore"/> and a recording
/// <see cref="IUnitOfWork"/> (CARD-1729 Phase 9): the early returns stop the reads, the candidate read gets the
/// configured kinds and the 24-hour cutoff, only incidents of bound AlwaysOn agents are paged, and each paged incident
/// is stamped and saved on its own while a failed send leaves it unstamped. IncidentPageNotifierTests keeps the
/// end-to-end cases on PostgreSQL; Phase9IncidentPageStoreTests covers the four queries.
/// </summary>
[Category("Unit")]
public sealed class IncidentPageNotifierUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 3, 15, 16, 0, TimeSpan.Zero);

    [Test]
    public async Task The_capacity_reason_stays_the_store_literal()
    {
        IncidentPageNotifier.ProviderCapacityReason.ShouldBe(IIncidentPageStore.ProviderCapacityReason);
        IIncidentPageStore.ProviderCapacityReason.ShouldBe("ProviderCapacity");
        await Task.CompletedTask;
    }

    [Test]
    public async Task No_wake_kinds_reads_nothing_and_no_digest_channel_stops_after_one_read()
    {
        var store = new FakeStore();
        await World.Notifier(store, kinds: []).SweepAsync(default);
        store.Calls.ShouldBeEmpty();

        await World.Notifier(store).SweepAsync(default);
        store.Calls.ShouldBe(["channels"]);
    }

    [Test]
    public async Task Only_incidents_of_bound_always_on_agents_are_paged_stamped_and_saved_one_by_one()
    {
        var store = new FakeStore();
        store.Channels.Add(Guid.NewGuid());
        var bound = Guid.NewGuid();
        var unbound = Guid.NewGuid();
        store.Candidates.AddRange([Incident(bound), Incident(unbound), Incident(bound)]);
        store.AlwaysOn.AddRange([new IncidentPageAgent(bound, "Bound"), new IncidentPageAgent(unbound, "Loose")]);
        store.Bound.Add(bound);
        var work = new RecordingWork();
        var messaging = new FakeAntiphonMessagingClient();

        await World.Notifier(store, work: work, messaging: messaging).SweepAsync(default);

        store.Calls.ShouldBe(["channels", "candidates", "always-on", "bound"]);
        var candidateArgs = store.CandidateArgs.ShouldHaveSingleItem();
        candidateArgs.Kinds.ShouldBe([AgentIncidentKind.ChannelReplyLost]);
        candidateArgs.Cutoff.ShouldBe(Now.UtcDateTime.AddHours(-24));
        store.AlwaysOnArgs.Single().ShouldBe([bound, unbound]);
        store.BoundArgs.Single().ShouldBe([bound, unbound]);
        messaging.SentReplies.Count.ShouldBe(2);
        store.Candidates.Where(i => i.AgentId == bound).ShouldAllBe(i => i.HumanNotifiedAt == Now.UtcDateTime);
        store.Candidates.Single(i => i.AgentId == unbound).HumanNotifiedAt.ShouldBeNull();
        work.Saves.ShouldBe(2);
    }

    [Test]
    public async Task A_failed_send_leaves_its_incident_unstamped_and_the_next_is_still_paged()
    {
        var store = new FakeStore();
        store.Channels.Add(Guid.NewGuid());
        var agent = Guid.NewGuid();
        var first = Incident(agent);
        var second = Incident(agent);
        store.Candidates.AddRange([first, second]);
        store.AlwaysOn.Add(new IncidentPageAgent(agent, "Agent"));
        store.Bound.Add(agent);
        var work = new RecordingWork();

        await World.Notifier(store, work: work, missingChannelOnFirstSend: true).SweepAsync(default);

        first.HumanNotifiedAt.ShouldBeNull();
        second.HumanNotifiedAt.ShouldBe(Now.UtcDateTime);
        work.Saves.ShouldBe(1);
    }

    private static AgentIncident Incident(Guid agentId) => new()
    {
        Id = Guid.NewGuid(), AgentId = agentId, Kind = AgentIncidentKind.ChannelReplyLost, Severity = AlertSeverity.Critical,
        Message = "lost", CreatedAt = Now.UtcDateTime.AddMinutes(-5),
    };

    private static class World
    {
        public static IncidentPageNotifier Notifier(FakeStore store, List<AgentIncidentKind>? kinds = null,
            RecordingWork? work = null, FakeAntiphonMessagingClient? messaging = null, bool missingChannelOnFirstSend = false)
        {
            var clock = new FakeTimeProvider(Now);
            var channels = DispatchProxy.Create<IChatChannelStore, ChannelStoreProxy>();
            ((ChannelStoreProxy)(object)channels).MissingOnFirst = missingChannelOnFirstSend;
            var settings = new DigestSettings
            {
                WakeOnIncidentKinds = kinds ?? [AgentIncidentKind.ChannelReplyLost],
                TimeZone = "Europe/London",
                PublicBaseUrl = "https://antiphon.example",
            };
            return new IncidentPageNotifier(store, work ?? new RecordingWork(),
                new ChatChannelService(channels, clock, messaging ?? new FakeAntiphonMessagingClient()),
                Options.Create(settings), clock, NullLogger<IncidentPageNotifier>.Instance);
        }
    }

    private sealed class FakeStore : IIncidentPageStore
    {
        public List<Guid> Channels { get; } = [];
        public List<AgentIncident> Candidates { get; } = [];
        public List<IncidentPageAgent> AlwaysOn { get; } = [];
        public List<Guid> Bound { get; } = [];
        public List<string> Calls { get; } = [];
        public List<(List<AgentIncidentKind> Kinds, DateTime Cutoff)> CandidateArgs { get; } = [];
        public List<List<Guid>> AlwaysOnArgs { get; } = [];
        public List<List<Guid>> BoundArgs { get; } = [];

        public Task<List<Guid>> ListDigestChannelIdsAsync(CancellationToken ct)
        {
            Calls.Add("channels");
            return Task.FromResult(Channels.ToList());
        }

        public Task<List<AgentIncident>> ListCandidatesAsync(List<AgentIncidentKind> kinds, DateTime cutoff, CancellationToken ct)
        {
            Calls.Add("candidates");
            CandidateArgs.Add((kinds.ToList(), cutoff));
            return Task.FromResult(Candidates.ToList());
        }

        public Task<List<IncidentPageAgent>> ListAlwaysOnAgentsAsync(List<Guid> agentIds, CancellationToken ct)
        {
            Calls.Add("always-on");
            AlwaysOnArgs.Add(agentIds.ToList());
            return Task.FromResult(AlwaysOn.Where(a => agentIds.Contains(a.Id)).ToList());
        }

        public Task<List<Guid>> ListBoundAgentIdsAsync(List<Guid> agentIds, CancellationToken ct)
        {
            Calls.Add("bound");
            BoundArgs.Add(agentIds.ToList());
            return Task.FromResult(Bound.Where(agentIds.Contains).ToList());
        }
    }

    private sealed class RecordingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null,
            bool joinExisting = true) => throw new NotSupportedException();

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();

        public void Discard() { }
    }

    /// <summary>The channel store the send reads: an enabled telegram channel (or none on the first send when asked) and the reply stamp.</summary>
    public class ChannelStoreProxy : DispatchProxy
    {
        private int _finds;
        public bool MissingOnFirst { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IChatChannelStore.StampLastReplyAsync))
                return Task.CompletedTask;
            if (targetMethod?.Name != nameof(IChatChannelStore.FindAsync))
                throw new InvalidOperationException($"The page must not call {targetMethod?.Name}.");
            var id = (Guid)args![0]!;
            if (_finds++ == 0 && MissingOnFirst)
                return Task.FromResult<ChatChannel?>(null);
            return Task.FromResult<ChatChannel?>(new ChatChannel
            {
                Id = id, Provider = "telegram", ExternalId = "123", Enabled = true, DigestEnabled = true,
            });
        }
    }
}
