using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Caching.Memory;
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
        public Task<List<Guid>> ListOwedReportsAsync(DateTime cutoff, Guid sessionId, CancellationToken ct) =>
            Task.FromResult<List<Guid>>([ReportId]);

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
