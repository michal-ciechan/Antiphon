using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Session health passes that take no action, over an in-memory <see cref="ISessionHealthStore"/> (CARD-1729 Phase 9).
/// No supervisor is wired, so a pass that tried to record an incident would fail. The repair, degradation and arming
/// cases stay on PostgreSQL in <see cref="SessionHealthTests"/>.
/// </summary>
[Category("Unit")]
public sealed class SessionHealthServiceUnitTests
{
    [Test]
    public async Task Unavailable_connection_count_does_not_record_rc_degraded()
    {
        var h = new Harness();
        var sessionId = h.Standing();
        h.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: 10)];
        h.Probe.Armed = false;
        h.Probe.StateFileFound = false;
        h.Probe.Connections = 0;
        h.Probe.ConnectionCountMeasured = false;

        (await h.Health().TickAsync(CancellationToken.None)).ShouldBe(0);
        (await h.Health().TickAsync(CancellationToken.None)).ShouldBe(0);
        h.Actions.AutomaticArms.ShouldBeEmpty();
        h.Work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task Healthy_bridge_resets_streaks_and_takes_no_action()
    {
        var h = new Harness();
        var sessionId = h.Standing();
        h.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: 10)];
        h.Probe.Connections = 2;

        for (var i = 0; i < 5; i++)
            (await h.Health().TickAsync(CancellationToken.None)).ShouldBe(0);

        h.Actions.AutomaticArms.ShouldBeEmpty();
        h.Work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task Busy_session_is_never_probed_or_repaired()
    {
        // Idle gate of 5 min: a session whose sequence moves every tick never becomes idle.
        var h = new Harness(idleQuietMinutes: 5);
        var sessionId = h.Standing();
        h.Probe.Connections = 0;

        for (var seq = 1; seq <= 5; seq++)
        {
            h.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: seq)];
            (await h.Health().TickAsync(CancellationToken.None)).ShouldBe(0);
        }

        h.Actions.AutomaticArms.ShouldBeEmpty();
        h.Work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task No_probe_prompts_are_ever_sent_to_an_idle_session()
    {
        var h = new Harness();
        var sessionId = h.Standing();
        h.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: 10)];

        // Days of idle silence with a healthy bridge: no synthetic prompts, no restarts.
        for (var i = 0; i < 5; i++)
        {
            h.Clock.Advance(TimeSpan.FromHours(12));
            (await h.Health().TickAsync(CancellationToken.None)).ShouldBe(0);
        }

        h.Actions.AutomaticArms.ShouldBeEmpty();
    }

    [Test]
    public async Task Only_card_free_live_remote_control_sessions_of_always_on_agents_are_candidates()
    {
        var h = new Harness();
        h.Probe.Armed = true;
        h.Probe.Connections = 2;
        var sessionId = h.Standing();
        h.Store.Agents.Add(new Agent { Id = Guid.NewGuid(), Name = "unparsable", AlwaysOn = true, PersistentSessionId = "not-a-guid" });
        h.Runner.Sessions = [RunnerDto(sessionId, pid: 4242, lastSeq: 1)];

        (await h.Health().TickAsync(CancellationToken.None)).ShouldBe(0);

        h.Probe.Calls.ShouldBe(1, "the one candidate with a live runner pid is probed");
        h.Store.KindsAsked.ShouldAllBe(kinds => kinds.SequenceEqual(new[] { AgentKind.ClaudeCode }));
    }

    private static SessionRunnerSessionDto RunnerDto(Guid sessionId, int pid, long lastSeq) =>
        new(sessionId, pid, DateTime.UtcNow, "Running", null, AgentExitReason.Unknown, lastSeq);

    private sealed class Harness(int idleQuietMinutes = 0)
    {
        public Store Store { get; } = new();
        public CountingWork Work { get; } = new();
        public ControllableRunnerClient Runner { get; } = new();
        public FakeRcProbe Probe { get; } = new();
        public RecordingHealthActions Actions { get; } = new();
        public MutableTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        private readonly SessionHealthStateStore _state = new();

        public Guid Standing()
        {
            var now = Clock.GetUtcNow().UtcDateTime;
            var session = new AgentSession
            {
                Id = Guid.NewGuid(), DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
                Cwd = Path.GetTempPath(), CreatedAt = now, StartedAt = now, LastSeenAt = now,
            };
            Store.Sessions.Add(session);
            Store.Agents.Add(new Agent
            {
                Id = Guid.NewGuid(), Name = "Health", AlwaysOn = true, RemoteControlEnabled = true,
                PersistentSessionId = session.Id.ToString("D"),
            });
            return session.Id;
        }

        public SessionHealthService Health() => new(Store, Work, Runner, Probe, Actions, supervisor: null!, _state,
            Options.Create(new SupervisionSettings
            {
                RcWatch = new RcWatchSettings
                {
                    Enabled = true,
                    IdleQuietMinutes = idleQuietMinutes,
                    ConsecutiveFailedProbesBeforeAction = 2,
                    ReArmAttemptsBeforeRestart = 1,
                    ReArmSettleMinutes = 0,
                },
            }),
            new MockEventBus(), Clock, NullLogger<SessionHealthService>.Instance);
    }

    private sealed class Store : ISessionHealthStore
    {
        private static readonly SessionStatus[] Live = [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

        public List<Agent> Agents { get; } = [];
        public List<AgentSession> Sessions { get; } = [];
        public List<AgentKind[]> KindsAsked { get; } = [];

        public Task<List<Agent>> ListAlwaysOnAgentsAsync(CancellationToken ct) =>
            Task.FromResult(Agents.Where(a => a.AlwaysOn).ToList());

        public Task<AgentSession?> FindCandidateSessionAsync(Guid sessionId, AgentKind[] kinds, CancellationToken ct)
        {
            KindsAsked.Add(kinds);
            return Task.FromResult(Sessions.FirstOrDefault(s => s.Id == sessionId && s.CardId == null
                && kinds.Contains(s.AgentKind) && Live.Contains(s.Status)));
        }
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null,
            bool joinExisting = true) => throw new NotSupportedException();

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();

        public void Discard() => throw new NotSupportedException();
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeRcProbe : IRcBridgeProbe
    {
        public int Connections { get; set; } = 2;
        public bool Armed { get; set; } = true;
        public bool StateFileFound { get; set; } = true;
        public bool ConnectionCountMeasured { get; set; } = true;
        public int Calls { get; private set; }

        public RcProbeResult Probe(int pid)
        {
            Calls++;
            return new(Armed, Connections, StateFileFound, ConnectionCountMeasured);
        }
    }

    private sealed class RecordingHealthActions : ISessionHealthActions
    {
        public List<(Guid SessionId, DateTime Generation)> AutomaticArms { get; } = [];

        public Task EnqueueWhenIdleAsync(Guid sessionId, string text, CancellationToken ct) =>
            throw new InvalidOperationException("nothing is enqueued");

        public Task<Guid?> RequestAutomaticArmAsync(Guid sessionId, DateTime acceptedStartedAt, CancellationToken ct)
        {
            AutomaticArms.Add((sessionId, acceptedStartedAt));
            return Task.FromResult<Guid?>(Guid.NewGuid());
        }

        public Task KillSessionAsync(Guid sessionId, CancellationToken ct) =>
            throw new InvalidOperationException("nothing is killed");

        public Task<string> SnapshotScreenAsync(Guid sessionId, CancellationToken ct) => Task.FromResult("screen");

        public Task SendRawInputAsync(Guid sessionId, string input, CancellationToken ct) =>
            throw new InvalidOperationException("nothing is typed");

        public Task<bool> TryDismissRemoteControlMenuAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class ControllableRunnerClient : ISessionRunnerClient
    {
        public IReadOnlyList<SessionRunnerSessionDto> Sessions { get; set; } = [];

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => Task.FromResult(Sessions);
        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => throw new NotSupportedException();
    
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));
        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);
        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);
        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
}
}
