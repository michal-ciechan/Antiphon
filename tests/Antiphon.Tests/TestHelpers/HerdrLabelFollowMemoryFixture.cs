using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Antiphon.Tests.TestHelpers.Ports;

namespace Antiphon.Tests.TestHelpers;

internal sealed class HerdrLabelFollowMemoryFixture : IHerdrLabelFollowStore
{
    private readonly InMemoryUnitOfWork _work = new InMemoryDatabase().OpenUnitOfWork();

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 9, 16, 0, 0, 0, TimeSpan.Zero));
    public Guid AgentId { get; } = Guid.NewGuid();
    public Guid SessionId { get; } = Guid.NewGuid();
    public Guid EditToken { get; } = Guid.NewGuid();
    public SessionRunnerSessionDto Dto { get; set; } = null!;
    public FakeSessionRunnerClient Runner { get; } = new();
    public HerdrLabelFollowDbFixture.RecordingBus Bus { get; } = new();
    public HerdrLabelFollowSettings Settings { get; } = new();
    public int Polls { get; private set; }
    public Agent? Agent { get; set; }
    private AgentSession Session { get; }

    public HerdrLabelFollowMemoryFixture()
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        Agent = new Agent
        {
            Id = AgentId, Name = "Follow", PersistentSessionId = SessionId.ToString(),
            SessionBackend = SessionBackend.Herdr, HerdrTabLabel = "Old",
            HerdrWorkspaceLabel = "Old workspace", HerdrPlacementEditToken = EditToken,
        };
        Session = new AgentSession
        {
            Id = SessionId, StandingAgentId = AgentId, SessionBackend = SessionBackend.Herdr,
            Status = SessionStatus.Running, StartedAt = now,
        };
        Dto = new(SessionId, 4243, now, "Running", null, AgentExitReason.Unknown, 0, Backend: SessionBackends.Herdr,
            HerdrOrigin: HerdrPaneOrigins.Launched, AcceptedStartedAt: now,
            LabelObservation: new(1, SessionId, now, "w1", "w1:t1", "w1:p1", HerdrPaneOrigins.Launched,
                new(1, AgentId, EditToken, "Old workspace", "Old"), 1, now, now.AddHours(1), "validated", "New", "New workspace", true));
        Runner.GetOverride = (_, _) => { Polls++; return Task.FromResult(Dto); };
    }

    public HerdrLabelFollowService Service() =>
        new(this, _work, Runner, Bus, Clock, Options.Create(Settings), NullLogger<HerdrLabelFollowService>.Instance);

    public Task<bool> ApplyAsync() => Service().ApplyAsync(AgentId, Dto, CancellationToken.None);

    public void Mutate(Action<Agent, AgentSession> change) => change(Agent!, Session);

    public Task<List<Guid>> ListCandidatesAsync(CancellationToken ct) =>
        throw new InvalidOperationException("A disabled sweep must skip the candidate query.");

    public Task<string?> ReadPointerAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(Agent?.PersistentSessionId);

    public Task<Agent?> LockPlacementAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(Agent is { } row && row.Id == agentId ? InMemoryRows<Agent>.Copy(row) : null);

    public Task<AgentSession?> ReadSessionAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult<AgentSession?>(Session.Id == sessionId ? Session : null);

    public Task<int> TryFollowAsync(Guid agentId, string? pointer, Guid editToken, Guid sessionId,
        DateTime generation, long sequence, string? tab, string? workspace, DateTime updatedAt, CancellationToken ct)
    {
        // These cases use a single writer. Cross-connection fencing and rollback stay on PostgreSQL.
        var agent = Agent!;
        agent.HerdrTabLabel = tab;
        agent.HerdrWorkspaceLabel = workspace;
        agent.UpdatedAt = updatedAt;
        agent.HerdrLabelFollowSessionId = sessionId;
        agent.HerdrLabelFollowStartedAt = generation;
        agent.HerdrLabelFollowSequence = sequence;
        return Task.FromResult(1);
    }

    public Task ReloadAsync(Agent agent, CancellationToken ct) => Task.CompletedTask;
}
