using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="PolicyRefreshService"/>'s front-door refusals over an in-memory <see cref="IPolicyRefreshStore"/>
/// (CARD-1729 Phase 9): every refusal happens before the runtime, the runner or the bundle read is reached.
/// PolicyRefreshServiceTests keeps the relaunch and notify lanes in the bridge harness; Phase9PolicyRefreshStoreTests
/// covers the queries.
/// </summary>
[Category("Unit")]
public sealed class PolicyRefreshServiceUnitTests
{
    [Test]
    public async Task A_disabled_sweep_opens_no_scope()
    {
        var world = new World(enabled: false);
        (await world.Service.SweepAsync(default)).ShouldBe(0);
        world.Store.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task A_missing_agent_is_not_found_and_a_pool_or_sessionless_agent_is_not_resumable()
    {
        var world = new World();
        await Should.ThrowAsync<NotFoundException>(() => world.Service.RefreshAgentAsync(Guid.NewGuid(), false, default));

        var pool = world.Agent(Guid.NewGuid().ToString("D"), pool: true);
        (await Should.ThrowAsync<ConflictException>(() => world.Service.RefreshAgentAsync(pool.Id, false, default)))
            .Code.ShouldBe(PolicyRefreshService.NotResumableCode);
        var sessionless = world.Agent("not-a-session");
        (await Should.ThrowAsync<ConflictException>(() => world.Service.RefreshAgentAsync(sessionless.Id, true, default)))
            .Code.ShouldBe(PolicyRefreshService.NotResumableCode);
        var stopped = world.Agent(Guid.NewGuid().ToString("D"));
        (await Should.ThrowAsync<ConflictException>(() => world.Service.RefreshAgentAsync(stopped.Id, true, default)))
            .Code.ShouldBe(PolicyRefreshService.NotResumableCode);

        world.Store.Calls.ShouldBe(["agent", "agent", "agent", "agent", "running-session"],
            "the pool and sessionless agents never read a session");
    }

    [Test]
    [Arguments("card")]
    [Arguments("herdr")]
    [Arguments("no-stamp")]
    [Arguments("off")]
    public async Task An_unrefreshable_session_or_an_Off_agent_is_refused_before_the_bundle_read(string shape)
    {
        var world = new World();
        var sessionId = Guid.NewGuid();
        var agent = world.Agent(sessionId.ToString("D"));
        var session = new AgentSession
        {
            Id = sessionId, Status = SessionStatus.Running, AgentKind = AgentKind.ClaudeCode, ComposedBundleStamp = "b1",
        };
        switch (shape)
        {
            case "card": session.CardId = Guid.NewGuid(); break;
            case "herdr": session.SessionBackend = SessionBackend.Herdr; break;
            case "no-stamp": session.ComposedBundleStamp = null; break;
            case "off": agent.PolicyRefreshMode = PolicyRefreshMode.Off; break;
        }
        world.Store.Running[sessionId] = session;

        (await Should.ThrowAsync<ConflictException>(() => world.Service.RefreshAgentAsync(agent.Id, true, default)))
            .Code.ShouldBe(PolicyRefreshService.NotResumableCode);
        world.Store.Calls.ShouldBe(["agent", "running-session"]);
    }

    private sealed class World
    {
        public FakeStore Store { get; } = new();
        public PolicyRefreshService Service { get; }

        public World(bool enabled = true)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IPolicyRefreshStore>(Store);
            var settings = new SupervisionSettings();
            settings.PolicyRefresh.Enabled = enabled;
            // Every refusal precedes the runtime and the runner, so the unit builds neither.
            Service = new PolicyRefreshService(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                null!, null!, Options.Create(settings), TimeProvider.System, NullLogger<PolicyRefreshService>.Instance);
        }

        public Agent Agent(string? persistentSessionId, bool pool = false)
        {
            var agent = new Agent
            {
                Id = Guid.NewGuid(), Name = "refresh", Kind = AgentKind.ClaudeCode, AlwaysOn = true,
                IsPoolDelegate = pool, PersistentSessionId = persistentSessionId,
            };
            Store.Agents[agent.Id] = agent;
            return agent;
        }
    }

    private sealed class FakeStore : IPolicyRefreshStore
    {
        public Dictionary<Guid, Agent> Agents { get; } = [];
        public Dictionary<Guid, AgentSession> Running { get; } = [];
        public List<string> Calls { get; } = [];

        private Task<T> Call<T>(string name, T value)
        {
            Calls.Add(name);
            return Task.FromResult(value);
        }

        public Task<List<Agent>> ListStandingAgentsAsync(CancellationToken ct) => Call("standing", Agents.Values.ToList());
        public Task<Dictionary<Guid, AgentSession>> ListRunningSessionsAsync(List<Guid> sessionIds, CancellationToken ct) =>
            Call("running-sessions", Running);
        public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) => Call("agent", Agents.GetValueOrDefault(agentId));
        public Task<AgentSession?> FindRunningSessionAsync(Guid sessionId, CancellationToken ct) =>
            Call("running-session", Running.GetValueOrDefault(sessionId));
        public Task<List<AgentBundleKey>> ReadBundleAttachmentsAsync(Guid agentId, CancellationToken ct) =>
            Call("bundles", new List<AgentBundleKey>());
        public Task<AgentSession> ReadSessionAsync(Guid sessionId, CancellationToken ct) => Call("session", Running[sessionId]);
        public Task<AgentSupervisionState?> FindSupervisionStateAsync(Guid agentId, CancellationToken ct) =>
            Call<AgentSupervisionState?>("supervision", null);
        public Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) => Call("working", false);
        public Task<bool> HasBlockingQueueRowAsync(Guid sessionId, CancellationToken ct) => Call("queue", false);
        public Task<DateTime?> ReadNewestTranscriptAtAsync(Guid sessionId, CancellationToken ct) => Call<DateTime?>("newest", null);
        public Task<bool> HasPolicyActionSinceAsync(Guid agentId, DateTime since, CancellationToken ct) => Call("recent", false);
        public Task<SessionStatus?> ReadSessionStatusAsync(Guid sessionId, CancellationToken ct) =>
            Call<SessionStatus?>("status", null);
    }
}
