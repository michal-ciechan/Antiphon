using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Settings;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="PoolDelegateRelease"/>'s persistence-backed rules over an in-memory <see cref="IPoolDelegateReleaseStore"/>
/// (CARD-1729 Phase 9): terminal evidence without a runtime, the kill-then-verify outcome, and the once-only unresolved
/// incident. The dispatcher and settlement classes keep the end-to-end releases; Phase9PoolDelegateReleaseStoreTests
/// covers the reads.
/// </summary>
[Category("Unit")]
public sealed class PoolDelegateReleaseUnitTests
{
    [Test]
    public async Task C2883_Secondary_pool_verification_deadline_cannot_prove_a_stopped_process_is_gone()
    {
        var store = new FakeStore();
        var id = Guid.NewGuid();
        store.Sessions[id] = new(SessionStatus.Stopped, null);
        var runner = new SessionReconciliationFixture.FakeRunnerClient { ListError = new TaskCanceledException() };
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var runtime = new AgentSessionRuntime(runner, new MockEventBus(), Options.Create(new AgentSessionSettings()),
            provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<AgentSessionRuntime>.Instance);

        (await PoolDelegateRelease.IsSessionTerminalAsync(store, id, runtime, default)).ShouldBeFalse();
        runner.ListError = null;
        (await PoolDelegateRelease.IsSessionTerminalAsync(store, id, runtime, default)).ShouldBeTrue();
    }

    [Test]
    public async Task C2883_A_kill_deadline_keeps_the_owner_and_caller_cancellation_propagates()
    {
        var store = new FakeStore();
        var session = Guid.NewGuid();
        store.Sessions[session] = new(SessionStatus.Running, "east");
        var agent = new Agent { Id = Guid.NewGuid(), Name = "pool" };
        using var stop = new CancellationTokenSource();
        Task<PoolDelegateRelease.KillOutcome> KillAsync() => PoolDelegateRelease.KillAndVerifyAsync(
            store, agent, session, (_, _) => throw new TaskCanceledException(), NullLogger.Instance, null, stop.Token);

        (await KillAsync()).ShouldBe(PoolDelegateRelease.KillOutcome.SessionStillLive);
        stop.Cancel();
        await Should.ThrowAsync<TaskCanceledException>(() => KillAsync());
    }

    [Test]
    [Arguments(null, null, false)]
    [Arguments(SessionStatus.Stopped, null, true)]
    [Arguments(SessionStatus.Stopped, "runner-a", false)]
    [Arguments(SessionStatus.Failed, null, false)]
    [Arguments(SessionStatus.Running, null, false)]
    public async Task Without_a_runtime_only_a_locally_recorded_Stopped_row_is_terminal(
        SessionStatus? status, string? runnerId, bool terminal)
    {
        var store = new FakeStore();
        var sessionId = Guid.NewGuid();
        if (status is { } s)
            store.Sessions[sessionId] = new PoolDelegateSessionState(s, runnerId);
        (await PoolDelegateRelease.IsSessionTerminalAsync(store, sessionId, null, default)).ShouldBe(terminal,
            status is null ? "a missing row is not exit evidence" : null);
        (await PoolDelegateRelease.IsSessionTerminalAsync(store, null, null, default)).ShouldBeTrue("no session to wait for");
    }

    [Test]
    public async Task A_failed_kill_is_logged_and_the_outcome_is_the_terminal_read_after_it()
    {
        var store = new FakeStore();
        var sessionId = Guid.NewGuid();
        var agent = new Agent { Id = Guid.NewGuid(), Name = "pool" };
        var killed = new List<Guid>();

        (await PoolDelegateRelease.KillAndVerifyAsync(store, agent, sessionId,
            (id, _) => { killed.Add(id); store.Sessions[id] = new(SessionStatus.Stopped, null); return Task.CompletedTask; },
            NullLogger.Instance, null, default)).ShouldBe(PoolDelegateRelease.KillOutcome.SessionTerminal);
        killed.ShouldBe([sessionId]);

        var live = Guid.NewGuid();
        store.Sessions[live] = new(SessionStatus.Running, null);
        (await PoolDelegateRelease.KillAndVerifyAsync(store, agent, live,
            (_, _) => throw new InvalidOperationException("runner down"),
            NullLogger.Instance, null, default)).ShouldBe(PoolDelegateRelease.KillOutcome.SessionStillLive);
        store.Reads.ShouldBe([sessionId, live]);
    }

    [Test]
    public async Task The_unresolved_incident_is_staged_once_per_agent_and_session_and_never_saved_here()
    {
        var store = new FakeStore();
        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 6, 14, 0, 0, DateTimeKind.Utc);
        var longMessage = new string('m', AgentIncident.MessageMaxLength + 10);

        await PoolDelegateRelease.RecordUnresolvedOnceAsync(store, agentId, sessionId, longMessage, now, default);
        await PoolDelegateRelease.RecordUnresolvedOnceAsync(store, agentId, sessionId, "again", now, default);
        await PoolDelegateRelease.RecordUnresolvedOnceAsync(store, agentId, null, "no session", now, default);

        store.Incidents.Count.ShouldBe(2);
        var first = store.Incidents[0];
        first.Kind.ShouldBe(AgentIncidentKind.DelegateReleaseUnresolved);
        first.Severity.ShouldBe(AlertSeverity.Error);
        first.CreatedAt.ShouldBe(now);
        first.Message.Length.ShouldBeLessThanOrEqualTo(AgentIncident.MessageMaxLength);
        store.Incidents[1].SessionId.ShouldBeNull();
    }

    private sealed class FakeStore : IPoolDelegateReleaseStore
    {
        public Dictionary<Guid, PoolDelegateSessionState> Sessions { get; } = [];
        public List<AgentIncident> Incidents { get; } = [];
        public List<Guid> Reads { get; } = [];

        public Task<PoolDelegateSessionState?> ReadSessionStateAsync(Guid sessionId, CancellationToken ct)
        {
            Reads.Add(sessionId);
            return Task.FromResult(Sessions.GetValueOrDefault(sessionId));
        }

        public Task<bool> HasReleaseUnresolvedAsync(Guid agentId, Guid? sessionId, CancellationToken ct) =>
            Task.FromResult(Incidents.Any(i => i.AgentId == agentId && i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.DelegateReleaseUnresolved));

        public void AddIncident(AgentIncident incident) => Incidents.Add(incident);
    }
}
