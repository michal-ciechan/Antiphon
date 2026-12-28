using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0653 reconcile job over the store and unit of work its scope hands it (CARD-1729 Phase 9). The runner round
/// trips stay in RunnerSlotEndpointTests and PhoneHomeDeferredKillTests.
/// </summary>
[Category("Unit")]
public sealed class RunnerSlotReconcileJobUnitTests
{
    [Test]
    public async Task The_scheduled_pass_reads_every_pending_intent_and_the_local_custody_pass_only_local_custody()
    {
        var store = new Store();
        var job = new RunnerSlotReconcileJob(new Directory(), store, new InMemoryDatabase().OpenUnitOfWork(),
            NullLogger<RunnerSlotReconcileJob>.Instance);

        (await job.ExecuteAsync(default)).ShouldBe(0);
        (await job.ExecuteLocalCustodyAsync(default)).ShouldBe(0);

        store.Scans.ShouldBe([false, true]);
    }

    [Test]
    public async Task An_intent_that_names_no_session_is_failed_by_the_scheduled_pass()
    {
        var store = new Store();
        var id = Guid.NewGuid();
        store.Pending.Add(new RunnerSlotPendingIntent(id, null, "pending:server2", "why", DateTime.UtcNow));
        var job = new RunnerSlotReconcileJob(new Directory(), store, new InMemoryDatabase().OpenUnitOfWork(),
            NullLogger<RunnerSlotReconcileJob>.Instance);

        (await job.ExecuteAsync(default)).ShouldBe(0);

        store.Marks.ShouldBe([(id, "failed:the intent names no session")]);
    }

    private sealed class Store : IRunnerSlotStore
    {
        public List<bool> Scans { get; } = [];
        public List<RunnerSlotPendingIntent> Pending { get; } = [];
        public List<(Guid, string)> Marks { get; } = [];

        public Task<List<RunnerSlotPendingIntent>> ListPendingAsync(bool localCustodyOnly, CancellationToken ct)
        {
            Scans.Add(localCustodyOnly);
            return Task.FromResult(Pending.ToList());
        }

        public Task SetRetryMessageAsync(Guid intentId, string message, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> MarkPendingAsync(Guid intentId, string failureReason, CancellationToken ct)
        {
            Marks.Add((intentId, failureReason));
            return Task.FromResult(1);
        }

        public Task<Dictionary<Guid, SeatDesktopRow>> LoadDesktopAsync(Guid[] sessionIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<RunnerSlotIntentState>> ListIntentStatesAsync(IReadOnlyCollection<Guid> intentIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerSlotIntentHistoryDto?> FindIntentAsync(Guid intentId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<RunnerSlotIntentHistoryDto>> ListPendingPageAsync(RunnerSlotPendingRunnerFilter? runner, Guid? sessionId, Guid? after,
            int take, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> ClaimPendingAsync(Guid sessionId, string direct, string swept, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentIncident?> LockIntentAsync(Guid intentId, CancellationToken ct) => throw new NotSupportedException();
        public Task LockObligationAsync(string key, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid?> FindObligationAsync(Guid? sessionId, string? failureReason, string? custodyIdentity, CancellationToken ct) =>
            throw new NotSupportedException();
        public void AddIncident(AgentIncident incident) => throw new NotSupportedException();
        public IUnitOfWork UnitOfWork { get; } = new InMemoryDatabase().OpenUnitOfWork();
        public Task StopReleasedAsync(Guid sessionId, DateTime requestedAt, string reason, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task RecordEndProofAsync(Guid sessionId, DateTime generation, string proof, string[] keep, CancellationToken ct) => Task.CompletedTask;
        public Task CloseStoppingAsync(Guid sessionId, DateTime generation, DateTime now, string proof, CancellationToken ct) => Task.CompletedTask;
        public Task<Guid?> FindPointerAgentIdAsync(string sessionKey, CancellationToken ct) => throw new NotSupportedException();
        public Task<VerificationExecution?> FindExecutionAsync(Guid executionId, Guid sessionId, DateTime generation, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Directory : ISessionRunnerDirectory
    {
        public IReadOnlyList<string> KnownRunnerIds => [];
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public int? DeclaredCapacity(string runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
    }
}
