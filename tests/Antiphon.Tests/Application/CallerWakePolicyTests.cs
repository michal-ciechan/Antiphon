using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class CallerWakePolicyTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Reports_require_an_idle_boundary_and_observe_the_claim_cooldown(bool working)
    {
        var store = new ReportStore { Working = working };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var unitOfWork = new InMemoryDatabase().OpenUnitOfWork();
        var service = new CallerWakeService(store, unitOfWork, shortfall: null!, TimeProvider.System, cache);

        var withoutTurnEnd = await PollAsync();
        withoutTurnEnd.ShouldNotBeNull();
        withoutTurnEnd.Idle.ShouldBeFalse();
        withoutTurnEnd.ReportTaskIds.ShouldBeEmpty();

        store.TurnEnded = true;
        var first = await PollAsync();
        first.ShouldNotBeNull();
        first.Idle.ShouldBe(!working);
        if (working)
        {
            first.ReportTaskIds.ShouldBeEmpty();
            store.Working = false;
            first = await PollAsync();
            first.ShouldNotBeNull();
        }

        first.ReportTaskIds.ShouldBe([store.ReportId]);
        var repeated = await PollAsync();
        repeated.ShouldNotBeNull();
        repeated.Idle.ShouldBeTrue();
        repeated.ReportTaskIds.ShouldBeEmpty();
        return;

        Task<CallerWakeService.Wake?> PollAsync() =>
            service.PollAsync(store.Agent.Id, store.Session.Id, store.Session.StartedAt, ReportStore.Token, default);
    }

    [Test]
    public async Task C2382_Unlisted_count_rides_only_a_claimed_report_wake()
    {
        var store = new ReportStore { TurnEnded = true };
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var database = new InMemoryDatabase();
        var a = new CallerWakeService(store, database.OpenUnitOfWork(), shortfall: null!, clock, cache);
        var b = new CallerWakeService(store, database.OpenUnitOfWork(), shortfall: null!, clock, cache);
        var id = store.ReportId;

        // (a) A claimed listing wake carries the store's remainder count.
        store.Page = new OwedReportPage([id], 3);
        var first = await PollAsync(a);
        first.ReportTaskIds.ShouldBe([id]);
        first.UnlistedReportCount.ShouldBe(3, "step a: the claimed wake carries the count");

        // (b) Inside the cooldown nothing is listed and nothing is counted.
        clock.Advance(TimeSpan.FromMinutes(1));
        var cooled = await PollAsync(a);
        cooled.ReportTaskIds.ShouldBeEmpty();
        cooled.UnlistedReportCount.ShouldBe(0, "step b: no listing inside the cooldown");

        // (c) B wins the claim from inside A's store read: A lost it and carries no count.
        clock.Advance(TimeSpan.FromMinutes(11));
        CallerWakeService.Wake? bWake = null;
        store.DuringList = async () => bWake = await PollAsync(b);
        var lost = await PollAsync(a);
        lost.ReportTaskIds.ShouldBeEmpty("step c: A lost the claim");
        lost.UnlistedReportCount.ShouldBe(0, "step c: a lost claim carries no count");
        lost.Idle.ShouldBeTrue();
        bWake.ShouldNotBeNull();
        bWake.ReportTaskIds.ShouldBe([id]);
        bWake.UnlistedReportCount.ShouldBe(3, "step c: the winner carries the count");

        // (d) An aged-only page lists nothing, so it never wakes with a count.
        clock.Advance(TimeSpan.FromMinutes(11));
        store.Page = new OwedReportPage([], 5);
        var agedOnly = await PollAsync(a);
        agedOnly.ReportTaskIds.ShouldBeEmpty();
        agedOnly.UnlistedReportCount.ShouldBe(0, "step d: an aged-only backlog does not wake");
        return;

        async Task<CallerWakeService.Wake> PollAsync(CallerWakeService service)
        {
            var wake = await service.PollAsync(store.Agent.Id, store.Session.Id, store.Session.StartedAt, ReportStore.Token, default);
            wake.ShouldNotBeNull();
            return wake;
        }
    }

    private sealed class ReportStore : ICallerWakeStore
    {
        public const string Token = "test-task-token";
        public Agent Agent { get; } = new() { Id = Guid.NewGuid() };
        public AgentSession Session { get; } = new()
        {
            Id = Guid.NewGuid(), AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
            StartedAt = DateTime.UtcNow.Date,
        };
        public Guid ReportId { get; } = Guid.NewGuid();
        public bool TurnEnded { get; set; }
        public bool Working { get; set; }

        public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
            Task.FromResult(Agent.Id == agentId ? Agent : null);

        public Task<AgentSession?> FindTaskSessionAsync(Guid agentId, string hash, CancellationToken ct) =>
            Task.FromResult(Agent.Id == agentId && hash == AgentTaskService.HashToken(Token) ? Session : null);

        public Task<long> LastSequenceAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(TurnEnded ? 1L : 0L);
        public Task<bool> HasTurnEndAsync(Guid sessionId, DateTime started, CancellationToken ct) => Task.FromResult(TurnEnded);
        public Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(Working);
        public OwedReportPage? Page { get; set; }
        public Func<Task>? DuringList { get; set; }

        public async Task<OwedReportPage> ListOwedReportsAsync(DateTime cutoff, DateTime horizon, Guid sessionId, CancellationToken ct)
        {
            if (DuringList is { } during)
            {
                DuringList = null;
                await during();
            }
            return Page ?? new OwedReportPage([ReportId], 0);
        }

        public Task<bool> HasTranscriptAfterAsync(Guid sessionId, long observed, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> IsCurrentSessionAsync(Guid sessionId, DateTime started, CancellationToken ct) =>
            Task.FromResult(sessionId == Session.Id && started == Session.StartedAt);

        public Task<AgentSession?> FindStandingSessionAsync(Guid sessionId, string hash, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> IsStandingOrchestratorAsync(Guid agentId, string bundle, AgentTaskRole specialistRole, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<KeepSixOrchestrator?> FindReminderAsync(Guid agentId, Guid sessionId, DateTime now, DateTime cutoff,
            string noteHeader, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> ClaimReminderAsync(Guid agentId, Guid sessionId, DateTime now, DateTime cutoff, string noteHeader,
            Guid? outstandingMessageId, long revision, long observed, CancellationToken ct) => throw new NotSupportedException();
    }
}
