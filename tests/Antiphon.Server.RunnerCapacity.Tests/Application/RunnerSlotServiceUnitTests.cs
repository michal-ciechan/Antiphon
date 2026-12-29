using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0653 / CARD-0679 D-7 release-intent rules over an in-memory <see cref="IRunnerSlotStore"/> (CARD-1729 Phase 9).
/// Phase9RunnerSlotStoreTests covers the intent queries, set-based marks, the SKIP LOCKED row lock and the obligation
/// lock on PostgreSQL; the runner round trips stay in RunnerSlotEndpointTests, PhoneHomeDeferredKillTests and
/// C2074IncidentCapIntentTests.
/// </summary>
[Category("Unit")]
public sealed class RunnerSlotServiceUnitTests
{
    private static readonly DateTime T0 = new(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2883_Silent_slot_owner_keeps_both_intents_and_another_owner_is_checked(bool remote)
    {
        var store = new Store();
        store.Intent("pending:east");
        store.Intent("pending:orphan:east");
        var last = store.Intent("pending:west");
        var silent = new SeatOccupancySamplerPostgresTests.ListingClient
        {
            ListError = remote
                ? new PhoneHomeTransportException(PhoneHomeProblemTypes.RequestTimeout, "silent")
                : new TaskCanceledException(),
        };
        var healthy = new SeatOccupancySamplerPostgresTests.ListingClient
        {
            Sessions = [new SessionRunnerSessionDto(last.SessionId!.Value, 1, T0, "Running", null, AgentExitReason.Unknown, 1)],
        };
        var directory = new ThrowingDirectory { Find = id => id == "east" ? silent : healthy };

        (await RunnerSlotService.ReconcilePendingReleasesAsync(directory, store, store.UnitOfWork, default)).ShouldBeEmpty();

        silent.Lists.ShouldBe(1);
        healthy.Lists.ShouldBe(1);
        store.Incidents.Select(i => i.FailureReason).ShouldBe(["pending:east", "pending:orphan:east", "pending:west"]);
    }

    [Test]
    public async Task Intent_outcomes_read_released_failed_closed_and_pending_from_the_marker()
    {
        var store = new Store();
        var released = store.Intent("reconciled");
        var custody = store.Intent("reconciled:custody-release:server2:1/" + Guid.NewGuid());
        var failed = store.Intent("failed:refused");
        var closed = store.Intent("closed:2026 by op: done");
        var pending = store.Intent("pending:server2");

        var outcomes = await RunnerSlotService.IntentOutcomesAsync(store,
            [released.Id, custody.Id, failed.Id, closed.Id, pending.Id], default);

        outcomes.Select(o => o.Outcome).ShouldBe(["released", "released", "failed", "closed", "pending"]);
        (await RunnerSlotService.IntentOutcomesAsync(store, [], default)).ShouldBeEmpty();
        store.StateReads.ShouldBe(1, "an empty id list reads nothing");
    }

    [Test]
    public async Task Close_settles_a_pending_intent_once_and_a_missing_one_is_not_found()
    {
        var store = new Store();
        var intent = store.Intent("pending:server2");
        var clock = new FakeTimeProvider(new DateTimeOffset(T0));

        var closed = await RunnerSlotService.CloseIntentAsync(store, intent.Id, "operator", "seat gone", clock, default);

        closed.FailureReason.ShouldBe($"closed:{clock.GetUtcNow():O} by operator: seat gone (was pending:server2)");
        intent.FailureReason.ShouldBe(closed.FailureReason);
        var settled = await Should.ThrowAsync<ConflictException>(() =>
            RunnerSlotService.CloseIntentAsync(store, intent.Id, "operator", "again", clock, default));
        settled.Code.ShouldBe("runner_slot_intent_settled");
        await Should.ThrowAsync<NotFoundException>(() => RunnerSlotService.GetIntentAsync(store, Guid.NewGuid(), default));
    }

    [Test]
    public async Task The_pending_page_names_the_runner_markers_and_returns_a_cursor_only_past_the_limit()
    {
        var store = new Store();
        for (var i = 0; i < 3; i++)
            store.Intent("pending:server2");

        var full = await RunnerSlotService.ListPendingIntentsAsync(store, "server2", null, null, 2, default);
        full.Intents.Count.ShouldBe(2);
        full.NextAfter.ShouldBe(full.Intents[^1].IntentId);
        store.LastTake.ShouldBe(3, "one past the limit tells whether a next page exists");
        store.LastFilter.ShouldBe(new RunnerSlotPendingRunnerFilter("pending:server2", "pending:orphan:server2",
            "pending:kill-generation:server2:", "pending:custody-release:" + (RunnerRequestIntent.CanonicalRunnerId("server2") ?? "") + ":"));

        var last = await RunnerSlotService.ListPendingIntentsAsync(store, null, null, null, 5, default);
        last.Intents.Count.ShouldBe(3);
        last.NextAfter.ShouldBeNull();
        store.LastFilter.ShouldBeNull();
    }

    [Test]
    public async Task Reconcile_fails_an_intent_with_no_session_and_leaves_a_custody_retry_that_is_not_due()
    {
        var store = new Store();
        var orphanless = store.Intent("pending:server2", noSession: true);
        var notDue = store.Intent(FormattableString.Invariant(
            $"pending:custody-release:server2:{T0.Ticks}/{Guid.NewGuid():D}/{T0.AddHours(1).Ticks}"));
        var work = new InMemoryDatabase().OpenUnitOfWork();

        var finished = await RunnerSlotService.ReconcilePendingReleasesAsync(
            new ThrowingDirectory(), store, work, default, new FakeTimeProvider(new DateTimeOffset(T0)));

        finished.ShouldBeEmpty();
        orphanless.FailureReason.ShouldBe("failed:the intent names no session");
        notDue.FailureReason!.ShouldStartWith("pending:custody-release:");
        store.Locked.ShouldBeEmpty("a retry that is not due takes no row lock");
    }

    [Test]
    public async Task A_deferred_kill_is_recorded_once_per_runner_session_and_generation_under_its_obligation_lock()
    {
        var store = new Store();
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var session = Guid.NewGuid();

        var first = await RunnerSlotService.RecordDeferredKillAsync(store, work, "server2", session, T0, "  lost  ", default);
        var again = await RunnerSlotService.RecordDeferredKillAsync(store, work, "server2", session, T0, "lost again", default);

        again.ShouldBe(first);
        var intent = store.Incidents.ShouldHaveSingleItem();
        (intent.Id, intent.Kind, intent.SessionId, intent.Message, intent.FailureReason).ShouldBe(
            (first, AgentIncidentKind.RunnerSlotReleaseIntent, (Guid?)session, "lost", $"pending:kill-generation:server2:{T0.Ticks}"));
        store.ObligationKeys.ShouldBe([
            $"runner-slot-release:{session:D}:pending:kill-generation:server2:{T0.Ticks}",
            $"runner-slot-release:{session:D}:pending:kill-generation:server2:{T0.Ticks}",
        ]);
        work.InTransaction.ShouldBeFalse("the owned transaction ended with the record");
    }

    private sealed class Store : IRunnerSlotStore
    {
        public List<AgentIncident> Incidents { get; } = [];
        public List<Guid> Locked { get; } = [];
        public List<string> ObligationKeys { get; } = [];
        public int StateReads { get; private set; }
        public int LastTake { get; private set; }
        public RunnerSlotPendingRunnerFilter? LastFilter { get; private set; }

        public AgentIncident Intent(string failureReason, bool noSession = false)
        {
            var incident = new AgentIncident
            {
                Id = Guid.NewGuid(), SessionId = noSession ? null : Guid.NewGuid(), Kind = AgentIncidentKind.RunnerSlotReleaseIntent,
                Severity = AlertSeverity.Warning, Message = "why", FailureReason = failureReason, CreatedAt = T0.AddSeconds(Incidents.Count),
            };
            Incidents.Add(incident);
            return incident;
        }

        private IEnumerable<AgentIncident> Pending => Incidents.Where(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent
            && i.FailureReason?.StartsWith(RunnerSlotIntentMarkers.Pending, StringComparison.Ordinal) == true);

        public Task<Dictionary<Guid, SeatDesktopRow>> LoadDesktopAsync(Guid[] sessionIds, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<List<RunnerSlotPendingIntent>> ListPendingAsync(bool localCustodyOnly, CancellationToken ct) =>
            Task.FromResult(Pending.OrderBy(i => i.CreatedAt)
                .Select(i => new RunnerSlotPendingIntent(i.Id, i.SessionId, i.FailureReason, i.Message, i.CreatedAt)).ToList());

        public Task<List<RunnerSlotIntentState>> ListIntentStatesAsync(IReadOnlyCollection<Guid> intentIds, CancellationToken ct)
        {
            StateReads++;
            return Task.FromResult(Incidents.Where(i => intentIds.Contains(i.Id)).OrderBy(i => i.CreatedAt)
                .Select(i => new RunnerSlotIntentState(i.Id, i.SessionId, i.FailureReason)).ToList());
        }

        public Task<RunnerSlotIntentHistoryDto?> FindIntentAsync(Guid intentId, CancellationToken ct) =>
            Task.FromResult(Incidents.Where(i => i.Id == intentId && i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent)
                .Select(i => new RunnerSlotIntentHistoryDto(i.Id, i.SessionId, i.Message, i.FailureReason, i.CreatedAt)).SingleOrDefault());

        public Task<List<RunnerSlotIntentHistoryDto>> ListPendingPageAsync(
            RunnerSlotPendingRunnerFilter? runner, Guid? sessionId, Guid? after, int take, CancellationToken ct)
        {
            LastFilter = runner;
            LastTake = take;
            return Task.FromResult(Pending.OrderBy(i => i.Id).Take(take)
                .Select(i => new RunnerSlotIntentHistoryDto(i.Id, i.SessionId, i.Message, i.FailureReason, i.CreatedAt)).ToList());
        }

        public Task SetRetryMessageAsync(Guid intentId, string message, CancellationToken ct)
        {
            Pending.Single(i => i.Id == intentId).Message = message;
            return Task.CompletedTask;
        }

        public Task<int> MarkPendingAsync(Guid intentId, string failureReason, CancellationToken ct)
        {
            var hit = Pending.SingleOrDefault(i => i.Id == intentId);
            if (hit is not null)
                hit.FailureReason = failureReason;
            return Task.FromResult(hit is null ? 0 : 1);
        }

        public Task<int> ClaimPendingAsync(Guid sessionId, string direct, string swept, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<AgentIncident?> LockIntentAsync(Guid intentId, CancellationToken ct)
        {
            Locked.Add(intentId);
            return Task.FromResult(Incidents.SingleOrDefault(i => i.Id == intentId));
        }

        public Task LockObligationAsync(string key, CancellationToken ct)
        {
            ObligationKeys.Add(key);
            return Task.CompletedTask;
        }

        public Task<Guid?> FindObligationAsync(Guid? sessionId, string? failureReason, string? custodyIdentity, CancellationToken ct) =>
            Task.FromResult(Incidents.Where(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent && i.SessionId == sessionId
                    && (custodyIdentity is null ? i.FailureReason == failureReason
                        : i.FailureReason?.Contains(custodyIdentity, StringComparison.Ordinal) == true))
                .OrderBy(i => i.CreatedAt).ThenBy(i => i.Id).Select(i => (Guid?)i.Id).FirstOrDefault());

        public void AddIncident(AgentIncident incident) => Incidents.Add(incident);

        public IUnitOfWork UnitOfWork { get; } = new InMemoryDatabase().OpenUnitOfWork();
        public Task StopReleasedAsync(Guid sessionId, DateTime requestedAt, string reason, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task RecordEndProofAsync(Guid sessionId, DateTime generation, string proof, string[] keep, CancellationToken ct) => Task.CompletedTask;
        public Task CloseStoppingAsync(Guid sessionId, DateTime generation, DateTime now, string proof, CancellationToken ct) => Task.CompletedTask;
        public Task<Guid?> FindPointerAgentIdAsync(string sessionKey, CancellationToken ct) => throw new NotSupportedException();

        public Task<VerificationExecution?> FindExecutionAsync(Guid executionId, Guid sessionId, DateTime generation, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class ThrowingDirectory : ISessionRunnerDirectory
    {
        public IReadOnlyList<string> KnownRunnerIds => [];
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public Func<string?, ISessionRunnerClient>? Find { get; init; }
        public ISessionRunnerClient Resolve(string? runnerId) => Find?.Invoke(runnerId) ?? throw new NotSupportedException();
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public int? DeclaredCapacity(string runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
    }
}
