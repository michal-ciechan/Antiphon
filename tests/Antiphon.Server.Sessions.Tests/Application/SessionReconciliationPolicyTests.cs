using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class SessionReconciliationPolicyTests
{
    [Test]
    public async Task Session_unknown_to_runner_is_failed_and_its_agent_reset()
    {
        var world = new World();
        var session = world.SeedSession(SessionStatus.Running, world.Now.AddMinutes(-10));
        var agent = world.SeedAgent(session.Id, world.Now.AddMinutes(-10));

        await world.Service.ScanAsync(CancellationToken.None);

        var dbSession = world.Sessions.Snapshot().ShouldHaveSingleItem();
        dbSession.Status.ShouldBe(SessionStatus.Failed);
        dbSession.FailureReason.ShouldNotBeNull().ShouldContain("does not know this session");
        dbSession.HerdrSupervisionFailureKind.ShouldBeNull();
        dbSession.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        dbSession.EndedAt.ShouldNotBeNull();
        world.Agents.FirstOrDefault(row => row.Id == agent.Id).ShouldNotBeNull().Status.ShouldBe(AgentStatus.Failed);
        world.Events.PublishedEvents.ShouldContain(e => e.EventName == "SessionExited");
        world.Events.PublishedEvents.ShouldContain(e => e.EventName == "AgentChanged");
    }

    [Test]
    public async Task Starting_session_within_grace_is_left_alone()
    {
        var world = new World();
        var session = world.SeedSession(SessionStatus.Starting, world.Now);
        world.SeedAgent(session.Id, world.Now);

        await world.Service.ScanAsync(CancellationToken.None);

        world.Sessions.Snapshot().ShouldHaveSingleItem().Status.ShouldBe(SessionStatus.Starting);
        world.Agents.Snapshot().ShouldHaveSingleItem().Status.ShouldBe(AgentStatus.Running);
    }

    [Test]
    public async Task Working_agent_within_grace_is_left_alone_even_without_live_session()
    {
        var world = new World();
        world.SeedAgent(Guid.NewGuid(), world.Now);

        await world.Service.ScanAsync(CancellationToken.None);

        world.Agents.Snapshot().ShouldHaveSingleItem().Status.ShouldBe(AgentStatus.Running);
    }

    private sealed class World
    {
        public DateTime Now { get; } = DateTime.UtcNow;
        public InMemoryRows<AgentSession> Sessions { get; } = new(s => s.Id);
        public InMemoryRows<Agent> Agents { get; } = new(a => a.Id);
        public MockEventBus Events { get; } = new();
        public SessionReconciliationService Service { get; }

        public World()
        {
            var database = new InMemoryDatabase();
            database.Table(Sessions, row => row.Id);
            database.Table(Agents, row => row.Id);
            var unitOfWork = database.OpenUnitOfWork();
            Service = new SessionReconciliationService(
                new Store(Sessions, Agents, unitOfWork), unitOfWork, new InMemoryRowLocks(unitOfWork),
                new HerdrLane(new HerdrPendingAlertState()),
                new SessionReconciliationFixture.FakeRunnerClient { Sessions = [] },
                Events, new NoOpAlerts(), new RunnerReachabilityState(), new SessionReAdoptionState(),
                new SessionGenerationCompatState(), new UnavailableCensus(), new PtyHostCensusAlertState(),
                Options.Create(new SessionReconciliationSettings
                {
                    Enabled = true,
                    StartingGraceMs = 90_000,
                    AgentGraceMs = 120_000,
                    CensusAlertEnabled = false,
                }),
                new FakeTimeProvider(new DateTimeOffset(Now)), NullLogger<SessionReconciliationService>.Instance);
        }

        public AgentSession SeedSession(SessionStatus status, DateTime startedAt)
        {
            var row = new AgentSession { Id = Guid.NewGuid(), Status = status, StartedAt = startedAt };
            Sessions.Insert(row);
            return row;
        }

        public Agent SeedAgent(Guid sessionId, DateTime updatedAt)
        {
            var row = new Agent
            {
                Id = Guid.NewGuid(), Name = "standing agent", PersistentSessionId = sessionId.ToString("D"),
                Status = AgentStatus.Running, UpdatedAt = updatedAt,
            };
            Agents.Insert(row);
            return row;
        }
    }

    private sealed class NoOpAlerts : IAlertService
    {
        public Task RaiseAsync(AlertRaise alert, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class UnavailableCensus : IPtyHostCensusProbe
    {
        public PtyHostCensus Take() => PtyHostCensus.Unavailable;
    }

    private sealed class Store : ISessionReconciliationStore
    {
        private readonly InMemoryRows<AgentSession> _sessions;
        private readonly InMemoryRows<Agent> _agents;
        private List<AgentSession> _trackedSessions = [];
        private List<Agent> _trackedAgents = [];

        public Store(InMemoryRows<AgentSession> sessions, InMemoryRows<Agent> agents, InMemoryUnitOfWork unitOfWork)
        {
            _sessions = sessions;
            _agents = agents;
            unitOfWork.Participate(() =>
            {
                foreach (var session in _trackedSessions)
                    _sessions.Update(session);
                foreach (var agent in _trackedAgents)
                    _agents.Update(agent);
            }, () =>
            {
                _trackedSessions.Clear();
                _trackedAgents.Clear();
            });
        }

        public IRunnerSlotStore RunnerSlots => throw new NotSupportedException();
        public Task<int> DeferCancellationAsync(AgentSession session, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AgentSession>> ListPendingCancellationsAsync(string runnerId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> CompleteCancellationAsync(Guid sessionId, Guid? cardId, DateTime generation, DateTime now, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<AgentSession>> ListLiveAsync(SessionStatus[] liveStatuses, string? ownerRunnerId, CancellationToken ct) {
            _trackedSessions = _sessions.Snapshot().Where(s => s.RunnerId == ownerRunnerId
                && liveStatuses.Contains(s.Status)).ToList();
            return Task.FromResult(_trackedSessions);
        }

        public Task<List<StoredExitEvidence>> ListTerminalEvidenceAsync(Guid[] exitedIds, string? ownerRunnerId, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<AgentSession>> ListTerminalAsync(Guid[] exitedIds, string? ownerRunnerId, CancellationToken ct) => throw new NotSupportedException();

        public Task ReloadAsync(AgentSession row, CancellationToken ct) => Task.CompletedTask;

        public Task ReloadAsync(Agent row, CancellationToken ct) => Task.CompletedTask;

        public bool HasChanges() => false;

        public Task<List<InterruptedLaunchCandidate>> ListInterruptedLaunchCandidatesAsync(string? owner, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> BlocksLaunchResumeAsync(Guid sessionId, DateTime generation, CancellationToken ct) => throw new NotSupportedException();

        public void AddIncident(AgentIncident row) => throw new NotSupportedException();

        public Task<bool> HasChannelAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Dictionary<Guid, AgentSession>> FindSessionsAsync(List<Guid> ids, CancellationToken ct) => throw new NotSupportedException();

        public Task PersistEscalationIncidentAsync(AgentIncident incident, CancellationToken ct) => throw new NotSupportedException();

        public Task<Agent?> FindClaimantAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(_agents.FirstOrDefault(a => a.PersistentSessionId == sessionId.ToString("D")));

        public Task<List<Agent>> ListRunningAgentsAsync(CancellationToken ct) {
            _trackedAgents = _agents.Snapshot().Where(a => a.Status == AgentStatus.Running).ToList();
            return Task.FromResult(_trackedAgents);
        }

        public Task<bool> HasLiveSessionAsync(Guid sessionId, SessionStatus[] liveStatuses, CancellationToken ct) =>
            Task.FromResult(_sessions.Any(s => s.Id == sessionId && liveStatuses.Contains(s.Status)));

        public Task<List<Guid>> ListKnownIdsAsync(List<Guid> runningIds, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> CountLiveAsync(SessionStatus[] liveStatuses, CancellationToken ct) => throw new NotSupportedException();

        public Task<(Guid TaskId, DateTime DispatchedAt)?> FindUndeliveredDispatchAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<(Guid TaskId, DateTime DispatchedAt)?>(null);

        public Task<bool> CancelSettledSubjectCheckAsync(Guid sessionId, DateTime utcNow, CancellationToken ct) =>
            Task.FromResult(false);
    }
}
