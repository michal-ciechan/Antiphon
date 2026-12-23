using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class CompactionRecoveryUnitTests
{
    [Test]
    public async Task Agent_without_preamble_gets_incident_but_no_note()
    {
        var world = new RecoveryWorld(preamble: null);
        await using var provider = world.CreateProvider();

        await provider.GetRequiredService<CompactionRecoveryService>().OnCompactBoundaryAsync(world.SessionId, 4, default);

        world.Incidents.ShouldBe([(world.AgentId, world.SessionId, 4L)]);
        world.Notes.ShouldBeEmpty();
        world.FindSession().CompactionRecoveryWatermark.ShouldBe(4);
    }

    [Test]
    public async Task Compact_boundary_on_a_claude_orchestrator_session_does_not_add_a_second_note()
    {
        var world = new RecoveryWorld("You are {agentName}.");
        await using var provider = world.CreateProvider();

        await provider.GetRequiredService<CompactionRecoveryService>().OnCompactBoundaryAsync(world.SessionId, 8, default);

        world.Notes.ShouldBe([(ChannelPreamble.RecoveryNoteBody, "compaction:8:recovery")]);
        world.InstructionsReads.ShouldBe(0, "Claude keeps its orchestrator instructions through compaction");
    }

    private sealed class RecoveryWorld : ICompactionRecoveryStore, ICompactionRecoveryRuntime
    {
        private readonly InMemoryDatabase _db = new();
        private readonly InMemoryRows<AgentSession> _sessions;
        private readonly Agent _agent;

        public RecoveryWorld(string? preamble)
        {
            _sessions = _db.Table(new InMemoryRows<AgentSession>(s => s.Id), s => s.Id);
            _sessions.Insert(new AgentSession { Id = SessionId, AgentKind = AgentKind.ClaudeCode });
            _agent = new Agent { Id = AgentId, PersistentSessionId = SessionId.ToString("D"), SystemPromptAppend = preamble };
        }

        public Guid SessionId { get; } = Guid.NewGuid();
        public Guid AgentId { get; } = Guid.NewGuid();
        public List<(Guid AgentId, Guid SessionId, long Sequence)> Incidents { get; } = [];
        public List<(string Body, string Key)> Notes { get; } = [];
        public int InstructionsReads { get; private set; }

        public ServiceProvider CreateProvider() => new ServiceCollection()
            .AddSingleton<ICompactionRecoveryStore>(this)
            .AddSingleton<ICompactionRecoveryRuntime>(this)
            .AddScoped(_ => _db.OpenUnitOfWork())
            .AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<InMemoryUnitOfWork>())
            .AddScoped<ISetBasedWriter>(_ => new InMemorySetBasedWriter(_db))
            .AddSingleton<CompactionRecoveryService>()
            .BuildServiceProvider();

        public AgentSession FindSession() => _sessions.FirstOrDefault(s => s.Id == SessionId)!;

        public Task<bool> UsesGrokRulesAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(false);

        public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(_sessions.FirstOrDefault(s => s.Id == sessionId));

        public Task<Agent?> FindStandingAgentAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(sessionId == SessionId ? _agent : null);

        public Task<string?> ReadInstructionsNoteAsync(AgentSession session, CancellationToken ct)
        {
            InstructionsReads++;
            return Task.FromResult<string?>("Read the orchestrator instructions.");
        }

        public Task EnqueueAsync(Guid sessionId, string body, string actionKey, CancellationToken ct)
        {
            sessionId.ShouldBe(SessionId);
            Notes.Add((body, actionKey));
            return Task.CompletedTask;
        }

        public Task RecordIncidentAsync(Guid agentId, Guid sessionId, long sequence, CancellationToken ct)
        {
            Incidents.Add((agentId, sessionId, sequence));
            return Task.CompletedTask;
        }
    }
}
