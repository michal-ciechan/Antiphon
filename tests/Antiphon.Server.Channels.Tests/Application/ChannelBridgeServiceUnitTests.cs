using System.Data;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ChannelBridgeService"/> over an in-memory <see cref="IChannelBridgeStore"/> resolved from each scope it
/// opens (CARD-1729 Phase 9): an accepted duplicate that already has a queue owner reads once and writes nothing; the wake
/// worker stall heartbeat reads nothing before the stall age, raises one incident with one save once the oldest unqueued
/// row is old enough, and does not raise again for the same stall; the withheld scan wraps its cursor on an empty page,
/// and on a candidate whose session is idle adds the incident, stamps the row and commits, tagging the Working read
/// with the caller the static read took. The bridge's database behaviour stays in ChannelBridgeTests,
/// ChannelInboundRecoveryTests and ChannelInputWithheldIncidentTests on PostgreSQL; Phase9ChannelBridgeStoreTests covers
/// the queries.
/// </summary>
[Category("Unit")]
public sealed class ChannelBridgeServiceUnitTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task An_accepted_duplicate_with_a_queue_owner_reads_once_and_writes_nothing()
    {
        var store = new FakeStore
        {
            Existing = new ChannelInbound { Id = Guid.NewGuid(), QueueMessageId = Guid.NewGuid(), EnvelopeJson = "{}" },
        };
        await using var provider = Provider(store);
        var bridge = Bridge(provider, new FakeTimeProvider(At));

        await bridge.HandleInboundAsync(Message(self: true), default);
        store.Calls.ShouldBeEmpty();

        await bridge.HandleInboundAsync(Message(self: false), default);
        store.Calls.ShouldBe(["begin", "native:telegram:chat-1/m-1"]);
        store.Work.Commits.ShouldBe(0);
        store.Work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task The_stall_heartbeat_raises_one_incident_per_stall()
    {
        var clock = new FakeTimeProvider(At);
        var agentId = Guid.NewGuid();
        var store = new FakeStore
        {
            Stalled = new ChannelInbound
            {
                Id = Guid.NewGuid(), AgentId = agentId, Provider = "telegram", ConversationId = "chat-1",
                NativeMessageId = "m-1", AcceptedAt = At.UtcDateTime,
            },
        };
        await using var provider = Provider(store);
        var bridge = Bridge(provider, clock);

        (await bridge.CheckWakeWorkerStallAsync(default)).ShouldBeFalse();
        store.Calls.ShouldBeEmpty();

        clock.Advance(ChannelBridgeService.WakeWorkerStallAge);
        (await bridge.CheckWakeWorkerStallAsync(default)).ShouldBeTrue();
        store.Calls.ShouldBe([$"stalled:{(At - TimeSpan.Zero).UtcDateTime:O}"]);
        var incident = store.Incidents.ShouldHaveSingleItem();
        incident.AgentId.ShouldBe(agentId);
        incident.FailureReason.ShouldBe("ChannelWakeWorkerStalled");
        store.Work.Saves.ShouldBe(1);

        (await bridge.CheckWakeWorkerStallAsync(default)).ShouldBeFalse();
        store.Calls.Count.ShouldBe(1);
    }

    [Test]
    public async Task The_withheld_scan_wraps_on_an_empty_page_and_raises_for_an_idle_session()
    {
        var clock = new FakeTimeProvider(At);
        var store = new FakeStore();
        await using var provider = Provider(store);
        var bridge = Bridge(provider, clock);

        await bridge.ScanWithheldChannelIncidentsAsync(default);
        store.Calls.ShouldBe(["begin", "timeouts", "page:"]);
        store.Work.Commits.ShouldBe(0);

        var queueId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var inboundId = Guid.NewGuid();
        store.Calls.Clear();
        store.Page = [new ChannelWithheldQueueHeadRow(queueId, At.UtcDateTime.AddMinutes(-20))];
        store.Candidates = [new ChannelWithheldCandidateRow(inboundId, Guid.NewGuid(), sessionId, "telegram", "chat-1", "m-1", "busy")];

        await bridge.ScanWithheldChannelIncidentsAsync(default);

        store.Calls.ShouldBe(["begin", "timeouts", "page:", $"candidates:{queueId}", $"working:{sessionId}",
            $"stamp:{inboundId}"]);
        store.WorkingCaller.ShouldBe(SessionMessageQueueService.FallbackCaller(
            "/repo/server/Application/Services/ChannelBridgeService.WithheldIncident.cs", "ScanWithheldChannelIncidentsAsync"));
        store.Incidents.ShouldHaveSingleItem().FailureReason.ShouldBe("ChannelInputWithheld");
        store.Work.Saves.ShouldBe(1);
        store.Work.Commits.ShouldBe(1);

        store.Calls.Clear();
        store.Page = [];
        await bridge.ScanWithheldChannelIncidentsAsync(default);
        store.Calls.ShouldBe(["begin", "timeouts", $"page:{At.UtcDateTime.AddMinutes(-20):O}/{queueId}"]);
    }

    private static ChannelMessage Message(bool self) => new()
    {
        Id = "id-1", Channel = "telegram", ChannelMessageId = "m-1",
        Conversation = new Conversation { Id = "chat-1", Kind = ConversationKind.Group },
        Author = new Participant { Id = "1001", IsSelf = self }, Timestamp = At, Text = "hi", ReplyHandle = "chat-1",
        Raw = JsonDocument.Parse("{}").RootElement.Clone(),
    };

    private static ServiceProvider Provider(FakeStore store)
    {
        var services = new ServiceCollection();
        services.AddScoped<IChannelBridgeStore>(_ => store);
        return services.BuildServiceProvider();
    }

    private static ChannelBridgeService Bridge(ServiceProvider provider, TimeProvider clock) => new(
        null!, null!, null!, null!, provider.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new ChannelBridgeSettings()), clock, NullLogger<ChannelBridgeService>.Instance);

    private sealed class FakeStore : IChannelBridgeStore
    {
        public List<string> Calls { get; } = [];
        public ChannelInbound? Existing { get; init; }
        public ChannelInbound? Stalled { get; init; }
        public List<ChannelWithheldQueueHeadRow> Page { get; set; } = [];
        public List<ChannelWithheldCandidateRow> Candidates { get; set; } = [];
        public List<AgentIncident> Incidents { get; } = [];
        public string? WorkingCaller { get; private set; }
        public RecordingWork Work { get; }

        public FakeStore() => Work = new RecordingWork(Calls);

        IUnitOfWork IChannelBridgeStore.Work => Work;

        public Task<ChannelInbound?> FindInboundByNativeIdAsync(string provider, string conversationId,
            string nativeMessageId, CancellationToken ct)
        {
            Calls.Add($"native:{provider}:{conversationId}/{nativeMessageId}");
            return Task.FromResult(Existing);
        }

        public Task<ChannelInbound?> FindOldestStalledInboundAsync(DateTime cutoff, CancellationToken ct)
        {
            Calls.Add($"stalled:{cutoff:O}");
            return Task.FromResult(Stalled);
        }

        public void AddIncident(AgentIncident incident) => Incidents.Add(incident);

        public Task SetWithheldScanTimeoutsAsync(CancellationToken ct)
        {
            Calls.Add("timeouts");
            return Task.CompletedTask;
        }

        public Task<List<ChannelWithheldQueueHeadRow>> ListWithheldQueuePageAsync(DateTime agedAt, int pageSize,
            DateTime? after, Guid afterId, CancellationToken ct)
        {
            Calls.Add(after is { } cursor ? $"page:{cursor:O}/{afterId}" : "page:");
            return Task.FromResult(Page.ToList());
        }

        public Task<List<ChannelWithheldCandidateRow>> ListWithheldCandidatesAsync(DateTime agedAt, int pageSize,
            Guid[] queueIds, CancellationToken ct)
        {
            Calls.Add("candidates:" + string.Join(",", queueIds));
            return Task.FromResult(Candidates.ToList());
        }

        public Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(Guid[] sessionIds, string caller, CancellationToken ct)
        {
            Calls.Add("working:" + string.Join(",", sessionIds));
            WorkingCaller = caller;
            return Task.FromResult<IReadOnlyDictionary<Guid, bool>>(sessionIds.ToDictionary(id => id, _ => false));
        }

        public Task StampInputWithheldIncidentAsync(Guid[] inboundIds, DateTime now, CancellationToken ct)
        {
            Calls.Add("stamp:" + string.Join(",", inboundIds));
            return Task.CompletedTask;
        }

        public Task<ChannelInbound?> FindInboundAsync(Guid inboundId, CancellationToken ct) => throw Unexpected();
        public void AddInbound(ChannelInbound inbound) => throw Unexpected();
        public Task<List<ChannelInboundHeadRow>> ListPendingHeadsAsync(long? afterHead, CancellationToken ct) => throw Unexpected();
        public Task<List<ChannelInboundMemberRow>> ListPendingMembersAsync(Guid agentId, long? afterSequence, CancellationToken ct) => throw Unexpected();
        public Task<List<Guid>> ListOwnedRunningSessionIdsAsync(CancellationToken ct) => throw Unexpected();
        public Task<List<ChannelInbound>> ListDeliverableAsync(Guid agentId, IReadOnlyList<Guid> inboundIds, CancellationToken ct) => throw Unexpected();
        public Task<List<ChannelInbound>> ListOldestDeliverableAsync(Guid agentId, CancellationToken ct) => throw Unexpected();
        public Task<ChannelInbound> LockInboundAsync(Guid inboundId, CancellationToken ct) => throw Unexpected();
        public Task<Guid> GetInboundIdByNativeIdAsync(string provider, string conversationId, string nativeMessageId) => throw Unexpected();
        public Task<Guid?> GetQueueMessageIdAsync(Guid inboundId) => throw Unexpected();
        public Task<IAsyncDisposable?> TryClaimAgentWakeAsync(Guid agentId, CancellationToken ct) => throw Unexpected();
        public Task<ChatChannel> GetChannelAsync(Guid? channelId, CancellationToken ct) => throw Unexpected();
        public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) => throw Unexpected();
        public Task<string?> FindAgentWorkingDirectoryAsync(Guid agentId) => throw Unexpected();
        public Task<AgentSupervisionState?> FindSupervisionAsync(Guid agentId, CancellationToken ct) => throw Unexpected();
        public Task<DateTime?> FindHerdrFailureHeldAtAsync(Guid agentId, CancellationToken ct) => throw Unexpected();
        public Task<SessionStatus?> FindSessionStatusAsync(Guid sessionId, CancellationToken ct) => throw Unexpected();
        public Task<bool> HasReplyLostIncidentSinceAsync(Guid agentId, string failureReason, DateTime since, CancellationToken ct) => throw Unexpected();
        public Task InsertWithheldScanFailureIncidentAsync(Guid id, int kind, int severity, string message, DateTime now, CancellationToken ct) => throw Unexpected();

        private static InvalidOperationException Unexpected() => new("not expected in this test");
    }

    private sealed class RecordingWork(List<string> calls) : IUnitOfWork
    {
        public int Saves { get; private set; }
        public int Commits { get; private set; }
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true)
        {
            calls.Add("begin");
            return Task.FromResult<ITransactionScope>(new Scope(this));
        }

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new InvalidOperationException("not expected in this test");

        public void Discard() { }

        private sealed class Scope(RecordingWork work) : ITransactionScope
        {
            public bool Owned => true;
            public Task CommitAsync(CancellationToken ct) { work.Commits++; return Task.CompletedTask; }
            public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
