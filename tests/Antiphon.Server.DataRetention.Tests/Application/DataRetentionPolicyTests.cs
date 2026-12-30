using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class DataRetentionPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_zero_session_window_skips_sessions()
    {
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var store = new DisabledWindowStore(work);
        var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Stopped, LastSeenAt = Now.AddDays(-100) };
        store.Sessions.Insert(session);

        var result = await CreateService(store, work).RunOnceAsync(CancellationToken.None);

        result.Passes!.Single(p => p.Pass == "Sessions").Status.ShouldBe(DataRetentionPassStatus.Skipped);
        result.Sessions.ShouldBe(0);
        store.Sessions.Snapshot().ShouldHaveSingleItem().Id.ShouldBe(session.Id);
    }

    [Test]
    public async Task A_zero_task_window_skips_tasks()
    {
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var store = new DisabledWindowStore(work);
        var id = Guid.NewGuid();
        store.Tasks.Insert(new AgentTask
        {
            Id = id, RootTaskId = id, Status = AgentTaskStatus.Succeeded,
            CreatedAt = Now.AddDays(-200), CompletedAt = Now.AddDays(-200),
        });

        var service = CreateService(store, work);
        (await service.PreviewTasksAsync(default)).Rows.ShouldBe(0);
        var result = await service.RunOnceAsync(CancellationToken.None);

        result.Passes!.Single(p => p.Pass == "Tasks").Status.ShouldBe(DataRetentionPassStatus.Skipped);
        result.Tasks.ShouldBe(0);
        store.Tasks.Snapshot().ShouldHaveSingleItem().Id.ShouldBe(id);
    }

    private static DataRetentionService CreateService(DisabledWindowStore store, InMemoryUnitOfWork work) =>
        new(store, work, Options.Create(new RetentionSettings
        {
            SessionRetentionDays = 0, TaskRetentionDays = 0, TranscriptRetentionDays = 0,
            QueuedMessageRetentionDays = 0, ChannelInboundPayloadGraceHours = 0,
            SubscriptionUsageRetentionDays = 0, WorktreeResidueHeldRowRetentionDays = 0, DuplicateQueueRowSessionsPerSweep = 0,
        }), Options.Create(new AuditSettings { RetentionDays = 0 }), new FakeTimeProvider(Now),
            NullLogger<DataRetentionService>.Instance, null!);

    private sealed class DisabledWindowStore(InMemoryUnitOfWork work) : IDataRetentionStore
    {
        public InMemoryRows<AgentSession> Sessions { get; } = work.Database.Table(new InMemoryRows<AgentSession>(s => s.Id), s => s.Id);
        public InMemoryRows<AgentTask> Tasks { get; } = work.Database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);

        public Task<int> RetainConfirmedPublicationIdentitiesAsync(CancellationToken ct) => Task.FromResult(0);
        public Task<int> DeleteTerminalCompactionRecoveriesAsync(DateTime cutoff, CheckCompactionRecoveryState[] unresolved, CancellationToken ct) => Task.FromResult(0);
        public Task<List<RetentionInboundCandidate>> ReadInboundPageAsync(long cursor, int pageSize, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionQueuedMessage?> FindQueueOwnerAsync(Guid ownerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<TranscriptEntry>> ReadPromptPageAsync(Guid sessionId, long sequence, int pageSize, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> ClearInboundEnvelopeAsync(Guid id, Guid ownerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadSessionCandidatesAsync(DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteEligibleSessionAsync(Guid sessionId, DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadTranscriptCandidatesAsync(DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteEligibleTranscriptAsync(Guid sessionId, DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadQueueSessionCandidatesAsync(DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteEligibleQueueRowsAsync(Guid sessionId, DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteResolvedModalEpisodesAsync(DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public IDisposable UseCommandTimeout(TimeSpan timeout) => throw new NotSupportedException();
        public Task<List<Guid>> ReadTaskRootsAsync(DateTime cutoff, Guid? cursor, int batchSize, HashSet<Guid>? previewed, CancellationToken ct) => throw new NotSupportedException();
        public Task<(int Trees, int Rows, bool More)> PreviewTaskTreesAsync(List<Guid> batch, DateTime cutoff, HashSet<Guid> outboundTaskIds, HashSet<Guid> previewed, CancellationToken ct) => throw new NotSupportedException();
        public Task<(int Trees, int Rows, bool More)> DeleteTaskTreesAsync(List<Guid> batch, DateTime cutoff, HashSet<Guid> outboundTaskIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteUsageSamplesAsync(DateTime cutoff, int size, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteQuotaObservationsAsync(DateTime cutoff, int size, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteResidueCandidatesAsync(DateTime cutoff, int size, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<string>> ReadPersistentSessionIdsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<List<DuplicateQueueCandidate>> ReadDuplicateQueueCandidatesAsync(IReadOnlyCollection<Guid> skip, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<long?> ReadLastSequenceAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<DuplicateQueueRows> ReadDuplicateQueueRowsAsync(Guid sessionId, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteDuplicateQueueRowsAsync(Guid sessionId, IReadOnlyCollection<DuplicateQueueCopy> copies, CancellationToken ct) => throw new NotSupportedException();
        public Task ReportDuplicateQueueRowsAsync(Guid sessionId, int rows, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkDuplicateQueueRowsCleanAsync(Guid sessionId, long cleanThroughSequence, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadOutboundSourceTaskIdsAsync(CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<ChannelOutboundDelivery> StreamProtectedDeliveries() => throw new NotSupportedException();
    }
}
